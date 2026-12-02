using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace SleepTimer;

internal static class WindowsPower
{
    private const uint SystemCommand = 0x0112;
    private const uint MonitorPower = 0xF170;
    private const uint AbortIfHung = 0x0002;
    private const uint Continuous = 0x80000000;
    private const uint SystemRequired = 0x00000001;

    public static bool SetKeepAwake(bool enabled) =>
        SetThreadExecutionState(Continuous | (enabled ? SystemRequired : 0)) != 0;

    public static bool TurnOffDisplay(nint window) =>
        SendMessageTimeout(window, SystemCommand, MonitorPower, 2, AbortIfHung, 1000, out _) != 0;

    public static async Task<string?> RequestShutdownAsync()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                Arguments = "/s /t 0",
                UseShellExecute = false,
                CreateNoWindow = true
            });

            if (process is null)
                return "Windows couldn't start the shutdown command.";

            await process.WaitForExitAsync();
            return process.ExitCode == 0 ? null : $"Windows rejected shutdown (error {process.ExitCode}).";
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            return $"Windows couldn't shut down. {error.Message}";
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static extern nint SendMessageTimeout(nint hwnd, uint message, nuint wParam, nint lParam,
        uint flags, uint timeoutMilliseconds, out nuint result);
}
