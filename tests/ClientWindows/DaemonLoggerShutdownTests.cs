using System.IO;
using System.IO.Compression;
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
}
