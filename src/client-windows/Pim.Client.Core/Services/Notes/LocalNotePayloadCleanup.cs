using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pim.Client.Core.Services.Notes;

[JsonConverter(typeof(JsonStringEnumConverter<LocalNotePayloadState>))]
public enum LocalNotePayloadState
{
    Present,
    Cleaned,
    PartlyCleaned,
    Retained,
}

[JsonConverter(typeof(JsonStringEnumConverter<LocalNoteCleanupMaterialOutcome>))]
public enum LocalNoteCleanupMaterialOutcome
{
    Deleted,
    AlreadyMissing,
    SharedReference,
    InUseOrPermission,
    FingerprintMismatch,
    LocalDraftChanged,
    RecordingActive,
    ReferencesUnreadable,
    ExportActive,
    PlaybackActive,
    ProcessingActive,
    OtherFailure,
}

[JsonConverter(typeof(JsonStringEnumConverter<LocalNoteCleanupDocumentOutcome>))]
public enum LocalNoteCleanupDocumentOutcome
{
    Cleared,
    AlreadyCleared,
    Changed,
    FingerprintMismatch,
    OtherFailure,
}

[JsonConverter(typeof(JsonStringEnumConverter<LocalNotePayloadCleanupOutcome>))]
public enum LocalNotePayloadCleanupOutcome
{
    Cleaned,
    PartlyCleaned,
    Retained,
    AlreadyCleaned,
    NotApplicable,
}

public sealed record LocalNoteCleanupMaterialReceipt
{
    public required Guid MaterialId { get; init; }
    public required string RelativePath { get; init; }
    public required string ContentSha256 { get; init; }
    public required long Length { get; init; }
    public required LocalNoteCleanupMaterialOutcome Outcome { get; init; }
    public string? Failure { get; init; }
    public bool Retryable { get; init; }
    public long ReleasedBytes { get; init; }
}

public sealed record LocalNoteCleanupDocumentReceipt
{
    public required LocalNoteCleanupDocumentOutcome Outcome { get; init; }
    public required string OriginalDocumentSha256 { get; init; }
    public string? Failure { get; init; }
    public bool Retryable { get; init; }
}

public sealed record LocalNotePayloadCleanupReceipt
{
    public int SchemaVersion { get; init; } = 1;
    public required Guid NoteId { get; init; }
    public required Guid VersionId { get; init; }
    public required string AccountScopeHash { get; init; }
    public required string Phase { get; init; }
    public required bool IsCurrent { get; init; }
    public required bool HasConflict { get; init; }
    public Guid? CurrentVersionId { get; init; }
    public required string ManifestSha256 { get; init; }
    public required string ReceiptSha256 { get; init; }
    public required DateTimeOffset ConfirmedAt { get; init; }
    public required IReadOnlyList<LocalNotePayloadCleanupFile> Files { get; init; }
    public required IReadOnlyList<LocalNoteCleanupMaterialReceipt> Materials { get; init; }
    public LocalNoteCleanupDocumentReceipt? Document { get; init; }
}

public sealed record LocalNotePayloadCleanupResult(
    LocalNotePayloadCleanupOutcome Outcome,
    string Reason,
    LocalNotePayloadCleanupReceipt? Receipt,
    IReadOnlyList<LocalNoteCleanupMaterialReceipt> Materials,
    long ReleasedBytes)
{
    public bool Attempted => Outcome is not LocalNotePayloadCleanupOutcome.NotApplicable;

    public bool Retryable
        => Materials.Any(material => material.Retryable)
            || Receipt?.Document?.Retryable == true;

    /// <summary>
    /// True when materials were already processed on disk but the final
    /// version/note receipt could not be committed. The reported materials
    /// and released bytes reflect the disk; a retry or reopen must repair the
    /// index before the version is treated as fully cleaned.
    /// </summary>
    public bool IndexRepairPending { get; init; }
}

public sealed record LocalNotePayloadCleanupFile(
    int Index,
    string Path,
    string Kind,
    string Sha256,
    long SizeBytes);

/// <summary>
/// Immutable identity of one complete whole-version receipt. The receipt is
/// accepted only when the caller has already proved that the server file
/// manifest matches the local fixed version byte for byte.
/// </summary>
public sealed record LocalNotePayloadCleanupAuthorization
{
    public const string CurrentSchema = "pim-note-payload-cleanup-receipt-v1";

    public required Guid NoteId { get; init; }
    public required Guid VersionId { get; init; }
    public required string ServerUrl { get; init; }
    public required string AccountId { get; init; }
    public required string Phase { get; init; }
    public required bool IsCurrent { get; init; }
    public required bool HasConflict { get; init; }
    public Guid? CurrentVersionId { get; init; }
    public required string ManifestSha256 { get; init; }
    public required IReadOnlyList<LocalNotePayloadCleanupFile> Files { get; init; }

    public static LocalNotePayloadCleanupAuthorization FromBundle(
        Guid noteId,
        Guid versionId,
        string serverUrl,
        string accountId,
        string phase,
        bool isCurrent,
        bool hasConflict,
        Guid? currentVersionId,
        ServerNoteMaterialBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        if (noteId == Guid.Empty
            || versionId == Guid.Empty
            || bundle.NoteId != noteId
            || bundle.VersionId != versionId
            || string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(accountId)
            || string.IsNullOrWhiteSpace(phase)
            || bundle.Files.Count == 0)
        {
            throw new InvalidDataException("本机清理授权缺少版本、账号或完整文件清单。");
        }

        var files = bundle.Files
            .Select((file, index) => new LocalNotePayloadCleanupFile(
                index,
                file.Path,
                file.Kind,
                file.Sha256,
                file.SizeBytes))
            .ToArray();
        if (files.Select(file => file.Path).Distinct(StringComparer.Ordinal).Count() != files.Length
            || files.Any(file =>
                string.IsNullOrWhiteSpace(file.Path)
                || string.IsNullOrWhiteSpace(file.Kind)
                || !IsSha256(file.Sha256)
                || file.SizeBytes < 0))
        {
            throw new InvalidDataException("本机清理授权的固定文件清单无效。");
        }

        return new LocalNotePayloadCleanupAuthorization
        {
            NoteId = noteId,
            VersionId = versionId,
            ServerUrl = serverUrl,
            AccountId = accountId,
            Phase = phase,
            IsCurrent = isCurrent,
            HasConflict = hasConflict,
            CurrentVersionId = currentVersionId,
            ManifestSha256 = Sha256(Encoding.UTF8.GetBytes(bundle.ManifestJson)),
            Files = files,
        };
    }

    public string ComputeReceiptSha256()
    {
        var canonical = JsonSerializer.Serialize(new
        {
            schema = CurrentSchema,
            noteId = NoteId.ToString("D"),
            versionId = VersionId.ToString("D"),
            serverUrl = ServerUrl,
            accountId = AccountId,
            phase = Phase,
            isCurrent = IsCurrent,
            hasConflict = HasConflict,
            currentVersionId = CurrentVersionId?.ToString("D"),
            manifestSha256 = ManifestSha256,
            files = Files
                .OrderBy(file => file.Index)
                .Select(file => new
                {
                    index = file.Index,
                    path = file.Path,
                    kind = file.Kind,
                    sha256 = file.Sha256,
                    sizeBytes = file.SizeBytes,
                })
                .ToArray(),
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return Sha256(Encoding.UTF8.GetBytes(canonical));
    }

    public string ComputeAccountScopeHash()
        => ComputeScopeHash(ServerUrl, AccountId);

    public static string ComputeScopeHash(string serverUrl, string accountId)
        => Sha256(Encoding.UTF8.GetBytes(serverUrl + "\n" + accountId));

    private static bool IsSha256(string? value)
        => value is { Length: 64 }
            && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string Sha256(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

public sealed record LocalNotePayloadCleanupLog
{
    public int SchemaVersion { get; init; } = 1;
    public required DateTimeOffset At { get; init; }
    public required Guid NoteId { get; init; }
    public required Guid VersionId { get; init; }
    public required string AccountScopeHash { get; init; }
    public required string ReceiptSha256 { get; init; }
    public required string Phase { get; init; }
    public required LocalNotePayloadCleanupOutcome Outcome { get; init; }
    public required string Reason { get; init; }
    public required long ReleasedBytes { get; init; }
    public required IReadOnlyList<LocalNoteCleanupMaterialReceipt> Materials { get; init; }
    public LocalNoteCleanupDocumentReceipt? Document { get; init; }
    public bool IndexRepairPending { get; init; }
}
