using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pim.Client.Core.Services.Notes;

/// <summary>
/// One client-side record of an actually observed search failure.
/// The query text is deliberately not stored; callers get its length and a
/// short stable hash so two failures of the same query can be correlated
/// without copying note content into the log.
/// </summary>
public sealed record NoteSearchFailureRecord
{
    public required DateTimeOffset OccurredAt { get; init; }
    public required string Surface { get; init; }
    public required string Stage { get; init; }
    public required string Kind { get; init; }
    public required string Message { get; init; }
    public string? Code { get; init; }
    public string? HttpStatus { get; init; }
    public string? CorrelationId { get; init; }
    public bool Retryable { get; init; }
    public int QueryLength { get; init; }
    public string? QueryHash { get; init; }
}

/// <summary>
/// Append-only JSONL journal for Windows search failures. Once a failure is
/// recorded it is never removed, so a later successful retry leaves the
/// original record readable for A04-11 diagnosis.
/// </summary>
public sealed class NoteSearchFailureLog
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public NoteSearchFailureLog(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("搜索失败日志路径不能为空。", nameof(path));
        }

        // The instance member `Path` shadows System.IO.Path here.
        _path = System.IO.Path.GetFullPath(path);
    }

    public string Path => _path;

    /// <summary>
    /// Best-effort append: a logging failure must never break the search UX.
    /// Returns false when the record could not be persisted.
    /// </summary>
    public async Task<bool> AppendAsync(
        NoteSearchFailureRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
            var line = JsonSerializer.Serialize(record, JsonOptions) + Environment.NewLine;
            await File.AppendAllTextAsync(_path, line, Encoding.UTF8, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<NoteSearchFailureRecord>> ReadAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(_path))
            {
                return [];
            }

            var records = new List<NoteSearchFailureRecord>();
            foreach (var line in await File.ReadAllLinesAsync(_path, cancellationToken))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var record = JsonSerializer.Deserialize<NoteSearchFailureRecord>(line, JsonOptions);
                    if (record is not null)
                    {
                        records.Add(record);
                    }
                }
                catch (JsonException)
                {
                    // A torn line must not hide the readable records.
                }
            }

            return records;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static string HashQuery(string query)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(query ?? string.Empty));
        return Convert.ToHexString(bytes)[..8].ToLowerInvariant();
    }
}
