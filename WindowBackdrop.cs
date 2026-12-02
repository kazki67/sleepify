using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace SleepTimer;

internal static class WindowBackdrop
{
    private const int UseImmersiveDarkMode = 20;
    private const int SystemBackdropType = 38;
    private const int DesktopAcrylic = 3;

    public static void Apply(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var darkMode = 1;
        DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref darkMode, sizeof(int));

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) ||
            SystemParameters.HighContrast ||
            HwndSource.FromHwnd(handle)?.CompositionTarget is not { } target)
            return;

        var backdrop = DesktopAcrylic;
        var margins = new Margins(-1, -1, -1, -1);
        if (DwmSetWindowAttribute(handle, SystemBackdropType, ref backdrop, sizeof(int)) >= 0 &&
            DwmExtendFrameIntoClientArea(handle, ref margins) >= 0)
        {
            target.BackgroundColor = Color.FromArgb(0, 0, 0, 0);
            window.Background = Brushes.Transparent;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Margins(int Left, int Right, int Top, int Bottom);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(nint window, ref Margins margins);
}
