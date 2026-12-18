using Avalonia;

namespace BoosterAI;

/// <summary>Which part of a working area a snapped frame covers. <see cref="None"/>: not a snap zone (free or filling it all).</summary>
internal enum SnapZone { None, Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight, Column }

/// <summary>
/// The snapped (Windows "arranged") main window (#643): its screen, the visible frame in physical pixels (DWM bounds, without the
/// invisible resize borders), and the outer top-left (Avalonia's <c>Position</c>) and client size in device-independent pixels that
/// reproduce it. The normal size before snapping stays in <see cref="MainWindowSize"/> and is never overwritten by these bounds.
/// </summary>
internal sealed record WindowSnap(ScreenArea Screen, int Left, int Top, int Width, int Height,
    int OuterX, int OuterY, double ClientWidth, double ClientHeight)
{
    internal PixelRect Visible => new(Left, Top, Width, Height);

    internal SnapZone Zone => Classify(Visible, Screen);

    /// <summary>Slack for edges that touch the working area; Windows places snapped frames exactly, Avalonia rounds DIPs.</summary>
    internal static int Tolerance(double scaling) => Math.Max(2, (int)Math.Ceiling(2 * (scaling > 0 ? scaling : 1)));

    internal static PixelRect WorkArea(ScreenArea screen) => new(screen.WorkX, screen.WorkY, screen.WorkWidth, screen.WorkHeight);

    internal static bool Near(PixelRect a, PixelRect b, int tolerance) =>
        Math.Abs(a.X - b.X) <= tolerance && Math.Abs(a.Y - b.Y) <= tolerance
        && Math.Abs(a.Right - b.Right) <= tolerance && Math.Abs(a.Bottom - b.Bottom) <= tolerance;

    /// <summary>The snap zone a visible frame covers on its screen's working area: halves, quarters, or a full-height column (Snap layouts, vertical maximize).</summary>
    internal static SnapZone Classify(PixelRect visible, ScreenArea screen)
    {
        var work = WorkArea(screen);
        var tolerance = Tolerance(screen.Scaling);
        if (visible.Width <= 0 || visible.Height <= 0) return SnapZone.None;
        bool left = Math.Abs(visible.X - work.X) <= tolerance, right = Math.Abs(visible.Right - work.Right) <= tolerance;
        bool top = Math.Abs(visible.Y - work.Y) <= tolerance, bottom = Math.Abs(visible.Bottom - work.Bottom) <= tolerance;
        if (left && right && top && bottom) return SnapZone.None;
        if (top && bottom) return left ? SnapZone.Left : right ? SnapZone.Right : SnapZone.Column;
        if (left && right) return top ? SnapZone.Top : bottom ? SnapZone.Bottom : SnapZone.None;
        if (top) return left ? SnapZone.TopLeft : right ? SnapZone.TopRight : SnapZone.None;
        if (bottom) return left ? SnapZone.BottomLeft : right ? SnapZone.BottomRight : SnapZone.None;
        return SnapZone.None;
    }

    /// <summary>
    /// Whether a normal-state window is snapped. <paramref name="arranged"/> is Windows' own answer (<c>IsWindowArranged</c>) and decides
    /// when known. Without it (older Windows 10 builds), a snapped window is one whose frame covers a snap zone while its restore
    /// rectangle (<c>rcNormalPosition</c>) differs: for an ordinary window that rectangle follows the window itself.
    /// </summary>
    internal static bool IsSnapped(bool? arranged, PixelRect outer, PixelRect normalOuter, PixelRect visible, ScreenArea screen) =>
        arranged ?? (Classify(visible, screen) != SnapZone.None && !Near(outer, normalOuter, Tolerance(screen.Scaling)));

    /// <summary><c>GetWindowPlacement</c> reports workspace coordinates: relative to the working area of the monitor the rectangle is on.</summary>
    internal static PixelRect FromWorkspace(PixelRect workspace, ScreenArea monitor) =>
        new(workspace.X + monitor.WorkX - monitor.X, workspace.Y + monitor.WorkY - monitor.Y, workspace.Width, workspace.Height);

    /// <summary>
    /// The client size in DIPs of the restore rectangle (an outer frame in physical pixels). The frame's non-client part is measured
    /// on the current window and scaled to the restore rectangle's screen.
    /// </summary>
    internal static Size NormalClient(PixelRect normalOuter, PixelRect currentOuter, Size currentClient, double currentScaling, double normalScaling)
    {
        var current = currentScaling > 0 ? currentScaling : 1;
        var normal = normalScaling > 0 ? normalScaling : 1;
        var ratio = normal / current;
        var chromeWidth = currentOuter.Width - currentClient.Width * current;
        var chromeHeight = currentOuter.Height - currentClient.Height * current;
        return new((normalOuter.Width - chromeWidth * ratio) / normal, (normalOuter.Height - chromeHeight * ratio) / normal);
    }

    /// <summary>
    /// Where to open the snapped window, or null when its screen is gone (then the normal placement applies). An unchanged screen
    /// gets the exact saved values; a changed working area or scaling keeps the zone's share of the working area.
    /// </summary>
    internal static SnapTarget? Decide(WindowSnap snap, IReadOnlyList<ScreenArea> screens, double minWidth, double minHeight)
    {
        var from = snap.Screen;
        if (screens.FirstOrDefault(s => s.SameBounds(from)) is not { } screen) return null;
        if (snap.Width <= 0 || snap.Height <= 0 || from.WorkWidth <= 0 || from.WorkHeight <= 0) return null;
        if (screen == from)
            return new(snap.OuterX, snap.OuterY, Math.Max(minWidth, snap.ClientWidth), Math.Max(minHeight, snap.ClientHeight), snap.Visible);

        int MapX(int x) => screen.WorkX + (int)Math.Round((x - from.WorkX) * (double)screen.WorkWidth / from.WorkWidth);
        int MapY(int y) => screen.WorkY + (int)Math.Round((y - from.WorkY) * (double)screen.WorkHeight / from.WorkHeight);
        var left = MapX(snap.Left);
        var top = MapY(snap.Top);
        var visible = new PixelRect(left, top, Math.Max(1, MapX(snap.Left + snap.Width) - left), Math.Max(1, MapY(snap.Top + snap.Height) - top));
        var oldScale = from.Scaling > 0 ? from.Scaling : 1;
        var newScale = screen.Scaling > 0 ? screen.Scaling : 1;
        var ratio = newScale / oldScale;
        var chromeWidth = snap.Width - snap.ClientWidth * oldScale;
        var chromeHeight = snap.Height - snap.ClientHeight * oldScale;
        return new(visible.X - (int)Math.Round((snap.Left - snap.OuterX) * ratio), visible.Y - (int)Math.Round((snap.Top - snap.OuterY) * ratio),
            Math.Max(minWidth, (visible.Width - chromeWidth * ratio) / newScale), Math.Max(minHeight, (visible.Height - chromeHeight * ratio) / newScale),
            visible);
    }

    /// <summary>
    /// The frame while dragging a restored snap loose, as Windows does for its own snapped windows: the normal size, with the grab point
    /// at the same share of the width and the same height on the title bar, under the cursor. It follows the cursor rather than the
    /// proposed drag rectangle, so it does not depend on how the move loop derives that rectangle.
    /// </summary>
    internal static PixelRect Release(PixelPoint cursor, PixelPoint grab, int snappedWidth, int normalWidth, int normalHeight)
    {
        var x = Math.Clamp(grab.X, 0, Math.Max(0, snappedWidth));
        var anchor = snappedWidth > 0 ? (int)Math.Round(x * (double)normalWidth / snappedWidth) : normalWidth / 2;
        var y = Math.Clamp(grab.Y, 0, Math.Max(0, normalHeight - 1));
        return new(cursor.X - anchor, cursor.Y - y, normalWidth, normalHeight);
    }
}

/// <summary>Where to open a snapped window: outer top-left in physical pixels, client size in DIPs, and the visible frame it gives.</summary>
internal readonly record struct SnapTarget(int X, int Y, double Width, double Height, PixelRect Visible);
