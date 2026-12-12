using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace Pim.Client.Core.Services;

/// <summary>
/// Abstraction for schtasks execution to allow unit testing.
/// </summary>
public interface ISchtasksRunner
{
    (int ExitCode, string Output) Exec(params string[] args);
}

/// <summary>
/// Registered Task Scheduler state for a single task path.
/// A task that exists but is disabled must not be treated as enabled
/// for auto-start.
/// </summary>
public enum ScheduledTaskState
{
    Missing,
    Unknown,
    Disabled,
    Enabled,
}

/// <summary>
/// Whether schtasks can be executed and its output can be interpreted.
/// Unknown means the runner could not confirm the task scheduler state and
/// callers must not substitute the registry fallback.
/// </summary>
public enum SchtasksAvailability
{
    Available,
    Unavailable,
    Unknown,
}

/// <summary>
/// Exact exported definition of one scheduled task. Restoring this snapshot
/// puts back the action, arguments, triggers, principal and enabled state that
/// existed before an upgrade attempt.
/// </summary>
public sealed record ScheduledTaskSnapshot(
    string TaskPath,
    string Xml,
    ScheduledTaskState State);

/// <summary>
/// Default runner using schtasks.exe via Process.
/// </summary>
public sealed class DefaultSchtasksRunner : ISchtasksRunner
{
    // Tag runner failures so callers never mistake a wrapped .NET startup
    // exception for an executed schtasks "task not found" response.
    internal const string StartFailurePrefix = "PIM_SCHTASKS_START_FAILURE: ";

    public (int ExitCode, string Output) Exec(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var a in args)
                psi.ArgumentList.Add(a);

            using var p = Process.Start(psi);
            if (p is null) return (1, StartFailurePrefix + "failed to start schtasks");
            var err = p.StandardError.ReadToEndAsync();
            var outStr = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, outStr + err.GetAwaiter().GetResult());
        }
        catch (Exception ex)
        {
            return (1, StartFailurePrefix + ex.Message);
        }
    }
}

/// <summary>
/// Manages \PIM\ scheduled tasks for daemon and KeyStats.
/// Uses schtasks.exe; falls back gracefully on failure.
/// </summary>
public sealed class ScheduledTaskService
{
    public const string DaemonTaskPath = @"\PIM\PIM Daemon";
    public const string KeyStatsTaskPath = @"\PIM\PIM KeyStats";
    public const string LegacyTaskName = "PimKeyStats";
    public const string LegacyTaskFull = @"\PimKeyStats";

    private readonly ISchtasksRunner _runner;

    public ScheduledTaskService(ISchtasksRunner? runner = null)
    {
        _runner = runner ?? new DefaultSchtasksRunner();
    }

    public bool TaskExists(string taskPath)
    {
        return ProbeTaskExistence(taskPath) == TaskExistence.Exists;
    }

    /// <summary>
    /// Distinguishes missing, unknown, disabled and enabled task states.
    /// schtasks returns exit code 0 for both existing-enabled and existing-disabled
    /// tasks, so the task XML's Settings/Enabled value is authoritative. If the
    /// XML query is unavailable, a successful plain query only proves existence,
    /// which is reported as Unknown and must never be treated as enabled.
    /// </summary>
    public ScheduledTaskState GetTaskState(string taskPath)
    {
        var (code, output) = _runner.Exec("/query", "/tn", taskPath, "/xml");
        if (code != 0)
        {
            // Some hosts do not support the XML query form. Existence alone
            // cannot distinguish enabled from disabled, so do not claim enabled.
            // Only an explicit "task not found" response proves the task is
            // missing; access-denied and other query failures stay Unknown.
            return ProbeTaskExistence(taskPath) == TaskExistence.Missing
                ? ScheduledTaskState.Missing
                : ScheduledTaskState.Unknown;
        }

        return IsTaskDisabled(output)
            ? ScheduledTaskState.Disabled
            : ScheduledTaskState.Enabled;
    }

    private enum TaskExistence
    {
        Missing,
        Unknown,
        Exists,
    }

    private TaskExistence ProbeTaskExistence(string taskPath)
    {
        var (code, output) = _runner.Exec("/query", "/tn", taskPath);
        if (code == 0)
        {
            return TaskExistence.Exists;
        }

        if (LooksLikeTaskNotFound(output)) return TaskExistence.Missing;
        if (_runner is not DefaultSchtasksRunner || !OperatingSystem.IsWindows()
            || LooksLikeProcessStartFailure(output)) return TaskExistence.Unknown;
        return ProbeRegisteredTask(taskPath);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static TaskExistence ProbeRegisteredTask(string taskPath)
    {
        object? service = null, root = null, task = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null || (service = Activator.CreateInstance(type)) is null) return TaskExistence.Unknown;
            ((dynamic)service).Connect();
            root = ((dynamic)service).GetFolder(@"\");
            try
            {
                task = ((dynamic)root).GetTask(taskPath);
                return task is null ? TaskExistence.Unknown : TaskExistence.Exists;
            }
            catch (Exception error) when (error.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070003))
            {
                return TaskExistence.Missing;
            }
        }
        catch (Exception)
        {
            return TaskExistence.Unknown;
        }
        finally
        {
            foreach (var value in new[] { task, root, service })
                if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }
    }

    private static bool LooksLikeTaskNotFound(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        if (LooksLikeProcessStartFailure(output))
        {
            return false;
        }

        // Only explicit task-absence evidence may prove a missing task.
        // Service 1060, logon-session 1312 and similar errors also contain
        // "does not exist" but describe other objects, so they stay Unknown.
        if (output.Contains("cannot find the file specified", StringComparison.OrdinalIgnoreCase)
            || output.Contains("no such task", StringComparison.OrdinalIgnoreCase)
            || output.Contains("找不到指定的文件", StringComparison.Ordinal)
            || output.Contains("找不到任务", StringComparison.Ordinal)
            || output.Contains("任务不存在", StringComparison.Ordinal))
        {
            return true;
        }

        // "The task \"...\" does not exist." explicitly names the task.
        return output.Contains("task", StringComparison.OrdinalIgnoreCase)
            && (output.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
                || output.Contains("not exist", StringComparison.OrdinalIgnoreCase));
    }

    private static bool LooksLikeProcessStartFailure(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        return output.StartsWith(
                   DefaultSchtasksRunner.StartFailurePrefix,
                   StringComparison.Ordinal)
            || output.Contains(
                "An error occurred trying to start process 'schtasks'",
                StringComparison.OrdinalIgnoreCase)
            || output.Contains("failed to start schtasks", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeModuleLoadFailure(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        return output.Contains(
                   "specified module could not be found",
                   StringComparison.OrdinalIgnoreCase)
            || output.Contains("找不到指定的模块", StringComparison.Ordinal);
    }

    public bool IsAvailable()
        => GetAvailability() == SchtasksAvailability.Available;

    /// <summary>
    /// Probes schtasks availability. An executed schtasks that reports a
    /// missing executable is unavailable; a runner startup/execution failure
    /// is unknown and must not be treated as a confirmed scheduler state.
    /// </summary>
    public SchtasksAvailability GetAvailability()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                return SchtasksAvailability.Unavailable;
            }

            var sysDir = Environment.SystemDirectory;
            if (!string.IsNullOrEmpty(sysDir))
            {
                var exe = Path.Combine(sysDir, "schtasks.exe");
                if (!File.Exists(exe)) return SchtasksAvailability.Unavailable;
            }

            // A present executable can still fail to start (PATH, job or
            // security restrictions), so probe through the runner instead
            // of treating file existence as availability.
            var (exitCode, output) = _runner.Exec("/query", "/fo", "LIST", "/v");
            // A zero-exit listing is a successful execution even when a task
            // name or detail contains startup-failure or missing-file words.
            if (exitCode == 0) return SchtasksAvailability.Available;
            if (LooksLikeProcessStartFailure(output)) return SchtasksAvailability.Unknown;
            // Windows 126 reports that a module could not be loaded. That is a
            // tool failure, not proof that Task Scheduler is absent, so it must
            // not enable the registry fallback.
            if (LooksLikeModuleLoadFailure(output)) return SchtasksAvailability.Unknown;
            // If runner reports "not found" or file missing, treat as unavailable
            if (!string.IsNullOrEmpty(output) && output.Contains("not found", StringComparison.OrdinalIgnoreCase))
                return SchtasksAvailability.Unavailable;
            if (!string.IsNullOrEmpty(output)
                && output.Contains("No such file", StringComparison.OrdinalIgnoreCase))
            {
                return SchtasksAvailability.Unavailable;
            }
            // Even if no tasks, schtasks returns 0 or 1 but is available
            return SchtasksAvailability.Available;
        }
        catch
        {
            return SchtasksAvailability.Unknown;
        }
    }

    public bool TryCreateDaemonTask(string exePath)
    {
        return TryCreateTask(DaemonTaskPath, AppLaunchCommand.BackgroundCommandLine(exePath), "highest");
    }

    public bool TryCreateKeyStatsTask(string exePath)
    {
        return TryCreateTask(KeyStatsTaskPath, $"\"{exePath}\"", "highest");
    }

    private bool TryCreateTask(string taskPath, string quotedTr, string runLevel)
    {
        // Try with delay first (Win8+), then without
        var withDelay = new[] { "/create", "/tn", taskPath, "/tr", quotedTr, "/sc", "onlogon", "/rl", runLevel, "/f", "/delay", "0000:10" };
        var (code, _) = _runner.Exec(withDelay);
        if (code == 0) return true;

        var withoutDelay = new[] { "/create", "/tn", taskPath, "/tr", quotedTr, "/sc", "onlogon", "/rl", runLevel, "/f" };
        var (code2, _) = _runner.Exec(withoutDelay);
        return code2 == 0;
    }

    public bool TryDeleteTask(string taskPath)
    {
        var (code, _) = _runner.Exec("/delete", "/tn", taskPath, "/f");
        return code == 0;
    }

    public bool TryDisableTask(string taskPath)
    {
        var (code, _) = _runner.Exec("/change", "/tn", taskPath, "/disable");
        return code == 0;
    }

    public bool TryRunTask(string taskPath)
    {
        var (code, _) = _runner.Exec("/run", "/tn", taskPath);
        return code == 0;
    }

    public bool TryRunKeyStatsTask()
    {
        return TryRunTask(KeyStatsTaskPath);
    }

    /// <summary>
    /// Export the full task XML before mutating an existing task. Returns null
    /// when the task cannot be read, so callers never claim a rollback they
    /// cannot perform.
    /// </summary>
    public ScheduledTaskSnapshot? TryCaptureTaskSnapshot(string taskPath)
    {
        try
        {
            var (code, output) = _runner.Exec("/query", "/tn", taskPath, "/xml");
            if (code != 0) return null;
            var xml = output.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
            if (xml.Length == 0 || !xml.Contains("<Task", StringComparison.Ordinal)) return null;
            return new ScheduledTaskSnapshot(
                taskPath,
                xml,
                IsTaskDisabled(xml) ? ScheduledTaskState.Disabled : ScheduledTaskState.Enabled);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Restore a captured task XML and confirm the resulting enabled state.
    /// schtasks imports XML only from a Unicode file, so the snapshot is written
    /// with a UTF-16 LE BOM into a disposable temp file.
    /// </summary>
    public bool TryRestoreTaskSnapshot(ScheduledTaskSnapshot snapshot)
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"pim-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(path, snapshot.Xml, Encoding.Unicode);
            var (code, _) = _runner.Exec(
                "/create",
                "/tn", snapshot.TaskPath,
                "/xml", path,
                "/f");
            if (code != 0) return false;
            var restored = GetTaskState(snapshot.TaskPath);
            return restored == snapshot.State;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    public bool EnsureDaemonTask(string exePath)
    {
        // /create with /f overwrites existing, so this is idempotent
        return TryCreateDaemonTask(exePath);
    }

    public bool EnsureKeyStatsTask(string exePath)
    {
        return TryCreateKeyStatsTask(exePath);
    }

    public void CleanupLegacyTasks()
    {
        TryDeleteTask(LegacyTaskName);
        TryDeleteTask(LegacyTaskFull);
    }

    public bool IsDaemonTaskRegistered()
    {
        return GetTaskState(DaemonTaskPath) == ScheduledTaskState.Enabled;
    }

    public bool IsKeyStatsTaskRegistered()
    {
        return TaskExists(KeyStatsTaskPath);
    }

    public bool? HasDaemonBackgroundArgument(string executable)
    {
        var (code, output) = _runner.Exec("/query", "/tn", DaemonTaskPath, "/xml");
        if (code != 0) return null;
        var text = output.Replace("\0", string.Empty, StringComparison.Ordinal);
        var start = text.IndexOf('<');
        if (start < 0) return null;
        try
        {
            var task = XDocument.Parse(text[start..]).Root;
            if (task is null) return null;
            var ns = task.Name.Namespace;
            var actions = task.Element(ns + "Actions")?.Elements().ToArray();
            if (actions is not [{ } action] || action.Name != ns + "Exec"
                || !string.Equals(action.Element(ns + "Command")?.Value.Trim('"'), executable,
                    StringComparison.OrdinalIgnoreCase))
                return null;
            var arguments = action.Element(ns + "Arguments")?.Value.Trim();
            if (string.IsNullOrEmpty(arguments)) return false;
            return string.Equals(arguments, AppLaunchCommand.BackgroundArgument, StringComparison.OrdinalIgnoreCase)
                ? true : null;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static bool IsTaskDisabled(string xmlOutput)
    {
        if (string.IsNullOrWhiteSpace(xmlOutput))
        {
            return false;
        }

        // Redirected schtasks XML can arrive as UTF-16 bytes decoded into a
        // single-byte string; removing NULs keeps the ASCII tags/values intact.
        var normalized = xmlOutput.Replace("\0", string.Empty, StringComparison.Ordinal);
        try
        {
            var document = XDocument.Parse(normalized);
            var enabledValue = document.Descendants()
                .FirstOrDefault(element =>
                    element.Name.LocalName == "Enabled"
                    && element.Parent?.Name.LocalName == "Settings")
                ?.Value;
            return bool.TryParse(enabledValue?.Trim(), out var enabled) && !enabled;
        }
        catch
        {
            return normalized.Contains(
                "<Enabled>false</Enabled>",
                StringComparison.OrdinalIgnoreCase);
        }
    }
}
