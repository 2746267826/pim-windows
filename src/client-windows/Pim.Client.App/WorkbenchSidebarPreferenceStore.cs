using System.IO;
using System.Text;

namespace Pim.Client.App;

internal sealed class WorkbenchSidebarPreferenceStore
{
    private static readonly object FileGate = new();
    private readonly string _path;

    public WorkbenchSidebarPreferenceStore(string? path = null)
    {
        _path = path ?? DefaultPath;
    }

    public static string DefaultPath
    {
        get
        {
            var root = Environment.GetEnvironmentVariable("PIM_CONFIG_DIR");
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PIM");
            }

            return Path.Combine(root, "workspace", "sidebar.state");
        }
    }

    public bool TryReadCollapsed(out bool collapsed, out string? error)
    {
        lock (FileGate)
        {
            collapsed = false;
            error = null;
            if (!File.Exists(_path))
            {
                return true;
            }

            try
            {
                collapsed = string.Equals(
                    File.ReadAllText(_path, Encoding.UTF8).Trim(),
                    "collapsed",
                    StringComparison.OrdinalIgnoreCase);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex.GetType().Name;
                return false;
            }
        }
    }

    public bool TrySaveCollapsed(bool collapsed, out string? error)
    {
        lock (FileGate)
        {
            error = null;
            var temporaryPath = _path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                var parentDirectory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrWhiteSpace(parentDirectory))
                {
                    Directory.CreateDirectory(parentDirectory);
                }

                File.WriteAllText(
                    temporaryPath,
                    collapsed ? "collapsed" : "expanded",
                    Encoding.UTF8);
                File.Move(temporaryPath, _path, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex.GetType().Name;
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(temporaryPath))
                    {
                        File.Delete(temporaryPath);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }
}
