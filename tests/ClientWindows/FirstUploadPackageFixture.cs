using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pim.Client.App;
using Pim.Client.Core.Services;

namespace Pim.Client.App.Tests;

internal sealed partial class IsolatedApiEnvironment
{
    private const string ApiSha = "abc938f5f1ba284f4a3b4f762913cb8ceff7cb77";
    private const string WindowsShaForPreview = "f6fc9bb35ea4706ab375b7e4a2e4af7e93b5504a";
    private const string WindowsSourceTree = "a81b51a018d8966d2a3c0c37b76eb94df3c0606d";
    private const string ArtifactName = "pim-api-v26.12.40-dev-abc938f";
    private const long ArtifactId = 16297547734;
    private const string ZipHash = "7c00aa9f245ac1b444b72aeb47f3247a19f92c89d798a9ba271a6efcdbd2736c";
    private const string TarHash = "a51a419e16a8cea8ad5965a13f29e862949584608c1bd72df42c56fcb1c75d63";
    private const string ApiDllHash = "6a359cb3d333aa8093389a90e524b2e66287f0dcba330fc9b3f57a1b0b3dcc50";
    private int? _publishedApiPort;
    internal string PreviewOwner { get; private set; } = "";
    internal string PreviewPassword { get; private set; } = "";

    internal static async Task<IsolatedApiEnvironment> StartFirstUploadPackageAsync(PreviewReceipt evidence)
    {
        var environment = new IsolatedApiEnvironment(IsolatedApiMode.FirstUploadPackage);
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var ct = budget.Token;
        try
        {
            environment.EnsureApprovedRunner();
            Directory.CreateDirectory(environment.Root);
            var workspace = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE")!;
            var testSha = (await Run("git", ["rev-parse", "HEAD"], workspace, ct)).Trim();
            var tree = (await Run("git", ["rev-parse", "HEAD:src"], workspace, ct)).Trim();
            evidence.Set("windowsProductCommit", WindowsShaForPreview);
            evidence.Set("verificationCommit", testSha);
            evidence.Set("windowsSourceTree", tree);
            evidence.Set("windowsOs", RuntimeInformation.OSDescription);
            evidence.Set("runnerImage", Environment.GetEnvironmentVariable("ImageVersion") ?? "unreported");
            evidence.Set("dotnetRuntime", RuntimeInformation.FrameworkDescription);
            evidence.Set("windowsAssemblyVersion", typeof(NativeWorkbenchWindow).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion);
            evidence.Set("windowsAssemblySha256", await FileDigest(typeof(NativeWorkbenchWindow).Assembly.Location, ct));
            PreviewReceipt.Require(tree == WindowsSourceTree && testSha == Environment.GetEnvironmentVariable("GITHUB_SHA"),
                "The tested checkout must have the pinned Windows product source tree.");
            evidence.Set("apiCommit", ApiSha);
            evidence.Set("artifactId", ArtifactId);
            evidence.Set("apiBuildRun", 48328550431L);
            evidence.Set("artifactName", ArtifactName);
            evidence.Set("artifactSource", $"https://github.com/2746267826/pim-api/actions/runs/48328550431/artifacts/{ArtifactId}");
            evidence.Set("artifactResolver", "nightly.link (anonymous redirect to GitHub artifact storage)");

            var package = await environment.GetPinnedPackage(evidence, ct);
            evidence.Stage = "fresh-postgres";
            var pgBin = ResolvePgBin();
            await environment.StartPostgresAsync(pgBin, ct);
            evidence.Set("postgresVersion", environment.PostgresVersion);
            evidence.Set("freshDatabase", environment.DatabaseName);

            environment._publishedApiPort = ResolveFreeLoopbackPort();
            await environment.StartFirstUploadServer(package, evidence, ct);
            var migrationCount = (await RunToolAsync(Path.Combine(pgBin, "psql.exe"),
                ["-h", "127.0.0.1", "-p", environment.PgPort.ToString(), "-U", "postgres", "-d", environment.DatabaseName,
                 "-At", "-c", "SELECT count(*) FROM \"__EFMigrationsHistory\""], environment.Root, null, ct));
            PreviewReceipt.Require(migrationCount.Code == 0 && int.TryParse(migrationCount.Output.Trim(), out var count) && count > 0,
                "The fresh database must have applied API migrations.");
            evidence.Set("appliedMigrations", int.Parse(migrationCount.Output.Trim()));
            return environment;
        }
        catch
        {
            await environment.CleanupAsync(deleteRoot: true);
            throw;
        }
    }

    private static async Task<string> FileDigest(string filename, CancellationToken ct)
    {
        await using var input = File.OpenRead(filename);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, ct)).ToLowerInvariant();
    }

    private async Task<string> GetPinnedPackage(PreviewReceipt evidence, CancellationToken ct)
    {
        evidence.Stage = "download-github-artifact";
        var zip = Path.Combine(Root, "artifact.zip");
        // This anonymous resolver redirects to GitHub's public artifact storage. No GH credential
        // is passed. Both nested digests were independently obtained from the defining GitHub run.
        var uri = new Uri($"https://nightly.link/2746267826/pim-api/actions/artifacts/{ArtifactId}.zip");
        using var web = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromMinutes(3),
        };
        for (var hop = 0; hop < 6; hop++)
        {
            var host = uri.IdnHost;
            PreviewReceipt.Require(uri.Scheme == "https" && uri.UserInfo.Length == 0 && (host == "nightly.link"
                || host == "github.com" || host == "api.github.com" || host.EndsWith(".blob.core.windows.net", StringComparison.Ordinal)
                || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal)), "Unexpected artifact transport origin.");
            using var response = await web.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                uri = new Uri(uri, location);
                continue;
            }
            evidence.Set("artifactDownloadHttp", (int)response.StatusCode);
            PreviewReceipt.Require(response.StatusCode == HttpStatusCode.OK, "The fixed artifact could not be downloaded.");
            await using var destination = File.Create(zip);
            await response.Content.CopyToAsync(destination, ct);
            evidence.Set("artifactDownloadHost", host);
            break;
        }
        evidence.Stage = "verify-artifact-zip";
        var zipDigest = await FileDigest(zip, ct);
        evidence.Set("zipSha256", zipDigest);
        evidence.Set("zipBytes", new FileInfo(zip).Length);
        PreviewReceipt.Require(zipDigest == ZipHash, "GitHub artifact ZIP SHA-256 differs.");
        var tar = Path.Combine(Root, ArtifactName + ".tar.gz");
        using (var archive = ZipFile.OpenRead(zip))
        {
            var entry = archive.Entries.Single();
            PreviewReceipt.Require(entry.FullName == Path.GetFileName(tar), "Unexpected inner archive name.");
            entry.ExtractToFile(tar);
        }
        evidence.Stage = "verify-api-package";
        var tarDigest = await FileDigest(tar, ct);
        evidence.Set("tarGzSha256", tarDigest);
        evidence.Set("tarGzBytes", new FileInfo(tar).Length);
        PreviewReceipt.Require(tarDigest == TarHash, "Packaged tar.gz SHA-256 differs.");
        var package = Path.Combine(Root, "package");
        Directory.CreateDirectory(package);
        await Run("tar.exe", ["-xzf", tar, "-C", package], Root, ct);
        var dllDigest = await FileDigest(Path.Combine(package, "Pim.Api.dll"), ct);
        evidence.Set("apiDllSha256", dllDigest);
        PreviewReceipt.Require(dllDigest == ApiDllHash, "The unpacked API executable assembly differs.");
        return package;
    }

    private async Task StartFirstUploadServer(string package, PreviewReceipt evidence, CancellationToken ct)
    {
        evidence.Stage = "start-published-kestrel";
        foreach (var child in new[] { "private", "jwt", "keys", "logs", "storage", "notes" })
            Directory.CreateDirectory(Path.Combine(Root, child));
        var bootstrap = Path.Combine(Root, "private", "setup.jsonl");
        var key = Path.Combine(Root, "jwt", "jwt.pem");
        using (var rsa = RSA.Create(2048))
            await File.WriteAllTextAsync(key, rsa.ExportRSAPrivateKeyPem(), ct);
        var env = new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Test", ["ASPNETCORE_URLS"] = ApiBaseUrl,
            ["ConnectionStrings__DefaultConnection"] = ConnectionString, ["PIM_OPS_RO_CONNECTION"] = ConnectionString,
            ["PIM_OPS_KEY"] = Guid.NewGuid().ToString("N"), ["Jwt__PrivateKeyPath"] = key,
            ["DataProtection__KeysPath"] = Path.Combine(Root, "keys"), ["ManagedStorage__Root"] = Path.Combine(Root, "storage"),
            ["NativeNotes__StorageRoot"] = Path.Combine(Root, "notes"), ["PIM_BOOTSTRAP_LOG_PATH"] = bootstrap,
            ["PIM_LOG_DIR"] = Path.Combine(Root, "logs"), ["PIM_LOG_LEVEL"] = "Fatal", ["DisableHangfire"] = "true",
            ["HTTP_PROXY"] = "http://127.0.0.1:1", ["HTTPS_PROXY"] = "http://127.0.0.1:1", ["NO_PROXY"] = "localhost,127.0.0.1",
        };
        ApiStdoutLog = Path.Combine(Root, "package.stdout");
        var stderr = Path.Combine(Root, "package.stderr");
        _apiProcess = StartProcess("dotnet", [Path.Combine(package, "Pim.Api.dll")], package, env, ApiStdoutLog, stderr);
        using var http = new HttpClient(ApiClient.CreateDefaultHandler()) { BaseAddress = new Uri(ApiBaseUrl) };
        var ready = false;
        for (var attempt = 0; attempt < 180 && !ready; attempt++)
        {
            if (_apiProcess.HasExited)
            {
                evidence.Set("apiExitCode", _apiProcess.ExitCode);
                var diagnostics = string.Join("\n", new[] { ApiStdoutLog, stderr }.Where(File.Exists).Select(path => Tail(path, 25)));
                evidence.Set("startupExceptionTypes", Regex.Matches(diagnostics, @"\b[A-Z][\w.]*Exception\b")
                    .Select(m => m.Value).Distinct().Take(8).ToArray());
                throw new PreviewValidationException("The packaged API exited before bootstrap.");
            }
            if (File.Exists(bootstrap))
            {
                try
                {
                    using var health = await http.GetAsync("/health/ready", ct);
                    ready = health.StatusCode == HttpStatusCode.OK;
                    evidence.Set("readyHttp", (int)health.StatusCode);
                }
                catch (HttpRequestException) { }
            }
            if (!ready) await Task.Delay(1000, ct);
        }
        PreviewReceipt.Require(ready, "The packaged API did not become ready on loopback.");
        evidence.Stage = "fresh-owner";
        using var bootstrapRecord = JsonDocument.Parse(await File.ReadAllTextAsync(bootstrap, ct));
        var admin = "k03-admin-" + Guid.NewGuid().ToString("N")[..8];
        var password = "K03!" + Guid.NewGuid().ToString("N");
        using var setup = await http.PostAsJsonAsync("/api/setup/initialize", new
        {
            token = bootstrapRecord.RootElement.GetProperty("BootstrapToken").GetString(), username = admin, password,
        }, ct);
        evidence.Set("initializeHttp", (int)setup.StatusCode);
        PreviewReceipt.Require(setup.StatusCode == HttpStatusCode.Created, "Fresh setup must return 201.");
        File.Delete(bootstrap);
        using var login = await http.PostAsJsonAsync("/api/v1/auth/login", new { username = admin, password }, ct);
        PreviewReceipt.Require(login.IsSuccessStatusCode, "Fixture administrator login failed.");
        using var session = JsonDocument.Parse(await login.Content.ReadAsStreamAsync(ct));
        http.DefaultRequestHeaders.Authorization = new("Bearer",
            session.RootElement.GetProperty("data").GetProperty("accessToken").GetString());
        PreviewOwner = "k03-owner-" + Guid.NewGuid().ToString("N")[..8];
        PreviewPassword = "K03!" + Guid.NewGuid().ToString("N");
        using var create = await http.PostAsJsonAsync("/api/v1/admin/users", new
        {
            username = PreviewOwner, email = PreviewOwner + "@example.invalid", password = PreviewPassword, role = "user",
        }, ct);
        evidence.Set("ownerCreationHttp", (int)create.StatusCode);
        PreviewReceipt.Require(create.StatusCode == HttpStatusCode.Created, "Fresh ordinary account creation must return 201.");
        using var live = await http.GetAsync("/api/version", ct);
        PreviewReceipt.Require(live.IsSuccessStatusCode, "Could not read the live API version.");
        using var version = JsonDocument.Parse(await live.Content.ReadAsStreamAsync(ct));
        var liveVersion = version.RootElement.GetProperty("version").GetString();
        var assemblyVersion = FileVersionInfo.GetVersionInfo(Path.Combine(package, "Pim.Api.dll")).ProductVersion;
        evidence.Set("liveApiVersion", liveVersion ?? "");
        evidence.Set("apiAssemblyVersion", assemblyVersion ?? "");
        PreviewReceipt.Require(!string.IsNullOrWhiteSpace(liveVersion) && liveVersion == assemblyVersion,
            "Live API version does not match the informational version of the verified DLL.");
    }
}
