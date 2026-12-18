using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pim.Client.App;
using Pim.Client.App.Services;
using Pim.Client.App.Tests;
using Pim.Client.Core.Services;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

internal static class DiagnosticExportTestSamples
{
    internal const string StandaloneJwt =
        "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJhbGljZSIsImlhdCI6MTcwMDAwMDAwMH0.B08GCRHUEJKP13";

    internal static byte[] CreateMinidump(int streamCount = 1)
    {
        if (streamCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(streamCount));
        }

        var bytes = new byte[32 + (streamCount * 12)];
        Encoding.ASCII.GetBytes("MDMP", 0, 4, bytes, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 0xA793);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)streamCount);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), 32);
        return bytes;
    }

    internal static byte[] CreatePageDump()
    {
        var bytes = new byte[0x2000];
        Encoding.ASCII.GetBytes("PAGE", 0, 4, bytes, 0);
        Encoding.ASCII.GetBytes("DUMP", 0, 4, bytes, 4);
        return bytes;
    }

    internal static string Sha256Hex(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static readonly string StandardJwt = string.Join(
        ".",
        new[]
        {
            "ey" + "JhbGciOiJIUzI1NiJ9",
            "ey" + "JzdWIiOiJxMDVTeW50aGV0aWMifQ",
            "c2lnbmF0dXJlX3ExMjM0NTY3ODkw",
        });

    internal static readonly string SyntheticThreeSegmentCredential = string.Join(
        ".",
        new[]
        {
            "ct" + "Muv" + "Q05SyntheticHeaderAAAA",
            "Q05SyntheticPayloadBBBBBBBBBBBBBBBB",
            "Q05SyntheticSignatureCCCCCCCCCCCC",
        });
}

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
        var dumpBytes = DiagnosticExportTestSamples.CreateMinidump();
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
            await File.WriteAllBytesAsync(dumpPath, dumpBytes);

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
            Assert.Contains("dumps/dump-001.dmp", names);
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
            Assert.Equal(dumpBytes, ReadEntryBytes(archive, "dumps/dump-001.dmp"));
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
                    "Authorization: Bearer Q05HEADERSECONDARY | machine=DESKTOP-Q05-AUTHBOUNDARY path=C:\\Users\\alice\\authboundary.dmp",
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
            Assert.DoesNotContain("Q05HEADERSECONDARY", boot, StringComparison.Ordinal);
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
            Assert.Contains("machine=DESKTOP-Q05-AUTHBOUNDARY", boot, StringComparison.Ordinal);
            Assert.Contains("path=C:\\Users\\alice\\dump.dmp", boot, StringComparison.Ordinal);
            Assert.Contains("path=C:\\Users\\alice\\authboundary.dmp", boot, StringComparison.Ordinal);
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
        var firstBytes = DiagnosticExportTestSamples.CreateMinidump()
            .Concat("first-dump"u8.ToArray())
            .ToArray();
        var secondBytes = DiagnosticExportTestSamples.CreateMinidump()
            .Concat("second-dump"u8.ToArray())
            .ToArray();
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
            Assert.Contains("dumps/dump-001.dmp", names);
            Assert.Contains("dumps/dump-002.dmp", names);
            Assert.Equal(firstBytes, ReadEntryBytes(archive, "dumps/dump-001.dmp"));
            Assert.Equal(secondBytes, ReadEntryBytes(archive, "dumps/dump-002.dmp"));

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
                DiagnosticExportTestSamples.CreateMinidump());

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
            Assert.DoesNotContain("dumps/dump-001.dmp", names);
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

public sealed class DiagnosticExportReviewRegressionTests
{
    private static string ReadEntry(ZipArchive archive, string name)
    {
        using var reader = new StreamReader(archive.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    private static byte[] ReadEntryBytes(ZipArchive archive, string name)
    {
        using var stream = archive.GetEntry(name)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    [Fact]
    public async Task DiagnosticExport_RedactsSameLineHeaderFieldsWithoutLosingTrailingDiagnostics()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-same-line-header-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        const string authSecret = "Q05AUTHCRED";
        const string cookieSecret = "Q05COOKIE1";
        const string cookieTheme = "Q05COOKIE2";
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                """{"message":"same-line header probe"}""" + "\n");
            await File.WriteAllTextAsync(
                BootstrapLog.FilePath,
                $"Authorization: Bearer {authSecret};Cookie: sid={cookieSecret}; theme={cookieTheme} "
                + @"machine=DESKTOP-Q05 path=C:\Users\alice\dump.dmp app=notepad.exe "
                + "exception=Q05EXCEPTIONTEXT trailing-diagnostic-Q05");

            DiagnosticExportResult? result = null;
            Exception? exportError = null;
            try
            {
                result = await new DiagnosticExportService(loggerDir, loggerDir)
                    .ExportAsync(Path.Combine(baseDir, "export"), []);
            }
            catch (Exception ex)
            {
                exportError = ex;
            }

            Assert.Null(exportError);
            Assert.NotNull(result);
            Assert.True(result!.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var bootstrap = ReadEntry(archive, "logs/bootstrap.log");
            Assert.DoesNotContain(authSecret, bootstrap, StringComparison.Ordinal);
            Assert.DoesNotContain(cookieSecret, bootstrap, StringComparison.Ordinal);
            Assert.DoesNotContain(cookieTheme, bootstrap, StringComparison.Ordinal);
            Assert.Contains("machine=DESKTOP-Q05", bootstrap, StringComparison.Ordinal);
            Assert.Contains(@"path=C:\Users\alice\dump.dmp", bootstrap, StringComparison.Ordinal);
            Assert.Contains("app=notepad.exe", bootstrap, StringComparison.Ordinal);
            Assert.Contains("exception=Q05EXCEPTIONTEXT", bootstrap, StringComparison.Ordinal);
            Assert.Contains("trailing-diagnostic-Q05", bootstrap, StringComparison.Ordinal);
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
    public async Task DiagnosticExport_RedactsStandaloneJwtJsonPropertyNamesAndValues()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-jwt-property-name-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var jwt = DiagnosticExportTestSamples.StandaloneJwt;
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                "{\"@mt\":\"nested jwt property probe\",\"username\":\"alice\","
                + "\"machine\":\"DESKTOP-Q05\","
                + "\"path\":\"C:\\\\Users\\\\alice\\\\dump.dmp\","
                + "\"app\":\"notepad.exe\","
                + "\"outer\":{\"" + jwt + "\":\"" + jwt + "\",\"keep\":42,"
                + "\"items\":[{\"" + jwt + "\":\"" + jwt + "\",\"name\":\"keep-array-name\"}]},"
                + "\"value\":\"" + jwt + "\"}\n");
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");

            var result = await new DiagnosticExportService(loggerDir, loggerDir)
                .ExportAsync(Path.Combine(baseDir, "export"), []);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var day = ReadEntry(archive, "logs/day.jsonl");
            Assert.DoesNotContain(jwt, day, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(day);
            var root = json.RootElement;
            Assert.Equal("alice", root.GetProperty("username").GetString());
            Assert.Equal("DESKTOP-Q05", root.GetProperty("machine").GetString());
            Assert.Equal(@"C:\Users\alice\dump.dmp", root.GetProperty("path").GetString());
            Assert.Equal("notepad.exe", root.GetProperty("app").GetString());
            Assert.Equal(42, root.GetProperty("outer").GetProperty("keep").GetInt32());
            Assert.Equal(
                "keep-array-name",
                root.GetProperty("outer").GetProperty("items")[0].GetProperty("name").GetString());
            Assert.Equal(
                "[REDACTED]",
                root.GetProperty("value").GetString());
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
    public async Task DiagnosticExport_RedactsStandardAndSyntheticCredentialJsonPropertyNamesAndValues()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-standard-and-synthetic-credential-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var standardJwt = DiagnosticExportTestSamples.StandardJwt;
        var syntheticCredential = DiagnosticExportTestSamples.SyntheticThreeSegmentCredential;
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                "{"
                + "\"@mt\":\"standard and synthetic credential probe\","
                + "\"username\":\"alice\","
                + "\"machine\":\"DESKTOP-Q05\","
                + "\"path\":\"C:\\\\Users\\\\alice\\\\dump.dmp\","
                + "\"app\":\"notepad.exe\","
                + "\"version\":\"1.2.3.4\","
                + "\"fileName\":\"report.2026.12.13.txt\","
                + "\"uuid\":\"123e4567-e89b-12d3-a456-426614174000\","
                + "\"outer\":{"
                + "\"" + standardJwt + "\":\"" + standardJwt + "\","
                + "\"" + syntheticCredential + "\":\"" + syntheticCredential + "\","
                + "\"keep\":42,"
                + "\"items\":["
                + "{\"" + standardJwt + "\":\"" + standardJwt + "\",\"name\":\"keep-standard-array-name\"},"
                + "{\"" + syntheticCredential + "\":\"" + syntheticCredential + "\",\"name\":\"keep-synthetic-array-name\"}"
                + "]"
                + "},"
                + "\"standardValue\":\"" + standardJwt + "\","
                + "\"syntheticValue\":\"" + syntheticCredential + "\""
                + "}\n");
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");

            var result = await new DiagnosticExportService(loggerDir, loggerDir)
                .ExportAsync(Path.Combine(baseDir, "export"), []);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var day = ReadEntry(archive, "logs/day.jsonl");
            Assert.DoesNotContain(standardJwt, day, StringComparison.Ordinal);
            Assert.DoesNotContain(syntheticCredential, day, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(day);
            var root = json.RootElement;
            Assert.Equal(
                "standard and synthetic credential probe",
                root.GetProperty("@mt").GetString());
            Assert.Equal("alice", root.GetProperty("username").GetString());
            Assert.Equal("DESKTOP-Q05", root.GetProperty("machine").GetString());
            Assert.Equal(@"C:\Users\alice\dump.dmp", root.GetProperty("path").GetString());
            Assert.Equal("notepad.exe", root.GetProperty("app").GetString());
            Assert.Equal("1.2.3.4", root.GetProperty("version").GetString());
            Assert.Equal("report.2026.12.13.txt", root.GetProperty("fileName").GetString());
            Assert.Equal(
                "123e4567-e89b-12d3-a456-426614174000",
                root.GetProperty("uuid").GetString());
            var outer = root.GetProperty("outer");
            var outerNames = outer.EnumerateObject().Select(property => property.Name).ToArray();
            Assert.Equal(outerNames.Length, outerNames.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(
                2,
                outerNames.Count(name => name.StartsWith("[REDACTED]", StringComparison.Ordinal)));
            Assert.Equal(42, outer.GetProperty("keep").GetInt32());
            var items = outer.GetProperty("items");
            Assert.Equal(
                "keep-standard-array-name",
                items[0].GetProperty("name").GetString());
            Assert.Equal(
                "keep-synthetic-array-name",
                items[1].GetProperty("name").GetString());
            Assert.Equal("[REDACTED]", root.GetProperty("standardValue").GetString());
            Assert.Equal("[REDACTED]", root.GetProperty("syntheticValue").GetString());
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
    public async Task DiagnosticExport_PreservesOrdinaryRedactedNamesWhenDynamicCredentialKeysPrecedeThem()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-redacted-name-collision-dynamic-first-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var standardJwt = DiagnosticExportTestSamples.StandardJwt;
        var syntheticCredential = DiagnosticExportTestSamples.SyntheticThreeSegmentCredential;
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                "{"
                + "\"@mt\":\"redacted name collision probe dynamic first\","
                + "\"username\":\"alice\","
                + "\"machine\":\"DESKTOP-Q05\","
                + "\"path\":\"C:\\\\Users\\\\alice\\\\dump.dmp\","
                + "\"app\":\"notepad.exe\","
                + "\"outer\":{"
                + "\"" + standardJwt + "\":\"" + standardJwt + "\","
                + "\"" + syntheticCredential + "\":\"" + syntheticCredential + "\","
                + "\"[REDACTED]\":\"original-marker-one\","
                + "\"[REDACTED]-2\":17,"
                + "\"keep\":42,"
                + "\"items\":["
                + "{\"" + standardJwt + "\":\"" + standardJwt + "\","
                + "\"[REDACTED]\":\"array-marker\",\"name\":\"keep-standard-array-name\"}"
                + "]"
                + "},"
                + "\"standardValue\":\"" + standardJwt + "\","
                + "\"syntheticValue\":\"" + syntheticCredential + "\""
                + "}\n");
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");

            var result = await new DiagnosticExportService(loggerDir, loggerDir)
                .ExportAsync(Path.Combine(baseDir, "export"), []);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var day = ReadEntry(archive, "logs/day.jsonl");
            Assert.DoesNotContain(standardJwt, day, StringComparison.Ordinal);
            Assert.DoesNotContain(syntheticCredential, day, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(day);
            var root = json.RootElement;
            Assert.Equal("alice", root.GetProperty("username").GetString());
            Assert.Equal("DESKTOP-Q05", root.GetProperty("machine").GetString());
            Assert.Equal(@"C:\Users\alice\dump.dmp", root.GetProperty("path").GetString());
            Assert.Equal("notepad.exe", root.GetProperty("app").GetString());
            Assert.Equal("[REDACTED]", root.GetProperty("standardValue").GetString());
            Assert.Equal("[REDACTED]", root.GetProperty("syntheticValue").GetString());

            var outer = root.GetProperty("outer");
            var outerProperties = outer.EnumerateObject().ToArray();
            var outerNames = outerProperties.Select(property => property.Name).ToArray();
            Assert.Equal(outerNames.Length, outerNames.Distinct(StringComparer.Ordinal).Count());

            var marker = Assert.Single(outerProperties, property => property.Name == "[REDACTED]");
            Assert.Equal(JsonValueKind.String, marker.Value.ValueKind);
            Assert.Equal("original-marker-one", marker.Value.GetString());
            var markerTwo = Assert.Single(outerProperties, property => property.Name == "[REDACTED]-2");
            Assert.Equal(JsonValueKind.Number, markerTwo.Value.ValueKind);
            Assert.Equal(17, markerTwo.Value.GetInt32());
            Assert.Equal(42, outer.GetProperty("keep").GetInt32());

            var generatedNames = outerProperties
                .Where(property => property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString() == "[REDACTED]")
                .Select(property => property.Name)
                .ToArray();
            Assert.Equal(2, generatedNames.Length);
            Assert.Equal(generatedNames.Length, generatedNames.Distinct(StringComparer.Ordinal).Count());
            Assert.DoesNotContain("[REDACTED]", generatedNames);
            Assert.DoesNotContain("[REDACTED]-2", generatedNames);
            Assert.All(
                generatedNames,
                name => Assert.True(
                    name.StartsWith("[REDACTED]", StringComparison.Ordinal),
                    $"unexpected generated name: {name}"));

            var item = outer.GetProperty("items")[0];
            var itemProperties = item.EnumerateObject().ToArray();
            var itemNames = itemProperties.Select(property => property.Name).ToArray();
            Assert.Equal(itemNames.Length, itemNames.Distinct(StringComparer.Ordinal).Count());
            var itemMarker = Assert.Single(itemProperties, property => property.Name == "[REDACTED]");
            Assert.Equal("array-marker", itemMarker.Value.GetString());
            var itemGeneratedNames = itemProperties
                .Where(property => property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString() == "[REDACTED]")
                .Select(property => property.Name)
                .ToArray();
            Assert.Single(itemGeneratedNames);
            Assert.NotEqual("[REDACTED]", itemGeneratedNames[0]);
            Assert.Equal(
                "keep-standard-array-name",
                item.GetProperty("name").GetString());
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
    public async Task DiagnosticExport_PreservesOrdinaryRedactedNamesWhenTheyPrecedeDynamicCredentialKeys()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-redacted-name-collision-ordinary-first-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var standardJwt = DiagnosticExportTestSamples.StandardJwt;
        var syntheticCredential = DiagnosticExportTestSamples.SyntheticThreeSegmentCredential;
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                "{"
                + "\"@mt\":\"redacted name collision probe ordinary first\","
                + "\"username\":\"alice\","
                + "\"machine\":\"DESKTOP-Q05\","
                + "\"path\":\"C:\\\\Users\\\\alice\\\\dump.dmp\","
                + "\"app\":\"notepad.exe\","
                + "\"outer\":{"
                + "\"[REDACTED]\":\"original-marker-one\","
                + "\"[REDACTED]-2\":17,"
                + "\"" + standardJwt + "\":\"" + standardJwt + "\","
                + "\"" + syntheticCredential + "\":\"" + syntheticCredential + "\","
                + "\"[REDACTED]-3\":\"original-marker-three\","
                + "\"keep\":42,"
                + "\"items\":["
                + "{\"[REDACTED]\":\"array-marker\","
                + "\"" + syntheticCredential + "\":\"" + syntheticCredential + "\","
                + "\"name\":\"keep-synthetic-array-name\"}"
                + "]"
                + "},"
                + "\"standardValue\":\"" + standardJwt + "\","
                + "\"syntheticValue\":\"" + syntheticCredential + "\""
                + "}\n");
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");

            var result = await new DiagnosticExportService(loggerDir, loggerDir)
                .ExportAsync(Path.Combine(baseDir, "export"), []);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var day = ReadEntry(archive, "logs/day.jsonl");
            Assert.DoesNotContain(standardJwt, day, StringComparison.Ordinal);
            Assert.DoesNotContain(syntheticCredential, day, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(day);
            var root = json.RootElement;
            Assert.Equal("alice", root.GetProperty("username").GetString());
            Assert.Equal("DESKTOP-Q05", root.GetProperty("machine").GetString());
            Assert.Equal(@"C:\Users\alice\dump.dmp", root.GetProperty("path").GetString());
            Assert.Equal("notepad.exe", root.GetProperty("app").GetString());
            Assert.Equal("[REDACTED]", root.GetProperty("standardValue").GetString());
            Assert.Equal("[REDACTED]", root.GetProperty("syntheticValue").GetString());

            var outer = root.GetProperty("outer");
            var outerProperties = outer.EnumerateObject().ToArray();
            var outerNames = outerProperties.Select(property => property.Name).ToArray();
            Assert.Equal(outerNames.Length, outerNames.Distinct(StringComparer.Ordinal).Count());

            var marker = Assert.Single(outerProperties, property => property.Name == "[REDACTED]");
            Assert.Equal(JsonValueKind.String, marker.Value.ValueKind);
            Assert.Equal("original-marker-one", marker.Value.GetString());
            var markerTwo = Assert.Single(outerProperties, property => property.Name == "[REDACTED]-2");
            Assert.Equal(JsonValueKind.Number, markerTwo.Value.ValueKind);
            Assert.Equal(17, markerTwo.Value.GetInt32());
            var markerThree = Assert.Single(outerProperties, property => property.Name == "[REDACTED]-3");
            Assert.Equal(JsonValueKind.String, markerThree.Value.ValueKind);
            Assert.Equal("original-marker-three", markerThree.Value.GetString());
            Assert.Equal(42, outer.GetProperty("keep").GetInt32());

            var generatedNames = outerProperties
                .Where(property => property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString() == "[REDACTED]")
                .Select(property => property.Name)
                .ToArray();
            Assert.Equal(2, generatedNames.Length);
            Assert.Equal(generatedNames.Length, generatedNames.Distinct(StringComparer.Ordinal).Count());
            Assert.DoesNotContain("[REDACTED]", generatedNames);
            Assert.DoesNotContain("[REDACTED]-2", generatedNames);
            Assert.DoesNotContain("[REDACTED]-3", generatedNames);
            Assert.All(
                generatedNames,
                name => Assert.True(
                    name.StartsWith("[REDACTED]", StringComparison.Ordinal),
                    $"unexpected generated name: {name}"));

            var item = outer.GetProperty("items")[0];
            var itemProperties = item.EnumerateObject().ToArray();
            var itemNames = itemProperties.Select(property => property.Name).ToArray();
            Assert.Equal(itemNames.Length, itemNames.Distinct(StringComparer.Ordinal).Count());
            var itemMarker = Assert.Single(itemProperties, property => property.Name == "[REDACTED]");
            Assert.Equal("array-marker", itemMarker.Value.GetString());
            var itemGeneratedNames = itemProperties
                .Where(property => property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString() == "[REDACTED]")
                .Select(property => property.Name)
                .ToArray();
            Assert.Single(itemGeneratedNames);
            Assert.NotEqual("[REDACTED]", itemGeneratedNames[0]);
            Assert.Equal(
                "keep-synthetic-array-name",
                item.GetProperty("name").GetString());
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
    public void DiagnosticPathPolicy_RejectsNetworkUriRootAndOccupiedPaths()
    {
        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            "pim-path-policy-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var allowed = DiagnosticPathPolicy.Classify(tempRoot);
            Assert.True(allowed.IsAllowed, allowed.Error);

            var unc = DiagnosticPathPolicy.Classify(@"\\server\share\PIM\diagnostics");
            Assert.False(unc.IsAllowed);
            Assert.Contains("本机", unc.Error ?? string.Empty, StringComparison.Ordinal);

            var uri = DiagnosticPathPolicy.Classify("https://example.test/PIM/diagnostics");
            Assert.False(uri.IsAllowed);
            Assert.Contains("URI", uri.Error ?? string.Empty, StringComparison.Ordinal);

            var root = Path.GetPathRoot(Path.GetTempPath());
            Assert.False(string.IsNullOrWhiteSpace(root));
            var rootCheck = DiagnosticPathPolicy.Classify(root);
            Assert.False(rootCheck.IsAllowed);
            Assert.Contains("根目录", rootCheck.Error ?? string.Empty, StringComparison.Ordinal);

            var occupied = Path.Combine(tempRoot, "occupied");
            File.WriteAllText(occupied, "not a directory");
            var fileCheck = DiagnosticPathPolicy.Classify(occupied);
            Assert.False(fileCheck.IsAllowed);
            Assert.Contains("文件", fileCheck.Error ?? string.Empty, StringComparison.Ordinal);

            if (OperatingSystem.IsWindows())
            {
                var mapped = DiagnosticPathPolicy.Classify(
                    @"Z:\PIM\diagnostics",
                    _ => DriveType.Network);
                Assert.False(mapped.IsAllowed);
                Assert.Contains("网络", mapped.Error ?? string.Empty, StringComparison.Ordinal);
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DiagnosticPathPolicy_RejectsRedirectedDocumentsReparseToNetwork()
    {
        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            "pim-redirected-documents-tests",
            Guid.NewGuid().ToString("N"));
        var documents = Path.Combine(tempRoot, "Documents");
        var diagnostics = Path.Combine(documents, "PIM", "diagnostics");
        Directory.CreateDirectory(Path.Combine(documents, "PIM"));
        try
        {
            var check = DiagnosticPathPolicy.Classify(
                diagnostics,
                _ => DriveType.Fixed,
                path => string.Equals(path, documents, StringComparison.OrdinalIgnoreCase)
                    ? @"\\server\share\Documents"
                    : null);

            Assert.False(check.IsAllowed);
            Assert.Contains(
                "网络",
                check.Error ?? string.Empty,
                StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DiagnosticPathPolicy_RejectsUnknownDrivesAndUnresolvedReparseTargets()
    {
        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            "pim-unprovable-output-policy-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var unknown = DiagnosticPathPolicy.Classify(
                tempRoot,
                _ => DriveType.Unknown);
            Assert.False(unknown.IsAllowed);
            Assert.Contains("本机", unknown.Error ?? string.Empty, StringComparison.Ordinal);

            var unresolved = DiagnosticPathPolicy.Classify(
                tempRoot,
                _ => DriveType.Fixed,
                _ => string.Empty);
            Assert.False(unresolved.IsAllowed);
            Assert.Contains("重解析", unresolved.Error ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DiagnosticExport_RejectsUnprovableOutputBeforeCreatingZipOrDumpFiles()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-unprovable-output-export-tests",
            Guid.NewGuid().ToString("N"));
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
                """{"message":"unprovable output probe"}""" + "\n");
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");
            await File.WriteAllBytesAsync(dumpPath, DiagnosticExportTestSamples.CreateMinidump());

            var unknownOutput = Path.Combine(baseDir, "unknown-drive-output");
            var unknownResult = await new DiagnosticExportService(
                    loggerDir,
                    loggerDir,
                    environment: new UnknownDriveOutputEnvironment())
                .ExportAsync(unknownOutput, [dumpPath]);
            Assert.False(unknownResult.Success);
            Assert.Contains(
                "本机",
                unknownResult.Error ?? string.Empty,
                StringComparison.Ordinal);
            Assert.False(Directory.Exists(unknownOutput));
            Assert.Empty(Directory.GetFiles(baseDir, "*.zip", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(baseDir, ".pim-dump-*.tmp", SearchOption.AllDirectories));

            var unresolvedOutput = Path.Combine(baseDir, "unresolved-reparse-output");
            var unresolvedResult = await new DiagnosticExportService(
                    loggerDir,
                    loggerDir,
                    environment: new UnresolvedReparseOutputEnvironment())
                .ExportAsync(unresolvedOutput, [dumpPath]);
            Assert.False(unresolvedResult.Success);
            Assert.Contains(
                "重解析",
                unresolvedResult.Error ?? string.Empty,
                StringComparison.Ordinal);
            Assert.False(Directory.Exists(unresolvedOutput));
            Assert.Empty(Directory.GetFiles(baseDir, "*.zip", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(baseDir, ".pim-dump-*.tmp", SearchOption.AllDirectories));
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
    public async Task DiagnosticExport_DefaultOutputRejectsNetworkCandidateAndUsesLocalFallback()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-default-output-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                """{"message":"default output probe"}""");

            var networkService = new DiagnosticExportService(
                loggerDir,
                loggerDir,
                environment: new FixedDefaultOutputEnvironment(
                    @"\\server\share\redirected\PIM\diagnostics"));
            var networkResult = await networkService.ExportAsync(string.Empty, []);
            Assert.False(networkResult.Success);
            Assert.Contains(
                "本机",
                networkResult.Error ?? string.Empty,
                StringComparison.Ordinal);

            var localDefault = Path.Combine(baseDir, "local-default", "PIM", "diagnostics");
            var localService = new DiagnosticExportService(
                loggerDir,
                loggerDir,
                environment: new FixedDefaultOutputEnvironment(localDefault));
            var localResult = await localService.ExportAsync(string.Empty, []);
            Assert.True(localResult.Success, localResult.Error);
            Assert.StartsWith(localDefault, localResult.ZipPath, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(localResult.ZipPath));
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
    public async Task DiagnosticExport_RecordsMissingLockedAndReadFailedDayLogStates()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-log-state-matrix-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            var dayPath = Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl");
            await File.WriteAllTextAsync(dayPath, """{"message":"day state probe"}""");
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");

            var readFailed = new DiagnosticExportService(
                loggerDir,
                loggerDir,
                environment: new ThrowingLogReadEnvironment(dayPath));
            var readFailedResult = await readFailed.ExportAsync(
                Path.Combine(baseDir, "export-read-failed"),
                []);
            Assert.True(readFailedResult.Success, readFailedResult.Error);
            AssertLogState(readFailedResult, 0, "read-failed", "logs/day.jsonl", "read-failed");

            var locked = new DiagnosticExportService(
                loggerDir,
                loggerDir,
                environment: new HResultLogOpenEnvironment(
                    dayPath,
                    unchecked((int)0x80070020u)));
            var lockedResult = await locked.ExportAsync(
                Path.Combine(baseDir, "export-locked"),
                []);
            Assert.True(lockedResult.Success, lockedResult.Error);
            AssertLogState(lockedResult, 0, "locked", "logs/day.jsonl", "locked");

            var blockedLogPath = Path.Combine(baseDir, "blocked-logs");
            await File.WriteAllTextAsync(blockedLogPath, "not a directory");
            Logger.LogDir = blockedLogPath;
            var blockedResult = await new DiagnosticExportService().ExportAsync(
                Path.Combine(baseDir, "export-blocked"),
                []);
            Assert.True(blockedResult.Success, blockedResult.Error);
            AssertLogState(blockedResult, 0, "read-failed", "logs/day.jsonl", "read-failed");
            using (var archive = ZipFile.OpenRead(blockedResult.ZipPath))
            {
                var manifest = JsonSerializer.Deserialize<JsonElement>(
                    ReadEntry(archive, "manifest.json"));
                var warnings = manifest.GetProperty("warnings")
                    .EnumerateArray()
                    .Select(item => item.GetString() ?? string.Empty)
                    .ToArray();
                Assert.Contains(
                    warnings,
                    text => text.Contains("目录", StringComparison.Ordinal)
                            && text.Contains("read-failed", StringComparison.OrdinalIgnoreCase));
            }

            var emptyLogs = Path.Combine(baseDir, "empty-logs");
            Directory.CreateDirectory(emptyLogs);
            Logger.LogDir = emptyLogs;
            BootstrapLog.LogDir = emptyLogs;
            BootstrapLog.FilePath = Path.Combine(emptyLogs, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(emptyLogs, "bootstrap.log.old");
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");
            var missingResult = await new DiagnosticExportService().ExportAsync(
                Path.Combine(baseDir, "export-missing"),
                []);
            Assert.True(missingResult.Success, missingResult.Error);
            AssertLogState(missingResult, 0, "missing", "logs/day.jsonl", "不存在");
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
    public async Task DiagnosticExport_RecordsBootstrapReadAndLockStatesWithoutLosingDayLog()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-bootstrap-state-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                """{"message":"bootstrap state probe"}""");
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");

            var readFailed = new DiagnosticExportService(
                loggerDir,
                loggerDir,
                environment: new ThrowingLogReadEnvironment(BootstrapLog.FilePath));
            var readFailedResult = await readFailed.ExportAsync(
                Path.Combine(baseDir, "export-bootstrap-read-failed"),
                []);
            Assert.True(readFailedResult.Success, readFailedResult.Error);
            using (var archive = ZipFile.OpenRead(readFailedResult.ZipPath))
            {
                Assert.NotNull(archive.GetEntry("logs/day.jsonl"));
                Assert.Null(archive.GetEntry("logs/bootstrap.log"));
                var manifest = JsonSerializer.Deserialize<JsonElement>(
                    ReadEntry(archive, "manifest.json"));
                Assert.Equal(
                    "included",
                    manifest.GetProperty("logs")[0].GetProperty("state").GetString());
                Assert.Equal(
                    "read-failed",
                    manifest.GetProperty("logs")[1].GetProperty("state").GetString());
                AssertBootstrapWarning(manifest, "read-failed");
            }

            var locked = new DiagnosticExportService(
                loggerDir,
                loggerDir,
                environment: new HResultLogOpenEnvironment(
                    BootstrapLog.FilePath,
                    unchecked((int)0x80070020u)));
            var lockedResult = await locked.ExportAsync(
                Path.Combine(baseDir, "export-bootstrap-locked"),
                []);
            Assert.True(lockedResult.Success, lockedResult.Error);
            using (var archive = ZipFile.OpenRead(lockedResult.ZipPath))
            {
                Assert.NotNull(archive.GetEntry("logs/day.jsonl"));
                Assert.Null(archive.GetEntry("logs/bootstrap.log"));
                var manifest = JsonSerializer.Deserialize<JsonElement>(
                    ReadEntry(archive, "manifest.json"));
                Assert.Equal(
                    "locked",
                    manifest.GetProperty("logs")[1].GetProperty("state").GetString());
                AssertBootstrapWarning(manifest, "locked");
            }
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
    public async Task DiagnosticExport_MapsSharingAndLockViolationHResultsToLocked()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-hresult-lock-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var dayPath = Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl");
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(dayPath, """{"message":"hresult lock probe"}""" + "\n");
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");

            foreach (var hresult in new[] { 32, 33 })
            {
                var service = new DiagnosticExportService(
                    loggerDir,
                    loggerDir,
                    environment: new HResultLogOpenEnvironment(
                        dayPath,
                        unchecked((int)(0x80070000u | (uint)hresult))));
                var result = await service.ExportAsync(
                    Path.Combine(baseDir, "export-day-" + hresult),
                    []);
                Assert.True(result.Success, result.Error);
                AssertLogState(result, 0, "locked", "logs/day.jsonl", "locked");
            }

            var bootstrapService = new DiagnosticExportService(
                loggerDir,
                loggerDir,
                environment: new HResultLogOpenEnvironment(
                    BootstrapLog.FilePath,
                    unchecked((int)0x80070021u)));
            var bootstrapResult = await bootstrapService.ExportAsync(
                Path.Combine(baseDir, "export-bootstrap-lock"),
                []);
            Assert.True(bootstrapResult.Success, bootstrapResult.Error);
            AssertLogState(
                bootstrapResult,
                1,
                "locked",
                "logs/bootstrap.log",
                "locked");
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
    public async Task DiagnosticExport_MapsOrdinaryOpenIoFailuresToReadFailedForDayAndBootstrap()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-hresult-read-failed-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var dayPath = Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl");
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(dayPath, """{"message":"ordinary io probe"}""" + "\n");
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");

            var dayService = new DiagnosticExportService(
                loggerDir,
                loggerDir,
                environment: new HResultLogOpenEnvironment(
                    dayPath,
                    unchecked((int)0x8007001Fu)));
            var dayResult = await dayService.ExportAsync(
                Path.Combine(baseDir, "export-day"),
                []);
            Assert.True(dayResult.Success, dayResult.Error);
            AssertLogState(dayResult, 0, "read-failed", "logs/day.jsonl", "read-failed");

            var bootstrapService = new DiagnosticExportService(
                loggerDir,
                loggerDir,
                environment: new HResultLogOpenEnvironment(
                    BootstrapLog.FilePath,
                    unchecked((int)0x8007001Fu)));
            var bootstrapResult = await bootstrapService.ExportAsync(
                Path.Combine(baseDir, "export-bootstrap"),
                []);
            Assert.True(bootstrapResult.Success, bootstrapResult.Error);
            AssertLogState(
                bootstrapResult,
                1,
                "read-failed",
                "logs/bootstrap.log",
                "read-failed");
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
    public async Task DiagnosticExport_MapsUnauthorizedOpenFailuresToReadFailedForDayAndBootstrap()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-unauthorized-open-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var dayPath = Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl");
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(dayPath, """{"message":"unauthorized probe"}""" + "\n");
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");

            var dayService = new DiagnosticExportService(
                loggerDir,
                loggerDir,
                environment: new UnauthorizedLogOpenEnvironment(dayPath));
            var dayResult = await dayService.ExportAsync(
                Path.Combine(baseDir, "export-day"),
                []);
            Assert.True(dayResult.Success, dayResult.Error);
            AssertLogState(dayResult, 0, "read-failed", "logs/day.jsonl", "read-failed");

            var bootstrapService = new DiagnosticExportService(
                loggerDir,
                loggerDir,
                environment: new UnauthorizedLogOpenEnvironment(BootstrapLog.FilePath));
            var bootstrapResult = await bootstrapService.ExportAsync(
                Path.Combine(baseDir, "export-bootstrap"),
                []);
            Assert.True(bootstrapResult.Success, bootstrapResult.Error);
            AssertLogState(
                bootstrapResult,
                1,
                "read-failed",
                "logs/bootstrap.log",
                "read-failed");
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
    public async Task DiagnosticExport_DoesNotMarkDumpUnchangedWhenSnapshotChangesDuringCopy()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-dump-change-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var dumpPath = Path.Combine(baseDir, "memory.dmp");
        var dumpBytes = DiagnosticExportTestSamples.CreateMinidump();
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                """{"message":"dump change probe"}""");
            await File.WriteAllBytesAsync(dumpPath, dumpBytes);

            var service = new DiagnosticExportService(
                loggerDir,
                loggerDir,
                environment: new ChangingDumpSnapshotEnvironment(dumpBytes));
            var result = await service.ExportAsync(
                Path.Combine(baseDir, "export"),
                [dumpPath]);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var names = archive.Entries.Select(entry => entry.FullName).ToArray();
            Assert.DoesNotContain("dumps/dump-001.dmp", names);
            var manifest = JsonSerializer.Deserialize<JsonElement>(
                ReadEntry(archive, "manifest.json"));
            Assert.Equal("changed", manifest.GetProperty("dumps")[0].GetProperty("state").GetString());
            var warnings = manifest.GetProperty("warnings")
                .EnumerateArray()
                .Select(item => item.GetString() ?? string.Empty)
                .ToArray();
            Assert.Contains(
                warnings,
                text => text.Contains("changed", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("变化", StringComparison.Ordinal));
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
    public async Task DiagnosticExport_DoesNotPublishPartialDumpWhenSourceReadFails()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-dump-copy-failure-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var dumpPath = Path.Combine(baseDir, "partial.dmp");
        var dumpBytes = DiagnosticExportTestSamples.CreateMinidump()
            .Concat("partial-dump"u8.ToArray())
            .ToArray();
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                """{"message":"dump copy failure probe"}""");
            await File.WriteAllBytesAsync(dumpPath, dumpBytes);

            var service = new DiagnosticExportService(
                loggerDir,
                loggerDir,
                environment: new FailingDumpCopyEnvironment(dumpBytes));
            var result = await service.ExportAsync(
                Path.Combine(baseDir, "export"),
                [dumpPath]);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            Assert.DoesNotContain(
                "dumps/dump-001.dmp",
                archive.Entries.Select(entry => entry.FullName));
            var manifest = JsonSerializer.Deserialize<JsonElement>(
                ReadEntry(archive, "manifest.json"));
            var dump = manifest.GetProperty("dumps")[0];
            Assert.Equal("read-failed", dump.GetProperty("state").GetString());
            Assert.Contains(
                "simulated dump copy failure",
                dump.GetProperty("error").GetString() ?? string.Empty,
                StringComparison.Ordinal);
            var warnings = manifest.GetProperty("warnings")
                .EnumerateArray()
                .Select(item => item.GetString() ?? string.Empty)
                .ToArray();
            Assert.Contains(
                warnings,
                text => text.Contains("read-failed", StringComparison.OrdinalIgnoreCase)
                        && text.Contains("partial.dmp", StringComparison.Ordinal));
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
    public async Task DiagnosticExport_RejectsTruncatedDumpHeadersButAcceptsCompleteHeaders()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-dump-header-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var validMdmp = Path.Combine(baseDir, "valid-mdmp.dmp");
        var validPage = Path.Combine(baseDir, "valid-page.dmp");
        var truncatedMdmp = Path.Combine(baseDir, "truncated-mdmp.dmp");
        var truncatedPage = Path.Combine(baseDir, "truncated-page.mdmp");
        var validMdmpBytes = DiagnosticExportTestSamples.CreateMinidump();
        var validPageBytes = DiagnosticExportTestSamples.CreatePageDump();
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                """{"message":"dump header probe"}""" + "\n");
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");
            await File.WriteAllBytesAsync(validMdmp, validMdmpBytes);
            await File.WriteAllBytesAsync(validPage, validPageBytes);
            await File.WriteAllBytesAsync(truncatedMdmp, "MDMPxxxx"u8.ToArray());
            await File.WriteAllBytesAsync(truncatedPage, "PAGExxxx"u8.ToArray());

            var result = await new DiagnosticExportService(loggerDir, loggerDir)
                .ExportAsync(
                    Path.Combine(baseDir, "export"),
                    [truncatedMdmp, truncatedPage, validMdmp, validPage]);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var manifest = JsonSerializer.Deserialize<JsonElement>(
                ReadEntry(archive, "manifest.json"));
            var dumps = manifest.GetProperty("dumps")
                .EnumerateArray()
                .ToDictionary(
                    item => item.GetProperty("sourcePath").GetString() ?? string.Empty,
                    StringComparer.OrdinalIgnoreCase);
            Assert.Equal("rejected", dumps[truncatedMdmp].GetProperty("state").GetString());
            Assert.Equal("rejected", dumps[truncatedPage].GetProperty("state").GetString());
            Assert.Equal("unchanged", dumps[validMdmp].GetProperty("state").GetString());
            Assert.Equal("unchanged", dumps[validPage].GetProperty("state").GetString());
            var names = archive.Entries.Select(entry => entry.FullName).ToArray();
            Assert.DoesNotContain("dumps/truncated-mdmp.dmp", names);
            Assert.DoesNotContain("dumps/truncated-page.mdmp", names);
            Assert.Contains("dumps/dump-001.dmp", names);
            Assert.Contains("dumps/dump-002.dmp", names);
            Assert.Equal(
                validMdmpBytes,
                ReadEntryBytes(archive, dumps[validMdmp].GetProperty("archivePath").GetString()!));
            Assert.Equal(
                validPageBytes,
                ReadEntryBytes(archive, dumps[validPage].GetProperty("archivePath").GetString()!));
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
    public async Task DiagnosticExport_ManifestArchivePathsMatchUniqueStableZipEntries()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-dump-entry-map-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        var firstDir = Path.Combine(baseDir, "one");
        var secondDir = Path.Combine(baseDir, "two");
        var firstName = "token=C14IEFJUPOKC.dmp";
        var firstDump = Path.Combine(firstDir, firstName);
        var secondDump = Path.Combine(secondDir, firstName);
        var firstBytes = DiagnosticExportTestSamples.CreateMinidump()
            .Concat("first-dump-Q05"u8.ToArray())
            .ToArray();
        var secondBytes = DiagnosticExportTestSamples.CreateMinidump()
            .Concat("second-dump-Q05"u8.ToArray())
            .ToArray();
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            Directory.CreateDirectory(firstDir);
            Directory.CreateDirectory(secondDir);
            await File.WriteAllTextAsync(
                Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl"),
                """{"message":"dump entry map probe"}""" + "\n");
            await File.WriteAllTextAsync(BootstrapLog.FilePath, "bootstrap readable");
            await File.WriteAllBytesAsync(firstDump, firstBytes);
            await File.WriteAllBytesAsync(secondDump, secondBytes);

            var result = await new DiagnosticExportService(loggerDir, loggerDir)
                .ExportAsync(Path.Combine(baseDir, "export"), [firstDump, secondDump]);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            var manifest = JsonSerializer.Deserialize<JsonElement>(
                ReadEntry(archive, "manifest.json"));
            var dumps = manifest.GetProperty("dumps").EnumerateArray().ToArray();
            Assert.Equal(2, dumps.Length);
            Assert.Equal(2, dumps.Select(dump => dump.GetProperty("archivePath").GetString())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count());
            Assert.Equal(
                2,
                dumps.Select(dump => dump.GetProperty("archivePath").GetString())
                    .Count(path => archive.GetEntry(path!) is not null));
            var sourcePaths = new[] { firstDump, secondDump };
            for (var index = 0; index < dumps.Length; index++)
            {
                var dump = dumps[index];
                var archivePath = dump.GetProperty("archivePath").GetString();
                Assert.NotNull(archivePath);
                Assert.StartsWith("dumps/dump-", archivePath, StringComparison.Ordinal);
                var entryBytes = ReadEntryBytes(archive, archivePath!);
                var expectedBytes = File.ReadAllBytes(sourcePaths[index]);
                Assert.Equal(expectedBytes, entryBytes);
                Assert.Equal(expectedBytes.LongLength, dump.GetProperty("sizeBytes").GetInt64());
                Assert.Equal(
                    DiagnosticExportTestSamples.Sha256Hex(expectedBytes),
                    dump.GetProperty("sha256").GetString());
            }

            Assert.Equal("dumps/dump-001.dmp", dumps[0].GetProperty("archivePath").GetString());
            Assert.Equal("dumps/dump-002.dmp", dumps[1].GetProperty("archivePath").GetString());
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
    public async Task DiagnosticExport_ReadsDayLogWhileWriterHoldsSharedHandle()
    {
        var originalLoggerDir = Logger.LogDir;
        var originalBootstrapDir = BootstrapLog.LogDir;
        var originalBootstrapFilePath = BootstrapLog.FilePath;
        var originalBootstrapOldFilePath = BootstrapLog.OldFilePath;
        var baseDir = Path.Combine(
            Path.GetTempPath(),
            "pim-diagnostic-shared-log-tests",
            Guid.NewGuid().ToString("N"));
        var loggerDir = Path.Combine(baseDir, "logs");
        try
        {
            Logger.LogDir = loggerDir;
            BootstrapLog.LogDir = loggerDir;
            BootstrapLog.FilePath = Path.Combine(loggerDir, "bootstrap.log");
            BootstrapLog.OldFilePath = Path.Combine(loggerDir, "bootstrap.log.old");
            Directory.CreateDirectory(loggerDir);
            var dayPath = Path.Combine(loggerDir, $"pim-daemon-{DateTime.Now:yyyyMMdd}.jsonl");
            await File.WriteAllTextAsync(dayPath, """{"message":"before writer"}""" + "\n");

            using var writer = new FileStream(
                dayPath,
                FileMode.Open,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            writer.Seek(0, SeekOrigin.End);
            var extra = Encoding.UTF8.GetBytes(
                """{"message":"while writer holds shared handle"}""" + "\n");
            writer.Write(extra, 0, extra.Length);
            writer.Flush();

            var service = new DiagnosticExportService(loggerDir, loggerDir);
            var result = await service.ExportAsync(Path.Combine(baseDir, "export"), []);

            Assert.True(result.Success, result.Error);
            using var archive = ZipFile.OpenRead(result.ZipPath);
            Assert.Contains(
                "logs/day.jsonl",
                archive.Entries.Select(entry => entry.FullName));
            var manifest = JsonSerializer.Deserialize<JsonElement>(
                ReadEntry(archive, "manifest.json"));
            Assert.Equal(
                "included",
                manifest.GetProperty("logs")[0].GetProperty("state").GetString());
            Assert.Contains(
                "while writer holds shared handle",
                ReadEntry(archive, "logs/day.jsonl"),
                StringComparison.Ordinal);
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

    private static void AssertLogState(
        DiagnosticExportResult result,
        int index,
        string state,
        string entryName,
        string warningNeedle)
    {
        using var archive = ZipFile.OpenRead(result.ZipPath);
        if (state is "included" or "unchanged")
        {
            Assert.NotNull(archive.GetEntry(entryName));
        }
        else
        {
            Assert.Null(archive.GetEntry(entryName));
        }

        var manifest = JsonSerializer.Deserialize<JsonElement>(
            ReadEntry(archive, "manifest.json"));
        Assert.Equal(
            state,
            manifest.GetProperty("logs")[index].GetProperty("state").GetString());
        var warnings = manifest.GetProperty("warnings")
            .EnumerateArray()
            .Select(item => item.GetString() ?? string.Empty)
            .ToArray();
        Assert.Contains(
            warnings,
            text => text.Contains(warningNeedle, StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertBootstrapWarning(JsonElement manifest, string state)
    {
        var warnings = manifest.GetProperty("warnings")
            .EnumerateArray()
            .Select(item => item.GetString() ?? string.Empty)
            .ToArray();
        Assert.Contains(
            warnings,
            text => text.Contains("启动日志", StringComparison.Ordinal)
                    && text.Contains(state, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class FixedDefaultOutputEnvironment(string defaultPath)
        : DiagnosticExportEnvironment
    {
        public override DiagnosticOutputDirectory GetDefaultOutputDirectory()
            => new(defaultPath, null);
    }

    private sealed class ThrowingLogReadEnvironment(string failingPath)
        : DiagnosticExportEnvironment
    {
        public override Stream OpenLogRead(string path)
            => string.Equals(path, failingPath, StringComparison.OrdinalIgnoreCase)
                ? new FailingReadStream()
                : base.OpenLogRead(path);
    }

    private sealed class HResultLogOpenEnvironment(string failingPath, int hresult)
        : DiagnosticExportEnvironment
    {
        public override Stream OpenLogRead(string path)
            => string.Equals(path, failingPath, StringComparison.OrdinalIgnoreCase)
                ? throw new IOException("simulated open failure", hresult)
                : base.OpenLogRead(path);
    }

    private sealed class UnauthorizedLogOpenEnvironment(string failingPath)
        : DiagnosticExportEnvironment
    {
        public override Stream OpenLogRead(string path)
            => string.Equals(path, failingPath, StringComparison.OrdinalIgnoreCase)
                ? throw new UnauthorizedAccessException("simulated access denial")
                : base.OpenLogRead(path);
    }

    private sealed class UnknownDriveOutputEnvironment()
        : DiagnosticExportEnvironment
    {
        public override DiagnosticPathCheck ClassifyOutputPath(string? path)
            => DiagnosticPathPolicy.Classify(path, _ => DriveType.Unknown);
    }

    private sealed class UnresolvedReparseOutputEnvironment()
        : DiagnosticExportEnvironment
    {
        public override DiagnosticPathCheck ClassifyOutputPath(string? path)
            => DiagnosticPathPolicy.Classify(
                path,
                _ => DriveType.Fixed,
                _ => string.Empty);
    }

    private sealed class ChangingDumpSnapshotEnvironment(byte[] bytes)
        : DiagnosticExportEnvironment
    {
        private int _snapshotCount;

        public override Stream OpenDumpRead(string path)
            => new MemoryStream(bytes, writable: false);

        public override DiagnosticFileSnapshot CaptureFileSnapshot(string path)
        {
            _snapshotCount++;
            return _snapshotCount == 1
                ? new DiagnosticFileSnapshot(bytes.LongLength, DateTime.UnixEpoch)
                : new DiagnosticFileSnapshot(
                    bytes.LongLength + 1,
                    DateTime.UnixEpoch.AddSeconds(1));
        }
    }

    private sealed class FailingDumpCopyEnvironment(byte[] bytes)
        : DiagnosticExportEnvironment
    {
        public override Stream OpenDumpRead(string path)
            => new FailAfterFirstReadStream(bytes);
    }

    private sealed class FailAfterFirstReadStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes, writable: false);
        private int _readCount;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            _readCount++;
            return _readCount == 1
                ? _inner.Read(buffer, offset, count)
                : throw new IOException("simulated dump copy failure");
        }

        public override long Seek(long offset, SeekOrigin origin)
            => _inner.Seek(offset, origin);

        public override void Flush()
        {
        }

        public override void SetLength(long value)
            => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class FailingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
            => throw new IOException("simulated read failure after open");

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin)
            => throw new NotSupportedException();

        public override void SetLength(long value)
            => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();
    }
}

[Collection(WpfApplicationCollection.Name)]
public sealed class DiagnosticExportWindowStateTests(WpfApplicationFixture wpf)
{
    [Fact]
    public async Task DiagnosticExportWindow_ClearsPreviousResultWhenNewRequestFails()
    {
        await wpf.RunAsync(async () =>
        {
            var root = Path.Combine(
                Path.GetTempPath(),
                "pim-diagnostic-window-state-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var api = new ApiClient(() => new HttpClientHandler());
                var auth = new AuthService(api, Path.Combine(root, "token.json"));
                var service = new DiagnosticExportService(
                    Path.Combine(root, "logs"),
                    Path.Combine(root, "logs"));
                var window = new DiagnosticExportWindow(auth, api, service);
                try
                {
                    var oldZip = Path.Combine(root, "old.zip");
                    window.BeginExportRequest();
                    window.ApplyExportResult(new DiagnosticExportResult(true, oldZip, null));
                    Assert.Equal(oldZip, window.ResultPathText.Text);
                    Assert.True(window.OpenFolderButton.IsEnabled);
                    Assert.Equal(oldZip, window.LastZipPathForTests);

                    window.BeginExportRequest();
                    Assert.Equal(string.Empty, window.ResultPathText.Text);
                    Assert.False(window.OpenFolderButton.IsEnabled);
                    Assert.Null(window.LastZipPathForTests);

                    window.ApplyExportResult(new DiagnosticExportResult(
                        false,
                        oldZip,
                        "synthetic failure"));
                    Assert.Equal(string.Empty, window.ResultPathText.Text);
                    Assert.False(window.OpenFolderButton.IsEnabled);
                    Assert.Null(window.LastZipPathForTests);
                    Assert.Contains(
                        "synthetic failure",
                        window.ResultStateText.Text,
                        StringComparison.Ordinal);
                }
                finally
                {
                    window.Close();
                }
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        });
    }
}
