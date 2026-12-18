namespace Pim.Client.Core.Contract;

internal static partial class ContractRequests
{
    internal static readonly (string Method, string Path) GetMobileDevices = ("GET", "/api/v1/mobile/devices");
    internal static readonly (string Method, string Path) GetLocationOverview = ("GET", "/api/v1/mobile/location/analytics/overview");
    internal static readonly (string Method, string Path) GetLocationTracks = ("GET", "/api/v1/mobile/location/analytics/tracks");
    internal static readonly (string Method, string Path) GetFrequentPlaces = ("GET", "/api/v1/mobile/location/analytics/frequent-places");
    internal static readonly (string Method, string Path) GetMovementStats = ("GET", "/api/v1/mobile/location/analytics/movement-stats");
    internal static readonly (string Method, string Path) GetLocationPoints = ("GET", "/api/v1/mobile/location/points");
    internal static readonly (string Method, string Path) GetMapTile = ("GET", "/api/v1/tiles/{z}/{x}/{y}.png");
}
