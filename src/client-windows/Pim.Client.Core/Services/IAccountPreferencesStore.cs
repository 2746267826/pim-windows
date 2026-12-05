namespace Pim.Client.Core.Services;

/// <summary>一次探测结果提交的结局。迟到请求必须被识别为 <see cref="Stale"/> 而不是覆盖较新的状态。</summary>
public enum ProbeCommitOutcome
{
    Committed,
    Stale,
    Failed
}

/// <summary>
/// 账号入口需要持久化的最小偏好：已提交的服务器目标，以及与该目标绑定的最近登录账号。
/// 生产实现由 <c>DaemonConfig</c> 提供；测试使用内存实现，避免接触真实用户配置。
/// </summary>
public interface IAccountPreferencesStore
{
    string? ReadServerUrl();

    /// <summary>最近一次匿名版本探测通过的目标；必须与当前服务器目标逐路径一致。</summary>
    string? ReadVerifiedServerUrl();

    string? ReadLastUsername(string serverUrl);

    bool TryWriteLastUsername(string serverUrl, string username, out string? error);

    /// <summary>
    /// 状态窗口保存服务器目标：目标变更与旧验证记录的清除、当前探测票据的撤销
    /// 必须在同一提交边界内一次落盘。保存失败时磁盘保持原值，调用方不得切换运行目标。
    /// </summary>
    bool TrySaveServerTarget(
        string serverUrl,
        out bool targetChanged,
        out string? error);

    /// <summary>
    /// 把「服务器目标 + 旧目标验证记录的清除」作为一次持久化提交，并发布一枚新的探测票据。
    /// 保存失败时磁盘上的目标与验证记录都保持原值，调用方不得发起探测。
    /// </summary>
    bool TryCommitServerTargetAndBeginProbe(
        string serverUrl,
        out string probeTicket,
        out string? error);

    /// <summary>
    /// 仅当目标仍是当前目标、且票据仍是该目标最新探测票据时，才写入/清除验证记录。
    /// 过期票据返回 <see cref="ProbeCommitOutcome.Stale"/> 且不写盘。
    /// </summary>
    ProbeCommitOutcome TryCommitProbeResult(
        string serverUrl,
        string probeTicket,
        bool verified,
        out string? error);

    /// <summary>
    /// 与 <see cref="TryCommitProbeResult(string, string, bool, out string?)"/> 相同的提交，
    /// 但在同一提交边界内复查取消：等待配置锁或落盘前已取消的请求不得写入验证记录。
    /// 未覆盖该重载的测试存储使用默认实现，在调用旧重载前检查取消。
    /// </summary>
    ProbeCommitOutcome TryCommitProbeResult(
        string serverUrl,
        string probeTicket,
        bool verified,
        CancellationToken cancellationToken,
        out string? error)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return TryCommitProbeResult(serverUrl, probeTicket, verified, out error);
    }

    /// <summary>授权目标应用失败时，用一次持久化恢复旧目标与旧验证记录，并撤销候选票据。</summary>
    bool TryRestoreServerTarget(
        string serverUrl,
        string verifiedServerUrl,
        out string? error);
}
