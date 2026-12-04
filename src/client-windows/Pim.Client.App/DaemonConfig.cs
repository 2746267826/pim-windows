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

    public bool AutoStart { get; set; } = true;
    public TrackerConfig Tracker { get; set; } = new();

    /// <summary>最近一次成功登录的账号名，仅用于同一服务器目标的重新登录预填。</summary>
    public string LastUsername { get; set; } = "";

    public string LastUsernameServerUrl { get; set; } = "";

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PIM");
    private static readonly string FilePath = Path.Combine(Dir, "config.json");

    public static DaemonConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                return JsonSerializer.Deserialize<DaemonConfig>(json) ?? new();
            }
        }
        catch { }
        return new();
    }

    public bool TrySave(out string? error)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var json = JsonSerializer.Serialize(this);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);
            // Atomic replace: move temp over target
            File.Move(tmp, FilePath, overwrite: true);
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
