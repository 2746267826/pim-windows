using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

public partial class ApiClient
{
    /// <summary><c>POST /api/v1/daemon/heartbeat</c>。响应体由服务端回执，本仓不作处理。</summary>
    public Task<DaemonHeartbeatDtoApiResponse?> ReportDaemonHeartbeatAsync(DaemonHeartbeatRequest request, CancellationToken ct = default)
        => SendJsonAsync<DaemonHeartbeatDtoApiResponse>(ContractOperation.ReportDaemonHeartbeat, request, ct);

    /// <summary><c>POST /api/v1/daemon/planned-offline</c>。响应体由服务端回执，本仓不作处理。</summary>
    public Task<DaemonHeartbeatDtoApiResponse?> ReportPlannedOfflineAsync(PlannedOfflineRequest request, CancellationToken ct = default)
        => SendJsonAsync<DaemonHeartbeatDtoApiResponse>(ContractOperation.ReportPlannedOffline, request, ct);

    /// <summary><c>GET /api/v1/endpoints</c>。</summary>
    public Task<EndpointStatusDtoIReadOnlyListApiResponse?> GetEndpointStatusesAsync(CancellationToken ct = default)
        => SendAsync<EndpointStatusDtoIReadOnlyListApiResponse>(ContractOperation.GetEndpointStatuses, null, null, ct);

    /// <summary><c>GET /api/v1/endpoints/{deviceId}/collection-quality</c>。</summary>
    public Task<EndpointCollectionQualityDtoApiResponse?> GetEndpointCollectionQualityAsync(
        string deviceId,
        CancellationToken ct = default)
        => SendAsync<EndpointCollectionQualityDtoApiResponse>(
            ContractOperation.GetEndpointCollectionQuality,
            [("deviceId", deviceId)],
            null,
            ct);

    /// <summary>
    /// <c>POST /api/v1/endpoints/{deviceId}/heartbeat</c>。
    /// 端点页（<c>GET /api/v1/endpoints</c>）的唯一数据来源；<c>last_heartbeat_at</c> 由服务端按收到时刻写入，
    /// 本仓不发送时间戳 —— 客户端无法、也不应该伪造"最后活着的时间"。
    /// </summary>
    public Task<EndpointStatusDtoApiResponse?> ReportEndpointHeartbeatAsync(
        string deviceId,
        EndpointHeartbeatRequest request,
        CancellationToken ct = default)
        => SendAsync<EndpointStatusDtoApiResponse>(
            ContractOperation.ReportEndpointHeartbeat,
            [("deviceId", deviceId)],
            request,
            ct);

    /// <summary><c>POST /api/v1/endpoints/{deviceId}/notification-actions</c>。</summary>
    public Task<EndpointNotificationActionResponseApiResponse?> SendEndpointNotificationActionAsync(
        string deviceId,
        EndpointNotificationActionRequest request,
        CancellationToken ct = default)
        => SendAsync<EndpointNotificationActionResponseApiResponse>(
            ContractOperation.SendEndpointNotificationAction,
            [("deviceId", deviceId)],
            request,
            ct);

    /// <summary>
    /// <c>GET /api/client/shell/latest</c>（匿名；注意它在 <c>/api/v1</c> 之外，走 host 根路径）。
    /// 守护程序的「检查更新」用它。
    ///
    /// <para>
    /// `allowTokenRenewal: false`：契约里该端点 `security: null`，**与登录状态无关**。若它跟着走
    /// 「临期先续期」那条路，令牌失效/断网时会在请求发出前就抛异常 —— 一个不需要认证的更新检查
    /// 会因为本地令牌状态而失败（首轮 review 的 Important）。
    /// 注意请求仍会带上共享客户端的 Bearer（服务端忽略；与 login/register/refresh 的既有情形一致）。
    /// </para>
    /// </summary>
    public Task<ClientShellLatestResponse?> GetClientShellLatestAsync(CancellationToken ct = default)
        => SendAsync<ClientShellLatestResponse>(
            ContractOperation.GetClientShellLatest, null, null, ct, allowTokenRenewal: false);
}
