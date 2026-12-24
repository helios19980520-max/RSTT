using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RSTT.App.Infrastructure;

/// <summary>Makes the frame that Windows draws around our windows match the dark design.</summary>
internal static class WindowFrame
{
    private const int UseImmersiveDarkMode = 20;
    private const int WindowCornerPreference = 33;
    private const int BorderColor = 34;
    private const int RoundedCorners = 2;
    private const int OutlineColor = 0x4A3022; // Outline #22304A as 0x00BBGGRR
    private const uint NearestMonitor = 2;

    /// <summary>Windows 10 does not know the corner and border settings and ignores them.</summary>
    public static void Apply(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        Set(handle, UseImmersiveDarkMode, 1);
        Set(handle, WindowCornerPreference, RoundedCorners);
        Set(handle, BorderColor, OutlineColor);
    }

    /// <summary>
    /// How far a maximized window reaches beyond the screen on each side. Windows places the
    /// resize border outside; content without a normal title bar would be cut off there.
    /// </summary>
    public static Thickness GetHiddenEdge(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (window.WindowState != WindowState.Maximized ||
            handle == nint.Zero ||
            !GetWindowRect(handle, out var bounds) ||
            !GetMonitorInfo(MonitorFromWindow(handle, NearestMonitor), ref monitor))
        {
            return default;
        }

        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(window);
        return new Thickness(
            Math.Max(0, monitor.Work.Left - bounds.Left) / dpi.DpiScaleX,
            Math.Max(0, monitor.Work.Top - bounds.Top) / dpi.DpiScaleY,
            Math.Max(0, bounds.Right - monitor.Work.Right) / dpi.DpiScaleX,
            Math.Max(0, bounds.Bottom - monitor.Work.Bottom) / dpi.DpiScaleY);
    }

    private static void Set(nint handle, int attribute, int value) =>
        _ = DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out NativeRect bounds);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo information);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }
}
