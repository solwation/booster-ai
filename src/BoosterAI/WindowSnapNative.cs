using System.Runtime.InteropServices;
using Avalonia;

namespace BoosterAI;

/// <summary>
/// Windows reads for the main window's snap state (#643). Windows has no public API that makes a window "arranged" (snapped), so
/// BoosterAI only reads it: <c>IsWindowArranged</c> where user32 exports it, else the restore rectangle from <c>GetWindowPlacement</c>.
/// All rectangles are physical pixels in screen coordinates; the app's UI thread is per-monitor DPI aware.
/// </summary>
internal static class WindowSnapNative
{
    internal const uint WmSizing = 0x0214, WmMoving = 0x0216, WmEnterSizeMove = 0x0231, WmExitSizeMove = 0x0232;

    /// <param name="Outer">GetWindowRect, which is Avalonia's <c>Position</c> and includes the invisible resize borders.</param>
    /// <param name="Visible">The DWM frame bounds that Snap aligns with the working area.</param>
    /// <param name="NormalOuter">The restore rectangle in screen coordinates.</param>
    /// <param name="Arranged">Windows' own answer, or null where the API is missing.</param>
    internal readonly record struct Frame(PixelRect Outer, PixelRect Visible, PixelRect NormalOuter, bool? Arranged);

    private delegate int IsWindowArrangedProc(nint hwnd);
    private static readonly IsWindowArrangedProc? IsWindowArranged = LoadIsWindowArranged();

    private static IsWindowArrangedProc? LoadIsWindowArranged()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return NativeLibrary.TryLoad("user32.dll", out var user32) && NativeLibrary.TryGetExport(user32, "IsWindowArranged", out var proc)
            ? Marshal.GetDelegateForFunctionPointer<IsWindowArrangedProc>(proc) : null;
    }

    internal static Frame? Read(nint hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == 0 || IsIconic(hwnd) || IsZoomed(hwnd) || !GetWindowRect(hwnd, out var outer)) return null;
        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        if (!GetWindowPlacement(hwnd, ref placement)) return null;
        var normal = placement.NormalPosition;
        var info = MonitorInfo.Create();
        if (!GetMonitorInfo(MonitorFromRect(ref normal, 2), ref info)) return null; // MONITOR_DEFAULTTONEAREST
        var monitor = new ScreenArea(info.Monitor.Left, info.Monitor.Top, info.Monitor.Width, info.Monitor.Height,
            info.Work.Left, info.Work.Top, info.Work.Width, info.Work.Height, 1);
        var visible = DwmGetWindowAttribute(hwnd, 9, out var frame, Marshal.SizeOf<Rect>()) == 0 && frame.Width > 0 ? frame : outer;
        return new(outer.Pixels, visible.Pixels, WindowSnap.FromWorkspace(normal.Pixels, monitor),
            IsWindowArranged is { } arranged ? arranged(hwnd) != 0 : null);
    }

    internal static PixelRect? Outer(nint hwnd) => OperatingSystem.IsWindows() && GetWindowRect(hwnd, out var r) ? r.Pixels : null;

    internal static PixelPoint? Cursor() => OperatingSystem.IsWindows() && GetCursorPos(out var p) ? new PixelPoint(p.X, p.Y) : null;

    /// <summary>Moves and sizes without activating or changing the z-order.</summary>
    internal static void Place(nint hwnd, PixelRect outer) =>
        SetWindowPos(hwnd, 0, outer.X, outer.Y, outer.Width, outer.Height, 0x0004 | 0x0010 | 0x0200); // NOZORDER | NOACTIVATE | NOOWNERZORDER

    internal static void WriteRect(nint pointer, PixelRect rect) =>
        Marshal.StructureToPtr(new Rect { Left = rect.X, Top = rect.Y, Right = rect.Right, Bottom = rect.Bottom }, pointer, false);

    [StructLayout(LayoutKind.Sequential)] private struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
        public readonly PixelRect Pixels => new(Left, Top, Math.Max(0, Width), Math.Max(0, Height));
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct WindowPlacement
    {
        public int Length, Flags, ShowCmd;
        public Point MinPosition, MaxPosition;
        public Rect NormalPosition;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor, Work;
        public int Flags;
        public static MonitorInfo Create() => new() { Size = Marshal.SizeOf<MonitorInfo>() };
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint hwnd, ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(ref Rect rect, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out Rect rect, int size);
}
