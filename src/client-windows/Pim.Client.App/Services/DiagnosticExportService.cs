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

/// <summary>
/// 只在本机生成诊断 ZIP。这里没有任何网络调用：日志按共享读复制，内存转储按原样写入，
/// 需要脱敏的文本和 JSON 在进入 ZIP 之前完成处理。
/// </summary>
internal sealed class DiagnosticExportService
{
    private const string Redacted = "[REDACTED]";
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

    // Header-style values continue to the end of the line. This must run before
    // key/value redaction so a value such as "Bearer abc" cannot leave a tail.
    private static readonly Regex SensitiveHeaderLine = new(
        @"(?im)^(?<prefix>[ \t]*(?:authorization|proxy-authorization|cookie|set-cookie|x-api-key)[ \t]*:[ \t]*).*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SensitiveHeaderAssignment = new(
        @"(?im)(?<prefix>\b(?:authorization|proxy-authorization|cookie|set-cookie|x-api-key)\s*[:=]\s*)[^\r\n]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BearerCredential = new(
        @"(?i)\bBearer[ \t]+[A-Za-z0-9._~+/=-]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex JwtCredential = new(
        @"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SensitiveAssignment = new(
        @"(?i)(?<prefix>[""']?(?:password|passwd|pwd|secret|client[_-]?secret|access[_-]?token|refresh[_-]?token|id[_-]?token|token|api[_-]?key|x[_-]?api[_-]?key|authorization|cookie|set-cookie|session(?:[_-]?id)?|credential|private[_-]?key|jwt|bearer)[""']?[ \t]*[:=][ \t]*)(?<value>""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|[^\s,;&}]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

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
        TimeProvider? timeProvider = null)
    {
        _logDirectory = logDirectory;
        _bootstrapLogDirectory = bootstrapLogDirectory;
        _serverAddress = serverAddress;
        _accountUsername = accountUsername;
        _isAuthenticated = isAuthenticated;
        _appVersion = appVersion;
        _timeProvider = timeProvider ?? TimeProvider.System;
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

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return "[invalid server address]";
        }

        var host = uri.Host;
        if (!host.StartsWith('[') && host.Contains(':', StringComparison.Ordinal))
        {
            host = "[" + host + "]";
        }

        var port = uri.IsDefaultPort
            ? string.Empty
            : ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
        var path = uri.AbsolutePath;
        return $"{uri.Scheme}://{host}{port}{path}".TrimEnd('/');
    }

    internal static string RedactText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value ?? string.Empty;
        }

        var text = SensitiveHeaderLine.Replace(value, "${prefix}" + Redacted);
        text = SensitiveHeaderAssignment.Replace(text, "${prefix}" + Redacted);
        text = BearerCredential.Replace(text, "Bearer " + Redacted);
        text = JwtCredential.Replace(text, Redacted);
        text = SensitiveAssignment.Replace(text, "${prefix}" + Redacted);
        text = HttpUrl.Replace(text, match => SanitizeUrlMatch(match.Value));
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

        var outputRoot = string.IsNullOrWhiteSpace(outputDirectory)
            ? DefaultOutputDirectory()
            : outputDirectory;
        Directory.CreateDirectory(outputRoot);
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
            return new DiagnosticExportResult(
                Success: true,
                ZipPath: zipPath,
                Error: null,
                Warnings: warnings,
                ContainsMemoryDumps: dumps.Count > 0);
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
                ContainsMemoryDumps: dumps.Count > 0);
        }
    }

    private static void AddLogEntries(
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
            candidates = Directory.Exists(logDirectory)
                ? Directory.GetFiles(
                        logDirectory,
                        $"pim-daemon-{now:yyyyMMdd}*.jsonl",
                        SearchOption.TopDirectoryOnly)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToArray()
                : [];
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
            warnings.Add("当天日志目录无法读取：" + RedactText(ex.Message));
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

    private static void AddBootstrapEntries(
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

    private static void AddDumpEntries(
        ZipArchive archive,
        IReadOnlyList<string> memoryDumpPaths,
        DateTimeOffset now,
        List<ManifestDump> dumps,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in memoryDumpPaths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.GetFullPath(path);
            var fileName = Path.GetFileName(fullPath);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = "memory.dmp";
            }

            var archivePath = UniqueDumpPath(fileName, usedNames);
            try
            {
                using var source = new FileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var entry = archive.CreateEntry(archivePath, CompressionLevel.NoCompression);
                entry.LastWriteTime = now;
                long size;
                string sha256;
                try
                {
                    using var target = entry.Open();
                    (size, sha256) = CopyWithSha256(source, target, cancellationToken);
                }
                catch
                {
                    entry.Delete();
                    throw;
                }

                dumps.Add(new ManifestDump(
                    archivePath,
                    fullPath,
                    "unchanged",
                    size,
                    sha256,
                    null));
            }
            catch (FileNotFoundException)
            {
                dumps.Add(new ManifestDump(
                    archivePath,
                    fullPath,
                    "missing",
                    0,
                    null,
                    "内存转储文件不存在。"));
                warnings.Add($"内存转储不存在：{fullPath}");
            }
            catch (DirectoryNotFoundException)
            {
                dumps.Add(new ManifestDump(
                    archivePath,
                    fullPath,
                    "missing",
                    0,
                    null,
                    "内存转储所在目录不存在。"));
                warnings.Add($"内存转储不存在：{fullPath}");
            }
            catch (IOException ex)
            {
                dumps.Add(new ManifestDump(
                    archivePath,
                    fullPath,
                    "locked",
                    0,
                    null,
                    RedactText(ex.Message)));
                warnings.Add($"内存转储无法读取（locked）：{fullPath}");
            }
            catch (UnauthorizedAccessException ex)
            {
                dumps.Add(new ManifestDump(
                    archivePath,
                    fullPath,
                    "read-failed",
                    0,
                    null,
                    RedactText(ex.Message)));
                warnings.Add($"内存转储无法读取（read-failed）：{fullPath}");
            }
        }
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
            ContainsMemoryDumps = dumps.Count > 0,
            MemoryDumpRisk = dumps.Count > 0 ? MemoryDumpRiskText : null,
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
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    if (IsSensitiveName(property.Name))
                    {
                        writer.WriteStringValue(Redacted);
                    }
                    else
                    {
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
        var normalized = name.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal);
        if (SensitivePropertyNames.Contains(normalized))
        {
            return true;
        }

        return normalized.EndsWith("password", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith("passwd", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith("secret", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith("token", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith("apikey", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith("authorization", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith("cookie", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith("sessionid", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith("jwt", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith("bearer", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith("credential", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith("credentials", StringComparison.OrdinalIgnoreCase);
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

        return SanitizeServerAddress(match) + trailing;
    }

    private static byte[]? TryReadShared(
        string path,
        out string state,
        out string? error)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            state = "included";
            error = null;
            return buffer.ToArray();
        }
        catch (FileNotFoundException)
        {
            state = "missing";
            error = "文件不存在。";
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            state = "missing";
            error = "文件所在目录不存在。";
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            state = "read-failed";
            error = ex.Message;
            return null;
        }
        catch (IOException ex)
        {
            state = "locked";
            error = ex.Message;
            return null;
        }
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

    private static string UniqueDumpPath(string fileName, HashSet<string> usedNames)
    {
        var candidate = "dumps/" + fileName;
        if (usedNames.Add(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var index = 2; ; index++)
        {
            candidate = $"dumps/{stem} ({index}){extension}";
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

    private static string DefaultOutputDirectory()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        return Path.Combine(root, "PIM", "diagnostics");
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
        string ArchivePath,
        string SourcePath,
        string State,
        long SizeBytes,
        string? Sha256,
        string? Error);
}
