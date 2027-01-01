using System.IO;
using System.Text.Json;
using Pim.Client.Core.Models;

namespace Pim.Client.App;

public class DaemonConfig
{
    /// <summary>
    /// 用户已提交的服务器根地址。空串表示尚未完成 L09 首启配置；
    /// 实际请求仍由 <c>ApiClient</c> 在未配置时使用本机默认地址。
    /// </summary>
    public string ServerUrl { get; set; } = "";

    /// <summary>
    /// 已通过匿名版本探测的服务器目标。地址保存成功不代表 API 可用；
    /// 只有该值与 <see cref="ServerUrl"/> 逐路径一致时才允许显示登录页。
    /// </summary>
    public string VerifiedServerUrl { get; set; } = "";

    /// <summary>
    /// 当前匿名版本探测票据。每次目标提交都会发布新票据，旧窗口的迟到结果
    /// 只有票据仍匹配时才能写入或清除验证记录。
    /// </summary>
    public string ProbeTicket { get; set; } = "";

    /// <summary>发布 <see cref="ProbeTicket"/> 时绑定的服务器目标。</summary>
    public string ProbeTicketServerUrl { get; set; } = "";

    public bool AutoStart { get; set; } = true;
    public TrackerConfig Tracker { get; set; } = new();

    /// <summary>Windows 本机外观偏好。旧配置缺少该字段时默认跟随系统。</summary>
    public string AppearancePreference { get; set; } = "System";

    /// <summary>今日任务的本机排序方式，默认按截止时间排列。</summary>
    public string TodayTaskSortMode { get; set; } = "Due";

    /// <summary>最近一次成功登录的账号名，仅用于同一服务器目标的重新登录预填。</summary>
    public string LastUsername { get; set; } = "";

    public string LastUsernameServerUrl { get; set; } = "";

    /// <summary>
    /// 配置目录：测试/便携场景可用 <c>PIM_CONFIG_DIR</c> 指向一次性目录；
    /// 未设置时仍使用运行用户的 <c>%LOCALAPPDATA%\PIM</c>。
    /// </summary>
    private static string ResolveConfigDir()
    {
        var overridden = Environment.GetEnvironmentVariable("PIM_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return overridden;
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PIM");
    }

    public static DaemonConfig Load()
    {
        TryLoad(out var config, out _);
        return config;
    }

    public static bool TryLoad(out DaemonConfig config, out string? error)
    {
        try
        {
            var filePath = Path.Combine(ResolveConfigDir(), "config.json");
            if (File.Exists(filePath))
            {
                var json = File.ReadAllText(filePath);
                config = JsonSerializer.Deserialize<DaemonConfig>(json)
                    ?? throw new JsonException("Configuration document is empty.");
                error = null;
                return true;
            }

            config = new DaemonConfig();
            error = null;
            return true;
        }
        catch (Exception exception)
        {
            config = new DaemonConfig();
            error = exception.GetType().Name;
            return false;
        }
    }

    public bool TrySave(out string? error)
    {
        try
        {
            var dir = ResolveConfigDir();
            var filePath = Path.Combine(dir, "config.json");
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(this);
            var tmp = filePath + ".tmp";
            File.WriteAllText(tmp, json);
            // Atomic replace: move temp over target
            File.Move(tmp, filePath, overwrite: true);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void Save()
    {
        TrySave(out _);
    }
}
