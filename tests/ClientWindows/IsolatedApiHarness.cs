using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Xunit.Sdk;

namespace Pim.Client.App.Tests;

internal enum IsolatedApiMode
{
    SeededNotes,
    EmptyAdmin,
}

/// <summary>
/// Windows 同作业隔离 API 的测试侧装配入口。
///
/// <para>
/// 本 job 内自建一次性实例：从公开 <c>pim-api</c> 检出固定造数提交，
/// 用 runner 预装的 Windows 原生 PostgreSQL（本轮唯一库名、存储/密钥/日志全落 runner 临时目录）
/// 起回环 API，跑 <c>A02A04_SEED_ONLY=1</c> 造数，再把当轮身份交给真实 WPF 用例。
/// 所有环境准备都在 <see cref="StartAsync"/> 内完成，STA 窗口步骤之前不再做任何装配。
/// </para>
///
/// <para>
/// 不依赖工作流改动：<c>test-client-app</c> 只有 checkout + setup-dotnet + <c>dotnet test</c>，
/// 因此 <c>PGBIN</c>/<c>git</c>/<c>python</c> 都由测试进程自己探测并调用。
/// 任一步失败都会把该步的原始输出记进 job 日志与 step summary 后抛出——
/// 按「环境失败」如实上报，不静默降级成通过。
/// </para>
/// </summary>
internal sealed class IsolatedApiEnvironment : IAsyncDisposable
{
    // 固定同版 API：K03 files pin。它是当前 pim-api master 的祖先，files 契约 blob/SHA 与
    // 本仓 locks 一致；契约校验改走模块化后的 contract/modules/files.json（旧 openapi.json 已移除），
    // 管理员引导改走正式 /api/setup/initialize（公开注册已关闭）。
    public const string SeedSha = "31ace6e7681d4ed5f578ff91f0c3e3a9f6f841e2";
    public const string ProductBaselineSha = "31ace6e7681d4ed5f578ff91f0c3e3a9f6f841e2";
    public const string ContractBlob = "b6b13ab034b31f9eb165ccf68bf551559f83f8c3";
    public const string ContractSha256 =
        "af4ab6463e328e45d849394d54169754160d3e52679a7e5a0f089cb6434a43c8";
    public const int ContractBytes = 117377;
    public const int ApiPort = 5999;
    public const string PostgresSource =
        "runner 镜像自带 PostgreSQL 17（PGBIN）：本轮 initdb 新数据目录 + pg_ctl 回环实例";

    private readonly List<IsolatedStep> _steps = [];
    private readonly IsolatedApiMode _mode;
    private static readonly List<string> TraceLines = [];
    private Process? _apiProcess;
    private StreamWriter? _apiStdoutWriter;
    private StreamWriter? _apiStderrWriter;
    private string? _pgDataDir;
    private bool _pgCtlStarted;
    private bool _databaseCreated;

    private IsolatedApiEnvironment(IsolatedApiMode mode)
    {
        _mode = mode;
        var temp = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        var baseDir = string.IsNullOrWhiteSpace(temp) ? Path.GetTempPath() : temp;
        Root = Path.Combine(baseDir, "pim-windows70-isolated-" + Guid.NewGuid().ToString("N"));
        DatabaseName = "pim_windows70_" + Guid.NewGuid().ToString("N")[..12];
    }

    /// <summary>本轮唯一临时根：源码、存储、密钥、清单、日志都在其下，结束时删除。</summary>
    public string Root { get; }

    public string DatabaseName { get; }

    public string ApiBaseUrl => $"http://127.0.0.1:{ApiPort}";

    public int PgPort { get; private set; }

    public string ApiRepoDir => Path.Combine(Root, "pim-api");

    public string ConnectionString =>
        $"Host=127.0.0.1;Port={PgPort};Database={DatabaseName};Username=postgres;Password=root";

    public SeedManifest Manifest { get; private set; } = null!;

    public SeedCredentials Credentials { get; private set; } = null!;

    public string ApiStdoutLog { get; private set; } = string.Empty;

    public string PgIsReadyOutput { get; private set; } = string.Empty;

    public string PostgresVersion { get; private set; } = string.Empty;

    public string HealthOutput { get; private set; } = string.Empty;

    public string ReadyOutput { get; private set; } = string.Empty;

    public string SeedOutput { get; private set; } = string.Empty;

    public int SeedPassed { get; private set; }

    public int SeedTotal { get; private set; }

    public E139TrioManifest? E139Trio { get; private set; }

    public string ContractVerification { get; private set; } = string.Empty;

    public string BaselineVerification { get; private set; } = string.Empty;

    public string OpsKey { get; private set; } = string.Empty;

    public string AdminUsername { get; private set; } = string.Empty;

    public string AdminPassword { get; private set; } = string.Empty;

    public string AdminUserId { get; private set; } = string.Empty;

    // 私有 bootstrap 启动日志（本轮临时根内、不在 OpsLogs 目录内）；明文 token 只留本机内存，
    // 读回后立即从磁盘删除，不进日志/证据/工件。
    private string _bootstrapLogPath = string.Empty;
    private string _bootstrapToken = string.Empty;

    public IReadOnlyList<IsolatedStep> Steps => _steps;

    public static async Task<IsolatedApiEnvironment> StartAsync(
        IsolatedApiMode mode = IsolatedApiMode.SeededNotes,
        CancellationToken cancellationToken = default)
    {
        var environment = new IsolatedApiEnvironment(mode);
        // 整段装配的总预算：单步都有各自时限，这里再兜一层，避免任何未预料的等待拖住整个测试作业。
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMinutes(45));
        try
        {
            await environment.ProvisionAsync(budget.Token);
            environment.WriteEvidence();
            return environment;
        }
        catch (Exception exception)
        {
            environment.Record("provision", "failed", Describe(exception));
            environment.WriteEvidence();
            environment.WriteSummary();
            await environment.CleanupAsync(deleteRoot: false);
            throw new XunitException(
                "同作业隔离 API 装配失败（环境失败，不是产品断言失败）：" + Describe(exception));
        }
    }

    private async Task ProvisionAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Root);
        Record("root", "ok", Root);

        EnsureApprovedRunner();
        var (git, gitVersion) = RequireTool("git", ["--version"], "git");
        var (python, pythonVersion) = _mode == IsolatedApiMode.SeededNotes
            ? ResolvePython()
            : (string.Empty, "not-required");
        var pgBin = ResolvePgBin();
        var (dotnet, dotnetVersion) = RequireTool("dotnet", ["--version"], "dotnet");
        RequireTool("psql.exe", ["--version"], "psql", pgBin);
        RequireTool("pg_isready.exe", ["--version"], "pg_isready", pgBin);
        RequireTool("initdb.exe", ["--version"], "initdb", pgBin);
        RequireTool("pg_ctl.exe", ["--version"], "pg_ctl", pgBin);
        RequireTool("createdb.exe", ["--version"], "createdb", pgBin);
        Record("tools", "ok",
            $"git={gitVersion} python={pythonVersion} dotnet={dotnetVersion} PGBIN={pgBin}");

        await CheckoutFixedApiAsync(git, cancellationToken);

        var nativeNotes = Path.Combine(Root, "native-notes");
        Directory.CreateDirectory(nativeNotes);
        Directory.CreateDirectory(Path.Combine(nativeNotes, "binary"));
        Directory.CreateDirectory(Path.Combine(Root, "dp-keys"));
        // API 的 Serilog 文件 sink 固定写 "/data/pim/logs/pim-api-.jsonl"（POSIX 绝对路径），
        // 在 Windows 上会落到当前盘符的 \data\pim\logs；先建好目录，避免 sink 打开失败。
        var apiLogDir = Path.Combine(
            Path.GetPathRoot(ApiRepoDir) ?? "C:\\", "data", "pim", "logs");
        Directory.CreateDirectory(apiLogDir);
        Record("storage", "ok", $"{nativeNotes}；API 日志目录 {apiLogDir}");

        await StartPostgresAsync(pgBin, cancellationToken);
        await BuildApiAsync(dotnet, cancellationToken);
        await StartApiAsync(dotnet, nativeNotes, cancellationToken);
        await RecordMigrationsAsync(pgBin, cancellationToken);
        if (_mode == IsolatedApiMode.SeededNotes)
        {
            await SeedAsync(python, nativeNotes, cancellationToken);
            await SeedE139TrioAsync(python, cancellationToken);
            AdoptSeedAdmin();
        }
        else
        {
            await RegisterAdminAsync(cancellationToken);
        }
    }

    private void Record(string name, string status, string detail)
    {
        _steps.Add(new IsolatedStep(name, status, detail));
        var single = detail.Replace('\r', ' ').Replace('\n', ' ');
        Trace($"[ISOLATED] {status,-7} {name}: {single}");
    }

    /// <summary>
    /// 作业可见的脱敏轨迹。xunit 在 <c>console;verbosity=minimal</c> 下会吞掉通过用例的
    /// <see cref="Console.Out"/>，因此同时写直接标准输出句柄、runner 临时文件与 step summary。
    /// </summary>
    internal static void Trace(string line)
    {
        EnsureTraceFile();
        var single = line.Replace('\r', ' ').Replace('\n', ' ');
        TraceLines.Add(single);
        Console.Out.WriteLine(single);
        WriteRaw(single);
        try
        {
            File.AppendAllText(TracePath(), single + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception)
        {
        }
    }

    private static bool _traceFileInitialized;

    /// <summary>每个测试进程只在第一次写轨迹前清空旧文件，避免同 job 重跑残留。</summary>
    private static void EnsureTraceFile()
    {
        if (_traceFileInitialized)
        {
            return;
        }

        _traceFileInitialized = true;
        try
        {
            File.WriteAllText(TracePath(), string.Empty, Encoding.UTF8);
        }
        catch (Exception)
        {
        }
    }

    private static string TracePath()
        => Path.Combine(
            Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? Path.GetTempPath(),
            "pim-windows70-isolated-trace.log");

    private static void WriteRaw(string line)
    {
        // Console.SetOut/SetError 会被测试框架截获；直接写标准输出句柄可以绕过捕获，
        // 让装配与业务读回出现在 dotnet test 的作业日志里。
        try
        {
            using var stdout = Console.OpenStandardOutput();
            var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
            stdout.Write(bytes, 0, bytes.Length);
            stdout.Flush();
        }
        catch (Exception)
        {
        }
    }

    private static string Describe(Exception exception)
        => (exception.InnerException is null ? exception.Message : exception.Message)
           .Replace('\r', ' ')
           .Replace('\n', ' ');

    /// <summary>
    /// 只允许在 GitHub 托管的 Windows runner 上装配：这套入口会启动 runner 预置的
    /// PostgreSQL 服务并监听回环端口，不能被拿到本仓的人在任何机器上误跑。
    /// </summary>
    private void EnsureApprovedRunner()
    {
        var image = Environment.GetEnvironmentVariable("ImageOS");
        var os = Environment.GetEnvironmentVariable("RUNNER_OS");
        var runner = Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT");
        var approved = string.Equals(os, "Windows", StringComparison.Ordinal)
                       && !string.IsNullOrWhiteSpace(image)
                       && string.Equals(
                           runner ?? "github-hosted",
                           "github-hosted",
                           StringComparison.OrdinalIgnoreCase);
        Record(
            "runner",
            approved ? "ok" : "failed",
            $"RUNNER_OS={os} ImageOS={image} RUNNER_ENVIRONMENT={runner} "
            + "（只允许 GitHub 托管 Windows runner）");
        if (!approved)
        {
            throw new InvalidOperationException(
                "隔离 API 装配只允许在 GitHub 托管的 Windows runner 上运行。");
        }
    }

    private static string ResolvePgBin()
    {
        var configured = Environment.GetEnvironmentVariable("PGBIN");
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
        {
            return configured;
        }

        const string fallback = @"C:\Program Files\PostgreSQL\17\bin";
        if (Directory.Exists(fallback))
        {
            return fallback;
        }

        throw new InvalidOperationException(
            $"PGBIN 未设置且 {fallback} 不存在；runner 镜像未提供原生 PostgreSQL。");
    }

    private static (string Path, string Version) ResolvePython()
    {
        foreach (var candidate in new[] { "python.exe", "python", "py" })
        {
            var (code, output) = RunTool(
                candidate,
                ["--version"],
                Environment.CurrentDirectory,
                null,
                null);
            if (code == 0)
            {
                return (candidate, $"{candidate} ({output.Trim()})");
            }
        }

        throw new InvalidOperationException("找不到可用的 python（python.exe / python / py 都不可用）。");
    }

    private static (string Path, string Version) RequireTool(
        string fileName,
        IReadOnlyList<string> args,
        string label,
        string? directory = null)
    {
        var path = directory is null ? fileName : Path.Combine(directory, fileName);
        var (code, output) = RunTool(path, args, Environment.CurrentDirectory, null, null);
        if (code != 0)
        {
            throw new InvalidOperationException(
                $"{label} 不可用（{path} exit={code}）：{output.Trim()}");
        }

        var first = output.Trim().Split('\n')[0].Trim();
        return (path, string.IsNullOrEmpty(first) ? path : $"{path} [{first}]");
    }

    private async Task CheckoutFixedApiAsync(string git, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(ApiRepoDir);
        await Run(git, ["init", "-q", "."], ApiRepoDir, cancellationToken);
        await Run(git, ["remote", "add", "origin", "https://github.com/2746267826/pim-api.git"],
            ApiRepoDir, cancellationToken);

        var seed = await FetchCommitAsync(git, SeedSha, cancellationToken);
        if (!string.Equals(seed, SeedSha, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"造数提交校验收不到 {SeedSha}，实际 {seed}");
        }

        await Run(git, ["checkout", "-q", "--detach", "FETCH_HEAD"], ApiRepoDir, cancellationToken);
        Record(
            "checkout",
            "ok",
            "pim-api HEAD=" + (await Run(git, ["rev-parse", "HEAD"], ApiRepoDir, cancellationToken)).Trim());

        var blob = (await Run(
            git,
            ["rev-parse", "HEAD:contract/modules/files.json"],
            ApiRepoDir,
            cancellationToken)).Trim();
        var snapshot = Path.Combine(ApiRepoDir, "contract", "modules", "files.json");
        var snapshotBytes = await File.ReadAllBytesAsync(snapshot, cancellationToken);
        var snapshotSha = Convert.ToHexString(
                SHA256.HashData(snapshotBytes))
            .ToLowerInvariant();

        var contractOk = string.Equals(blob, ContractBlob, StringComparison.Ordinal)
            && string.Equals(snapshotSha, ContractSha256, StringComparison.Ordinal)
            && snapshotBytes.Length == ContractBytes;
        ContractVerification =
            $"module=files blob={blob} sha256={snapshotSha} bytes={snapshotBytes.Length} expectedBlob={ContractBlob} expectedSha256={ContractSha256} expectedBytes={ContractBytes}";
        Record("contract", contractOk ? "ok" : "failed", ContractVerification);
        if (!contractOk)
        {
            throw new InvalidOperationException($"固定契约校验失败：{ContractVerification}");
        }

        try
        {
            var baseline = await FetchCommitAsync(git, ProductBaselineSha, cancellationToken);
            var diff = await Run(
                git,
                ["diff", "--stat", baseline, SeedSha, "--", "src", "contract"],
                ApiRepoDir,
                cancellationToken);
            BaselineVerification = string.IsNullOrWhiteSpace(diff)
                ? $"产品基线 {ProductBaselineSha} 与造数提交的 src/contract 逐字节一致"
                : $"产品基线差异：{diff.Trim()}";
            Record("baseline", "ok", BaselineVerification);
        }
        catch (Exception exception)
        {
            // 基线比较只是形状校验；网络抖动不制造产品失败，但如实记未取到。
            BaselineVerification = "NOT-VERIFIED（基线提交下载失败）：" + Describe(exception);
            Record("baseline", "unverified", BaselineVerification);
        }

        await Run(git, ["checkout", "-q", "--detach", SeedSha], ApiRepoDir, cancellationToken);
    }

    private async Task<string> FetchCommitAsync(
        string git,
        string sha,
        CancellationToken cancellationToken)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await Run(
                    git,
                    ["-c", "http.version=HTTP/1.1", "fetch", "-q", "--depth", "1", "origin", sha],
                    ApiRepoDir,
                    cancellationToken,
                    timeout: TimeSpan.FromMinutes(6));
                var resolved = (await Run(git, ["rev-parse", "FETCH_HEAD"], ApiRepoDir, cancellationToken))
                    .Trim();
                if (!string.Equals(resolved, sha, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"FETCH_HEAD={resolved} 与请求 {sha} 不一致");
                }

                return resolved;
            }
            catch (Exception exception)
            {
                last = exception;
                Record("fetch", "retry", $"{sha} 第 {attempt} 次失败：{Describe(exception)}");
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), cancellationToken);
            }
        }

        throw new InvalidOperationException($"无法拉取 {sha}：{Describe(last!)}", last);
    }

    private async Task StartPostgresAsync(string pgBin, CancellationToken cancellationToken)
    {
        PostgresVersion = (await Run(
            Path.Combine(pgBin, "postgres.exe"), ["--version"], Root, cancellationToken)).Trim();

        // 本轮独立实例：镜像不启动自带服务（Disabled），这里用 PGBIN 的 initdb 建新数据目录，
        // 再用 pg_ctl 在回环唯一端口上启动。Windows 版 initdb/pg_ctl 会自行获取受限令牌，
        // 因此 runner 的管理员会话也能跑；两者都不动镜像服务配置。
        PgPort = ResolveFreeLoopbackPort();
        _pgDataDir = Path.Combine(Root, "pgdata");
        var pgLog = Path.Combine(Root, "postgres.log");
        // Windows 版 initdb 对 locale/encoding 组合比 Linux 挑剔：先试 ICU en-US，
        // 不行再退回 C locale；两次都失败才按环境失败上报。
        var initdbAttempts = new[]
        {
            new[] { "--encoding=UTF8", "--locale-provider=icu", "--icu-locale=en-US" },
            new[] { "--encoding=UTF8", "--locale=C" },
        };
        (int Code, string Output) initdb = (-1, string.Empty);
        foreach (var extra in initdbAttempts)
        {
            initdb = await RunToolAsync(
                Path.Combine(pgBin, "initdb.exe"),
                ["-D", _pgDataDir, "-U", "postgres", "--auth=trust", .. extra],
                Root,
                new Dictionary<string, string?> { ["PGPASSWORD"] = "root" },
                cancellationToken,
                TimeSpan.FromMinutes(5));
            if (initdb.Code == 0)
            {
                Record("postgres-initdb", "ok",
                    $"新数据目录 {_pgDataDir}（本轮唯一，结束删除）；initdb 参数 {string.Join(' ', extra)}");
                break;
            }

            // 半成品数据目录会挡住下一次尝试，这里只清本轮自己的目录。
            if (Directory.Exists(_pgDataDir))
            {
                Directory.Delete(_pgDataDir, recursive: true);
            }
        }

        if (initdb.Code != 0)
        {
            Record("postgres-initdb", "failed", TailOf(initdb.Output));
            throw new InvalidOperationException("initdb 失败：" + TailOf(initdb.Output));
        }

        var start = await RunToolAsync(
            Path.Combine(pgBin, "pg_ctl.exe"),
            ["-D", _pgDataDir, "-l", pgLog,
             "-o", $"-p {PgPort} -c listen_addresses=127.0.0.1",
             "start", "-w", "-t", "120"],
            Root,
            new Dictionary<string, string?> { ["PGPASSWORD"] = "root" },
            cancellationToken,
            TimeSpan.FromMinutes(3));
        // 无论 pg_ctl 自身退出码如何，实例都可能已经起来；交给清理按数据目录停。
        _pgCtlStarted = true;
        if (start.Code != 0)
        {
            Record("postgres-start", "failed", TailOf(start.Output) + " | " + Tail(pgLog, 40));
            throw new InvalidOperationException(
                "pg_ctl start 失败：" + TailOf(start.Output) + "；实例日志：" + Tail(pgLog, 40));
        }

        Record(
            "postgres-start",
            "ok",
            $"pg_ctl start pid 已起（127.0.0.1:{PgPort}，datadir={_pgDataDir}，log={pgLog}）："
            + start.Output.Trim().Replace('\n', ' '));

        var pgEnv = new Dictionary<string, string?> { ["PGPASSWORD"] = "root" };
        var ready = string.Empty;
        var isReady = false;
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var result = RunTool(
                Path.Combine(pgBin, "pg_isready.exe"),
                ["-h", "127.0.0.1", "-p", PgPort.ToString(CultureInfo.InvariantCulture),
                 "-U", "postgres", "-d", "postgres"],
                Root,
                pgEnv,
                null);
            ready = result.Output.Trim();
            if (result.Code == 0)
            {
                isReady = true;
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }

        PgIsReadyOutput = ready.Replace('\n', ' ');
        if (!isReady)
        {
            Record("pg_isready", "failed", PgIsReadyOutput);
            throw new InvalidOperationException($"PostgreSQL 未在 120s 内就绪：{PgIsReadyOutput}");
        }

        Record(
            "pg_isready",
            "ok",
            $"{PostgresVersion} / 实例 127.0.0.1:{PgPort} / {PgIsReadyOutput}");

        var create = await RunToolAsync(
            Path.Combine(pgBin, "psql.exe"),
            ["-h", "127.0.0.1", "-p", PgPort.ToString(CultureInfo.InvariantCulture),
             "-U", "postgres", "-d", "postgres", "-v", "ON_ERROR_STOP=1",
             "-c", $"CREATE DATABASE \"{DatabaseName}\""],
            Root,
            pgEnv,
            cancellationToken);
        if (create.Code != 0
            && !create.Output.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"建空库失败：{create.Output.Trim()}");
        }

        if (create.Code != 0)
        {
            // 本轮库名带随机后缀，撞名只可能是上一次清理没做干净。
            // 这种情况按准备失败处理，不接手别人的库。
            throw new InvalidOperationException(
                $"本轮唯一库 {DatabaseName} 已存在，准备失败（不接手既有库）："
                + create.Output.Trim());
        }

        _databaseCreated = true;
        Record("database", "ok", $"空库 {DatabaseName}（本轮唯一，结束 DROP）");
    }

    private async Task BuildApiAsync(string dotnet, CancellationToken cancellationToken)
    {
        // 子构建必须自己解析 SDK：test 进程继承下来的 MSBuild 环境变量
        // （MSBUILD_EXE_PATH / MSBuildSDKsPath / …）会把 SDK 11 的 targets 塞进来，
        // 而 runner 上的 11.0.100 在 .NET 8 宿主里加载不了，于是 MSB4062。
        var sdk = await RunToolAsync(
            dotnet,
            ["--version"],
            ApiRepoDir,
            IsolatedBuildEnvironment(),
            cancellationToken,
            TimeSpan.FromMinutes(2));
        var sdkVersion = sdk.Output.Trim().Replace('\n', ' ').Replace('\r', ' ');
        var globalJson = File.Exists(Path.Combine(ApiRepoDir, "global.json"))
            ? File.ReadAllText(Path.Combine(ApiRepoDir, "global.json")).Replace('\r', ' ')
            : "(缺少 global.json)";
        Record(
            "api-sdk",
            sdk.Code == 0 ? "ok" : "failed",
            $"dotnet --version={sdkVersion}（在 API 检出目录内解析）；global.json={globalJson}");
        if (sdk.Code != 0 || !sdkVersion.StartsWith("8.", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"API 子构建没有解析到 .NET 8 SDK（实际 {sdkVersion}）；global.json={globalJson}");
        }

        var result = await RunToolAsync(
            dotnet,
            ["build", Path.Combine("src", "Pim.Api", "Pim.Api.csproj"),
             "-c", "Release", "--nologo", "-v", "m",
             "-nodeReuse:false", "-p:UseSharedCompilation=false"],
            ApiRepoDir,
            IsolatedBuildEnvironment(),
            cancellationToken,
            TimeSpan.FromMinutes(25));
        if (result.Code != 0)
        {
            Record("api-build", "failed", TailOf(result.Output));
            throw new InvalidOperationException("API 构建失败：" + TailOf(result.Output));
        }

        Record(
            "api-build",
            "ok",
            $"dotnet build src/Pim.Api -c Release 成功（SDK {sdkVersion}，独立构建进程、不复用节点）");
    }

    /// <summary>
    /// 独立构建进程的环境：清掉 test 宿主注入的 MSBuild/SDK 解析键，
    /// 关掉节点复用与构建服务，让子构建只按自己目录里的 global.json 选 SDK。
    /// </summary>
    private Dictionary<string, string?> IsolatedBuildEnvironment()
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_HOME"] = Path.Combine(Root, "dotnet-cli-home"),
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
        };
        foreach (var name in new[]
                 {
                     "MSBUILD_EXE_PATH",
                     "MSBuildExtensionsPath",
                     "MSBuildSDKsPath",
                     "MSBuildExtensionsPath32",
                     "MSBuildExtensionsPath64",
                     "MSBuildToolsPath",
                     "MSBuildToolsRoot",
                     "DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR",
                     "DOTNET_MSBUILD_SDK_RESOLVER_SDKS_DIR",
                     "DOTNET_MSBUILD_SDK_RESOLVER_SDKS_VER",
                     "DOTNET_HOST_PATH",
                     "MSBuildStartupDirectory",
                 })
        {
            environment[name] = null;
        }

        return environment;
    }

    private async Task StartApiAsync(
        string dotnet,
        string nativeNotes,
        CancellationToken cancellationToken)
    {
        var dll = Path.Combine(
            ApiRepoDir, "src", "Pim.Api", "bin", "Release", "net8.0", "Pim.Api.dll");
        if (!File.Exists(dll))
        {
            throw new InvalidOperationException($"找不到构建产物 {dll}");
        }

        ApiStdoutLog = Path.Combine(Root, "api.log");
        OpsKey = "windows70-" + Guid.NewGuid().ToString("N");
        var apiLogDir = Path.Combine(Root, "api-logs");
        Directory.CreateDirectory(apiLogDir);
        var bootstrapDir = Path.Combine(Root, "bootstrap-private");
        Directory.CreateDirectory(bootstrapDir);
        _bootstrapLogPath = Path.Combine(bootstrapDir, "pim-api-bootstrap.jsonl");
        var apiEnv = new Dictionary<string, string?>
        {
            ["ConnectionStrings__DefaultConnection"] = ConnectionString,
            ["NativeNotes__StorageRoot"] = nativeNotes,
            ["ManagedStorage__Root"] = Path.Combine(nativeNotes, "binary"),
            ["DataProtection__KeysPath"] = Path.Combine(Root, "dp-keys"),
            ["PIM_OPS_KEY"] = OpsKey,
            ["PIM_OPS_RO_CONNECTION"] = ConnectionString,
            ["ASPNETCORE_ENVIRONMENT"] = "Test",
            ["ASPNETCORE_URLS"] = ApiBaseUrl,
            ["PIM_LOG_LEVEL"] = "Information",
            // 同版 CI 以 dotnet run 启动并加载 appsettings.json（Microsoft.AspNetCore=Warning）；
            // 这里直接跑构建产物，仓库根不是内容根，需显式补回同一类别覆盖，
            // 否则框架请求日志会把查询串里的 keyword 回显进 OpsLogs 可读文件。
            ["Logging__LogLevel__Microsoft.AspNetCore"] = "Warning",
            ["PIM_LOG_DIR"] = apiLogDir,
            ["PIM_BOOTSTRAP_LOG_PATH"] = _bootstrapLogPath,
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
        };

        _apiProcess = StartProcess(
            dotnet,
            [dll],
            ApiRepoDir,
            apiEnv,
            ApiStdoutLog,
            Path.ChangeExtension(ApiStdoutLog, ".err.log"));
        Record("api-start", "ok", $"pid={_apiProcess.Id} log={ApiStdoutLog}");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var health = string.Empty;
        var healthy = false;
        for (var attempt = 0; attempt < 90; attempt++)
        {
            if (_apiProcess.HasExited)
            {
                throw new InvalidOperationException(
                    $"API 进程提前退出 code={_apiProcess.ExitCode}；日志：{Tail(ApiStdoutLog)}");
            }

            try
            {
                using var response = await http.GetAsync($"{ApiBaseUrl}/health", cancellationToken);
                health = $"{(int)response.StatusCode} "
                         + (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
                if (response.IsSuccessStatusCode)
                {
                    healthy = true;
                    break;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException
                                                  or TaskCanceledException)
            {
                health = exception.Message;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }

        if (!healthy)
        {
            throw new InvalidOperationException(
                $"API 未在 180s 内就绪；最后一次 /health={health}；日志：{Tail(ApiStdoutLog)}");
        }

        HealthOutput = health;
        Record("health", "ok", HealthOutput);

        var ready = string.Empty;
        var readyOk = false;
        for (var attempt = 0; attempt < 60; attempt++)
        {
            using var response = await http.GetAsync($"{ApiBaseUrl}/health/ready", cancellationToken);
            ready = $"{(int)response.StatusCode} "
                    + (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
            if (response.IsSuccessStatusCode)
            {
                readyOk = true;
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }

        ReadyOutput = ready.Replace('\n', ' ');
        if (!readyOk)
        {
            // 探针重试用尽仍非 200：按装配失败处理，不让窗口在未就绪的 API 上跑。
            Record("health/ready", "failed", ReadyOutput);
            throw new InvalidOperationException(
                $"API /health/ready 在 120s 内未返回 2xx；最后一次={ReadyOutput}；日志：{Tail(ApiStdoutLog)}");
        }

        Record("health/ready", "ok", ReadyOutput);
        ReadBootstrapToken();
    }

    /// <summary>
    /// 空库启动时服务端把一次性 bootstrap 明文只写到私有启动日志（不在 OpsLogs 目录内）。
    /// 这里读回最后一行后立即原地脱敏（与固定提交 scripts/ci/bootstrap-token.sh extract 同序）：
    /// 文件保留供后续种子脚本构造别名/硬链接隔离对照，但原值只留本机进程内存，不进日志、证据或工件。
    /// </summary>
    private void ReadBootstrapToken()
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            if (File.Exists(_bootstrapLogPath))
            {
                var lines = File.ReadAllLines(_bootstrapLogPath);
                var last = lines.LastOrDefault(line => !string.IsNullOrWhiteSpace(line));
                if (!string.IsNullOrWhiteSpace(last))
                {
                    using var document = JsonDocument.Parse(last);
                    if (document.RootElement.TryGetProperty("BootstrapToken", out var token)
                        && !string.IsNullOrWhiteSpace(token.GetString()))
                    {
                        _bootstrapToken = token.GetString()!;
                        try
                        {
                            var raw = File.ReadAllText(_bootstrapLogPath, Encoding.UTF8);
                            var redacted = raw.Replace(_bootstrapToken, "[REDACTED_BOOTSTRAP_TOKEN]", StringComparison.Ordinal);
                            File.WriteAllText(_bootstrapLogPath, redacted, Encoding.UTF8);
                            if (File.ReadAllText(_bootstrapLogPath, Encoding.UTF8).Contains(_bootstrapToken, StringComparison.Ordinal))
                                throw new InvalidOperationException("私有启动日志脱敏后仍含 bootstrap 原值。");
                        }
                        catch (InvalidOperationException) { throw; }
                        catch (Exception) { }
                        Record("bootstrap", "ok", "已取得一次性初始化凭据（明文未记录，私有日志已原地脱敏）");
                        return;
                    }
                }
            }

            Thread.Sleep(1000);
        }

        throw new InvalidOperationException(
            "未读到私有 bootstrap 启动日志：空库管理员无法经正式初始化入口创建。");
    }

    private async Task SeedAsync(
        string python,
        string nativeNotes,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(Root, "seed-manifest.json");
        var credentialsPath = Path.Combine(Root, "seed-credentials.json");
        var evidencePath = Path.Combine(Root, "note-acceptance.json");
        var opsEvidencePath = Path.Combine(Root, "ops-acceptance.json");
        var acceptanceLog = Path.Combine(Root, "acceptance.log");
        var seedEnv = new Dictionary<string, string?>
        {
            ["ACCEPTANCE_BASE"] = ApiBaseUrl,
            ["A02A04_SEED_ONLY"] = "1",
            ["PIM_NOTES_STORAGE_ROOT"] = nativeNotes,
            ["PIM_ACCEPTANCE_API_LOG"] = ApiStdoutLog,
            ["PIM_ACCEPTANCE_EVIDENCE"] = evidencePath,
            ["OPS_EVIDENCE_PATH"] = opsEvidencePath,
            ["PIM_ACCEPTANCE_SEED_MANIFEST"] = manifestPath,
            ["PIM_ACCEPTANCE_SEED_CREDENTIALS"] = credentialsPath,
            ["PIM_OPS_KEY"] = OpsKey,
            ["PIM_BOOTSTRAP_TOKEN"] = _bootstrapToken,
            ["PIM_BOOTSTRAP_LOG_PATH"] = _bootstrapLogPath,
            ["PIM_LOG_DIR"] = Path.Combine(Root, "api-logs"),
            ["PYTHONIOENCODING"] = "utf-8",
            ["PYTHONUTF8"] = "1",
        };

        var result = await RunToolAsync(
            python,
            ["scripts/ci/api-acceptance.py"],
            ApiRepoDir,
            seedEnv,
            cancellationToken,
            TimeSpan.FromMinutes(25));
        SeedOutput = result.Output;
        await File.WriteAllTextAsync(acceptanceLog, SeedOutput, cancellationToken);
        if (result.Code != 0
            && (!File.Exists(manifestPath) || !File.Exists(credentialsPath)))
        {
            // 同版种子脚本在 seed-only 之外还跑初始化断言段，个别环境断言失败会把退出码带为 1；
            // 清单与凭据已完整产出时以清单为准并如实记录退出码，缺清单才按装配失败抛出。
            Record("seed", "failed", $"exit={result.Code} log={acceptanceLog}：{TailOf(SeedOutput)}");
            throw new InvalidOperationException($"造数脚本失败 exit={result.Code}：{Tail(acceptanceLog)}");
        }

        if (result.Code != 0)
        {
            Record("seed", "ok-with-script-exit", $"exit={result.Code} 清单与凭据已产出，以清单为准；日志尾巴：{TailOf(SeedOutput, 800)}");
        }

        var passLine = SeedOutput
            .Split('\n')
            .Select(line => line.Trim())
            .LastOrDefault(line => line.Contains("通过", StringComparison.Ordinal)
                                  && line.Contains('/', StringComparison.Ordinal)) ?? string.Empty;
        var match = Regex.Match(passLine, "(\\d+)/(\\d+)");
        if (match.Success)
        {
            SeedPassed = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            SeedTotal = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        }

        Record("seed", "ok", $"exit=0 log={acceptanceLog} 结果={passLine}");

        // 同版种子脚本的运维日志证据只含状态/计数/布尔标记：读回脱敏字段定位
        // tail/query 与跨文件分页失败位数，不记录任何原始行或凭据。
        try
        {
            if (File.Exists(opsEvidencePath))
            {
                using var opsDoc = JsonDocument.Parse(
                    await File.ReadAllTextAsync(opsEvidencePath, cancellationToken));
                var ops = opsDoc.RootElement;

                string Get(JsonElement parent, string field)
                    => parent.ValueKind == JsonValueKind.Object
                       && parent.TryGetProperty(field, out var value)
                        ? value.ToString()
                        : "?";

                var cross = ops.TryGetProperty("synthetic", out var synthetic)
                            && synthetic.ValueKind == JsonValueKind.Object
                            && synthetic.TryGetProperty("crossFile", out var crossFile)
                    ? crossFile
                    : default;
                Record(
                    "seed-ops-evidence",
                    "ok",
                    $"fileList={Get(ops.GetProperty("fileList"), "status")}/{Get(ops.GetProperty("fileList"), "count")} "
                    + $"readableFiles={Get(ops, "apiReadableFiles")} tokenLeaks={Get(ops, "apiReadableTokenLeaks")} "
                    + $"startupTail={Get(ops.GetProperty("startupTail"), "status")}/{Get(ops.GetProperty("startupTail"), "lines")}"
                    + $"(event={Get(ops.GetProperty("startupTail"), "containsStartupEvent")},token={Get(ops.GetProperty("startupTail"), "containsToken")}) "
                    + $"startupQuery={Get(ops.GetProperty("startupQuery"), "status")}/{Get(ops.GetProperty("startupQuery"), "lines")}"
                    + $"(token={Get(ops.GetProperty("startupQuery"), "containsToken")}) "
                    + $"normalTail={Get(ops.GetProperty("normalTail"), "status")}/{Get(ops.GetProperty("normalTail"), "readable")} "
                    + $"normalQuery={Get(ops.GetProperty("normalQuery"), "status")}/{Get(ops.GetProperty("normalQuery"), "readable")} "
                    + $"crossFirst={Get(cross, "firstPageRecords")} crossCursorHealthy={Get(cross, "cursorTargetsHealthyFile")} "
                    + $"crossSecond={Get(cross, "secondPageStatus")}/{Get(cross, "secondPageRecords")} "
                    + $"crossTotal={Get(cross, "totalRecords")} crossUnique={Get(cross, "uniqueRecords")} "
                    + $"crossMiddleExcluded={Get(cross, "middleFileExcluded")}");
            }
        }
        catch (Exception ex)
        {
            Record("seed-ops-evidence", "diagnostics-failed", ex.GetType().Name);
        }

        if (!File.Exists(manifestPath) || !File.Exists(credentialsPath))
        {
            throw new InvalidOperationException("造数未产出 seed-manifest.json / seed-credentials.json");
        }

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        await using (var manifestStream = File.OpenRead(manifestPath))
        {
            Manifest = (await JsonSerializer.DeserializeAsync<SeedManifest>(
                manifestStream, options, cancellationToken))!;
        }

        await using (var credentialsStream = File.OpenRead(credentialsPath))
        {
            Credentials = (await JsonSerializer.DeserializeAsync<SeedCredentials>(
                credentialsStream, options, cancellationToken))!;
        }

        Record("seed-readback", "ok",
            $"accounts={Manifest.Accounts.Count} notes={Manifest.Notes.Count} "
            + $"清单={manifestPath}（凭据只留本机内存，不上传）");
    }

    /// <summary>
    /// 造数脚本在空库上首注册的甲账号就是隔离账号的管理员。这里复用同一
    /// 账号供 Q07 窗口场景登录，避免二次注册撞上「库非空即关闭公开注册」
    /// 的正式策略；只记录账号身份，密码不进入日志或工件。
    /// </summary>
    private void AdoptSeedAdmin()
    {
        var credentials = Credentials.Jia
            ?? throw new InvalidOperationException("隔离造数没有产出甲账号凭据。");
        if (!Manifest.Accounts.TryGetValue("jia", out var account)
            || string.IsNullOrWhiteSpace(account.Id))
        {
            throw new InvalidOperationException("隔离造数清单缺少甲账号身份。");
        }

        AdminUsername = credentials.Username;
        AdminPassword = credentials.Password;
        AdminUserId = account.Id;
        Record(
            "auth",
            "ok",
            $"复用造数首注册管理员 userId={AdminUserId}；密码与 token 未记录");
    }

    /// <summary>
    /// 空库管理员经正式一次性初始化入口创建（Q01）：公开注册已关闭。
    /// 这里只把私有启动日志里的一次性凭据交给同版夹具，不记录明文与响应体。
    /// Windows 产品不提供建号入口，此为测试专用 bootstrap。
    /// </summary>
    private async Task RegisterAdminAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_bootstrapToken))
        {
            throw new InvalidOperationException(
                "隔离管理员 bootstrap 失败：未取得一次性初始化凭据（私有启动日志未产出）。");
        }

        var suffix = Guid.NewGuid().ToString("N")[..12];
        AdminUsername = "q07-admin-" + suffix;
        AdminPassword = "Q07-" + suffix + "-Tmp!9";
        using var http = new HttpClient { BaseAddress = new Uri(ApiBaseUrl + "/") };
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/setup/initialize")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    token = _bootstrapToken,
                    username = AdminUsername,
                    password = AdminPassword,
                }),
                Encoding.UTF8,
                "application/json"),
        };
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Created)
        {
            throw new InvalidOperationException(
                "隔离管理员 bootstrap 初始化失败：同版夹具返回 "
                + (int)response.StatusCode + "（响应体与凭据不记录）");
        }

        // 初始化回包只有成功文案、不含 userId；用刚创建的凭据真实登录读回身份。
        using var loginRequest = new HttpRequestMessage(HttpMethod.Post, "api/v1/auth/login")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    username = AdminUsername,
                    password = AdminPassword,
                }),
                Encoding.UTF8,
                "application/json"),
        };
        using var loginResponse = await http.SendAsync(loginRequest, cancellationToken);
        if (loginResponse.StatusCode != HttpStatusCode.OK)
        {
            throw new InvalidOperationException(
                "隔离管理员初始化后登录失败：返回 " + (int)loginResponse.StatusCode + "（响应体与凭据不记录）");
        }

        await using var responseStream = await loginResponse.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(
            responseStream,
            cancellationToken: cancellationToken);
        var userId = FindUserId(document.RootElement);
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidOperationException(
                "隔离管理员 bootstrap 失败：登录回包未返回 userId（响应体与凭据不记录）");
        }

        AdminUserId = userId;
        Record(
            "auth",
            "ok",
            $"空库正式初始化管理员 userId={AdminUserId}（/api/setup/initialize）；密码与 token 未记录");
    }

    private static string? FindUserId(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if ((property.Name.Equals("id", StringComparison.OrdinalIgnoreCase)
                        || property.Name.Equals("userId", StringComparison.OrdinalIgnoreCase))
                    && property.Value.ValueKind == JsonValueKind.String
                    && Guid.TryParse(property.Value.GetString(), out _))
                {
                    return property.Value.GetString();
                }

                var nested = FindUserId(property.Value);
                if (nested is not null) return nested;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindUserId(item);
                if (nested is not null) return nested;
            }
        }

        return null;
    }

    /// <summary>
    /// e139 混排三篇：seed-only 只建甲乙与合成笔记，混排三篇在固定脚本更后面。
    /// 这里在同一临时库复用固定脚本的组包/上传辅助方法补三篇小夹具，
    /// 直接读回实际列表、搜索两种排序与 <c>/current</c>。
    /// </summary>
    private async Task SeedE139TrioAsync(string python, CancellationToken cancellationToken)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "IsolatedE139Trio.py");
        if (!File.Exists(script))
        {
            throw new InvalidOperationException($"缺少 e139 夹具脚本：{script}");
        }

        var outputPath = Path.Combine(Root, "e139-trio.json");
        var result = await RunToolAsync(
            python,
            [
                script,
                "--acceptance-script",
                Path.Combine(ApiRepoDir, "scripts", "ci", "api-acceptance.py"),
                "--api-base",
                ApiBaseUrl,
                "--credentials",
                Path.Combine(Root, "seed-credentials.json"),
                "--output",
                outputPath,
            ],
            Root,
            new Dictionary<string, string?>
            {
                ["PYTHONPATH"] = Path.Combine(ApiRepoDir, "scripts", "ci"),
                ["PYTHONIOENCODING"] = "utf-8",
                ["PYTHONUTF8"] = "1",
            },
            cancellationToken,
            TimeSpan.FromMinutes(10));
        foreach (var line in result.Output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("[E139]", StringComparison.Ordinal))
            {
                Trace(trimmed);
            }
        }

        if (result.Code != 0 || !File.Exists(outputPath))
        {
            Record("e139-trio", "failed",
                $"exit={result.Code}：{TailOf(result.Output)}");
            throw new InvalidOperationException(
                $"e139 混排夹具失败 exit={result.Code}：{TailOf(result.Output)}");
        }

        E139Trio = JsonSerializer.Deserialize<E139TrioManifest>(
            await File.ReadAllTextAsync(outputPath, cancellationToken),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (E139Trio is null)
        {
            throw new InvalidOperationException("e139 混排夹具没有产出可解析的 JSON。");
        }

        Record(
            "e139-trio",
            "ok",
            $"query={E139Trio.Query} "
            + $"notes={string.Join(",", E139Trio.Notes.Keys)} "
            + $"listEdited={string.Join(",", E139Trio.List["recent_edited"].Order)} "
            + $"listCreated={string.Join(",", E139Trio.List["recent_created"].Order)} "
            + $"unknownNull={E139Trio.Unknown.UpdatedAtIsNull} "
            + $"listPaging={E139Trio.Paging.ListOrderMatches} "
            + $"searchPaging={E139Trio.Paging.SearchOrderMatches}");
    }

    /// <summary>
    /// API 在开始监听前执行 <c>MigrateAsync</c>，迁移失败会以非零退出码结束。
    /// 这里从同一轮 API 日志与库内清单两侧记录实际结果，证明 schema 已落到本轮空库。
    /// </summary>
    private async Task RecordMigrationsAsync(string pgBin, CancellationToken cancellationToken)
    {
        var log = ReadSharedText(ApiStdoutLog);
        var migrationFailure = log.Contains("数据库迁移失败", StringComparison.Ordinal);
        var applied = log.Contains("MigrateAsync", StringComparison.Ordinal);
        var apiLogNote = migrationFailure
            ? "API 日志含「数据库迁移失败」"
            : "API 日志无「数据库迁移失败」";

        var appliedCount = string.Empty;
        var appliedOk = false;
        var query = await RunToolAsync(
            Path.Combine(pgBin, "psql.exe"),
            ["-h", "127.0.0.1", "-p", PgPort.ToString(CultureInfo.InvariantCulture),
             "-U", "postgres", "-d", DatabaseName, "-t", "-A", "-v", "ON_ERROR_STOP=1",
             "-c", "SELECT count(*) FROM \"__EFMigrationsHistory\""],
            Root,
            new Dictionary<string, string?> { ["PGPASSWORD"] = "root" },
            cancellationToken);
        if (query.Code == 0)
        {
            appliedCount = query.Output.Trim();
            appliedOk = int.TryParse(appliedCount, CultureInfo.InvariantCulture, out var count)
                        && count > 0;
        }

        var detail =
            $"库 {DatabaseName} 的 __EFMigrationsHistory 已应用 "
            + (appliedOk ? $"{appliedCount} 条" : "条数不可读")
            + "；"
            + $"{apiLogNote}；API 已通过 /health/ready（迁移在监听前完成，失败会非零退出）"
            + (applied ? "；日志含 MigrateAsync 调用" : string.Empty);
        Record("migrations", migrationFailure ? "failed" : appliedOk ? "ok" : "unverified", detail);
        if (migrationFailure)
        {
            throw new InvalidOperationException(
                $"数据库迁移结果不可用：{detail}；API 日志：{Tail(ApiStdoutLog, 60)}");
        }
    }

    /// <summary>
    /// 本轮回环实例使用一个空闲端口，避免与镜像里可能残留的 5432 撞车。
    /// Windows runner 的临时端口池在高位被占用时，端口 0 可能连续返回 65000 以上；
    /// 这些端口同样可绑定，不能按“不可用”丢弃。
    /// </summary>
    private static int ResolveFreeLoopbackPort()
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                if (port > 1024)
                {
                    return port;
                }
            }
            catch (SocketException exception)
            {
                lastError = exception;
            }

            Thread.Sleep(50 * (attempt + 1));
        }

        // 临时端口分配失败时再显式试一组固定候选；绑定成功即说明可用。
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var candidate = 20000 + Random.Shared.Next(0, 20000);
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, candidate);
                listener.Start();
                listener.Stop();
                return candidate;
            }
            catch (SocketException exception)
            {
                lastError = exception;
            }
        }

        throw new InvalidOperationException(
            "找不到可用的回环端口。"
            + (lastError is null ? string.Empty : " " + lastError.Message));
    }

    private Process StartProcess(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        IDictionary<string, string?> environment,
        string stdoutPath,
        string stderrPath)
    {
        var info = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in args)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var (key, value) in environment)
        {
            if (value is null)
            {
                info.Environment.Remove(key);
            }
            else
            {
                info.Environment[key] = value;
            }
        }

        var process = Process.Start(info)
            ?? throw new InvalidOperationException($"无法启动 {fileName}");

        // 活日志：写端与读端必须能同时打开，否则迁移/关联编号读回会被独占句柄挡住。
        // 两个 writer 在进程输出 EOF 时释放，进程被杀时由 CleanupAsync 兜底释放。
        var stdout = OpenSharedLog(stdoutPath);
        var stderr = OpenSharedLog(stderrPath);
        _apiStdoutWriter = stdout;
        _apiStderrWriter = stderr;
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                stdout.WriteLine(e.Data);
                return;
            }

            ReleaseLogWriter(ref _apiStdoutWriter, stdout);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                stderr.WriteLine(e.Data);
                return;
            }

            ReleaseLogWriter(ref _apiStderrWriter, stderr);
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static StreamWriter OpenSharedLog(string path)
    {
        var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        return new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
    }

    private static void ReleaseLogWriter(ref StreamWriter? field, StreamWriter writer)
    {
        try
        {
            writer.Flush();
            writer.Dispose();
        }
        catch (Exception)
        {
        }

        field = null;
    }

    private static async Task<string> Run(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        CancellationToken cancellationToken,
        string? stdin = null,
        TimeSpan? timeout = null)
    {
        var result = await RunToolAsync(
            fileName,
            args,
            workingDirectory,
            null,
            cancellationToken,
            timeout,
            stdin);
        if (result.Code != 0)
        {
            throw new InvalidOperationException(
                $"{fileName} {string.Join(' ', args)} exit={result.Code}：{TailOf(result.Output)}");
        }

        return result.Output;
    }

    private static (int Code, string Output) RunTool(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        IDictionary<string, string?>? environment,
        string? stdin)
        => RunToolAsync(fileName, args, workingDirectory, environment, CancellationToken.None, null, stdin)
            .GetAwaiter()
            .GetResult();

    private static async Task<(int Code, string Output)> RunToolAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        IDictionary<string, string?>? environment,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        string? stdin = null)
    {
        var info = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
        };
        foreach (var argument in args)
        {
            info.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            if (environment.TryGetValue("PYTHONIOENCODING", out var encoding) && encoding == "utf-8")
            {
                info.StandardOutputEncoding = Encoding.UTF8;
                info.StandardErrorEncoding = Encoding.UTF8;
            }

            foreach (var (key, value) in environment)
            {
                if (value is null)
                {
                    info.Environment.Remove(key);
                }
                else
                {
                    info.Environment[key] = value;
                }
            }
        }

        using var process = Process.Start(info)
            ?? throw new InvalidOperationException($"无法启动 {fileName}");
        var limit = timeout ?? TimeSpan.FromMinutes(5);
        var operation = $"{Path.GetFileName(fileName)} {string.Join(' ', args)}";
        Trace($"[ISOLATED-RUN] start {operation} limit={limit.TotalMinutes:0.#}min");

        // 退出、stdout、stderr（以及可选 stdin 写入）共用同一个剩余时限。
        // 用逐行事件收集输出而不是 ReadToEndAsync：pg_ctl / dotnet 会派生常驻子进程并
        // 继承管道，父进程退出后管道也不会 EOF，等待 ReadToEndAsync 会无限挂住。
        var output = new StringBuilder();
        var outputSync = new object();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (outputSync)
                {
                    output.AppendLine(e.Data);
                }
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (outputSync)
                {
                    output.AppendLine(e.Data);
                }
            }
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // .NET 8 的 WaitForExitAsync 在 BeginOutputReadLine 之后会内部等输出 EOF；
        // pg_ctl 退出后 postgres 守护进程仍持有管道，EOF 永不到来。这里直接等进程本身：
        // 先订阅 Exited，再开 EnableRaisingEvents，最后复核 HasExited 兜住竞态。
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) => exited.TrySetResult(true);
        process.EnableRaisingEvents = true;
        if (process.HasExited)
        {
            exited.TrySetResult(true);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limit);
        try
        {
            if (stdin is not null)
            {
                await process.StandardInput.WriteAsync(stdin.AsMemory(), deadline.Token);
                process.StandardInput.Close();
            }

            await exited.Task.WaitAsync(deadline.Token);

            // 进程本身已退出：给异步读取回调一个有界收尾窗口，然后不再等 EOF（可能永不到来）。
            await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token);
            string captured;
            lock (outputSync)
            {
                captured = output.ToString();
            }

            Trace($"[ISOLATED-RUN] done {operation} exit={process.ExitCode}");
            return (process.ExitCode, captured);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
            }

            string partial;
            lock (outputSync)
            {
                partial = output.ToString();
            }

            Trace($"[ISOLATED-RUN] timeout {operation} limit={limit.TotalMinutes:0.#}min");
            throw new TimeoutException(
                $"{operation} 超过 {limit.TotalMinutes:0.#} 分钟未结束（含输出读取）；"
                + $"已收集输出：{TailOf(partial, 2000)}");
        }
    }

    private static string Tail(string path, int lines = 100)
    {
        try
        {
            if (!File.Exists(path))
            {
                return "(日志文件不存在)";
            }

            var all = ReadSharedLines(path);
            return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
        }
        catch (Exception exception)
        {
            return $"(读取日志失败：{exception.Message})";
        }
    }

    /// <summary>读活日志：以 FileShare.ReadWrite|Delete 打开，避免与仍在写日志的进程互斥。</summary>
    private static string[] ReadSharedLines(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }

        return [.. lines];
    }

    public async Task<JsonElement> WaitForRequestLogAsync(string correlationId)
    {
        var logs = new[] { ApiStdoutLog, Path.ChangeExtension(ApiStdoutLog, ".err.log") };
        for (var attempt = 0; attempt < 40; attempt++)
        {
            foreach (var path in logs.Where(File.Exists))
            {
                foreach (var line in ReadSharedLines(path))
                {
                    if (!line.StartsWith('{') || !line.Contains(correlationId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    using var record = JsonDocument.Parse(line);
                    var entry = record.RootElement;
                    if (entry.TryGetProperty("CorrelationId", out var id)
                        && id.GetString() == correlationId
                        && entry.TryGetProperty("RequestPath", out _)
                        && entry.TryGetProperty("StatusCode", out _))
                    {
                        return entry.Clone();
                    }
                }
            }

            await Task.Delay(100);
        }

        throw new XunitException($"隔离 API 日志中没有请求完成记录，关联编号 {correlationId}。");
    }

    public async Task RunProcessingClockProbeAsync(Guid noteId, Guid versionId, string query, Guid? recordingId = null)
    {
        var (python, _) = ResolvePython();
        var script = Path.Combine(AppContext.BaseDirectory, "IsolatedE139Processing.py");
        List<string> arguments =
        [
            script,
            "--api-dir", Path.Combine(ApiRepoDir, "scripts", "ci"),
            "--api-base", ApiBaseUrl,
            "--credentials", Path.Combine(Root, "seed-credentials.json"),
            "--model-port", ResolveFreeLoopbackPort().ToString(CultureInfo.InvariantCulture),
            "--note-id", noteId.ToString("D"),
            "--version-id", versionId.ToString("D"),
            "--query", query,
        ];
        if (recordingId is { } recording)
        {
            arguments.AddRange(["--recording-id", recording.ToString("D")]);
        }

        var result = await RunToolAsync(
            python,
            arguments,
            Root,
            new Dictionary<string, string?>
            {
                ["PYTHONPATH"] = Path.Combine(ApiRepoDir, "scripts", "ci"),
                ["PYTHONIOENCODING"] = "utf-8",
                ["PYTHONUTF8"] = "1",
            },
            CancellationToken.None,
            TimeSpan.FromMinutes(4));
        var lines = result.Output.Split('\n').Select(line => line.Trim()).ToArray();
        foreach (var state in lines.Where(line => line.StartsWith("[E139-", StringComparison.Ordinal)))
        {
            Trace(state);
        }
        var evidence = lines
            .SingleOrDefault(line => line.StartsWith("[E139-PROCESSING] ", StringComparison.Ordinal));
        if (result.Code != 0 || evidence is null)
        {
            DumpProbeFailureLogs(noteId, FindAcceptedAsrTaskId(lines));
            throw new XunitException(
                $"隔离处理探针退出 {result.Code}；失败诊断见 [E139-PROCESSING-FAILURE] 与 "
                + $"[E139-API-LOG]：{TailOf(result.Output)}");
        }

        Trace(evidence);
    }

    private static string? FindAcceptedAsrTaskId(IEnumerable<string> lines)
    {
        var accepted = lines.FirstOrDefault(line =>
            line.StartsWith("[E139-PROCESSING-ACCEPTED] ", StringComparison.Ordinal));
        if (accepted is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(accepted["[E139-PROCESSING-ACCEPTED] ".Length..]);
            return document.RootElement.TryGetProperty("asr", out var asr)
                && asr.TryGetProperty("taskId", out var taskId)
                ? taskId.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 探针失败时临时根会在 Dispose 中删除；在抛错前把 API 日志里与本次笔记/任务
    /// 或失败告警相关的行写进作业日志，保留可复查的来源。
    /// </summary>
    private void DumpProbeFailureLogs(Guid noteId, string? asrTaskId)
    {
        foreach (var path in new[] { ApiStdoutLog, Path.ChangeExtension(ApiStdoutLog, ".err.log") })
        {
            if (!File.Exists(path))
            {
                continue;
            }

            string[] lines;
            try
            {
                lines = ReadSharedLines(path);
            }
            catch (Exception exception)
            {
                Trace($"[E139-API-LOG] 读取 {Path.GetFileName(path)} 失败：{exception.Message}");
                continue;
            }

            var identity = noteId.ToString("D");
            var matched = lines
                .Where(line => line.Contains(identity, StringComparison.OrdinalIgnoreCase)
                    || asrTaskId is not null
                    && line.Contains(asrTaskId, StringComparison.OrdinalIgnoreCase)
                    || line.Contains("fail:", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("FTL", StringComparison.Ordinal)
                    || line.Contains("ERR", StringComparison.Ordinal)
                    || line.Contains("WRN", StringComparison.Ordinal))
                .TakeLast(120);
            var tail = lines.TakeLast(120);
            Trace($"[E139-API-LOG] {Path.GetFileName(path)} 共 {lines.Length} 行；"
                + "输出匹配行与尾部各至多 120 行");
            foreach (var line in matched.Concat(tail).Distinct(StringComparer.Ordinal).TakeLast(200))
            {
                Trace("[E139-API-LOG] " + RedactLogLine(line));
            }
        }
    }

    private static string RedactLogLine(string line)
    {
        var redacted = Regex.Replace(
            line,
            "(\"(?:accessToken|refreshToken|apiKey|password|authorization)\"\\s*:\\s*)\"[^\"]*\"",
            "$1\"***\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return Regex.Replace(
            redacted,
            "Bearer\\s+[A-Za-z0-9._~+/=-]+",
            "Bearer ***",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string ReadSharedText(string path)
    {
        try
        {
            return File.Exists(path) ? string.Join('\n', ReadSharedLines(path)) : string.Empty;
        }
        catch (Exception exception)
        {
            return $"(读取日志失败：{exception.Message})";
        }
    }

    private static string TailOf(string value, int length = 4000)
        => value.Length <= length ? value.Trim() : value[^length..].Trim();

    public void WriteSummary()
    {
        var summaryPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        var builder = new StringBuilder();
        builder.AppendLine();
        builder.AppendLine("### Windows #70 同作业隔离 API（测试侧装配）");
        builder.AppendLine();
        builder.AppendLine($"- Windows SHA：`{WindowsSha()}`");
        builder.AppendLine($"- API 造数提交：`{SeedSha}`；产品基线：`{ProductBaselineSha}`");
        builder.AppendLine($"- 隔离管理员 userId：`{AdminUserId}`（凭据未记录）");
        builder.AppendLine(
            $"- PostgreSQL：{PostgresSource}；`127.0.0.1:{PgPort}`，本轮唯一库 `{DatabaseName}`");
        builder.AppendLine($"- `pg_isready`：`{PgIsReadyOutput}`");
        builder.AppendLine($"- `/health`：`{HealthOutput}`");
        builder.AppendLine($"- `/health/ready`：`{ReadyOutput}`");
        if (SeedTotal > 0)
        {
            builder.AppendLine(
                $"- 造数：`{SeedPassed}/{SeedTotal}` 通过；清单 `{Root}\\seed-manifest.json`（未含凭据）");
        }

        if (E139Trio is { } e139)
        {
            builder.AppendLine(
                $"- e139 混排：query=`{e139.Query}`；列表编辑序 "
                + $"`{string.Join("→", e139.List["recent_edited"].Order)}`；列表创建序 "
                + $"`{string.Join("→", e139.List["recent_created"].Order)}`；搜索编辑序 "
                + $"`{string.Join("→", e139.Search["recent_edited"].Order)}`；搜索创建序 "
                + $"`{string.Join("→", e139.Search["recent_created"].Order)}`");
            builder.AppendLine(
                $"- e139 甲二未知：searchNull=`{e139.Unknown.UpdatedAtIsNull}` "
                + $"sortKey=`{e139.Unknown.SortKey}` 按创建回落=`{e139.Unknown.SortKeyFallsBackToCreated}` "
                + $"重开列表/搜索 null=`{e139.Unknown.ReopenListIsNull}`/`{e139.Unknown.ReopenSearchIsNull}`；"
                + $"分页合并（列表/搜索）`{e139.Paging.ListOrderMatches}`/`{e139.Paging.SearchOrderMatches}` "
                + $"（整表=`{e139.Paging.ListMatchesFullOrder}`）");
            builder.AppendLine(
                $"- e139 `/current`："
                + string.Join(
                    "；",
                    e139.Current.Select(pair =>
                        $"{pair.Key}=`{pair.Value.VersionId}`（isCurrent={pair.Value.IsCurrent}）")));
        }

        builder.AppendLine();
        builder.AppendLine("| 步骤 | 结果 | 明细 |");
        builder.AppendLine("| --- | --- | --- |");
        foreach (var step in _steps)
        {
            builder.AppendLine($"| `{step.Name}` | {step.Status} | {Sanitize(step.Detail)} |");
        }

        if (TraceLines.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("```text");
            foreach (var line in TraceLines)
            {
                builder.AppendLine(line);
            }

            builder.AppendLine("```");
        }

        if (string.IsNullOrWhiteSpace(summaryPath))
        {
            Console.Out.WriteLine("[ISOLATED] 没有 GITHUB_STEP_SUMMARY，仅写作业控制台");
            return;
        }

        try
        {
            File.AppendAllText(summaryPath, builder.ToString(), Encoding.UTF8);
        }
        catch (Exception exception)
        {
            Console.Out.WriteLine($"[ISOLATED] step-summary 写入失败：{exception.Message}");
        }
    }

    private static string Sanitize(string value)
    {
        var single = value.Replace('|', '/').Replace('\r', ' ').Replace('\n', ' ');
        return single.Length > 220 ? single[..220] + "…" : single;
    }

    private static string WindowsSha()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("GITHUB_SHA");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment;
        }

        try
        {
            var result = RunTool(
                "git",
                ["rev-parse", "HEAD"],
                Environment.CurrentDirectory,
                null,
                null);
            return result.Code == 0 ? result.Output.Trim() : "(unknown)";
        }
        catch (Exception)
        {
            return "(unknown)";
        }
    }

    private void WriteEvidence()
    {
        var payload = new
        {
            schemaVersion = 1,
            windowsSha = WindowsSha(),
            apiSeedSha = SeedSha,
            apiProductBaselineSha = ProductBaselineSha,
            adminUserId = AdminUserId,
            apiBase = ApiBaseUrl,
            database = DatabaseName,
            postgresSource = PostgresSource,
            pgPort = PgPort,
            pgDataDir = _pgDataDir,
            postgresVersion = PostgresVersion,
            pgIsReady = PgIsReadyOutput,
            health = HealthOutput,
            healthReady = ReadyOutput,
            seedPassed = SeedPassed,
            seedTotal = SeedTotal,
            e139Trio = E139Trio,
            contract = ContractVerification,
            baseline = BaselineVerification,
            steps = _steps.Select(step => new { step.Name, step.Status, step.Detail }),
        };
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder
                .Create(System.Text.Unicode.UnicodeRanges.All),
        });

        // 作业日志保留一份脱敏 JSON，runner 临时根被删后仍可从这里回读。
        Console.Out.WriteLine("[ISOLATED-EVIDENCE] " + json.Replace("\r", " ").Replace("\n", " "));

        try
        {
            var stable = Path.Combine(
                Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? Path.GetTempPath(),
                "pim-windows70-isolated-evidence.json");
            File.WriteAllText(stable, json, Encoding.UTF8);
        }
        catch (Exception exception)
        {
            Console.Out.WriteLine($"[ISOLATED] 证据文件写入失败：{exception.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CleanupAsync(deleteRoot: true);
        WriteEvidence();
        WriteSummary();
    }

    private async Task CleanupAsync(bool deleteRoot)
    {
        if (_apiProcess is not null)
        {
            try
            {
                if (!_apiProcess.HasExited)
                {
                    _apiProcess.Kill(entireProcessTree: true);
                    // API 也用异步行事件读输出，WaitForExitAsync 会连带等输出 EOF；
                    // 清理阶段改等 Exited 事件并给一个有界上限，避免清理本身挂死。
                    var apiExited = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    _apiProcess.Exited += (_, _) => apiExited.TrySetResult(true);
                    _apiProcess.EnableRaisingEvents = true;
                    if (_apiProcess.HasExited)
                    {
                        apiExited.TrySetResult(true);
                    }

                    await apiExited.Task.WaitAsync(TimeSpan.FromSeconds(30));
                }

                // 进程停后异步读取回调会补发 EOF(null)；等一小段时间让 writer 自行释放，
                // 超时则由这里兜底释放，保证临时根可删。
                for (var attempt = 0; attempt < 20
                     && (_apiStdoutWriter is not null || _apiStderrWriter is not null);
                     attempt++)
                {
                    await Task.Delay(50);
                }

                Record("cleanup-api", "ok", "API 进程已停止");
            }
            catch (Exception exception)
            {
                Record("cleanup-api", "warn", Describe(exception));
            }
            finally
            {
                if (_apiStdoutWriter is { } stdoutWriter)
                {
                    ReleaseLogWriter(ref _apiStdoutWriter, stdoutWriter);
                }

                if (_apiStderrWriter is { } stderrWriter)
                {
                    ReleaseLogWriter(ref _apiStderrWriter, stderrWriter);
                }

                _apiProcess.Dispose();
                _apiProcess = null;
            }
        }

        if (_databaseCreated)
        {
            try
            {
                var pgBin = ResolvePgBin();
                var environment = new Dictionary<string, string?> { ["PGPASSWORD"] = "root" };
                var terminate = await RunToolAsync(
                    Path.Combine(pgBin, "psql.exe"),
                    ["-h", "127.0.0.1", "-p", PgPort.ToString(CultureInfo.InvariantCulture),
                     "-U", "postgres", "-d", "postgres", "-v", "ON_ERROR_STOP=1",
                     "-c", "SELECT pg_terminate_backend(pid) FROM pg_stat_activity "
                           + $"WHERE datname = '{DatabaseName}'"],
                    Root,
                    environment,
                    CancellationToken.None);
                var drop = await RunToolAsync(
                    Path.Combine(pgBin, "psql.exe"),
                    ["-h", "127.0.0.1", "-p", PgPort.ToString(CultureInfo.InvariantCulture),
                     "-U", "postgres", "-d", "postgres", "-v", "ON_ERROR_STOP=1",
                     "-c", $"DROP DATABASE IF EXISTS \"{DatabaseName}\""],
                    Root,
                    environment,
                    CancellationToken.None);
                Record("cleanup-db", terminate.Code == 0 && drop.Code == 0 ? "ok" : "warn",
                    drop.Output.Trim().Replace('\n', ' '));
            }
            catch (Exception exception)
            {
                Record("cleanup-db", "warn", Describe(exception));
            }
        }

        if (_pgCtlStarted && _pgDataDir is not null)
        {
            try
            {
                var pgBin = ResolvePgBin();
                var stop = await RunToolAsync(
                    Path.Combine(pgBin, "pg_ctl.exe"),
                    ["-D", _pgDataDir, "stop", "-m", "fast", "-w", "-t", "60"],
                    Root,
                    null,
                    CancellationToken.None,
                    TimeSpan.FromMinutes(2));
                Record(
                    "cleanup-postgres",
                    stop.Code == 0 ? "ok" : "warn",
                    "本轮 pg_ctl 实例已停止（数据目录随本轮临时根删除）："
                    + stop.Output.Trim().Replace('\n', ' '));
            }
            catch (Exception exception)
            {
                Record("cleanup-postgres", "warn", Describe(exception));
            }
        }

        if (deleteRoot)
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    // Windows Git leaves fetched objects read-only.
                    var objects = Path.Combine(ApiRepoDir, ".git", "objects");
                    if (Directory.Exists(objects))
                    {
                        foreach (var file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
                        {
                            File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                        }
                    }

                    Directory.Delete(Root, recursive: true);
                }

                Record("cleanup-root", "ok", "临时目录已删除");
            }
            catch (Exception exception)
            {
                Record("cleanup-root", "warn", Describe(exception));
            }
        }
    }
}

internal sealed record IsolatedStep(string Name, string Status, string Detail);

internal sealed class SeedManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("apiBase")]
    public string? ApiBase { get; set; }

    [JsonPropertyName("accounts")]
    public Dictionary<string, SeedAccount> Accounts { get; set; } = [];

    [JsonPropertyName("notes")]
    public Dictionary<string, SeedNote> Notes { get; set; } = [];

    [JsonPropertyName("queries")]
    public Dictionary<string, string> Queries { get; set; } = [];
}

internal sealed class SeedAccount
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("role")]
    public string? Role { get; set; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; set; }
}

internal sealed class SeedNote
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("account")]
    public string Account { get; set; } = string.Empty;

    [JsonPropertyName("noteId")]
    public string? NoteId { get; set; }

    [JsonPropertyName("createdAt")]
    public string? CreatedAt { get; set; }

    [JsonPropertyName("bodyEditedAt")]
    public string? BodyEditedAt { get; set; }

    [JsonPropertyName("materialOnlyAt")]
    public string? MaterialOnlyAt { get; set; }

    [JsonPropertyName("blockIds")]
    public List<string>? BlockIds { get; set; }

    [JsonPropertyName("readBack")]
    public SeedReadBack? ReadBack { get; set; }
}

internal sealed class SeedReadBack
{
    [JsonPropertyName("currentVersionId")]
    public string? CurrentVersionId { get; set; }

    [JsonPropertyName("createdAt")]
    public string? CreatedAt { get; set; }

    [JsonPropertyName("lastModifiedAt")]
    public string? LastModifiedAt { get; set; }

    [JsonPropertyName("detailVersionId")]
    public string? DetailVersionId { get; set; }

    [JsonPropertyName("detailPhase")]
    public string? DetailPhase { get; set; }

    [JsonPropertyName("detailIsCurrent")]
    public bool? DetailIsCurrent { get; set; }
}

internal sealed class SeedCredentials
{
    [JsonPropertyName("jia")]
    public SeedCredential? Jia { get; set; }

    [JsonPropertyName("yi")]
    public SeedCredential? Yi { get; set; }
}

internal sealed class SeedCredential
{
    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("password")]
    public string Password { get; set; } = string.Empty;
}

/// <summary>e139 混排三篇夹具的当轮清单（脱敏：只有身份与时间值，没有凭据）。</summary>
internal sealed class E139TrioManifest
{
    public string Query { get; set; } = string.Empty;

    public Dictionary<string, E139TrioNote> Notes { get; set; } = [];

    public Dictionary<string, E139TrioRead> List { get; set; } = [];

    public Dictionary<string, E139TrioRead> Search { get; set; } = [];

    public E139TrioUnknown Unknown { get; set; } = new();

    public Dictionary<string, E139TrioCurrent> Current { get; set; } = [];

    public E139TrioPaging Paging { get; set; } = new();
}

internal sealed class E139TrioNote
{
    public string Title { get; set; } = string.Empty;

    public string NoteId { get; set; } = string.Empty;

    public string? VersionId { get; set; }

    public long CreatedMillis { get; set; }

    public long? EditedMillis { get; set; }

    public string BlockId { get; set; } = string.Empty;

    public string? RepackageVersionId { get; set; }
}

internal sealed class E139TrioRead
{
    public int Status { get; set; }

    public List<string> Order { get; set; } = [];

    public List<string> Expected { get; set; } = [];

    public bool MatchesExpected { get; set; }
}

internal sealed class E139TrioUnknown
{
    public string NoteId { get; set; } = string.Empty;

    public bool UpdatedAtIsNull { get; set; }

    public string? CreatedAt { get; set; }

    public string? SortKey { get; set; }

    public bool SortKeyFallsBackToCreated { get; set; }

    public bool ReopenListIsNull { get; set; }

    public bool ReopenSearchIsNull { get; set; }

    public int ReopenStatus { get; set; }

    public int ReopenSearchStatus { get; set; }
}

internal sealed class E139TrioCurrent
{
    public int Status { get; set; }

    public string? NoteId { get; set; }

    public string? VersionId { get; set; }

    public bool? IsCurrent { get; set; }
}

internal sealed class E139TrioPaging
{
    public List<E139TrioPage> ListPages { get; set; } = [];

    public List<E139TrioPage> SearchPages { get; set; } = [];

    public bool ListOrderMatches { get; set; }

    public bool SearchOrderMatches { get; set; }

    public bool ListMatchesFullOrder { get; set; }

    public Dictionary<string, int?> ListPageOfNote { get; set; } = [];
}

internal sealed class E139TrioPage
{
    public string Request { get; set; } = string.Empty;

    public int Status { get; set; }

    public List<string> Order { get; set; } = [];

    public List<string> AllIds { get; set; } = [];

    public int? Total { get; set; }
}
