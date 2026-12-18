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
    /// <summary>
    /// <c>GET /api/version</c>（匿名）。L09 首启“连接并继续”用它验证目标确实是可用的 PIM API；
    /// 路径来自生成物，不手写接口地址。
    /// </summary>
    public Task<ApiVersionResponse?> GetApiVersionAsync(CancellationToken ct = default)
        => SendAsync<ApiVersionResponse>(
            ContractOperation.GetApiVersion,
            null,
            null,
            ct,
            allowTokenRenewal: false);
}
