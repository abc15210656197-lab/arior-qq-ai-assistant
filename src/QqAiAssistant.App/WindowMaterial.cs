using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace QqAiAssistant.App;

internal static class WindowMaterial
{
    private const int BorderColor = 34;
    private const int CornerPreference = 33;
    private const int TransitionsForceDisabled = 3;
    private const int NoSystemCorners = 1;
    private const int RoundSystemCorners = 2;
    private const int NoBorderColor = unchecked((int)0xFFFFFFFE);
    private const int AlternateFill = 1;
    private const double CornerDepth = 22;
    private const double CornerExponent = 3.5;
    private const int CornerSteps = 22;

    internal static void FlushCompositor() => _ = DwmFlush();

    // WM_NCCALCSIZE is deliberately left to WindowChrome, which answers WVR_REDRAW. Answering 0 instead keeps the
    // previous picture glued to the new top-left corner while a resize waits for the next frame, so dragging the
    // left or top edge makes the edges that do not move shake. That was tried here and reverted.

    /// <summary>
    /// Turns Windows' own animations for one window (maximize, restore, minimize, open, close) on or off.
    /// They only exist for windows that keep the native caption style.
    /// </summary>
    internal static void SetSystemTransitions(nint hwnd, bool enabled)
    {
        if (hwnd == 0) return;
        var forceDisabled = enabled ? 0 : 1;
        _ = DwmSetWindowAttribute(hwnd, TransitionsForceDisabled, ref forceDisabled, sizeof(int));
    }

    /// <summary>
    /// Windows places a maximized window that has the native caption style so that its sizing frame hangs over
    /// the monitor's work area on every side (11 px at 150 %). WindowChrome makes that frame part of the client
    /// area, so the content would be cut off by the same amount. Returns the overhang in device-independent
    /// units, to be used as the root margin while maximized; zero when the window is not maximized.
    /// </summary>
    internal static Thickness MaximizedOverhang(nint hwnd, double scaleX, double scaleY)
    {
        if (hwnd == 0 || !IsZoomed(hwnd) || !GetWindowRect(hwnd, out var window)) return default;
        var monitor = MonitorFromWindow(hwnd, 2);
        var bounds = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref bounds)) return default;
        return Overhang(window.Left, window.Top, window.Right, window.Bottom,
            bounds.Work.Left, bounds.Work.Top, bounds.Work.Right, bounds.Work.Bottom, scaleX, scaleY);
    }

    /// <summary>How far a window rectangle reaches beyond a work area on each side; never negative.</summary>
    internal static Thickness Overhang(int left, int top, int right, int bottom,
        int workLeft, int workTop, int workRight, int workBottom, double scaleX, double scaleY)
    {
        if (!(scaleX > 0) || !(scaleY > 0)) return default;
        return new Thickness(Math.Max(0, workLeft - left) / scaleX, Math.Max(0, workTop - top) / scaleY,
            Math.Max(0, right - workRight) / scaleX, Math.Max(0, bottom - workBottom) / scaleY);
    }

    internal static nint ConstrainMaximizedBounds(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int getMinMaxInfo = 0x0024;
        if (message != getMinMaxInfo) return 0;
        var monitor = MonitorFromWindow(hwnd, 2);
        var bounds = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref bounds)) return 0;
        var limits = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        limits.MaxPosition = new(bounds.Work.Left - bounds.Monitor.Left, bounds.Work.Top - bounds.Monitor.Top);
        limits.MaxSize = new(bounds.Work.Right - bounds.Work.Left, bounds.Work.Bottom - bounds.Work.Top);
        Marshal.StructureToPtr(limits, lParam, false);
        handled = true;
        return 0;
    }

    public static void UseCompositedCorners(Window window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            UseContinuousCorners(window);
            return;
        }

        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            var color = NoBorderColor;
            _ = DwmSetWindowAttribute(hwnd, BorderColor, ref color, sizeof(int));
            var corner = RoundSystemCorners;
            _ = DwmSetWindowAttribute(hwnd, CornerPreference, ref corner, sizeof(int));
        };
    }

    public static void UseContinuousCorners(Window window)
    {
        var hwnd = nint.Zero;
        (int Width, int Height, int Radius)? current = null;
        var pending = false;
        var closed = false;
        void RequestRegionUpdate(bool force = false)
        {
            if (force) current = null;
            if (hwnd == 0 || pending || closed) return;
            pending = true;
            window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                pending = false;
                if (closed || window.WindowState == WindowState.Minimized || !GetWindowRect(hwnd, out var bounds))
                    return;
                var width = bounds.Right - bounds.Left;
                var height = bounds.Bottom - bounds.Top;
                var radius = (int)Math.Round(CornerDepth * GetDpiForWindow(hwnd) / 96);
                if (window.WindowState == WindowState.Maximized)
                {
                    _ = SetWindowRgn(hwnd, 0, true);
                    current = null;
                    return;
                }
                if (width <= radius * 2 || height <= radius * 2 || radius < 1 || current == (width, height, radius))
                    return;

                var vertices = new NativePoint[4 * (CornerSteps + 1)];
                for (var i = 0; i <= CornerSteps; i++)
                {
                    var angle = i * (Math.PI / 2) / CornerSteps;
                    var x = radius - (int)Math.Round(radius * Math.Pow(Math.Cos(angle), 2 / CornerExponent));
                    var y = radius - (int)Math.Round(radius * Math.Pow(Math.Sin(angle), 2 / CornerExponent));
                    var reverse = CornerSteps - i;
                    vertices[i] = new NativePoint(x, y);
                    vertices[(CornerSteps + 1) + reverse] = new NativePoint(width - x, y);
                    vertices[2 * (CornerSteps + 1) + i] = new NativePoint(width - x, height - y);
                    vertices[3 * (CornerSteps + 1) + reverse] = new NativePoint(x, height - y);
                }
                var region = CreatePolygonRgn(vertices, vertices.Length, AlternateFill);
                if (region == 0) return;
                // Windows takes ownership only after a successful SetWindowRgn.
                if (SetWindowRgn(hwnd, region, true) == 0) DeleteObject(region);
                else current = (width, height, radius);
            }));
        }

        window.SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(window).Handle;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                var color = NoBorderColor;
                _ = DwmSetWindowAttribute(hwnd, BorderColor, ref color, sizeof(int));
                var corner = NoSystemCorners;
                _ = DwmSetWindowAttribute(hwnd, CornerPreference, ref corner, sizeof(int));
            }
            RequestRegionUpdate();
        };
        window.SizeChanged += (_, _) => RequestRegionUpdate();
        window.DpiChanged += (_, _) => RequestRegionUpdate();
        window.StateChanged += (_, _) => RequestRegionUpdate(force: true);
        window.ContentRendered += (_, _) => RequestRegionUpdate(force: true);
        window.Activated += (_, _) => RequestRegionUpdate(force: true);
        window.Deactivated += (_, _) => RequestRegionUpdate(force: true);
        window.Closed += (_, _) => closed = true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(int X, int Y);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo { public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect bounds);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint hwnd, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    [DllImport("gdi32.dll")]
    private static extern nint CreatePolygonRgn([In] NativePoint[] vertices, int count, int mode);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint handle);
}
