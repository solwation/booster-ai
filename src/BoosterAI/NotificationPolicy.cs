using System.Runtime.InteropServices;

namespace BoosterAI;

/// <summary>What a system notification (and its sound) is about, for <see cref="NotificationPolicy"/>.</summary>
public enum NotifyKind
{
    /// <summary>Status changes, closed or failed tabs, quota warnings and notices, model switch offers: the window shows them anyway.</summary>
    Info,
    /// <summary>An agent's question (boosterai_ask, #249) or permission prompt (#295): the user must act, so it is more important.</summary>
    NeedsUser,
}

/// <summary>
/// Whether a system notification is sent (#325). The decision: while the main window is visible to the user, even if it
/// is not focused, <see cref="NotifyKind.Info"/> notifications and their sounds are skipped, because the user can see the
/// change in the window itself. <see cref="NotifyKind.NeedsUser"/> ones keep their own rule (an unfocused window notifies,
/// as before) and ignore visibility: a visible but unfocused window may be on a second screen while the user types
/// elsewhere, and an unanswered question blocks the agent. A focused window is visible by definition, whatever the probe says.
/// A skipped notification is dropped: callers must not record it as sent nor queue it for later.
/// </summary>
public static class NotificationPolicy
{
    public static bool Allow(NotifyKind kind, bool focused, bool visible) =>
        kind == NotifyKind.NeedsUser || !(focused || visible);
}

/// <summary>
/// Is the main window visible to the user: shown (not hidden to the tray), not minimized, on a screen and, on Windows,
/// not fully covered by other windows. The geometry is pure (<see cref="AnyPointOurs"/>) so tests inject the hit test.
/// </summary>
public static class WindowVisibility
{
    /// <summary>
    /// Samples a 3x3 grid inside the rectangle (at 20, 50 and 80 percent) and asks <paramref name="owns"/> what is on top at
    /// each point: true when our window, false when another window, null when no screen shows the point. The window counts
    /// as visible when at least one sample shows it. Nine probes are cheap (no screenshot, no enumeration of all windows) and
    /// find any covering that leaves a fifth of the window uncovered in a sampled cell; a thin sliver between samples can
    /// be missed, which only means a notification is sent as before.
    /// </summary>
    public static bool AnyPointOurs(int left, int top, int right, int bottom, Func<int, int, bool?> owns)
    {
        if (right <= left || bottom <= top) return false;
        foreach (var fy in new[] { 0.5, 0.2, 0.8 })
            foreach (var fx in new[] { 0.5, 0.2, 0.8 })
                if (owns(left + (int)((right - left) * fx), top + (int)((bottom - top) * fy)) == true) return true;
        return false;
    }

    /// <summary>
    /// Windows probe for the window handle. Why WindowFromPoint on sample points: it answers exactly "what would the user
    /// see here" including z-order, other apps' topmost windows and screen edges, with one cheap call per point; the
    /// alternatives (GetWindow(GW_HWNDPREV) walks with region math, or DWM thumbnails) are heavier or less reliable.
    /// Minimized (IsIconic), hidden (IsWindowVisible) and cloaked windows (another virtual desktop, DWM) are not visible.
    /// A disabled window (a modal dialog of ours is open) is skipped by WindowFromPoint, so then the window counts as
    /// visible when it is shown and not minimized, which is right: our dialog is on top of it.
    /// </summary>
    public static bool IsVisibleWindows(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero) return false;
        if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd)) return false;
        if (NativeMethods.DwmGetWindowAttribute(hwnd, 13, out var cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        if (!NativeMethods.GetWindowRect(hwnd, out var r)) return true;
        if (!NativeMethods.IsWindowEnabled(hwnd)) return true;
        return AnyPointOurs(r.Left, r.Top, r.Right, r.Bottom, (x, y) =>
        {
            if (NativeMethods.MonitorFromPoint(new NativeMethods.Point { X = x, Y = y }, 0) == IntPtr.Zero) return null;
            var hit = NativeMethods.WindowFromPoint(new NativeMethods.Point { X = x, Y = y });
            return hit != IntPtr.Zero && NativeMethods.GetAncestor(hit, 2) == hwnd; // GA_ROOT
        });
    }

    /// <summary>Linux and others: only shown and not minimized (there is no cheap, portable occlusion test).</summary>
    public static bool IsVisibleSimple(bool isVisible, bool minimized) => isVisible && !minimized;

    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr h);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out Rect r);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point p);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(Point p, uint flags);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    }
}
