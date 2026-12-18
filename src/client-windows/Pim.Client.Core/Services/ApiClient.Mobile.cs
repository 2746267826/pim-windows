using System.Buffers.Binary;
using System.Globalization;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

/// <summary>Inclusive calendar dates in the mobile service's default time zone.</summary>
public sealed record LocationHistoryRange(DateOnly FirstDay, DateOnly LastDay, string? DeviceId)
{
    public static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);

    internal DateTimeOffset StartUtc => MidnightUtc(FirstDay);
    internal DateTimeOffset EndUtc => MidnightUtc(LastDay.AddDays(1));

    private static DateTimeOffset MidnightUtc(DateOnly date)
        => new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), BeijingOffset).ToUniversalTime();

    internal (string Name, string? Value)[] Query()
    {
        if (FirstDay > LastDay || FirstDay == DateOnly.MinValue || LastDay == DateOnly.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(LastDay));

        return
        [
            ("RangeStartUtc", StartUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)),
            ("RangeEndUtc", EndUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)),
            ("Timezone", "Asia/Shanghai"),
            ("DeviceId", DeviceId),
        ];
    }
}

public partial class ApiClient
{
    public Task<MobileDeviceDtoIReadOnlyListApiResponse?> GetMobileDevicesAsync(CancellationToken ct = default)
        => SendAsync<MobileDeviceDtoIReadOnlyListApiResponse>(
            ContractOperation.GetMobileDevices, null, null, ct, logRouteTemplate: true);

    public Task<MobileLocationAnalyticsOverviewResponseApiResponse?> GetLocationOverviewAsync(
        LocationHistoryRange range, bool force, CancellationToken ct = default)
        => SendAsync<MobileLocationAnalyticsOverviewResponseApiResponse>(
            ContractOperation.GetLocationOverview, null, null, ct,
            queryValues: AnalyticsQuery(range, force), logRouteTemplate: true);

    public Task<MobileLocationTrackDtoIReadOnlyListApiResponse?> GetLocationTracksAsync(
        LocationHistoryRange range, bool force, CancellationToken ct = default)
        => SendAsync<MobileLocationTrackDtoIReadOnlyListApiResponse>(
            ContractOperation.GetLocationTracks, null, null, ct,
            queryValues: AnalyticsQuery(range, force), logRouteTemplate: true);

    public Task<MobileFrequentPlacesResponseApiResponse?> GetFrequentPlacesAsync(
        LocationHistoryRange range, bool force, CancellationToken ct = default)
        => SendAsync<MobileFrequentPlacesResponseApiResponse>(
            ContractOperation.GetFrequentPlaces, null, null, ct,
            queryValues: AnalyticsQuery(range, force), logRouteTemplate: true);

    public Task<MobileMovementStatsResponseApiResponse?> GetMovementStatsAsync(
        LocationHistoryRange range, bool force, CancellationToken ct = default)
        => SendAsync<MobileMovementStatsResponseApiResponse>(
            ContractOperation.GetMovementStats, null, null, ct,
            queryValues: AnalyticsQuery(range, force), logRouteTemplate: true);

    private static (string Name, string? Value)[] AnalyticsQuery(LocationHistoryRange range, bool force)
        => [.. range.Query(), ("force", force ? "true" : "false")];

    public Task<MobileManagedLocationPointPageDtoApiResponse?> GetLocationPointsAsync(
        LocationHistoryRange range, string? segmentId = null, string? cursor = null, CancellationToken ct = default)
        => SendAsync<MobileManagedLocationPointPageDtoApiResponse>(
            ContractOperation.GetLocationPoints, null, null, ct,
            queryValues:
            [
                .. range.Query(),
                ("SegmentId", segmentId),
                // The server only applies segment boundaries when IncludeExcluded is false.
                ("IncludeExcluded", segmentId is null ? "true" : "false"),
                ("Cursor", cursor),
                ("PageSize", "100"),
            ], logRouteTemplate: true);

    public async Task<byte[]> GetMapTileAsync(int zoom, int column, int row, CancellationToken ct = default)
    {
        if (zoom is < 0 or > 19) throw new ArgumentOutOfRangeException(nameof(zoom));
        if (column < 0 || column >= 1 << zoom) throw new ArgumentOutOfRangeException(nameof(column));
        if (row < 0 || row >= 1 << zoom) throw new ArgumentOutOfRangeException(nameof(row));

        var operation = ContractOperation.GetMapTile;
        var relativePath = operation.Resolve(
            ("z", zoom.ToString(CultureInfo.InvariantCulture)),
            ("x", column.ToString(CultureInfo.InvariantCulture)),
            ("y", row.ToString(CultureInfo.InvariantCulture)));
        // ResponseHeadersRead ends HttpClient's timeout before the body is consumed.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var lease = CaptureClientLease();
        using var response = await SendResponseWithAuthRetryAsync(
            () => lease.Client.GetAsync(relativePath, HttpCompletionOption.ResponseHeadersRead, token),
            token, allowTokenRenewal: false, lease, timingLabel: $"{operation.HttpMethod} {operation.PathTemplate}")
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        const int maxBytes = 1024 * 1024;
        if (response.Content.Headers.ContentLength > maxBytes || !string.Equals(
            response.Content.Headers.ContentType?.MediaType, operation.ResponseMediaTypes.Single(),
            StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid map tile response.");

        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var content = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (content.Length + read > maxBytes) throw new InvalidDataException("Map tile is too large.");
            content.Write(buffer, 0, read);
        }
        var bytes = content.ToArray();
        ValidateTileHeader(bytes);
        return bytes;
    }

    private static void ValidateTileHeader(ReadOnlySpan<byte> bytes)
    {
        // Bound decoded size as well as transport size before handing the image to WPF.
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.Length < 33 || !bytes.StartsWith(signature) || !bytes[12..16].SequenceEqual("IHDR"u8)
            || BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]) is 0 or > 1024
            || BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]) is 0 or > 1024)
            throw new InvalidDataException("Invalid map tile header.");
    }
}
