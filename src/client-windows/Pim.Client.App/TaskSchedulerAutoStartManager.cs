using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Pim.Client.App.Services;
using Pim.Client.Core.Services;

namespace Pim.Client.App;

/// <summary>
/// Manages auto-start via Task Scheduler (\PIM\PIM Daemon + \PIM\PIM KeyStats),
/// with legacy HKCU\Run cleanup and graceful fallback to registry when not elevated.
/// </summary>
public static class TaskSchedulerAutoStartManager
{
    public const string DaemonTaskPath = ScheduledTaskService.DaemonTaskPath;
    public const string KeyStatsTaskPath = ScheduledTaskService.KeyStatsTaskPath;
    public const string LegacyTaskName = ScheduledTaskService.LegacyTaskName;

    // Test hook: inject custom runner
    internal static ISchtasksRunner? TestRunner { get; set; }

    // Test hook: exercise the production availability probe instead of the
    // in-process TestRunner shortcut. Null/false in production; tests install
    // and restore it in try/finally.
    internal static bool? TestProbeSchtasksAvailability { get; set; }

    // Test seams: WPF tests exercise the real schtasks query/delete/create
    // state machine through TestRunner, but registry writes and reads must
    // stay off the real HKCU/HKLM. Null in production; tests install and
    // restore them in try/finally.
    internal static Action<bool>? TestSetRegistry { get; set; }
    internal static Func<bool>? TestIsRegistryRegistered { get; set; }
    internal static Func<RegistryAutoStartSnapshot?>? TestReadRegistryAutoStart { get; set; }
    internal static Func<RegistryAutoStartSnapshot, bool>? TestWriteRegistryAutoStart { get; set; }
    internal static Action? TestCleanLegacyRunEntries { get; set; }

    // Low-level registry read seam: when installed, the production read
    // still performs OpenSubKey -> GetValueNames -> GetValueKind -> GetValue
    // -> GetValueKind in that order, but each RegistryKey operation is
    // delegated to the test instead of a real HKCU key. Null in production.
    internal static class TestRegistryKeyReader
    {
        internal static Func<object?>? TestOpenSubKey { get; set; }
        internal static Func<string[]>? TestGetValueNames { get; set; }
        internal static Func<RegistryValueKind>? TestGetValueKind { get; set; }
        internal static Func<object?>? TestGetValue { get; set; }
    }

    // Test seam: point the daemon action at a byte-identical copy whose path
    // contains spaces without moving the test host. Null in production.
    internal static string? TestExecutablePath { get; set; }

    private static ScheduledTaskService CreateService()
        => new ScheduledTaskService(TestRunner);

    private static string ExecutablePath
    {
        get
        {
            var path = TestExecutablePath ?? Environment.ProcessPath ?? "";
            return path;
        }
    }

    private static string KeyStatsExePath
    {
        get
        {
            var dir = Path.GetDirectoryName(ExecutablePath) ?? AppDomain.CurrentDomain.BaseDirectory;
            return Path.Combine(dir, KeyStatsProcessManager.ExeFileName);
        }
    }

    /// <summary>
    /// Whether the daemon task exists and is enabled. A manually disabled task
    /// still answers <c>schtasks /query</c> with exit code 0, so this must read
    /// the task's Enabled setting instead of relying on the exit code alone.
    /// </summary>
    public static bool IsRegistered => GetState() == ScheduledTaskState.Enabled;

    /// <summary>
    /// Current daemon-task state. When Task Scheduler is unavailable the
    /// registry fallback can report only enabled or disabled; query failures
    /// while schtasks is available remain unknown instead of becoming false.
    /// </summary>
    public static ScheduledTaskState GetState()
    {
        try
        {
            var svc = CreateService();
            var availability = GetSchtasksAvailability(svc);
            if (availability == SchtasksAvailability.Unknown)
            {
                Logger.Warn(
                    "Unable to confirm schtasks availability; auto-start state is unknown.");
                return ScheduledTaskState.Unknown;
            }

            if (availability == SchtasksAvailability.Available)
            {
                return svc.GetTaskState(DaemonTaskPath);
            }

            return GetRegistryState();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to query auto-start task state: {ex.Message}");
            return ScheduledTaskState.Unknown;
        }
    }

    /// <summary>
    /// Set or clear auto-start. Returns true if operation succeeded via tasks or registry fallback.
    /// New design: only \PIM\PIM Daemon (HIGHEST), KeyStats runs as child process inheriting privilege.
    /// When enabled, ensures daemon exists and cleans legacy KeyStats task/registry entries.
    /// When disabled, deletes an enabled daemon task (an already-disabled task is
    /// left as disabled) and cleans all.
    /// </summary>
    public static bool Set(bool enabled)
    {
        try
        {
            var svc = CreateService();
            var availability = GetSchtasksAvailability(svc);
            if (availability == SchtasksAvailability.Unknown)
            {
                Logger.Warn(
                    $"Unable to confirm schtasks availability; refusing Set({enabled}) "
                    + "and registry fallback.");
                return false;
            }

            bool schtasksAvailable = availability == SchtasksAvailability.Available;

            if (enabled)
            {
                if (schtasksAvailable)
                {
                    bool daemonEnabled = false;
                    try { daemonEnabled = svc.IsDaemonTaskRegistered(); } catch { }

                    var background = daemonEnabled ? svc.HasDaemonBackgroundArgument(ExecutablePath) : false;
                    if (background is null)
                    {
                        Logger.Warn("Cannot verify the existing daemon logon action; leaving it untouched.");
                        return false;
                    }
                    if (background == true)
                    {
                        // Already registered, clean legacy KeyStats artifacts
                        try { svc.TryDeleteTask(KeyStatsTaskPath); } catch { }
                        try { svc.CleanupLegacyTasks(); } catch { }
                        CleanLegacyRunEntries();
                        return true;
                    }

                    bool daemonOk = svc.TryCreateDaemonTask(ExecutablePath);
                    // Ensure legacy KeyStats task removed
                    try { svc.TryDeleteTask(KeyStatsTaskPath); } catch { }
                    try { svc.CleanupLegacyTasks(); } catch { }
                    CleanLegacyRunEntries();

                    if (daemonOk)
                        return true;

                    Logger.Warn($"Failed to create daemon scheduled task (exit non-zero), need elevation.");
                    return false;
                }
                // schtasks not available (non-Windows): fallback to registry
                if (!SetRegistry(true)) return false;
                try { svc.TryDeleteTask(KeyStatsTaskPath); } catch { }
                try { svc.CleanupLegacyTasks(); } catch { }
                CleanLegacyKeyStatsOnly();
                return true;
            }
            else
            {
                if (schtasksAvailable)
                {
                    var daemonState = ScheduledTaskState.Unknown;
                    try { daemonState = svc.GetTaskState(DaemonTaskPath); } catch { }
                    if (daemonState is ScheduledTaskState.Missing or ScheduledTaskState.Disabled)
                    {
                        try { svc.TryDeleteTask(KeyStatsTaskPath); } catch { }
                        try { svc.CleanupLegacyTasks(); } catch { }
                        CleanLegacyRunEntries();
                        return SetRegistry(false);
                    }

                    var daemonClosed = false;
                    if (daemonState == ScheduledTaskState.Enabled)
                    {
                        svc.TryDeleteTask(DaemonTaskPath);
                        var afterDelete = ScheduledTaskState.Unknown;
                        try { afterDelete = svc.GetTaskState(DaemonTaskPath); } catch { }
                        daemonClosed = afterDelete is ScheduledTaskState.Missing
                            or ScheduledTaskState.Disabled;

                        if (!daemonClosed)
                        {
                            daemonClosed = svc.TryDisableTask(DaemonTaskPath);
                        }
                    }
                    else
                    {
                        // An unreadable XML state still lets schtasks disable an
                        // existing task explicitly. Its success exit code is the
                        // confirmation; without it, do not claim the task closed.
                        daemonClosed = svc.TryDisableTask(DaemonTaskPath);
                    }

                    try { svc.TryDeleteTask(KeyStatsTaskPath); } catch { }
                    try { svc.CleanupLegacyTasks(); } catch { }
                    CleanLegacyRunEntries();
                    if (daemonClosed)
                    {
                        return SetRegistry(false);
                    }

                    Logger.Warn(
                        $"Failed to confirm daemon scheduled task disabled (state={daemonState}, maybe elevation required)");
                    return false;
                }
                if (!SetRegistry(false)) return false;
                CleanLegacyRunEntries();
                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"TaskSchedulerAutoStartManager.Set({enabled}) failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Sync current config to system (idempotent). Used at startup.
    /// </summary>
    public static void Sync(bool enabled)
    {
        // Best-effort; don't throw
        try { Set(enabled); } catch (Exception ex) { Logger.Warn($"Sync auto-start failed: {ex.Message}"); }
    }

    public static bool TryRunKeyStatsTask()
    {
        try
        {
            var svc = CreateService();
            if (GetSchtasksAvailability(svc) != SchtasksAvailability.Available) return false;
            if (!svc.IsKeyStatsTaskRegistered()) return false;
            return svc.TryRunTask(KeyStatsTaskPath);
        }
        catch (Exception ex)
        {
            Logger.Warn($"TryRunKeyStatsTask failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Capture the complete daemon task definition before an enable/disable
    /// attempt may upgrade or replace it. Null means the task could not be
    /// exported and a failed configuration write must report the rollback as
    /// unverified instead of calling Set() on the already-upgraded task.
    /// </summary>
    internal static ScheduledTaskSnapshot? TryCaptureDaemonTaskSnapshot()
    {
        try
        {
            var svc = CreateService();
            if (GetSchtasksAvailability(svc) != SchtasksAvailability.Available) return null;
            return svc.TryCaptureTaskSnapshot(DaemonTaskPath);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to capture daemon task snapshot: {ex.Message}");
            return null;
        }
    }

    internal readonly record struct RegistryAutoStartSnapshot(
        bool Exists,
        string? Value,
        RegistryValueKind Kind)
    {
        public static RegistryAutoStartSnapshot Existing(
            string value,
            RegistryValueKind kind)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (!IsSupportedRegistryValueKind(kind))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(kind),
                    kind,
                    "Only registry string values can be restored as auto-start commands.");
            }

            return new RegistryAutoStartSnapshot(
                Exists: true,
                Value: value,
                Kind: kind);
        }

        public static RegistryAutoStartSnapshot Existing(string value)
            => Existing(value, RegistryValueKind.String);

        public static RegistryAutoStartSnapshot Absent
            => new(
                Exists: false,
                Value: null,
                Kind: RegistryValueKind.None);
    }

    /// <summary>
    /// Capture the registry auto-start registration when the registry fallback
    /// is the active backend. Null means either the task scheduler is active or
    /// the registration could not be read, so a later rollback must not pretend
    /// it restored the original state.
    /// </summary>
    internal static RegistryAutoStartSnapshot? TryCaptureRegistryAutoStartSnapshot()
    {
        try
        {
            var svc = CreateService();
            if (GetSchtasksAvailability(svc) != SchtasksAvailability.Unavailable)
            {
                return null;
            }

            return ReadRegistryAutoStartSnapshot();
        }
        catch (Exception ex)
        {
            Logger.Warn(
                $"Failed to capture registry auto-start snapshot: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Restore and re-read the registry auto-start registration captured
    /// before the change. False means the registry backend is no longer active
    /// or the registration could not be confirmed back to its original value.
    /// </summary>
    internal static bool TryRestoreRegistryAutoStartSnapshot(
        RegistryAutoStartSnapshot snapshot)
    {
        try
        {
            var svc = CreateService();
            if (GetSchtasksAvailability(svc) != SchtasksAvailability.Unavailable)
            {
                return false;
            }

            if (!IsValidRegistrySnapshot(snapshot))
            {
                return false;
            }

            if (!TryWriteRegistryAutoStartSnapshot(snapshot))
            {
                return false;
            }

            return ReadRegistryAutoStartSnapshot() is { } after
                && RegistrySnapshotsEqual(snapshot, after);
        }
        catch (Exception ex)
        {
            Logger.Warn(
                $"Failed to restore registry auto-start snapshot: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Restore and re-read the exact daemon task definition captured before
    /// the change. False means at least one field or the enabled state could
    /// not be confirmed back to its original value.
    /// </summary>
    internal static bool TryRestoreDaemonTaskSnapshot(ScheduledTaskSnapshot snapshot)
    {
        try
        {
            var svc = CreateService();
            if (GetSchtasksAvailability(svc) != SchtasksAvailability.Available) return false;
            return svc.TryRestoreTaskSnapshot(snapshot);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to restore daemon task snapshot: {ex.Message}");
            return false;
        }
    }

    internal static bool IsSchtasksAvailable(ScheduledTaskService svc)
        => GetSchtasksAvailability(svc) == SchtasksAvailability.Available;

    internal static SchtasksAvailability GetSchtasksAvailability(ScheduledTaskService svc)
    {
        try
        {
            if (TestRunner != null && TestProbeSchtasksAvailability != true)
                return SchtasksAvailability.Available;
            return svc.GetAvailability();
        }
        catch
        {
            return SchtasksAvailability.Unknown;
        }
    }

    private static ScheduledTaskState GetRegistryState()
    {
        if (ReadRegistryAutoStartSnapshot() is not { } snapshot)
        {
            Logger.Warn(
                "Failed to read registry auto-start state; state is unknown.");
            return ScheduledTaskState.Unknown;
        }

        return snapshot.Exists
            && AppLaunchCommand.IsDaemonRunEntry(
                ResolveRegistryCommand(snapshot),
                ExecutablePath)
            ? ScheduledTaskState.Enabled
            : ScheduledTaskState.Disabled;
    }

    private static string? ResolveRegistryCommand(
        RegistryAutoStartSnapshot snapshot)
        => snapshot.Exists
            && snapshot.Kind == RegistryValueKind.ExpandString
                ? Environment.ExpandEnvironmentVariables(snapshot.Value!)
                : snapshot.Value;

    private static RegistryAutoStartSnapshot? ReadRegistryAutoStartSnapshot()
    {
        try
        {
            // The low-level seam must win over the snapshot-level seam:
            // new regressions exercise the production OpenSubKey ->
            // GetValueNames -> GetValueKind -> GetValue order itself, so a
            // snapshot fake installed by the same scope must not short-circuit
            // it. Historical snapshot-only tests clear the low-level seam in
            // Dispose and keep using TestReadRegistryAutoStart.
            var testOpenSubKey = TestRegistryKeyReader.TestOpenSubKey;
            if (testOpenSubKey is not null)
            {
                return ReadRegistryAutoStartSnapshotThroughSeam(testOpenSubKey);
            }

            var exactTest = TestReadRegistryAutoStart;
            if (exactTest is not null)
            {
                return NormalizeRegistrySnapshot(exactTest());
            }

            var registeredTest = TestIsRegistryRegistered;
            if (registeredTest is not null)
            {
                return registeredTest()
                    ? RegistryAutoStartSnapshot.Existing(
                        AppLaunchCommand.BackgroundCommandLine(ExecutablePath))
                    : RegistryAutoStartSnapshot.Absent;
            }

            const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
            using var key = Registry.CurrentUser.OpenSubKey(run);
            if (key is null)
            {
                // No Run subkey is the same proved-absence outcome as a subkey
                // without PIM: the value itself cannot exist under a missing key.
                return RegistryAutoStartSnapshot.Absent;
            }

            // GetValue(name, null, ...) cannot be used for existence evidence:
            // unsupported types and some native query failures return the
            // supplied default. Prove presence first from the value names,
            // then classify the value before reading its contents backwards.
            string[] valueNames;
            try
            {
                valueNames = key.GetValueNames();
            }
            catch (Exception ex)
            {
                Logger.Warn(
                    $"Failed to enumerate registry auto-start values: {ex.Message}");
                return null;
            }

            if (!valueNames.Contains(
                    "PIM",
                    StringComparer.OrdinalIgnoreCase))
            {
                // The key exists and its value-name enumeration proves PIM is
                // absent. Do not fall through to the default-valued GetValue.
                return RegistryAutoStartSnapshot.Absent;
            }

            RegistryValueKind kind;
            try
            {
                kind = key.GetValueKind("PIM");
            }
            catch (Exception ex)
            {
                Logger.Warn(
                    $"Failed to read registry auto-start value kind: {ex.Message}");
                return null;
            }

            if (!IsSupportedRegistryValueKind(kind))
            {
                Logger.Warn(
                    $"Registry auto-start value has unsupported kind {kind}.");
                return null;
            }

            object? value;
            try
            {
                value = key.GetValue(
                    "PIM",
                    null,
                    RegistryValueOptions.DoNotExpandEnvironmentNames);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to read registry auto-start value: {ex.Message}");
                return null;
            }

            if (value is not string commandLine
                || string.IsNullOrWhiteSpace(commandLine))
            {
                // PIM was present but its contents could not be obtained as a
                // non-empty command. A null/non-string here is a read failure,
                // not evidence of absence.
                Logger.Warn(
                    "Registry auto-start value could not be read as a command string.");
                return null;
            }

            try
            {
                // Re-check presence and kind after reading the text. The value
                // could have been replaced or deleted between the enumeration
                // and GetValue calls; any drift is unknown rather than absent.
                RegistryValueKind afterKind;
                try
                {
                    afterKind = key.GetValueKind("PIM");
                }
                catch (ArgumentException)
                {
                    Logger.Warn(
                        "Registry auto-start value disappeared during read.");
                    return null;
                }

                if (afterKind != kind)
                {
                    Logger.Warn(
                        $"Registry auto-start value kind changed during read: {kind} -> {afterKind}.");
                    return null;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(
                    $"Failed to re-check registry auto-start value: {ex.Message}");
                return null;
            }

            return RegistryAutoStartSnapshot.Existing(commandLine, kind);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to read registry auto-start value: {ex.Message}");
            return null;
        }
    }

    private static RegistryAutoStartSnapshot? ReadRegistryAutoStartSnapshotThroughSeam(
        Func<object?> testOpenSubKey)
    {
        object? key;
        try
        {
            key = testOpenSubKey();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to open registry auto-start key: {ex.Message}");
            return null;
        }

        if (key is null)
        {
            return RegistryAutoStartSnapshot.Absent;
        }

        // The delegated operations below intentionally mirror the real
        // RegistryKey sequence so call order, counts and drift checks are
        // exercised by production code, not by a snapshot-level fake.
        string[] valueNames;
        try
        {
            var getValueNames = TestRegistryKeyReader.TestGetValueNames
                ?? throw new InvalidOperationException(
                    "Test registry reader is incomplete.");
            valueNames = getValueNames();
        }
        catch (Exception ex)
        {
            Logger.Warn(
                $"Failed to enumerate registry auto-start values: {ex.Message}");
            return null;
        }

        if (!valueNames.Contains("PIM", StringComparer.OrdinalIgnoreCase))
        {
            return RegistryAutoStartSnapshot.Absent;
        }

        RegistryValueKind kind;
        try
        {
            var getValueKind = TestRegistryKeyReader.TestGetValueKind
                ?? throw new InvalidOperationException(
                    "Test registry reader is incomplete.");
            kind = getValueKind();
        }
        catch (Exception ex)
        {
            Logger.Warn(
                $"Failed to read registry auto-start value kind: {ex.Message}");
            return null;
        }

        if (!IsSupportedRegistryValueKind(kind))
        {
            Logger.Warn(
                $"Registry auto-start value has unsupported kind {kind}.");
            return null;
        }

        object? value;
        try
        {
            var getValue = TestRegistryKeyReader.TestGetValue
                ?? throw new InvalidOperationException(
                    "Test registry reader is incomplete.");
            value = getValue();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to read registry auto-start value: {ex.Message}");
            return null;
        }

        if (value is not string commandLine
            || string.IsNullOrWhiteSpace(commandLine))
        {
            Logger.Warn(
                "Registry auto-start value could not be read as a command string.");
            return null;
        }

        RegistryValueKind afterKind;
        try
        {
            var getValueKindAfter = TestRegistryKeyReader.TestGetValueKind
                ?? throw new InvalidOperationException(
                    "Test registry reader is incomplete.");
            afterKind = getValueKindAfter();
        }
        catch (ArgumentException)
        {
            Logger.Warn("Registry auto-start value disappeared during read.");
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warn(
                $"Failed to re-check registry auto-start value: {ex.Message}");
            return null;
        }

        if (afterKind != kind)
        {
            Logger.Warn(
                $"Registry auto-start value kind changed during read: {kind} -> {afterKind}.");
            return null;
        }

        return RegistryAutoStartSnapshot.Existing(commandLine, kind);
    }

    private static RegistryAutoStartSnapshot? NormalizeRegistrySnapshot(
        RegistryAutoStartSnapshot? snapshot)
        => snapshot is { Exists: false, Value: null } absent
            ? absent
            : (snapshot is { Exists: true, Value: not null } present
                && IsSupportedRegistryValueKind(present.Kind))
                ? present
                : null;

    private static bool IsValidRegistrySnapshot(RegistryAutoStartSnapshot snapshot)
        => snapshot.Exists
            ? !string.IsNullOrWhiteSpace(snapshot.Value)
                && IsSupportedRegistryValueKind(snapshot.Kind)
            : snapshot.Value is null
                && snapshot.Kind == RegistryValueKind.None;

    private static bool RegistrySnapshotsEqual(
        RegistryAutoStartSnapshot expected,
        RegistryAutoStartSnapshot actual)
        => expected.Exists == actual.Exists
            && (!expected.Exists
                || (expected.Kind == actual.Kind
                    && string.Equals(
                        expected.Value,
                        actual.Value,
                        StringComparison.Ordinal)));

    private static bool IsSupportedRegistryValueKind(RegistryValueKind kind)
        => kind is RegistryValueKind.String or RegistryValueKind.ExpandString;

    private static bool TryWriteRegistryAutoStartSnapshot(
        RegistryAutoStartSnapshot snapshot)
    {
        var test = TestWriteRegistryAutoStart;
        if (test is not null)
        {
            return test(snapshot);
        }

        try
        {
            const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
            if (snapshot.Exists)
            {
                using var key = Registry.CurrentUser.CreateSubKey(run);
                if (key is null)
                {
                    return false;
                }

                key.SetValue("PIM", snapshot.Value!, snapshot.Kind);
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(run, writable: true);
                key?.DeleteValue("PIM", throwOnMissingValue: false);
            }

            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn(
                $"Failed to restore registry auto-start command: {ex.Message}");
            return false;
        }
    }

    private static bool SetRegistry(bool enabled)
    {
        var test = TestSetRegistry;
        if (test is not null)
        {
            test(enabled);
            return true;
        }

        try
        {
            const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
            using var key = enabled ? Registry.CurrentUser.CreateSubKey(run) : Registry.CurrentUser.OpenSubKey(run, writable: true);
            if (enabled)
                key?.SetValue("PIM", AppLaunchCommand.BackgroundCommandLine(ExecutablePath));
            else
                key?.DeleteValue("PIM", throwOnMissingValue: false);
            return enabled
                ? string.Equals(key?.GetValue("PIM") as string, AppLaunchCommand.BackgroundCommandLine(ExecutablePath), StringComparison.OrdinalIgnoreCase)
                : key?.GetValue("PIM") is null;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to {(enabled ? "enable" : "disable")} registry auto-start: {ex.Message}");
            return false;
        }
    }

    internal static void CleanLegacyRunEntries()
    {
        var test = TestCleanLegacyRunEntries;
        if (test is not null)
        {
            test();
            return;
        }

        try
        {
            // HKCU
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
            {
                k?.DeleteValue("PIM", false);
                k?.DeleteValue("KeyStats", false);
            }
            // HKLM (defensive, may require elevation)
            try
            {
                using var k2 = Registry.LocalMachine.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                k2?.DeleteValue("PIM", false);
                k2?.DeleteValue("KeyStats", false);
            }
            catch { }
        }
        catch { }
    }

    internal static void CleanLegacyKeyStatsOnly()
    {
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
            {
                k?.DeleteValue("KeyStats", false);
            }
            try
            {
                using var k2 = Registry.LocalMachine.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                k2?.DeleteValue("KeyStats", false);
            }
            catch { }
        }
        catch { }
    }
}
