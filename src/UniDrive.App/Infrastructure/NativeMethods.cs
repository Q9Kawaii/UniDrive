using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace UniDrive.App.Infrastructure;

internal static class NativeMethods
{
    private const int DwmUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    public static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr icon);

    /// <summary>Give the window a dark title bar. Call before the window is shown.</summary>
    public static void UseDarkTitleBar(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            var enabled = 1;
            _ = DwmSetWindowAttribute(new WindowInteropHelper(window).Handle,
                DwmUseImmersiveDarkMode, ref enabled, sizeof(int));
        };
    }
}
