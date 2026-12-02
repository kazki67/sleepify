using System.ComponentModel;
using System.Diagnostics;

namespace SleepTimer;

internal static class SpotifyProcess
{
    public static Task<string?> CloseAsync() =>
        Task.Run(() => CloseAsync(GetLocalSpotifyProcesses));

    internal static async Task<string?> CloseAsync(Func<Process[]> findProcesses)
    {
        var initial = findProcesses();
        if (initial.Length == 0)
            return null;

        try
        {
            foreach (var process in initial)
                TryProcessAction(process, () => process.CloseMainWindow());

            using var gracePeriod = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await Task.WhenAll(initial.Select(process => WaitForExitAsync(process, gracePeriod.Token)));
            }
            catch (OperationCanceledException) when (gracePeriod.IsCancellationRequested)
            {
                // Stop background helpers after giving Spotify time to exit normally.
            }
        }
        finally
        {
            DisposeProcesses(initial);
        }

        var remaining = findProcesses();
        try
        {
            using var stopPeriod = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            foreach (var process in remaining)
                TryProcessAction(process, () => process.Kill());

            try
            {
                await Task.WhenAll(remaining.Select(process => WaitForExitAsync(process, stopPeriod.Token)));
            }
            catch (OperationCanceledException) when (stopPeriod.IsCancellationRequested)
            {
                // Recheck below so a process exiting at the timeout is handled correctly.
            }
        }
        finally
        {
            DisposeProcesses(remaining);
        }

        var running = findProcesses();
        try
        {
            return running.Length == 0 ? null : "Spotify couldn't be closed completely.";
        }
        finally
        {
            DisposeProcesses(running);
        }
    }

    private static Process[] GetLocalSpotifyProcesses()
    {
        using var current = Process.GetCurrentProcess();
        var sessionId = current.SessionId;
        var local = new List<Process>();
        foreach (var process in Process.GetProcessesByName("Spotify"))
        {
            try
            {
                if (process.SessionId == sessionId && !process.HasExited)
                {
                    local.Add(process);
                    continue;
                }
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            {
                // The process may have already exited.
            }

            process.Dispose();
        }
        return [.. local];
    }

    private static void TryProcessAction(Process process, Action action)
    {
        try
        {
            if (!process.HasExited)
                action();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            // A final process check reports any instance that remains open.
        }
    }

    private static async Task WaitForExitAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            // The process may have exited before the wait was registered.
        }
    }

    private static void DisposeProcesses(IEnumerable<Process> processes)
    {
        foreach (var process in processes)
            process.Dispose();
    }
}
