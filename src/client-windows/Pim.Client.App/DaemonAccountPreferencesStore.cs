using Pim.Client.Core.Services;

namespace Pim.Client.App;

/// <summary>
/// <see cref="IAccountPreferencesStore"/> 的生产实现：服务器目标与最近账号写入 daemon config，
/// 保存失败会如实返回给 L09 的连接流程，而不是被静默吞掉。
/// </summary>
public sealed class DaemonAccountPreferencesStore : IAccountPreferencesStore
{
    public string? ReadServerUrl() => DaemonConfig.Load().ServerUrl;

    public bool TryWriteServerUrl(string serverUrl, out string? error)
    {
        var config = DaemonConfig.Load();
        config.ServerUrl = serverUrl;
        return config.TrySave(out error);
    }

    public string? ReadVerifiedServerUrl() => DaemonConfig.Load().VerifiedServerUrl;

    public bool TryWriteVerifiedServerUrl(string serverUrl, out string? error)
    {
        var config = DaemonConfig.Load();
        config.VerifiedServerUrl = serverUrl;
        return config.TrySave(out error);
    }

    public string? ReadLastUsername(string serverUrl)
    {
        var config = DaemonConfig.Load();
        if (string.IsNullOrWhiteSpace(config.LastUsername)
            || !ServerUrlPolicy.AreSameTarget(config.LastUsernameServerUrl, serverUrl))
        {
            return null;
        }

        return config.LastUsername;
    }

    public bool TryWriteLastUsername(string serverUrl, string username, out string? error)
    {
        var config = DaemonConfig.Load();
        config.LastUsername = username;
        config.LastUsernameServerUrl = serverUrl;
        return config.TrySave(out error);
    }
}
