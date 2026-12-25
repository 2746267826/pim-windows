using System.Text.Json;

namespace Pim.Client.Core.Services.Notes;

public sealed record LocalStorageCacheSettings(
    bool AutomaticCleanupEnabled,
    DateTimeOffset UpdatedAtUtc)
{
    public static LocalStorageCacheSettings Defaults { get; } =
        new(true, DateTimeOffset.MinValue);
}

public sealed record LocalStorageCacheSettingsLoadResult(
    LocalStorageCacheSettings Settings,
    bool ResetToSafeDefaults,
    string? Detail);

/// <summary>
/// Stores the account-independent Q07 preference. A missing file uses the
/// product default. Corrupt or unreadable input disables automatic deletion
/// until the user explicitly enables it again.
/// </summary>
public sealed class LocalStorageCacheSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly Func<DateTimeOffset> _now;

    public LocalStorageCacheSettingsStore(
        string? path = null,
        Func<DateTimeOffset>? now = null)
    {
        _path = Path.GetFullPath(path ?? DefaultPath);
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public static string DefaultPath
    {
        get
        {
            var root = Environment.GetEnvironmentVariable("PIM_CONFIG_DIR");
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PIM");
            }

            return Path.Combine(root, "storage-cache-settings.json");
        }
    }

    public async Task<LocalStorageCacheSettingsLoadResult> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(_path))
        {
            return new LocalStorageCacheSettingsLoadResult(
                LocalStorageCacheSettings.Defaults with { UpdatedAtUtc = _now() },
                ResetToSafeDefaults: false,
                Detail: null);
        }

        try
        {
            await using var stream = new FileStream(
                _path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var settings = await JsonSerializer.DeserializeAsync<LocalStorageCacheSettings>(
                stream,
                JsonOptions,
                cancellationToken);
            if (settings is null)
            {
                return Reset("settings-empty");
            }

            return new LocalStorageCacheSettingsLoadResult(
                settings,
                ResetToSafeDefaults: false,
                Detail: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (
            ex is IOException
                or UnauthorizedAccessException
                or JsonException
                or NotSupportedException)
        {
            return Reset(ex.GetType().Name);
        }
    }

    public async Task SaveAsync(
        LocalStorageCacheSettings settings,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = settings with { UpdatedAtUtc = _now() };
        var directory = Path.GetDirectoryName(_path)
            ?? throw new InvalidOperationException("存储设置路径无效。");
        Directory.CreateDirectory(directory);

        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                temporary,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, normalized, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private LocalStorageCacheSettingsLoadResult Reset(string detail)
        => new(
            LocalStorageCacheSettings.Defaults with
            {
                AutomaticCleanupEnabled = false,
                UpdatedAtUtc = _now(),
            },
            ResetToSafeDefaults: true,
            Detail: detail);
}
