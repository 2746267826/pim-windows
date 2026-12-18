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
    /// <summary><c>POST /api/v1/auth/login</c>（匿名）。</summary>
    public Task<AuthResponseApiResponse?> LoginAsync(LoginRequest request, CancellationToken ct = default)
        => SendJsonAsync<AuthResponseApiResponse>(ContractOperation.Login, request, ct);

    /// <summary>
    /// <c>POST /api/v1/auth/refresh</c>（匿名）。
    /// 与其它方法一样不触发任何令牌续期：否则会出现
    /// 「续期 → 发 /auth/refresh → 令牌仍临期 → 触发续期 → 单飞复用自己 → 自等待」的死锁
    /// （WO-ISSUES-396-400-20261007 REQ-5 / issue #400）。
    /// </summary>
    public Task<AuthResponseApiResponse?> RefreshTokenAsync(RefreshRequest request, CancellationToken ct = default)
        => SendJsonAsync<AuthResponseApiResponse>(ContractOperation.RefreshToken, request, ct, allowTokenRenewal: false);
}
