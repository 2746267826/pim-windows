using Pim.Client.Core.Services;

namespace Pim.Client.App;

/// <summary>
/// <see cref="IAccountPreferencesStore"/> 的生产实现：服务器目标与最近账号写入 daemon config，
/// 保存失败会如实返回给 L09 的连接流程，而不是被静默吞掉。
///
/// 所有读-改-写都在同一进程锁内完成：目标与验证记录一次落盘，探测票据的发布与校验
/// 也以磁盘配置为准，因此同进程内不同登录窗口建立的协调器共享同一套 CAS 语义。
/// </summary>
public sealed class DaemonAccountPreferencesStore : IAccountPreferencesStore
{
    private static readonly object ConfigGate = new();

    public string? ReadServerUrl()
    {
        lock (ConfigGate)
        {
            return DaemonConfig.Load().ServerUrl;
        }
    }

    public string? ReadVerifiedServerUrl()
    {
        lock (ConfigGate)
        {
            return DaemonConfig.Load().VerifiedServerUrl;
        }
    }

    public string? ReadLastUsername(string serverUrl)
    {
        lock (ConfigGate)
        {
            var config = DaemonConfig.Load();
            if (string.IsNullOrWhiteSpace(config.LastUsername)
                || !ServerUrlPolicy.AreSameTarget(config.LastUsernameServerUrl, serverUrl))
            {
                return null;
            }

            return config.LastUsername;
        }
    }

    public bool TryWriteLastUsername(string serverUrl, string username, out string? error)
    {
        lock (ConfigGate)
        {
            var config = DaemonConfig.Load();
            config.LastUsername = username;
            config.LastUsernameServerUrl = serverUrl;
            return config.TrySave(out error);
        }
    }

    /// <summary>
    /// 保存开机自启开关。必须与服务器目标、验证记录和探测票据共用同一配置提交边界，
    /// 否则在途探测持有的旧整文件快照会在落盘时覆盖用户刚保存的值。
    /// </summary>
    public bool TrySaveAutoStart(bool enabled, out string? error)
    {
        lock (ConfigGate)
        {
            var config = DaemonConfig.Load();
            config.AutoStart = enabled;
            return config.TrySave(out error);
        }
    }

    internal string ReadAppearancePreference()
    {
        lock (ConfigGate)
        {
            return DaemonConfig.Load().AppearancePreference;
        }
    }

    internal bool TrySaveAppearancePreference(
        AppearancePreference preference,
        out string? error)
    {
        lock (ConfigGate)
        {
            var config = DaemonConfig.Load();
            config.AppearancePreference = AppearancePreferenceValues.ToStorageValue(preference);
            return config.TrySave(out error);
        }
    }

    public bool TrySaveServerTarget(
        string serverUrl,
        out bool targetChanged,
        out string? error)
    {
        lock (ConfigGate)
        {
            var config = DaemonConfig.Load();
            targetChanged = string.IsNullOrWhiteSpace(config.ServerUrl)
                || !ServerUrlPolicy.AreSameTarget(config.ServerUrl, serverUrl);

            config.ServerUrl = serverUrl;
            if (targetChanged)
            {
                config.VerifiedServerUrl = "";
            }

            // 用户显式保存目标即撤销所有在途探测：旧窗口的迟到结果不得再写验证记录。
            config.ProbeTicket = "";
            config.ProbeTicketServerUrl = "";

            if (!config.TrySave(out error))
            {
                targetChanged = false;
                return false;
            }

            return true;
        }
    }

    public bool TryCommitServerTargetAndBeginProbe(
        string serverUrl,
        out string probeTicket,
        out string? error)
    {
        lock (ConfigGate)
        {
            var config = DaemonConfig.Load();
            var targetChanged = string.IsNullOrWhiteSpace(config.ServerUrl)
                || !ServerUrlPolicy.AreSameTarget(config.ServerUrl, serverUrl);
            var ticket = Guid.NewGuid().ToString("N");

            config.ServerUrl = serverUrl;
            if (targetChanged)
            {
                config.VerifiedServerUrl = "";
            }

            config.ProbeTicket = ticket;
            config.ProbeTicketServerUrl = serverUrl;

            if (!config.TrySave(out error))
            {
                probeTicket = "";
                return false;
            }

            probeTicket = ticket;
            return true;
        }
    }

    public ProbeCommitOutcome TryCommitProbeResult(
        string serverUrl,
        string probeTicket,
        bool verified,
        out string? error)
        => TryCommitProbeResult(
            serverUrl,
            probeTicket,
            verified,
            CancellationToken.None,
            out error);

    public ProbeCommitOutcome TryCommitProbeResult(
        string serverUrl,
        string probeTicket,
        bool verified,
        CancellationToken cancellationToken,
        out string? error)
    {
        lock (ConfigGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var config = DaemonConfig.Load();
            var ticketIsCurrent = ServerUrlPolicy.AreSameTarget(config.ServerUrl, serverUrl)
                && string.Equals(config.ProbeTicket, probeTicket, StringComparison.Ordinal)
                && ServerUrlPolicy.AreSameTarget(config.ProbeTicketServerUrl, serverUrl);
            if (!ticketIsCurrent)
            {
                error = null;
                return ProbeCommitOutcome.Stale;
            }

            cancellationToken.ThrowIfCancellationRequested();
            config.VerifiedServerUrl = verified ? serverUrl : "";
            config.ProbeTicket = "";
            config.ProbeTicketServerUrl = "";
            return config.TrySave(out error)
                ? ProbeCommitOutcome.Committed
                : ProbeCommitOutcome.Failed;
        }
    }

    public bool TryRestoreServerTarget(
        string serverUrl,
        string verifiedServerUrl,
        out string? error)
    {
        lock (ConfigGate)
        {
            var config = DaemonConfig.Load();
            config.ServerUrl = serverUrl;
            config.VerifiedServerUrl = verifiedServerUrl;
            config.ProbeTicket = "";
            config.ProbeTicketServerUrl = "";
            return config.TrySave(out error);
        }
    }
}
