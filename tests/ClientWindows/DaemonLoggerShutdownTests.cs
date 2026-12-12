using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Pim.Client.App.Services;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

/// <summary>
/// Logger.Shutdown 安全性测试。
/// （Logger 经 Compile Link 编入测试程序集，与 Pim.Client.App 中的实例互不影响。）
/// </summary>
public class DaemonLoggerShutdownTests
{
    private static string ReadEntry(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open());
        return reader.ReadToEnd();
    }

    private static byte[] ReadEntryBytes(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name);
        Assert.NotNull(entry);
        using var stream = entry!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    [Fact]
    public void Shutdown_WithoutInitialize_IsSafeNoOp()
    {
        var ex = Record.Exception(() => Logger.Shutdown());

        Assert.Null(ex);
    }

    [Fact]
    public async Task DiagnosticExport_CreatesRedactedLocalZipWithManifestAndUnchangedDumps()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(Path.GetTempPath(), "pim-diagnostic-export-tests", Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var dumpPath = Path.Combine(baseDir, "memory.dmp");
        var outputDirectory = Path.Combine(baseDir, "export");
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                """
                {"@mt":"login server=https://user:secret@pim.example.test/?token=query Authorization=Bearer abc","token":"fresh","apiKey":"old","jwt":"j.w.t"}
                """);
            await File.WriteAllTextAsync(
                BootstrapLog.FilePath,
                "server=https://pim.example.test?token=unknown#fragment password=hunter2 cookie=_sid=7");
            await File.WriteAllTextAsync(
                BootstrapLog.OldFilePath,
                "old server=https://legacy.example.test?token=archived password=old-secret");
            await File.WriteAllTextAsync(dumpPath, "DUMP-ABC123");

            var service = new DiagnosticExportService();
            var result = await service.ExportAsync(outputDirectory, [dumpPath]);

            Assert.True(result.Success, result.Error);
            Assert.True(File.Exists(result.ZipPath));
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var names = archive.Entries.Select(entry => entry.FullName).ToArray();
            Assert.Contains("status-summary.txt", names);
            Assert.Equal(3, names.Count(name => name.StartsWith("logs/", StringComparison.Ordinal)));
            Assert.Contains("logs/day.jsonl", names);
            Assert.Contains("logs/bootstrap.log", names);
            Assert.Contains("logs/bootstrap.log.old", names);
            Assert.Contains("dumps/memory.dmp", names);
            var day = ReadEntry(archive, "logs/day.jsonl");
            var bootstrap = ReadEntry(archive, "logs/bootstrap.log");
            var bootstrapOld = ReadEntry(archive, "logs/bootstrap.log.old");
            Assert.DoesNotContain("abc", day, StringComparison.Ordinal);
            Assert.DoesNotContain("fresh", day, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("old", day, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("j.w.t", day, StringComparison.Ordinal);
            Assert.DoesNotContain("unknown", bootstrap, StringComparison.Ordinal);
            Assert.DoesNotContain("hunter2", bootstrap, StringComparison.Ordinal);
            Assert.DoesNotContain("_sid=7", bootstrap, StringComparison.Ordinal);
            Assert.DoesNotContain("archived", bootstrapOld, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("old-secret", bootstrapOld, StringComparison.Ordinal);
            Assert.Contains("https://pim.example.test", day, StringComparison.Ordinal);
            Assert.Contains("https://pim.example.test", bootstrap, StringComparison.Ordinal);
            Assert.Contains("https://legacy.example.test", bootstrapOld, StringComparison.Ordinal);
            Assert.DoesNotContain("token=query", day, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("token=unknown", bootstrap, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("DUMP-ABC123", ReadEntry(archive, "dumps/memory.dmp"));
            var manifest = JsonSerializer.Deserialize<JsonElement>(ReadEntry(archive, "manifest.json"));
            Assert.Equal("pim-windows-diagnostic", manifest.GetProperty("kind").GetString());
            Assert.Equal("disabled", manifest.GetProperty("upload").GetProperty("state").GetString());
            Assert.Equal("included", manifest.GetProperty("logs")[0].GetProperty("state").GetString());
            Assert.Equal("included", manifest.GetProperty("logs")[2].GetProperty("state").GetString());
            Assert.Equal("unchanged", manifest.GetProperty("dumps")[0].GetProperty("state").GetString());
        }
        finally
        {
            Logger.LogDir = originalLoggerDir;
            BootstrapLog.LogDir = originalBootstrapDir;
            BootstrapLog.FilePath = originalBootstrapFilePath;
            BootstrapLog.OldFilePath = originalBootstrapOldFilePath;
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DiagnosticExport_ManifestRecordsLockedDayLogAndMissingBootstrapLog()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(Path.GetTempPath(), "pim-diagnostic-lock-tests", Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            var dayPath = Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl");
            await File.WriteAllTextAsync(dayPath, """{"message":"held open"}""");
            using var locked = new FileStream(
                dayPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);

            var service = new DiagnosticExportService();
            var result = await service.ExportAsync(Path.Combine(baseDir, "export"), []);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var manifest = JsonSerializer.Deserialize<JsonElement>(ReadEntry(archive, "manifest.json"));
            Assert.Equal("locked", manifest.GetProperty("logs")[0].GetProperty("state").GetString());
            Assert.Equal("missing", manifest.GetProperty("logs")[1].GetProperty("state").GetString());
            Assert.Equal("missing", manifest.GetProperty("logs")[2].GetProperty("state").GetString());
            var warnings = manifest.GetProperty("warnings")
                .EnumerateArray()
                .Select(item => item.GetString() ?? string.Empty)
                .ToArray();
            Assert.Contains(warnings, text => text.Contains("未打包", StringComparison.Ordinal));
        }
        finally
        {
            Logger.LogDir = originalLoggerDir;
            BootstrapLog.LogDir = originalBootstrapDir;
            BootstrapLog.FilePath = originalBootstrapFilePath;
            BootstrapLog.OldFilePath = originalBootstrapOldFilePath;
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DiagnosticExport_SanitizesServerAddressAndPreservesNonCredentialIdentifiers()
    {
        Assert.Equal(
            "https://pim.example.test:8443/tenant-a",
            DiagnosticExportService.SanitizeServerAddress(
                "https://user:pass@pim.example.test:8443/tenant-a?token=abc#fragment"));

        var redacted = DiagnosticExportService.RedactJson(
            """{"username":"alice","password":"p","nested":{"access_token":"t"},"message":"Authorization: Bearer abc JWT eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.ghUvnBZrUfGihXugRPAdHcM4xMA2LYl4XRZaQGPtPE0.hnibzlkym585lMptpcD7uQ5oT4u9P1d9r2w4R2k8Zh1","path":"C:\\Users\\alice\\dump.dmp"}""");
        using var json = JsonDocument.Parse(redacted);
        Assert.Equal("alice", json.RootElement.GetProperty("username").GetString());
        Assert.Equal(
            "C:\\Users\\alice\\dump.dmp",
            json.RootElement.GetProperty("path").GetString());
        Assert.Equal(
            "[REDACTED]",
            json.RootElement.GetProperty("password").GetString());
        Assert.Equal(
            "[REDACTED]",
            json.RootElement.GetProperty("nested").GetProperty("access_token").GetString());
        Assert.DoesNotContain("abc", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("eyJhbGci", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Shutdown_IsIdempotent_CanCallRepeatedly()
    {
        var ex = Record.Exception(() =>
        {
            Logger.Shutdown();
            Logger.Shutdown();
            Logger.Shutdown();
        });

        Assert.Null(ex);
    }

    [Fact]
    public void Write_AfterShutdown_FallsBackWithoutThrowing()
    {
        Logger.Shutdown();

        var ex = Record.Exception(() =>
        {
            Logger.Info("info after shutdown");
            Logger.Warn("warn after shutdown");
            Logger.Error("error after shutdown", new InvalidOperationException("boom"));
        });

        Assert.Null(ex);
    }

    [Fact]
    public void Initialize_And_Shutdown_FlushesBufferedLogsToDisk()
    {
        var originalDir = Logger.LogDir;
        var tempDir = Path.Combine(Path.GetTempPath(), "pim-logger-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            Logger.LogDir = tempDir;
            Logger.Initialize();
            Logger.Info("Test message before shutdown");
            Logger.Shutdown();

            var logFiles = Directory.GetFiles(tempDir, "pim-daemon-*.jsonl");
            Assert.NotEmpty(logFiles);
            var content = File.ReadAllText(logFiles[0]);
            Assert.Contains("Test message before shutdown", content);
        }
        finally
        {
            Logger.Shutdown();
            Logger.LogDir = originalDir;
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DiagnosticExport_RedactsMultiSegmentTextAndJsonCredentialsAtDataBoundaries()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(Path.GetTempPath(), "pim-diagnostic-redaction-tests", Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var outputDirectory = Path.Combine(baseDir, "export");
        var jwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.Q05JWTPAYLOAD01.Q05JWTSIGNATURE01";
        var passwordKey = "password";
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                $$"""
                {"@mt":"login","username":"alice","machine":"DESKTOP-Q05","path":"C:\\Users\\alice\\dump.dmp","app":"notepad.exe","exception":"Q05EXCEPTIONTEXT","noteBearer":"Bearer Q05BEARERTOKEN","noteJwt":"{{jwt}}","nested":{"token":"Q05NESTEDTOKEN"},"items":[{"access_token":"Q05ARRAYTOKEN","name":"keep-array-name"}],"token_Q05DYNAMICNAME":"Q05DYNAMICVALUE","url":"https://user:Q05URLPASS@pim.example.test:8443/tenant-a?token=Q05QUERY#frag trailing-diagnostic-Q05"}
                """);
            var bootstrap = string.Join(
                "\n",
                [
                    "[2026-12-13 01:00:00.000] [1234] Authorization: Bearer Q05HEADERFIRST",
                    "  Q05HEADERCONTINUED",
                    "Proxy-Authorization: Basic Q05PROXY",
                    "Cookie: sid=Q05COOKIE1; theme=Q05COOKIE2 | machine=DESKTOP-Q05 path=C:\\Users\\alice\\dump.dmp",
                    "Set-Cookie: a=Q05SETCOOKIE1; b=Q05SETCOOKIE2",
                    "X-Api-Key=Q05APIKEY",
                    passwordKey + "=Q05PASSWORD alpha,beta;gamma&delta {\"nested\":\"Q05NESTEDJSON\"} username=alice machine=DESKTOP-Q05 path=C:\\Users\\alice\\dump.dmp app=notepad.exe exception=Q05EXCEPTIONTEXT",
                    "standalone JWT " + jwt + " and Bearer Q05STANDALONEBEARER",
                    "url https://user:Q05URLPASS2@pim.example.test:8443/tenant-a?token=Q05QUERY2#frag trailing-diagnostic-Q05",
                ]);
            await File.WriteAllTextAsync(BootstrapLog.FilePath, bootstrap);

            var service = new DiagnosticExportService();
            var result = await service.ExportAsync(outputDirectory, []);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var day = ReadEntry(archive, "logs/day.jsonl");
            var boot = ReadEntry(archive, "logs/bootstrap.log");

            Assert.DoesNotContain("Q05DYNAMICNAME", day, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05DYNAMICVALUE", day, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05NESTEDTOKEN", day, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05ARRAYTOKEN", day, StringComparison.Ordinal);
            Assert.DoesNotContain(jwt, day, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05BEARERTOKEN", day, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05URLPASS", day, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05QUERY", day, StringComparison.Ordinal);

            using var json = JsonDocument.Parse(day);
            Assert.Equal("alice", json.RootElement.GetProperty("username").GetString());
            Assert.Equal("DESKTOP-Q05", json.RootElement.GetProperty("machine").GetString());
            Assert.Equal(
                "C:\\Users\\alice\\dump.dmp",
                json.RootElement.GetProperty("path").GetString());
            Assert.Equal("notepad.exe", json.RootElement.GetProperty("app").GetString());
            Assert.Equal(
                "Q05EXCEPTIONTEXT",
                json.RootElement.GetProperty("exception").GetString());
            Assert.Equal(
                "keep-array-name",
                json.RootElement.GetProperty("items")[0].GetProperty("name").GetString());
            var url = json.RootElement.GetProperty("url").GetString() ?? string.Empty;
            Assert.Contains("https://pim.example.test:8443/tenant-a", url, StringComparison.Ordinal);
            Assert.Contains("trailing-diagnostic-Q05", url, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05URLPASS", url, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05QUERY", url, StringComparison.Ordinal);

            Assert.DoesNotContain("Q05HEADERFIRST", boot, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05HEADERCONTINUED", boot, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05PROXY", boot, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05COOKIE1", boot, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05COOKIE2", boot, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05SETCOOKIE1", boot, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05SETCOOKIE2", boot, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05APIKEY", boot, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05PASSWORD", boot, StringComparison.Ordinal);
            Assert.DoesNotContain("alpha,beta", boot, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05NESTEDJSON", boot, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05STANDALONEBEARER", boot, StringComparison.Ordinal);
            Assert.DoesNotContain(jwt, boot, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05URLPASS2", boot, StringComparison.Ordinal);
            Assert.DoesNotContain("Q05QUERY2", boot, StringComparison.Ordinal);
            Assert.Contains("username=alice", boot, StringComparison.Ordinal);
            Assert.Contains("machine=DESKTOP-Q05", boot, StringComparison.Ordinal);
            Assert.Contains("path=C:\\Users\\alice\\dump.dmp", boot, StringComparison.Ordinal);
            Assert.Contains("app=notepad.exe", boot, StringComparison.Ordinal);
            Assert.Contains("exception=Q05EXCEPTIONTEXT", boot, StringComparison.Ordinal);
            Assert.Contains("https://pim.example.test:8443/tenant-a", boot, StringComparison.Ordinal);
            Assert.Contains("trailing-diagnostic-Q05", boot, StringComparison.Ordinal);
        }
        finally
        {
            Logger.LogDir = originalLoggerDir;
            BootstrapLog.LogDir = originalBootstrapDir;
            BootstrapLog.FilePath = originalBootstrapFilePath;
            BootstrapLog.OldFilePath = originalBootstrapOldFilePath;
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DiagnosticExport_RejectsRootOutputDirectoryBeforeCreatingZip()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(Path.GetTempPath(), "pim-diagnostic-root-output-tests", Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var root = Path.GetPathRoot(Path.GetTempPath());
        var existingRootZips = string.IsNullOrWhiteSpace(root)
            ? []
            : Directory.GetFiles(root, "pim-diagnostics-*.zip")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        DiagnosticExportResult? result = null;
        Exception? exportException = null;
        try
        {
            Assert.False(string.IsNullOrWhiteSpace(root));
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                """{"message":"root output probe"}""");

            var service = new DiagnosticExportService();
            try
            {
                result = await service.ExportAsync(root!, []);
            }
            catch (Exception ex)
            {
                exportException = ex;
            }

            Assert.Null(exportException);
            Assert.NotNull(result);
            Assert.False(result!.Success, "驱动器根目录必须被拒绝");
            Assert.Contains("本机", result.Error ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(root))
            {
                foreach (var path in Directory.GetFiles(root, "pim-diagnostics-*.zip"))
                {
                    if (existingRootZips.Contains(path))
                    {
                        continue;
                    }

                    try { File.Delete(path); } catch { }
                }
            }

            Logger.LogDir = originalLoggerDir;
            BootstrapLog.LogDir = originalBootstrapDir;
            BootstrapLog.FilePath = originalBootstrapFilePath;
            BootstrapLog.OldFilePath = originalBootstrapOldFilePath;
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DiagnosticExport_RejectsInvalidDumpEntriesAndKeepsBinaryDumpsExact()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(Path.GetTempPath(), "pim-diagnostic-dump-tests", Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var firstDump = Path.Combine(baseDir, "one", "memory.dmp");
        var secondDump = Path.Combine(baseDir, "two", "memory.dmp");
        var notes = Path.Combine(baseDir, "notes.txt");
        var fakeDump = Path.Combine(baseDir, "fake.dmp");
        var firstBytes = new byte[] { 0x4D, 0x44, 0x4D, 0x50, 0x00, 0x01, 0x02, 0xFF, 0x10, 0x20 };
        var secondBytes = new byte[] { 0x4D, 0x44, 0x4D, 0x50, 0xAA, 0xBB, 0xCC, 0xDD, 0x01, 0x02 };
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            Directory.CreateDirectory(Path.GetDirectoryName(firstDump)!);
            Directory.CreateDirectory(Path.GetDirectoryName(secondDump)!);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                """{"message":"dump probe"}""");
            await File.WriteAllTextAsync(notes, "Q05PLAINTEXTSECRET");
            await File.WriteAllTextAsync(fakeDump, "Q05FAKEDUMPSECRET");
            await File.WriteAllBytesAsync(firstDump, firstBytes);
            await File.WriteAllBytesAsync(secondDump, secondBytes);

            var service = new DiagnosticExportService();
            var result = await service.ExportAsync(
                Path.Combine(baseDir, "export"),
                [notes, fakeDump, firstDump, secondDump]);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var names = archive.Entries.Select(entry => entry.FullName).ToArray();
            Assert.Equal(2, names.Count(name => name.StartsWith("dumps/", StringComparison.Ordinal)));
            Assert.DoesNotContain("dumps/notes.txt", names);
            Assert.DoesNotContain("dumps/fake.dmp", names);
            Assert.Contains("dumps/memory.dmp", names);
            Assert.Contains("dumps/memory (2).dmp", names);
            Assert.Equal(firstBytes, ReadEntryBytes(archive, "dumps/memory.dmp"));
            Assert.Equal(secondBytes, ReadEntryBytes(archive, "dumps/memory (2).dmp"));

            var manifest = JsonSerializer.Deserialize<JsonElement>(ReadEntry(archive, "manifest.json"));
            var dumps = manifest.GetProperty("dumps")
                .EnumerateArray()
                .ToDictionary(
                    item => item.GetProperty("sourcePath").GetString() ?? string.Empty,
                    StringComparer.OrdinalIgnoreCase);
            Assert.Equal("rejected", dumps[notes].GetProperty("state").GetString());
            Assert.Equal("rejected", dumps[fakeDump].GetProperty("state").GetString());
            Assert.Equal("unchanged", dumps[firstDump].GetProperty("state").GetString());
            Assert.Equal("unchanged", dumps[secondDump].GetProperty("state").GetString());
            Assert.Equal(
                firstBytes.LongLength,
                dumps[firstDump].GetProperty("sizeBytes").GetInt64());
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(firstBytes)).ToLowerInvariant(),
                dumps[firstDump].GetProperty("sha256").GetString());
            Assert.Equal(
                secondBytes.LongLength,
                dumps[secondDump].GetProperty("sizeBytes").GetInt64());
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(secondBytes)).ToLowerInvariant(),
                dumps[secondDump].GetProperty("sha256").GetString());
        }
        finally
        {
            Logger.LogDir = originalLoggerDir;
            BootstrapLog.LogDir = originalBootstrapDir;
            BootstrapLog.FilePath = originalBootstrapFilePath;
            BootstrapLog.OldFilePath = originalBootstrapOldFilePath;
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DiagnosticExport_DoesNotMarkDumpUnchangedWhenWriterHoldsHandle()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(Path.GetTempPath(), "pim-diagnostic-dump-lock-tests", Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var dumpPath = Path.Combine(baseDir, "memory.dmp");
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                """{"message":"dump lock probe"}""");
            await File.WriteAllBytesAsync(
                dumpPath,
                [0x4D, 0x44, 0x4D, 0x50, 0x00, 0x01, 0x02, 0xFF]);

            using var writer = new FileStream(
                dumpPath,
                FileMode.Open,
                FileAccess.Write,
                FileShare.ReadWrite);
            var service = new DiagnosticExportService();
            var result = await service.ExportAsync(Path.Combine(baseDir, "export"), [dumpPath]);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var names = archive.Entries.Select(entry => entry.FullName).ToArray();
            Assert.DoesNotContain("dumps/memory.dmp", names);
            var manifest = JsonSerializer.Deserialize<JsonElement>(ReadEntry(archive, "manifest.json"));
            Assert.Equal("locked", manifest.GetProperty("dumps")[0].GetProperty("state").GetString());
            var warnings = manifest.GetProperty("warnings")
                .EnumerateArray()
                .Select(item => item.GetString() ?? string.Empty)
                .ToArray();
            Assert.Contains(
                warnings,
                text => text.Contains("锁定", StringComparison.Ordinal)
                        || text.Contains("locked", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Logger.LogDir = originalLoggerDir;
            BootstrapLog.LogDir = originalBootstrapDir;
            BootstrapLog.FilePath = originalBootstrapFilePath;
            BootstrapLog.OldFilePath = originalBootstrapOldFilePath;
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DiagnosticExport_RecordsDayLogDirectoryFailureAsReadFailedNotMissing()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(Path.GetTempPath(), "pim-diagnostic-log-state-tests", Guid.NewGuid().ToString("N"));
        var blockedLogPath = Path.Combine(baseDir, "blocked-logs");
        var bootstrapDir = Path.Combine(baseDir, "bootstrap");
        try
        {
            Directory.CreateDirectory(baseDir);
            await File.WriteAllTextAsync(blockedLogPath, "this path is a file, not a log directory");
            Logger.LogDir = blockedLogPath;
            BootstrapLog.LogDir = bootstrapDir;
            BootstrapLog.FilePath = Path.Combine(bootstrapDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(bootstrapDir, "bootstrap.log.old");
            Directory.CreateDirectory(bootstrapDir);
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");

            var service = new DiagnosticExportService();
            var result = await service.ExportAsync(Path.Combine(baseDir, "export"), []);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var names = archive.Entries.Select(entry => entry.FullName).ToArray();
            Assert.DoesNotContain("logs/day.jsonl", names);
            Assert.Contains("logs/bootstrap.log", names);

            var manifest = JsonSerializer.Deserialize<JsonElement>(ReadEntry(archive, "manifest.json"));
            Assert.Equal("read-failed", manifest.GetProperty("logs")[0].GetProperty("state").GetString());
            Assert.Equal("included", manifest.GetProperty("logs")[1].GetProperty("state").GetString());
            Assert.Equal("missing", manifest.GetProperty("logs")[2].GetProperty("state").GetString());
            var warnings = manifest.GetProperty("warnings")
                .EnumerateArray()
                .Select(item => item.GetString() ?? string.Empty)
                .ToArray();
            Assert.Contains(
                warnings,
                text => text.Contains("目录", StringComparison.Ordinal)
                        && text.Contains("read-failed", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Logger.LogDir = originalLoggerDir;
            BootstrapLog.LogDir = originalBootstrapDir;
            BootstrapLog.FilePath = originalBootstrapFilePath;
            BootstrapLog.OldFilePath = originalBootstrapOldFilePath;
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }
}
