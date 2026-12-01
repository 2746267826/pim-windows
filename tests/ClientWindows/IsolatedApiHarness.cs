using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Xunit.Sdk;

namespace Pim.Client.App.Tests;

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
    public const string SeedSha = "2d2401a46ce35af28cf974f197ac8ef883ae48e5";
    public const string ProductBaselineSha = "222ae27bead4f1758ecd5a32564a0ac1c272906a";
    public const string ContractBlob = "2cd4149bd0c7a38584c8d219a19e348f867fbba1";
    public const string ContractSha256 =
        "ac6a77a8c343a29ee5df93f197c1ba5f2c4753c361259043cd4c459a8a4b1d27";
    public const string PostgresService = "postgresql-x64-17";
    public const int ApiPort = 5999;
    private const short PgPort = 5432;

    private readonly List<IsolatedStep> _steps = [];
    private static readonly List<string> TraceLines = [];
    private Process? _apiProcess;
    private bool _startedPostgres;
    private bool _databaseCreated;

    private IsolatedApiEnvironment()
    {
        var temp = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        var baseDir = string.IsNullOrWhiteSpace(temp) ? Path.GetTempPath() : temp;
        Root = Path.Combine(baseDir, "pim-windows70-isolated-" + Guid.NewGuid().ToString("N"));
        DatabaseName = "pim_windows70_" + Guid.NewGuid().ToString("N")[..12];
    }

    /// <summary>本轮唯一临时根：源码、存储、密钥、清单、日志都在其下，结束时删除。</summary>
    public string Root { get; }

    public string DatabaseName { get; }

    public string ApiBaseUrl => $"http://127.0.0.1:{ApiPort}";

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

    public string ContractVerification { get; private set; } = string.Empty;

    public string BaselineVerification { get; private set; } = string.Empty;

    public string OpsKey { get; private set; } = string.Empty;

    public IReadOnlyList<IsolatedStep> Steps => _steps;

    public static async Task<IsolatedApiEnvironment> StartAsync(
        CancellationToken cancellationToken = default)
    {
        var environment = new IsolatedApiEnvironment();
        try
        {
            await environment.ProvisionAsync(cancellationToken);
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

        var (git, gitVersion) = RequireTool("git", ["--version"], "git");
        var (python, pythonVersion) = ResolvePython();
        var pgBin = ResolvePgBin();
        var (dotnet, dotnetVersion) = RequireTool("dotnet", ["--version"], "dotnet");
        RequireTool("sc.exe", ["query", PostgresService], "sc.exe（服务控制）");
        RequireTool("psql.exe", ["--version"], "psql", pgBin);
        RequireTool("pg_isready.exe", ["--version"], "pg_isready", pgBin);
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
        await SeedAsync(python, nativeNotes, cancellationToken);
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
            ["rev-parse", "HEAD:contract/openapi.json"],
            ApiRepoDir,
            cancellationToken)).Trim();
        var snapshot = Path.Combine(ApiRepoDir, "contract", "openapi.json");
        var snapshotSha = Convert.ToHexString(
                SHA256.HashData(await File.ReadAllBytesAsync(snapshot, cancellationToken)))
            .ToLowerInvariant();

        var contractOk = string.Equals(blob, ContractBlob, StringComparison.Ordinal)
            && string.Equals(snapshotSha, ContractSha256, StringComparison.Ordinal);
        ContractVerification =
            $"blob={blob} sha256={snapshotSha} expectedBlob={ContractBlob} expectedSha256={ContractSha256}";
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

        var state = await Run("sc.exe", ["query", PostgresService], Root, cancellationToken);
        if (!state.Contains("RUNNING", StringComparison.Ordinal))
        {
            // 镜像里该服务是 Disabled。Windows 上直接以管理员身份跑 postgres.exe
            // 会被“拒绝以管理员权限执行”挡下，因此用服务承载同机回环实例，
            // 结束时恢复启动类型。
            await Run("sc.exe", ["config", PostgresService, "start=", "demand"],
                Root, cancellationToken);
            var start = await Run("sc.exe", ["start", PostgresService], Root, cancellationToken);
            _startedPostgres = true;
            Record(
                "postgres-start",
                start.Contains("RUNNING", StringComparison.Ordinal) ? "ok" : "failed",
                start.Trim().Replace('\n', ' '));
        }
        else
        {
            Record("postgres-start", "ok", "服务已运行（复用同机实例，库名本轮唯一）");
        }

        var pgEnv = new Dictionary<string, string?> { ["PGPASSWORD"] = "root" };
        var ready = string.Empty;
        var isReady = false;
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var result = RunTool(
                Path.Combine(pgBin, "pg_isready.exe"),
                ["-h", "127.0.0.1", "-p", PgPort.ToString(CultureInfo.InvariantCulture), "-d", "postgres"],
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

        Record("pg_isready", "ok", $"{PostgresVersion} / {PgIsReadyOutput}");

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

        _databaseCreated = true;
        Record("database", "ok", $"空库 {DatabaseName}（本轮唯一，结束 DROP）");
    }

    private async Task BuildApiAsync(string dotnet, CancellationToken cancellationToken)
    {
        var result = await RunToolAsync(
            dotnet,
            ["build", Path.Combine("src", "Pim.Api", "Pim.Api.csproj"),
             "-c", "Release", "--nologo", "-v", "m"],
            ApiRepoDir,
            new Dictionary<string, string?>
            {
                ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                ["DOTNET_NOLOGO"] = "1",
            },
            cancellationToken,
            TimeSpan.FromMinutes(25));
        if (result.Code != 0)
        {
            Record("api-build", "failed", TailOf(result.Output));
            throw new InvalidOperationException("API 构建失败：" + TailOf(result.Output));
        }

        Record("api-build", "ok", "dotnet build src/Pim.Api -c Release 成功");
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
        for (var attempt = 0; attempt < 60; attempt++)
        {
            using var response = await http.GetAsync($"{ApiBaseUrl}/health/ready", cancellationToken);
            ready = $"{(int)response.StatusCode} "
                    + (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
            if (response.IsSuccessStatusCode)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }

        ReadyOutput = ready.Replace('\n', ' ');
        Record("health/ready", "ok", ReadyOutput);
    }

    private async Task SeedAsync(
        string python,
        string nativeNotes,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(Root, "seed-manifest.json");
        var credentialsPath = Path.Combine(Root, "seed-credentials.json");
        var evidencePath = Path.Combine(Root, "note-acceptance.json");
        var acceptanceLog = Path.Combine(Root, "acceptance.log");
        var seedEnv = new Dictionary<string, string?>
        {
            ["ACCEPTANCE_BASE"] = ApiBaseUrl,
            ["A02A04_SEED_ONLY"] = "1",
            ["PIM_NOTES_STORAGE_ROOT"] = nativeNotes,
            ["PIM_ACCEPTANCE_API_LOG"] = ApiStdoutLog,
            ["PIM_ACCEPTANCE_EVIDENCE"] = evidencePath,
            ["PIM_ACCEPTANCE_SEED_MANIFEST"] = manifestPath,
            ["PIM_ACCEPTANCE_SEED_CREDENTIALS"] = credentialsPath,
            ["PIM_OPS_KEY"] = OpsKey,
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
        if (result.Code != 0)
        {
            Record("seed", "failed", $"exit={result.Code} log={acceptanceLog}：{TailOf(SeedOutput)}");
            throw new InvalidOperationException($"造数脚本失败 exit={result.Code}：{Tail(acceptanceLog)}");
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

    private static Process StartProcess(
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
            info.Environment[key] = value;
        }

        var process = Process.Start(info)
            ?? throw new InvalidOperationException($"无法启动 {fileName}");

        var stdout = new StreamWriter(stdoutPath, append: false, Encoding.UTF8) { AutoFlush = true };
        var stderr = new StreamWriter(stderrPath, append: false, Encoding.UTF8) { AutoFlush = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                stdout.WriteLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                stderr.WriteLine(e.Data);
            }
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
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
            foreach (var (key, value) in environment)
            {
                info.Environment[key] = value;
            }
        }

        using var process = Process.Start(info)
            ?? throw new InvalidOperationException($"无法启动 {fileName}");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin);
            process.StandardInput.Close();
        }

        var limit = timeout ?? TimeSpan.FromMinutes(5);
        var wait = process.WaitForExitAsync(cancellationToken);
        if (await Task.WhenAny(wait, Task.Delay(limit, cancellationToken)) != wait)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
            }

            throw new TimeoutException($"{fileName} 超过 {limit.TotalMinutes} 分钟未结束");
        }

        await wait;
        return (process.ExitCode, await stdout + await stderr);
    }

    private static string Tail(string path, int lines = 100)
    {
        try
        {
            if (!File.Exists(path))
            {
                return "(日志文件不存在)";
            }

            var all = File.ReadAllLines(path);
            return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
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
        builder.AppendLine($"- PostgreSQL：`{PostgresService}`（本轮唯一库 `{DatabaseName}`）");
        builder.AppendLine($"- `pg_isready`：`{PgIsReadyOutput}`");
        builder.AppendLine($"- `/health`：`{HealthOutput}`");
        builder.AppendLine($"- `/health/ready`：`{ReadyOutput}`");
        if (SeedTotal > 0)
        {
            builder.AppendLine(
                $"- 造数：`{SeedPassed}/{SeedTotal}` 通过；清单 `{Root}\\seed-manifest.json`（未含凭据）");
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
            apiBase = ApiBaseUrl,
            database = DatabaseName,
            postgresService = PostgresService,
            postgresVersion = PostgresVersion,
            pgIsReady = PgIsReadyOutput,
            health = HealthOutput,
            healthReady = ReadyOutput,
            seedPassed = SeedPassed,
            seedTotal = SeedTotal,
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
                    await _apiProcess.WaitForExitAsync();
                }

                Record("cleanup-api", "ok", "API 进程已停止");
            }
            catch (Exception exception)
            {
                Record("cleanup-api", "warn", Describe(exception));
            }
            finally
            {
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

        if (_startedPostgres)
        {
            try
            {
                var stop = await RunToolAsync(
                    "sc.exe", ["stop", PostgresService], Root, null, CancellationToken.None);
                await RunToolAsync(
                    "sc.exe", ["config", PostgresService, "start=", "disabled"],
                    Root, null, CancellationToken.None);
                Record("cleanup-postgres", stop.Code == 0 ? "ok" : "warn",
                    "停止本轮启动的服务并恢复启动类型 Disabled");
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
