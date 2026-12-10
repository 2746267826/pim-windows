using System.ComponentModel;
using System.Diagnostics;
using Pim.Client.Core.Models;

namespace Pim.Client.Core.Services;

public sealed record KeyStatsConvergencePlan(
    int? KeepProcessId,
    IReadOnlyList<int> ProcessIdsToStop,
    bool ShouldStart);

public sealed class KeyStatsProcessManager
{
    public const string ProcessName = "KeyStats";
    public const string ExeFileName = "KeyStats.exe";
    public const string AccessDeniedError = "access-denied";
    private readonly List<Process> _owned = [];

    public static KeyStatsConvergencePlan BuildConvergencePlan(
        IReadOnlyList<KeyStatsProcessInfo> processes,
        int currentSessionId)
    {
        var current = processes
            .Where(p => p.IsCurrentUserSession && p.SessionId == currentSessionId)
            .OrderBy(p => p.ProcessId)
            .ToList();
        var foreign = processes
            .Where(p => !(p.IsCurrentUserSession && p.SessionId == currentSessionId))
            .Select(p => p.ProcessId)
            .ToList();

        if (current.Count == 0)
        {
            return new KeyStatsConvergencePlan(null, foreign, ShouldStart: true);
        }

        var keep = current[0].ProcessId;
        var stopExtraCurrent = current.Skip(1).Select(p => p.ProcessId);
        var stop = foreign.Concat(stopExtraCurrent).Distinct().OrderBy(id => id).ToArray();
        return new KeyStatsConvergencePlan(keep, stop, ShouldStart: false);
    }

    public static bool NeedsElevation(IReadOnlyList<KeyStatsStopResult> stopResults)
        => stopResults.Any(r => !r.Succeeded && string.Equals(r.Error, AccessDeniedError, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<int> FailedStopIds(IReadOnlyList<KeyStatsStopResult> stopResults)
        => stopResults.Where(r => !r.Succeeded).Select(r => r.ProcessId).ToArray();

    public IReadOnlyList<KeyStatsProcessInfo> ListProcesses(int currentSessionId)
    {
        var result = new List<KeyStatsProcessInfo>();
        foreach (var process in Process.GetProcessesByName(ProcessName))
        {
            try
            {
                var sessionId = process.SessionId;
                result.Add(new KeyStatsProcessInfo(
                    process.Id,
                    sessionId,
                    sessionId == currentSessionId));
            }
            catch
            {
                // ignore processes that exit mid-enumeration
            }
            finally
            {
                process.Dispose();
            }
        }

        return result;
    }

    public IReadOnlyList<KeyStatsStopResult> StopProcesses(IEnumerable<int> processIds)
        => processIds.Distinct().Select(TryStop).ToArray();

    public KeyStatsStopResult TryStop(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(3000) && !process.HasExited)
            {
                return new KeyStatsStopResult(processId, Succeeded: false, Error: "timeout");
            }

            return new KeyStatsStopResult(processId, Succeeded: true, Error: null);
        }
        catch (ArgumentException)
        {
            // process already gone
            return new KeyStatsStopResult(processId, Succeeded: true, Error: null);
        }
        catch (InvalidOperationException)
        {
            // process already exited
            return new KeyStatsStopResult(processId, Succeeded: true, Error: null);
        }
        catch (Win32Exception ex)
        {
            if (ex.NativeErrorCode == 5)
            {
                return new KeyStatsStopResult(processId, Succeeded: false, Error: AccessDeniedError);
            }

            return new KeyStatsStopResult(processId, Succeeded: false, Error: $"win32-{ex.NativeErrorCode}");
        }
        catch (UnauthorizedAccessException)
        {
            return new KeyStatsStopResult(processId, Succeeded: false, Error: AccessDeniedError);
        }
        catch (Exception ex)
        {
            return new KeyStatsStopResult(processId, Succeeded: false, Error: ex.GetType().Name);
        }
    }

    public KeyStatsConvergencePlan EnsureRunning(string keyStatsExePath, int currentSessionId)
    {
        var processes = ListProcesses(currentSessionId);
        var plan = BuildConvergencePlan(processes, currentSessionId);

        StopProcesses(plan.ProcessIdsToStop);

        if (plan.ShouldStart)
        {
            StartInCurrentSession(keyStatsExePath);
        }

        return plan;
    }

    public void Restart(string keyStatsExePath, int currentSessionId)
    {
        foreach (var process in ListProcesses(currentSessionId))
        {
            TryStop(process.ProcessId);
        }

        StartInCurrentSession(keyStatsExePath);
    }

    public void StartInCurrentSession(string keyStatsExePath)
    {
        if (!File.Exists(keyStatsExePath))
        {
            throw new FileNotFoundException("KeyStats.exe not found", keyStatsExePath);
        }

        StartOwned(new ProcessStartInfo
        {
            FileName = keyStatsExePath,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(keyStatsExePath) ?? Environment.CurrentDirectory
        });
    }

    internal int StartOwned(ProcessStartInfo start)
    {
        lock (_owned)
        {
            var child = Process.Start(start) ?? throw new InvalidOperationException("无法取得 KeyStats 子进程。");
            _owned.Add(child);
            return child.Id;
        }
    }

    public async Task StopOwnedForExitAsync(CancellationToken cancellationToken)
    {
        Process[] children;
        lock (_owned) children = _owned.ToArray();
        foreach (var child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pid = child.Id;
            try
            {
                if (!child.HasExited)
                {
                    using var self = Process.GetCurrentProcess();
                    if (child.SessionId != self.SessionId)
                        throw new InvalidOperationException("子进程不属于本次 Windows 会话。");
                    try { child.Kill(); }
                    catch (InvalidOperationException) when (child.HasExited) { }
                    await child.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                }
                lock (_owned) _owned.Remove(child);
                child.Dispose();
            }
            catch (Exception error)
            {
                throw new InvalidOperationException($"本实例的 KeyStats (PID {pid}) 未确认退出：{error.Message}", error);
            }
        }
    }
}
