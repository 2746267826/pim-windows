namespace Pim.Client.Core.Services;

/// <summary>
/// 账号入口需要持久化的最小偏好：已提交的服务器目标，以及与该目标绑定的最近登录账号。
/// 生产实现由 <c>DaemonConfig</c> 提供；测试使用内存实现，避免接触真实用户配置。
/// </summary>
public interface IAccountPreferencesStore
{
    string? ReadServerUrl();

    bool TryWriteServerUrl(string serverUrl, out string? error);

    /// <summary>最近一次匿名版本探测通过的目标；必须与当前服务器目标逐路径一致。</summary>
    string? ReadVerifiedServerUrl();

    bool TryWriteVerifiedServerUrl(string serverUrl, out string? error);

    string? ReadLastUsername(string serverUrl);

    bool TryWriteLastUsername(string serverUrl, string username, out string? error);
}
