using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pim.Client.App.Services;

internal sealed record DiagnosticExportOptions(
    bool IncludeStatusSummary = true,
    bool IncludeDayLog = true,
    bool IncludeBootstrapLog = true);

internal sealed record DiagnosticExportResult(
    bool Success,
    string ZipPath,
    string? Error,
    IReadOnlyList<string>? Warnings = null,
    bool ContainsMemoryDumps = false);

internal sealed record DiagnosticPathCheck(
    bool IsAllowed,
    string FullPath,
    string? Error)
{
    public static DiagnosticPathCheck Allow(string fullPath) => new(true, fullPath, null);

    public static DiagnosticPathCheck Reject(string fullPath, string error) => new(false, fullPath, error);
}

internal sealed record DiagnosticOutputDirectory(string? FullPath, string? Error);

internal readonly record struct DiagnosticFileSnapshot(long Length, DateTime LastWriteTimeUtc);

/// <summary>
/// 诊断导出使用的本机文件系统边界。默认实现直接访问 Windows 文件系统；
/// 测试可以覆盖单个方法，证明拒绝、读取失败和复制中变化等代码路径。
/// </summary>
internal class DiagnosticExportEnvironment
{
    public virtual DiagnosticPathCheck ClassifyOutputPath(string? path)
        => DiagnosticPathPolicy.Classify(path);

    public virtual DiagnosticOutputDirectory GetDefaultOutputDirectory()
    {
        var candidates = new List<string>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidates.Add(Path.Combine(localAppData, "PIM", "diagnostics"));
        }

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(documents))
        {
            candidates.Add(Path.Combine(documents, "PIM", "diagnostics"));
        }

        var temp = Path.GetTempPath();
        if (!string.IsNullOrWhiteSpace(temp))
        {
            candidates.Add(Path.Combine(temp, "PIM", "diagnostics"));
        }

        var failures = new List<string>();
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var check = ClassifyOutputPath(candidate);
            if (check.IsAllowed)
            {
                return new DiagnosticOutputDirectory(check.FullPath, null);
            }

            failures.Add(check.Error ?? candidate);
        }

        return new DiagnosticOutputDirectory(
            null,
            "无法找到经过校验的本机输出目录：" + string.Join("；", failures));
    }

    public virtual string[] EnumerateDayLogFiles(string directory, string pattern)
        => Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public virtual Stream OpenLogRead(string path)
        => new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

    public virtual Stream OpenDumpRead(string path)
        => new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);

    public virtual DiagnosticFileSnapshot CaptureFileSnapshot(string path)
    {
        var info = new FileInfo(path);
        info.Refresh();
        if (!info.Exists)
        {
            throw new FileNotFoundException("文件不存在。", path);
        }

        return new DiagnosticFileSnapshot(info.Length, info.LastWriteTimeUtc);
    }

    public virtual void DeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // 清理失败不覆盖原始导出错误。
        }
    }
}

internal static class DiagnosticPathPolicy
{
    public static DiagnosticPathCheck Classify(string? path)
        => Classify(path, null, null);

    internal static DiagnosticPathCheck Classify(
        string? path,
        Func<string, DriveType>? driveTypeProbe,
        Func<string, string?>? resolveReparseTargetProbe = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return DiagnosticPathCheck.Reject(string.Empty, "输出目录为空。");
        }

        var raw = path.Trim();
        if (IsUncLike(raw))
        {
            return DiagnosticPathCheck.Reject(
                raw,
                "UNC 或网络共享路径不能作为诊断输出目录；诊断包只能写入本机目录。");
        }

        if (LooksLikeUri(raw))
        {
            return DiagnosticPathCheck.Reject(
                raw,
                "不能使用 URI 作为诊断输出目录；诊断包只能写入本机文件系统路径。");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(raw);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return DiagnosticPathCheck.Reject(raw, "输出目录无效：" + ex.Message);
        }

        if (IsDriveRoot(fullPath))
        {
            return DiagnosticPathCheck.Reject(
                fullPath,
                "不能把诊断包写入驱动器根目录；请选择经过校验的本机目录。");
        }

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root))
        {
            return DiagnosticPathCheck.Reject(fullPath, "无法确定输出目录所在驱动器。");
        }

        if (OperatingSystem.IsWindows() || driveTypeProbe is not null)
        {
            try
            {
                var driveType = driveTypeProbe?.Invoke(root) ?? new DriveInfo(root).DriveType;
                if (driveType == DriveType.Network)
                {
                    return DiagnosticPathCheck.Reject(
                        fullPath,
                        "映射的网络驱动器不能作为诊断输出目录；诊断包只能写入本机目录。");
                }

                if (driveType == DriveType.Unknown)
                {
                    return DiagnosticPathCheck.Reject(
                        fullPath,
                        "无法确认输出目录所在驱动器为本机存储；诊断包只能写入经过确认的本机目录。");
                }

                if (driveType == DriveType.NoRootDirectory)
                {
                    return DiagnosticPathCheck.Reject(fullPath, "输出目录所在驱动器不可用。");
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                return DiagnosticPathCheck.Reject(
                    fullPath,
                    "无法验证输出目录所在驱动器：" + ex.Message);
            }
        }

        var existingAncestor = FindExistingAncestor(fullPath);
        if (!string.IsNullOrWhiteSpace(existingAncestor))
        {
            if (File.Exists(existingAncestor))
            {
                return DiagnosticPathCheck.Reject(
                    fullPath,
                    "输出路径被文件占用，无法创建本机诊断目录。");
            }

            foreach (var directory in EnumerateExistingDirectories(fullPath))
            {
                var resolvedTarget = ResolveReparseTarget(
                    directory,
                    resolveReparseTargetProbe);
                if (resolvedTarget is null)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(resolvedTarget))
                {
                    return DiagnosticPathCheck.Reject(
                        fullPath,
                        "输出目录的重解析点无法解析到最终本机目标；诊断包只能写入经过确认的本机目录。");
                }

                if (IsUncLike(resolvedTarget))
                {
                    return DiagnosticPathCheck.Reject(
                        fullPath,
                        "输出目录解析到网络共享，拒绝写入；诊断包只能落在本机。");
                }

                var resolvedRoot = Path.GetPathRoot(resolvedTarget);
                if (!string.IsNullOrWhiteSpace(resolvedRoot)
                    && (OperatingSystem.IsWindows() || driveTypeProbe is not null))
                {
                    try
                    {
                        var resolvedDriveType = driveTypeProbe?.Invoke(resolvedRoot)
                                                ?? new DriveInfo(resolvedRoot).DriveType;
                        if (resolvedDriveType == DriveType.Network)
                        {
                            return DiagnosticPathCheck.Reject(
                                fullPath,
                                "输出目录解析到网络驱动器，拒绝写入；诊断包只能落在本机。");
                        }

                        if (resolvedDriveType == DriveType.Unknown)
                        {
                            return DiagnosticPathCheck.Reject(
                                fullPath,
                                "无法确认重解析目标所在驱动器为本机存储；诊断包只能写入经过确认的本机目录。");
                        }
                    }
                    catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                    {
                        return DiagnosticPathCheck.Reject(
                            fullPath,
                            "无法验证输出目录的最终位置：" + ex.Message);
                    }
                }
            }
        }

        return DiagnosticPathCheck.Allow(fullPath);
    }

    private static IEnumerable<string> EnumerateExistingDirectories(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root))
        {
            yield break;
        }

        if (Directory.Exists(root))
        {
            yield return root;
        }

        var remainder = fullPath[root.Length..];
        var current = root;
        foreach (var part in remainder.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (Directory.Exists(current))
            {
                yield return current;
            }
        }
    }

    private static bool IsUncLike(string value)
        => value.StartsWith(@"\\", StringComparison.Ordinal)
           || value.StartsWith("//", StringComparison.Ordinal);

    private static bool LooksLikeUri(string value)
    {
        if (value.Length >= 2 && char.IsLetter(value[0]) && value[1] == ':')
        {
            return false;
        }

        if (Path.IsPathRooted(value) && !value.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
               && !string.IsNullOrWhiteSpace(uri.Scheme);
    }

    private static bool IsDriveRoot(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        return string.Equals(
            fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindExistingAncestor(string fullPath)
    {
        var current = fullPath;
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (Directory.Exists(current) || File.Exists(current))
            {
                return current;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent)
                || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent;
        }

        var root = Path.GetPathRoot(fullPath);
        return !string.IsNullOrWhiteSpace(root) && Directory.Exists(root) ? root : null;
    }

    private static string? ResolveReparseTarget(
        string path,
        Func<string, string?>? resolveReparseTargetProbe)
    {
        if (resolveReparseTargetProbe is not null)
        {
            return resolveReparseTargetProbe(path);
        }

        try
        {
            var info = new DirectoryInfo(path);
            if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return null;
            }

            return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return string.Empty;
        }
    }
}

/// <summary>
/// 只在本机生成诊断 ZIP。这里没有任何网络调用：日志按共享读复制，内存转储按原样写入，
/// 需要脱敏的文本和 JSON 在进入 ZIP 之前完成处理。
/// </summary>
internal sealed class DiagnosticExportService
{
    private const string Redacted = "[REDACTED]";
    private const int MinidumpHeaderSize = 32;
    private const int PageDumpHeaderSize = 0x1000;
    private const uint MinidumpVersion = 0xA793;
    private const string MemoryDumpRiskText =
        "内存转储按原样打包，可能包含进程内存中的敏感信息（包括密码、令牌和 Cookie）。"
        + "请仅在受信任的环境中保存和转发；导出过程不会上传任何文件。";

    private static readonly HashSet<string> SensitivePropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "pwd", "secret", "clientsecret", "client_secret",
        "token", "accesstoken", "access_token", "refreshtoken", "refresh_token",
        "idtoken", "id_token", "apitoken", "api_token", "apikey", "api_key",
        "xapikey", "x_api_key", "authorization", "cookie", "setcookie", "set_cookie",
        "session", "sessionid", "session_id", "credential", "credentials",
        "privatekey", "private_key", "jwt", "bearer",
    };

    private static readonly HashSet<string> CanonicalSensitiveNames = new(StringComparer.Ordinal)
    {
        "password2pyuze2w", "password", "passwd", "pwd", "secret", "clientsecret",
        "token", "accesstoken", "refreshtoken", "idtoken", "apitoken", "apikey", "xapikey",
        "authorization", "proxyauthorization", "cookie", "setcookie", "session", "sessionid",
        "credential", "credentials", "privatekey", "jwt", "bearer",
    };

    // Header-style values continue to the physical line and, for obsolete HTTP
    // continuation syntax, through every directly following indented line.
    private static readonly Regex SensitiveHeaderField = new(
        @"(?im)(?<![A-Za-z0-9_/=&?.-])(?<name>proxy-authorization|authorization|set-cookie|cookie|x-api-key)[ \t]*[:=][ \t]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Matches a sensitive key without assuming any single separator stops the
    // value. The value tail is determined by the data-boundary scanner below.
    private static readonly Regex SensitiveKey = new(
        @"(?i)(?<![A-Za-z0-9_-])(?<key>password|proxy-authorization|client[_-]?secret|access[_-]?token|refresh[_-]?token|private[_-]?key|x[_-]?api[_-]?key|set[_-]?cookie|session(?:[_-]?id)?|authorization|credential(?:s)?|api[_-]?key|passwd|secret|bearer|cookie|token|pwd|jwt)(?![A-Za-z0-9_-])[""']?[ \t]*[:=][ \t]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // JSON fragments in otherwise free-form text may carry the credential in
    // the property name itself (for example token_<random>). Mask both sides.
    private static readonly Regex SensitiveJsonProperty = new(
        @"(?i)(?<name>""[^""]*(?:password|token|secret|passwd|api[_-]?key|authorization|cookie|credential|private[_-]?key|jwt|bearer)[^""]*"")\s*:\s*(?<value>""(?:\\.|[^""\\])*""|[^,}\]\r\n]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BearerCredential = new(
        @"(?i)\bBearer[ \t]+[A-Za-z0-9._~+/=:@-]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CredentialToken = new(
        @"\b(?:eyJ[A-Za-z0-9_-]{4,}|ctMuv[A-Za-z0-9_-]{8,})\.[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> HeaderTailFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "machine", "machinename", "computer", "computername", "host", "hostname",
        "username", "user", "account", "accountname", "windowsuser",
        "app", "application", "process", "processname", "module", "assembly",
        "exception", "errormessage", "message", "msg", "event", "eventid", "category",
        "thread", "threadid", "pid", "tid", "source", "status", "state", "operation", "method",
        "url", "server", "endpoint", "diagnostic", "trailing", "file", "filename", "filepath",
        "path", "directory",
    };

    // Cookie attributes are part of the sensitive cookie value, not diagnostic tail
    // fields. In particular, Path=/ and Domain=... must be covered by the mask.
    private static readonly HashSet<string> CookieAttributeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "path", "domain", "expires", "max-age", "secure", "httponly", "samesite",
        "priority", "partitioned",
    };

    private static readonly Regex HttpUrl = new(
        @"(?i)\bhttps?://[^\s""'<>\\]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private static readonly JsonDocumentOptions JsonDocumentOptions = new()
    {
        MaxDepth = 128,
        AllowTrailingCommas = true,
    };

    private static readonly JsonWriterOptions IndentedJsonWriterOptions = new()
    {
        Indented = true,
    };

    private static readonly JsonWriterOptions CompactJsonWriterOptions = new();

    private readonly string? _logDirectory;
    private readonly string? _bootstrapLogDirectory;
    private readonly string? _serverAddress;
    private readonly string? _accountUsername;
    private readonly bool? _isAuthenticated;
    private readonly string? _appVersion;
    private readonly TimeProvider _timeProvider;
    private readonly DiagnosticExportEnvironment _environment;

    public DiagnosticExportService()
        : this(null, null, null, null, null)
    {
    }

    internal DiagnosticExportService(
        string? logDirectory,
        string? bootstrapLogDirectory,
        string? serverAddress = null,
        string? accountUsername = null,
        bool? isAuthenticated = null,
        string? appVersion = null,
        TimeProvider? timeProvider = null,
        DiagnosticExportEnvironment? environment = null)
    {
        _logDirectory = logDirectory;
        _bootstrapLogDirectory = bootstrapLogDirectory;
        _serverAddress = serverAddress;
        _accountUsername = accountUsername;
        _isAuthenticated = isAuthenticated;
        _appVersion = appVersion;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _environment = environment ?? new DiagnosticExportEnvironment();
    }

    public Task<DiagnosticExportResult> ExportAsync(
        string outputDirectory,
        IReadOnlyList<string>? memoryDumpPaths = null,
        CancellationToken cancellationToken = default,
        DiagnosticExportOptions? options = null)
        => Task.Run(
            () => Export(
                outputDirectory,
                memoryDumpPaths ?? [],
                options ?? new DiagnosticExportOptions(),
                cancellationToken),
            cancellationToken);

    internal static string SanitizeServerAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return SanitizeHttpUrlText(value.Trim()) ?? "[invalid server address]";
    }

    internal static string RedactText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value ?? string.Empty;
        }

        // URLs are handled first so a token= query parameter cannot be mistaken
        // for a free-form assignment and swallow the diagnostic text after it.
        var text = HttpUrl.Replace(value, match => SanitizeUrlMatch(match.Value));
        text = RedactHeaderFields(text);
        text = SensitiveJsonProperty.Replace(
            text,
            match =>
            {
                var propertyValue = match.Groups["value"].Value;
                return propertyValue.StartsWith('"')
                    ? $"\"{Redacted}\": \"{Redacted}\""
                    : $"\"{Redacted}\": {Redacted}";
            });
        text = RedactSensitiveAssignments(text);
        text = BearerCredential.Replace(text, "Bearer " + Redacted);
        text = CredentialToken.Replace(text, Redacted);
        return text;
    }

    internal static string RedactJson(string json, bool indented = false)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return json;
        }

        try
        {
            using var document = JsonDocument.Parse(json, JsonDocumentOptions);
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(
                       buffer,
                       indented ? IndentedJsonWriterOptions : CompactJsonWriterOptions))
            {
                WriteRedacted(document.RootElement, writer);
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (JsonException)
        {
            return RedactText(json);
        }
    }

    private DiagnosticExportResult Export(
        string outputDirectory,
        IReadOnlyList<string> memoryDumpPaths,
        DiagnosticExportOptions options,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetLocalNow();
        var logs = new List<ManifestLog>();
        var dumps = new List<ManifestDump>();
        var warnings = new List<string>();
        var logDirectory = _logDirectory ?? Logger.LogDir;
        var bootstrapDirectory = _bootstrapLogDirectory ?? BootstrapLog.LogDir;
        var statusSummary = BuildStatusSummary(now, memoryDumpPaths);
        var statusBytes = Encoding.UTF8.GetBytes(RedactText(statusSummary));

        DiagnosticPathCheck outputCheck;
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            var defaultOutput = _environment.GetDefaultOutputDirectory();
            if (string.IsNullOrWhiteSpace(defaultOutput.FullPath))
            {
                return new DiagnosticExportResult(
                    Success: false,
                    ZipPath: string.Empty,
                    Error: defaultOutput.Error ?? "无法找到经过校验的本机输出目录。",
                    Warnings: warnings,
                    ContainsMemoryDumps: false);
            }

            outputCheck = _environment.ClassifyOutputPath(defaultOutput.FullPath);
        }
        else
        {
            outputCheck = _environment.ClassifyOutputPath(outputDirectory);
        }

        if (!outputCheck.IsAllowed)
        {
            return new DiagnosticExportResult(
                Success: false,
                ZipPath: string.Empty,
                Error: outputCheck.Error ?? "诊断包只能写入本机目录。",
                Warnings: warnings,
                ContainsMemoryDumps: false);
        }

        var outputRoot = outputCheck.FullPath;
        try
        {
            Directory.CreateDirectory(outputRoot);
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or NotSupportedException
                                   or ArgumentException)
        {
            return new DiagnosticExportResult(
                Success: false,
                ZipPath: string.Empty,
                Error: RedactText("无法创建本机输出目录：" + ex.Message),
                Warnings: warnings,
                ContainsMemoryDumps: false);
        }

        var postCreateCheck = _environment.ClassifyOutputPath(outputRoot);
        if (!postCreateCheck.IsAllowed)
        {
            return new DiagnosticExportResult(
                Success: false,
                ZipPath: string.Empty,
                Error: postCreateCheck.Error ?? "输出目录在创建后不再满足本机限制。",
                Warnings: warnings,
                ContainsMemoryDumps: false);
        }

        var zipPath = NextAvailablePath(outputRoot, now);
        var temporaryZip = zipPath + ".tmp-" + Guid.NewGuid().ToString("N");

        try
        {
            using (var zipStream = new FileStream(
                       temporaryZip,
                       FileMode.CreateNew,
                       FileAccess.ReadWrite,
                       FileShare.None))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                if (options.IncludeStatusSummary)
                {
                    AddBytes(archive, "status-summary.txt", statusBytes, now);
                }

                AddLogEntries(
                    archive,
                    logDirectory,
                    now,
                    options.IncludeDayLog,
                    logs,
                    warnings,
                    cancellationToken);
                AddBootstrapEntries(
                    archive,
                    bootstrapDirectory,
                    now,
                    options.IncludeBootstrapLog,
                    logs,
                    warnings,
                    cancellationToken);
                AddDumpEntries(
                    archive,
                    memoryDumpPaths,
                    now,
                    outputRoot,
                    dumps,
                    warnings,
                    cancellationToken);

                var manifest = BuildManifest(
                    now,
                    statusBytes.LongLength,
                    options.IncludeStatusSummary,
                    logs,
                    dumps,
                    warnings);
                var manifestJson = RedactJson(
                    JsonSerializer.Serialize(manifest, ManifestJsonOptions),
                    indented: true);
                AddBytes(
                    archive,
                    "manifest.json",
                    Encoding.UTF8.GetBytes(manifestJson),
                    now);
            }

            File.Move(temporaryZip, zipPath);
            var containsMemoryDumps = dumps.Any(dump => dump.State == "unchanged");
            return new DiagnosticExportResult(
                Success: true,
                ZipPath: zipPath,
                Error: null,
                Warnings: warnings,
                ContainsMemoryDumps: containsMemoryDumps);
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or NotSupportedException
                                   or InvalidDataException)
        {
            TryDelete(temporaryZip);
            return new DiagnosticExportResult(
                Success: false,
                ZipPath: zipPath,
                Error: RedactText(ex.Message),
                Warnings: warnings,
                ContainsMemoryDumps: dumps.Any(dump => dump.State == "unchanged"));
        }
    }

    private void AddLogEntries(
        ZipArchive archive,
        string logDirectory,
        DateTimeOffset now,
        bool include,
        List<ManifestLog> logs,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        if (!include)
        {
            logs.Add(new ManifestLog(
                "logs/day.jsonl",
                "day-log",
                Path.Combine(logDirectory, $"pim-daemon-{now:yyyyMMdd}.jsonl"),
                "skipped",
                0,
                null,
                "用户未选择当天日志。"));
            return;
        }

        var exact = Path.Combine(logDirectory, $"pim-daemon-{now:yyyyMMdd}.jsonl");
        string[] candidates;
        try
        {
            candidates = _environment.EnumerateDayLogFiles(
                logDirectory,
                $"pim-daemon-{now:yyyyMMdd}*.jsonl");
        }
        catch (DirectoryNotFoundException ex)
        {
            if (File.Exists(logDirectory))
            {
                logs.Add(new ManifestLog(
                    "logs/day.jsonl",
                    "day-log",
                    exact,
                    "read-failed",
                    0,
                    null,
                    RedactText(ex.Message)));
                warnings.Add(
                    "当天日志目录无法访问（read-failed）：路径被文件占用，而不是日志目录。"
                    + RedactText(ex.Message));
                return;
            }

            logs.Add(new ManifestLog(
                "logs/day.jsonl",
                "day-log",
                exact,
                "missing",
                0,
                null,
                RedactText(ex.Message)));
            warnings.Add("当天日志目录不存在，ZIP 中不会包含该文件。");
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logs.Add(new ManifestLog(
                "logs/day.jsonl",
                "day-log",
                exact,
                "read-failed",
                0,
                null,
                RedactText(ex.Message)));
            warnings.Add("当天日志目录无法访问（read-failed）：" + RedactText(ex.Message));
            return;
        }

        if (candidates.Length == 0)
        {
            logs.Add(new ManifestLog(
                "logs/day.jsonl",
                "day-log",
                exact,
                "missing",
                0,
                null,
                "当天日志不存在。"));
            warnings.Add("当天日志不存在，ZIP 中不会包含该文件。");
            return;
        }

        for (var index = 0; index < candidates.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = candidates[index];
            var archivePath = index == 0 ? "logs/day.jsonl" : $"logs/day-{index + 1}.jsonl";
            var bytes = TryReadShared(source, out var state, out var error);
            if (bytes is null)
            {
                logs.Add(new ManifestLog(
                    archivePath,
                    "day-log",
                    source,
                    state,
                    0,
                    null,
                    RedactText(error)));
                warnings.Add($"当天日志未打包（{state}）：{source}");
                continue;
            }

            var redacted = Encoding.UTF8.GetBytes(RedactJsonLines(Encoding.UTF8.GetString(bytes)));
            AddBytes(archive, archivePath, redacted, now);
            logs.Add(new ManifestLog(
                archivePath,
                "day-log",
                source,
                "included",
                redacted.LongLength,
                null,
                null));
        }
    }

    private void AddBootstrapEntries(
        ZipArchive archive,
        string bootstrapDirectory,
        DateTimeOffset now,
        bool include,
        List<ManifestLog> logs,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        foreach (var (suffix, archiveName, category, required) in new[]
                 {
                     ("", "logs/bootstrap.log", "bootstrap-log", true),
                     (".old", "logs/bootstrap.log.old", "bootstrap-old-log", false),
                 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = Path.Combine(bootstrapDirectory, "bootstrap.log" + suffix);
            if (!include)
            {
                logs.Add(new ManifestLog(
                    archiveName,
                    category,
                    source,
                    "skipped",
                    0,
                    null,
                    "用户未选择启动日志。"));
                continue;
            }

            var bytes = TryReadShared(source, out var state, out var error);
            if (bytes is null)
            {
                logs.Add(new ManifestLog(
                    archiveName,
                    category,
                    source,
                    state,
                    0,
                    null,
                    RedactText(error)));
                if (required || state != "missing")
                {
                    warnings.Add($"启动日志未打包（{state}）：{source}");
                }

                continue;
            }

            var redacted = Encoding.UTF8.GetBytes(RedactText(Encoding.UTF8.GetString(bytes)));
            AddBytes(archive, archiveName, redacted, now);
            logs.Add(new ManifestLog(
                archiveName,
                category,
                source,
                "included",
                redacted.LongLength,
                null,
                null));
        }
    }

    private void AddDumpEntries(
        ZipArchive archive,
        IReadOnlyList<string> memoryDumpPaths,
        DateTimeOffset now,
        string outputRoot,
        List<ManifestDump> dumps,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dumpSequence = 1;
        foreach (var path in memoryDumpPaths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException
                                       or NotSupportedException
                                       or PathTooLongException)
            {
                dumps.Add(new ManifestDump(
                    null,
                    path,
                    "rejected",
                    0,
                    null,
                    RedactText(ex.Message)));
                warnings.Add("内存转储路径无效，已拒绝（rejected）。");
                continue;
            }

            var fileName = Path.GetFileName(fullPath);
            if (!IsSupportedDumpExtension(fileName))
            {
                dumps.Add(new ManifestDump(
                    null,
                    fullPath,
                    "rejected",
                    0,
                    null,
                    "只允许 .dmp 或 .mdmp 内存转储；该文件未打包。"));
                warnings.Add($"内存转储已拒绝（rejected）：{fullPath} 不是 .dmp/.mdmp 文件。");
                continue;
            }

            DiagnosticFileSnapshot before;
            try
            {
                before = _environment.CaptureFileSnapshot(fullPath);
            }
            catch (FileNotFoundException)
            {
                AddDumpFailure(dumps, warnings, fullPath, "missing", "内存转储文件不存在。");
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                AddDumpFailure(dumps, warnings, fullPath, "missing", "内存转储所在目录不存在。");
                continue;
            }
            catch (UnauthorizedAccessException ex)
            {
                AddDumpFailure(dumps, warnings, fullPath, "read-failed", RedactText(ex.Message));
                continue;
            }
            catch (IOException ex)
            {
                AddDumpFailure(dumps, warnings, fullPath, "read-failed", RedactText(ex.Message));
                continue;
            }

            Stream? source = null;
            string? stagingPath = null;
            var writingArchive = false;
            try
            {
                try
                {
                    source = _environment.OpenDumpRead(fullPath);
                }
                catch (FileNotFoundException)
                {
                    AddDumpFailure(
                        dumps,
                        warnings,
                        fullPath,
                        "missing",
                        "内存转储文件不存在。");
                    continue;
                }
                catch (DirectoryNotFoundException)
                {
                    AddDumpFailure(
                        dumps,
                        warnings,
                        fullPath,
                        "missing",
                        "内存转储所在目录不存在。");
                    continue;
                }
                catch (UnauthorizedAccessException ex)
                {
                    AddDumpFailure(
                        dumps,
                        warnings,
                        fullPath,
                        "read-failed",
                        RedactText(ex.Message));
                    continue;
                }
                catch (IOException ex)
                {
                    AddDumpFailure(
                        dumps,
                        warnings,
                        fullPath,
                        "locked",
                        RedactText(ex.Message));
                    continue;
                }

                long sourceLength;
                try
                {
                    sourceLength = source.Length;
                }
                catch (NotSupportedException)
                {
                    sourceLength = -1;
                }

                var header = new byte[MinidumpHeaderSize];
                var headerLength = 0;
                while (headerLength < header.Length)
                {
                    var read = source.Read(header, headerLength, header.Length - headerLength);
                    if (read == 0)
                    {
                        break;
                    }

                    headerLength += read;
                }

                if (!HasDumpHeader(header.AsSpan(0, headerLength), sourceLength))
                {
                    dumps.Add(new ManifestDump(
                        null,
                        fullPath,
                        "rejected",
                        0,
                        null,
                        "文件头不是受支持的内存转储格式（MDMP/PAGE），未打包。"));
                    warnings.Add(
                        $"内存转储已拒绝（rejected）：{fullPath} 不是有效的 .dmp/.mdmp 文件。");
                    continue;
                }

                source.Seek(0, SeekOrigin.Begin);
                stagingPath = Path.Combine(
                    outputRoot,
                    ".pim-dump-" + Guid.NewGuid().ToString("N") + ".tmp");
                long size;
                string sha256;
                using (var staging = new FileStream(
                           stagingPath,
                           FileMode.CreateNew,
                           FileAccess.Write,
                           FileShare.None))
                {
                    (size, sha256) = CopyWithSha256(source, staging, cancellationToken);
                }

                var after = _environment.CaptureFileSnapshot(fullPath);
                if (after != before)
                {
                    dumps.Add(new ManifestDump(
                        null,
                        fullPath,
                        "changed",
                        0,
                        null,
                        "内存转储在复制期间发生变化，未打包。"));
                    warnings.Add($"内存转储在复制期间发生变化（changed）：{fullPath}");
                    continue;
                }

                var archivePath = NextDumpArchivePath(
                    Path.GetExtension(fileName).ToLowerInvariant(),
                    dumpSequence++,
                    usedNames);
                writingArchive = true;
                AddFile(archive, archivePath, stagingPath, now, cancellationToken);
                dumps.Add(new ManifestDump(
                    archivePath,
                    fullPath,
                    "unchanged",
                    size,
                    sha256,
                    null));
            }
            catch (Exception ex) when (!writingArchive
                                       && (ex is FileNotFoundException
                                           or DirectoryNotFoundException))
            {
                AddDumpFailure(
                    dumps,
                    warnings,
                    fullPath,
                    "missing",
                    "内存转储文件或目录在复制期间消失。");
            }
            catch (UnauthorizedAccessException ex) when (!writingArchive)
            {
                AddDumpFailure(dumps, warnings, fullPath, "read-failed", RedactText(ex.Message));
            }
            catch (IOException ex) when (!writingArchive)
            {
                AddDumpFailure(dumps, warnings, fullPath, "read-failed", RedactText(ex.Message));
            }
            finally
            {
                source?.Dispose();
                if (stagingPath is not null)
                {
                    _environment.DeleteFile(stagingPath);
                }
            }
        }
    }

    private static void AddDumpFailure(
        List<ManifestDump> dumps,
        List<string> warnings,
        string sourcePath,
        string state,
        string error)
    {
        dumps.Add(new ManifestDump(null, sourcePath, state, 0, null, error));
        warnings.Add($"内存转储未打包（{state}）：{sourcePath}");
    }

    private static bool IsSupportedDumpExtension(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        return extension.Equals(".dmp", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".mdmp", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasDumpHeader(ReadOnlySpan<byte> header, long sourceLength)
    {
        if (header.Length < 4 || sourceLength < 0)
        {
            return false;
        }

        if (header[..4].SequenceEqual("PAGE"u8))
        {
            return sourceLength >= PageDumpHeaderSize
                   && header.Length >= 8
                   && header[4..8].SequenceEqual("DUMP"u8);
        }

        if (!header[..4].SequenceEqual("MDMP"u8)
            || header.Length < MinidumpHeaderSize
            || sourceLength < MinidumpHeaderSize)
        {
            return false;
        }

        var version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
        var streamCount = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
        var directoryRva = BinaryPrimitives.ReadUInt32LittleEndian(header[12..16]);
        if (version != MinidumpVersion || streamCount == 0 || directoryRva < MinidumpHeaderSize)
        {
            return false;
        }

        var directoryEnd = (long)directoryRva + ((long)streamCount * 12);
        return directoryEnd <= sourceLength;
    }

    private string BuildStatusSummary(DateTimeOffset now, IReadOnlyList<string> memoryDumpPaths)
    {
        var server = string.IsNullOrWhiteSpace(_serverAddress)
            ? "(none)"
            : SanitizeServerAddress(_serverAddress);
        var appVersion = _appVersion
            ?? typeof(DiagnosticExportService).Assembly.GetName().Version?.ToString()
            ?? "unknown";
        var authState = _isAuthenticated switch
        {
            true => "已登录",
            false => "未登录",
            null => "未知",
        };
        var sb = new StringBuilder();
        sb.AppendLine("PIM Windows 诊断摘要");
        sb.AppendLine($"生成时间（本地）：{now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"生成时间（UTC）：{now.ToUniversalTime():yyyy-MM-dd HH:mm:ss 'Z'}");
        sb.AppendLine($"应用版本：{appVersion}");
        sb.AppendLine($"操作系统：{RuntimeInformation.OSDescription}");
        sb.AppendLine($"进程：{Environment.ProcessId}");
        sb.AppendLine($"机器名：{Environment.MachineName}");
        sb.AppendLine($"用户名：{Environment.UserName}");
        sb.AppendLine($"账户状态：{authState}");
        sb.AppendLine($"账户用户名：{_accountUsername ?? "(none)"}");
        sb.AppendLine($"服务器：{server}");
        sb.AppendLine($"程序路径：{Environment.ProcessPath ?? AppContext.BaseDirectory}");
        sb.AppendLine($"内存转储数量：{memoryDumpPaths.Count}");
        foreach (var path in memoryDumpPaths)
        {
            sb.AppendLine($"内存转储：{path}");
        }

        sb.AppendLine("上传：否（仅在本机生成 ZIP，不会上传）");
        if (memoryDumpPaths.Count > 0)
        {
            sb.AppendLine(MemoryDumpRiskText);
        }

        return sb.ToString();
    }

    private static object BuildManifest(
        DateTimeOffset now,
        long statusSize,
        bool includeStatusSummary,
        IReadOnlyList<ManifestLog> logs,
        IReadOnlyList<ManifestDump> dumps,
        IReadOnlyList<string> warnings)
    {
        var appVersion = typeof(DiagnosticExportService).Assembly.GetName().Version?.ToString()
                         ?? "unknown";
        return new
        {
            Kind = "pim-windows-diagnostic",
            FormatVersion = 1,
            GeneratedAtUtc = now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            GeneratedAtLocal = now.ToString("O", CultureInfo.InvariantCulture),
            AppVersion = appVersion,
            MachineName = Environment.MachineName,
            UserName = Environment.UserName,
            Uploaded = false,
            Upload = new
            {
                State = "disabled",
                Destination = "local-only",
                Reason = "本诊断导出只写入用户选择的本地目录，不会上传。",
            },
            ContainsMemoryDumps = dumps.Any(dump => dump.State == "unchanged"),
            MemoryDumpRisk = dumps.Any(dump => dump.State == "unchanged")
                ? MemoryDumpRiskText
                : null,
            StatusSummary = new
            {
                ArchivePath = "status-summary.txt",
                State = includeStatusSummary ? "included" : "skipped",
                SizeBytes = statusSize,
            },
            Logs = logs,
            Dumps = dumps,
            Warnings = warnings,
        };
    }

    private static string RedactJsonLines(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        var lines = normalized.Split('\n');
        var sb = new StringBuilder(text.Length);
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Length == 0)
            {
                continue;
            }

            sb.Append(RedactJson(line));
            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static void WriteRedacted(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var reservedNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!IsSensitiveName(property.Name) || IsCanonicalSensitiveName(property.Name))
                    {
                        reservedNames.Add(property.Name);
                    }
                }

                var generatedNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (IsSensitiveName(property.Name))
                    {
                        if (IsCanonicalSensitiveName(property.Name))
                        {
                            writer.WritePropertyName(property.Name);
                        }
                        else
                        {
                            var suffix = 1;
                            string redactedName;
                            do
                            {
                                redactedName = suffix == 1 ? Redacted : Redacted + "-" + suffix;
                                suffix++;
                            }
                            while (reservedNames.Contains(redactedName)
                                   || !generatedNames.Add(redactedName));

                            writer.WritePropertyName(redactedName);
                        }

                        writer.WriteStringValue(Redacted);
                    }
                    else
                    {
                        writer.WritePropertyName(property.Name);
                        WriteRedacted(property.Value, writer);
                    }
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteRedacted(item, writer);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(RedactText(element.GetString()));
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static bool IsSensitiveName(string name)
    {
        if (name.Contains("password", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (BearerCredential.IsMatch(name) || CredentialToken.IsMatch(name))
        {
            return true;
        }

        var normalized = new string(name
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());
        if (SensitivePropertyNames.Contains(normalized))
        {
            return true;
        }

        return normalized.Contains("passwd", StringComparison.Ordinal)
               || normalized.Contains("secret", StringComparison.Ordinal)
               || normalized.Contains("token", StringComparison.Ordinal)
               || normalized.Contains("apikey", StringComparison.Ordinal)
               || normalized.Contains("authorization", StringComparison.Ordinal)
               || normalized.Contains("cookie", StringComparison.Ordinal)
               || normalized.Contains("sessionid", StringComparison.Ordinal)
               || normalized.Contains("credential", StringComparison.Ordinal)
               || normalized.Contains("privatekey", StringComparison.Ordinal)
               || normalized.Contains("jwt", StringComparison.Ordinal)
               || normalized.Contains("bearer", StringComparison.Ordinal);
    }

    private static bool IsCanonicalSensitiveName(string name)
    {
        var normalized = new string(name
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());
        return CanonicalSensitiveNames.Contains(normalized);
    }

    private static string SanitizeUrlMatch(string match)
    {
        var trailing = string.Empty;
        while (match.Length > 0 && match[^1] is '.' or ',' or ';' or ')' or ']' or '}'
                   or '。' or '，' or '；' or '）' or '】' or '》')
        {
            trailing = match[^1] + trailing;
            match = match[..^1];
        }

        return (SanitizeHttpUrlText(match) ?? "[invalid server address]") + trailing;
    }

    private static string? SanitizeHttpUrlText(string value)
    {
        var schemeSeparator = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator <= 0)
        {
            return null;
        }

        var scheme = value[..schemeSeparator];
        if (!scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            && !scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var authorityStart = schemeSeparator + 3;
        var authorityEnd = value.Length;
        for (var index = authorityStart; index < value.Length; index++)
        {
            if (value[index] is '/' or '?' or '#')
            {
                authorityEnd = index;
                break;
            }
        }

        var authority = value[authorityStart..authorityEnd];
        var userInfoSeparator = authority.LastIndexOf('@');
        if (userInfoSeparator >= 0)
        {
            authority = authority[(userInfoSeparator + 1)..];
        }

        if (authority.Length == 0 || authority.Any(char.IsWhiteSpace))
        {
            return null;
        }

        var pathEnd = value.Length;
        for (var index = authorityEnd; index < value.Length; index++)
        {
            if (value[index] is '?' or '#')
            {
                pathEnd = index;
                break;
            }
        }

        var path = authorityEnd < pathEnd ? value[authorityEnd..pathEnd] : string.Empty;
        return (scheme.ToLowerInvariant() + "://" + authority + path).TrimEnd('/');
    }

    private static string RedactHeaderFields(string text)
    {
        var matches = SensitiveHeaderField.Matches(text);
        if (matches.Count == 0)
        {
            return text;
        }

        var ranges = new List<(int Start, int End)>();
        foreach (Match match in matches)
        {
            var valueStart = match.Index + match.Length;
            var lineEnd = FindLineEnd(text, valueStart);
            var valueEnd = FindHeaderTrailingFieldBoundary(
                text,
                valueStart,
                lineEnd,
                match.Groups["name"].Value);
            if (valueEnd > valueStart)
            {
                ranges.Add((valueStart, valueEnd));
            }

            var cursor = lineEnd;
            while (true)
            {
                var nextLineStart = SkipNewLine(text, cursor);
                if (nextLineStart == cursor)
                {
                    break;
                }

                var contentStart = nextLineStart;
                while (contentStart < text.Length
                       && (text[contentStart] == ' ' || text[contentStart] == '\t'))
                {
                    contentStart++;
                }

                if (contentStart == nextLineStart)
                {
                    break;
                }

                var continuationEnd = FindLineEnd(text, contentStart);
                if (continuationEnd == contentStart)
                {
                    break;
                }

                ranges.Add((contentStart, continuationEnd));
                cursor = continuationEnd;
            }
        }

        var merged = new List<(int Start, int End)>();
        foreach (var range in ranges.OrderBy(range => range.Start).ThenBy(range => range.End))
        {
            if (range.End <= range.Start)
            {
                continue;
            }

            if (merged.Count > 0 && range.Start <= merged[^1].End)
            {
                var previous = merged[^1];
                merged[^1] = (previous.Start, Math.Max(previous.End, range.End));
                continue;
            }

            merged.Add(range);
        }

        if (merged.Count == 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        var position = 0;
        foreach (var range in merged)
        {
            builder.Append(text, position, range.Start - position);
            builder.Append(Redacted);
            position = range.End;
        }

        builder.Append(text, position, text.Length - position);
        return builder.ToString();
    }

    private static int FindHeaderTrailingFieldBoundary(
        string text,
        int start,
        int end,
        string headerName)
    {
        var isCookieHeader = headerName.Equals("cookie", StringComparison.OrdinalIgnoreCase)
                             || headerName.Equals("set-cookie", StringComparison.OrdinalIgnoreCase);
        var braceDepth = 0;
        var bracketDepth = 0;
        var inQuote = false;
        var quote = '\0';
        var escaped = false;
        for (var index = start; index < end; index++)
        {
            var current = text[index];
            if (inQuote)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (current == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (current == quote)
                {
                    inQuote = false;
                }

                continue;
            }

            if (current is '"' or '\'')
            {
                inQuote = true;
                quote = current;
                continue;
            }

            switch (current)
            {
                case '{':
                    braceDepth++;
                    continue;
                case '}':
                    if (braceDepth > 0)
                    {
                        braceDepth--;
                    }

                    continue;
                case '[':
                    bracketDepth++;
                    continue;
                case ']':
                    if (bracketDepth > 0)
                    {
                        bracketDepth--;
                    }

                    continue;
            }

            if (braceDepth != 0 || bracketDepth != 0)
            {
                continue;
            }

            if (current == '|'
                && index > start
                && index + 1 < end
                && char.IsWhiteSpace(text[index - 1])
                && char.IsWhiteSpace(text[index + 1]))
            {
                return index - 1;
            }

            if (index > start
                && char.IsWhiteSpace(text[index - 1])
                && IsIdentifierStart(current))
            {
                var tokenEnd = index;
                while (tokenEnd < end && IsIdentifierPart(text[tokenEnd]))
                {
                    tokenEnd++;
                }

                var fieldName = text[index..tokenEnd];
                var separator = tokenEnd;
                while (separator < end && (text[separator] == ' ' || text[separator] == '\t'))
                {
                    separator++;
                }

                if (separator < end
                    && text[separator] is '=' or ':'
                    && HeaderTailFieldNames.Contains(fieldName)
                    && !(isCookieHeader && CookieAttributeNames.Contains(fieldName)))
                {
                    return index - 1;
                }
            }
        }

        return end;
    }

    private static string RedactSensitiveAssignments(string text)
    {
        var matches = SensitiveKey.Matches(text);
        if (matches.Count == 0)
        {
            return text;
        }

        var builder = new StringBuilder(text);
        for (var matchIndex = matches.Count - 1; matchIndex >= 0; matchIndex--)
        {
            var match = matches[matchIndex];
            var valueStart = match.Index + match.Length;
            if (valueStart >= text.Length)
            {
                continue;
            }

            var valueEnd = FindAssignmentValueEnd(
                text,
                valueStart,
                FindLineEnd(text, valueStart));
            if (valueEnd <= valueStart)
            {
                continue;
            }

            if (string.Equals(
                    text[valueStart..valueEnd],
                    Redacted,
                    StringComparison.Ordinal))
            {
                continue;
            }

            ReplaceRange(builder, valueStart, valueEnd, Redacted);
        }

        return builder.ToString();
    }

    private static int FindAssignmentValueEnd(string text, int start, int end)
    {
        if (start >= end)
        {
            return start;
        }

        var first = text[start];
        if (first is '"' or '\'')
        {
            var quote = first;
            var quotedEscaped = false;
            for (var index = start + 1; index < end; index++)
            {
                var current = text[index];
                if (quotedEscaped)
                {
                    quotedEscaped = false;
                    continue;
                }

                if (current == '\\')
                {
                    quotedEscaped = true;
                    continue;
                }

                if (current == quote)
                {
                    return index + 1;
                }
            }

            return end;
        }

        var braceDepth = 0;
        var bracketDepth = 0;
        var inQuote = false;
        var quoteChar = '\0';
        var escaped = false;
        for (var index = start; index < end; index++)
        {
            var current = text[index];
            if (inQuote)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (current == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (current == quoteChar)
                {
                    inQuote = false;
                }

                continue;
            }

            switch (current)
            {
                case '"':
                case '\'':
                    inQuote = true;
                    quoteChar = current;
                    continue;
                case '{':
                    braceDepth++;
                    continue;
                case '}':
                    if (braceDepth > 0)
                    {
                        braceDepth--;
                    }

                    continue;
                case '[':
                    bracketDepth++;
                    continue;
                case ']':
                    if (bracketDepth > 0)
                    {
                        bracketDepth--;
                    }

                    continue;
            }

            if (braceDepth != 0 || bracketDepth != 0)
            {
                continue;
            }

            if (current == '|'
                && index > start
                && index + 1 < end
                && char.IsWhiteSpace(text[index - 1])
                && char.IsWhiteSpace(text[index + 1]))
            {
                return index - 1;
            }

            if (index > start && char.IsWhiteSpace(text[index - 1]) && IsIdentifierStart(current))
            {
                var probe = index;
                while (probe < end && IsIdentifierPart(text[probe]))
                {
                    probe++;
                }

                var separator = probe;
                while (separator < end && (text[separator] == ' ' || text[separator] == '\t'))
                {
                    separator++;
                }

                if (separator < end
                    && (text[separator] == '=' || IsFieldColon(text, index, probe, separator)))
                {
                    return index - 1;
                }
            }
        }

        return end;
    }

    private static bool IsFieldColon(string text, int tokenStart, int tokenEnd, int colonIndex)
    {
        if (text[colonIndex] != ':')
        {
            return false;
        }

        // Drive letters (C:\) and URL schemes (http://) are values, not fields.
        if (tokenEnd - tokenStart == 1 && char.IsLetter(text[tokenStart]))
        {
            return false;
        }

        if (colonIndex + 2 < text.Length
            && text[colonIndex + 1] == '/'
            && text[colonIndex + 2] == '/')
        {
            return false;
        }

        for (var index = tokenStart; index < tokenEnd; index++)
        {
            if (!char.IsDigit(text[index]))
            {
                return true;
            }
        }

        // A bare timestamp such as 12:34 is not a field assignment.
        return false;
    }

    private static bool IsIdentifierStart(char value)
        => char.IsLetter(value) || value == '_';

    private static bool IsIdentifierPart(char value)
        => char.IsLetterOrDigit(value) || value is '_' or '-' or '.';

    private static int FindLineEnd(string text, int start)
    {
        for (var index = start; index < text.Length; index++)
        {
            if (text[index] is '\r' or '\n')
            {
                return index;
            }
        }

        return text.Length;
    }

    private static int SkipNewLine(string text, int index)
    {
        if (index >= text.Length)
        {
            return index;
        }

        if (text[index] == '\r')
        {
            return index + 1 < text.Length && text[index + 1] == '\n'
                ? index + 2
                : index + 1;
        }

        return text[index] == '\n' ? index + 1 : index;
    }

    private static void ReplaceRange(
        StringBuilder builder,
        int start,
        int end,
        string replacement)
    {
        if (end <= start)
        {
            return;
        }

        builder.Remove(start, end - start);
        builder.Insert(start, replacement);
    }

    private byte[]? TryReadShared(
        string path,
        out string state,
        out string? error)
    {
        Stream? stream = null;
        try
        {
            stream = _environment.OpenLogRead(path);
            try
            {
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                state = "included";
                error = null;
                return buffer.ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                state = "read-failed";
                error = ex.Message;
                return null;
            }
        }
        catch (FileNotFoundException ex)
        {
            state = "missing";
            error = "文件不存在：" + ex.FileName;
            return null;
        }
        catch (DirectoryNotFoundException ex)
        {
            state = "missing";
            error = "文件所在目录不存在：" + ex.Message;
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            state = "read-failed";
            error = ex.Message;
            return null;
        }
        catch (IOException ex) when (IsFileLockConflict(ex))
        {
            state = "locked";
            error = ex.Message;
            return null;
        }
        catch (IOException ex)
        {
            state = "read-failed";
            error = ex.Message;
            return null;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private static bool IsFileLockConflict(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if ((current.HResult & 0xFFFF) is 32 or 33)
            {
                return true;
            }

            if (current is System.ComponentModel.Win32Exception win32
                && win32.NativeErrorCode is 32 or 33)
            {
                return true;
            }
        }

        return false;
    }

    private static void AddBytes(
        ZipArchive archive,
        string archivePath,
        byte[] bytes,
        DateTimeOffset now)
    {
        var entry = archive.CreateEntry(archivePath, CompressionLevel.Optimal);
        entry.LastWriteTime = now;
        using var stream = entry.Open();
        stream.Write(bytes);
    }

    private static void AddFile(
        ZipArchive archive,
        string archivePath,
        string sourcePath,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(archivePath, CompressionLevel.NoCompression);
        entry.LastWriteTime = now;
        using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);
        using var target = entry.Open();
        CopyWithSha256(source, target, cancellationToken);
    }

    private static (long Size, string Sha256) CopyWithSha256(
        System.IO.Stream source,
        System.IO.Stream target,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long size = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = source.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                break;
            }

            target.Write(buffer, 0, read);
            hash.AppendData(buffer, 0, read);
            size += read;
        }

        return (size, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }

    private static string NextDumpArchivePath(
        string extension,
        int sequence,
        HashSet<string> usedNames)
    {
        for (var index = sequence; ; index++)
        {
            var candidate = $"dumps/dump-{index:000}{extension}";
            if (usedNames.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static string NextAvailablePath(string outputRoot, DateTimeOffset now)
    {
        var stem = "pim-diagnostics-" + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var candidate = Path.Combine(outputRoot, stem + ".zip");
        for (var index = 2; File.Exists(candidate); index++)
        {
            candidate = Path.Combine(outputRoot, $"{stem}-{index}.zip");
        }

        return candidate;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 临时文件清理失败不覆盖真正的导出错误。
        }
    }

    private sealed record ManifestLog(
        string ArchivePath,
        string Category,
        string SourcePath,
        string State,
        long SizeBytes,
        string? Sha256,
        string? Error);

    private sealed record ManifestDump(
        string? ArchivePath,
        string SourcePath,
        string State,
        long SizeBytes,
        string? Sha256,
        string? Error);
}
