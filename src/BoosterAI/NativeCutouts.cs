using Avalonia;
using Avalonia.VisualTree;
using System.Runtime.InteropServices;

namespace BoosterAI;

/// <summary>#783: a window with small surfaces of its own over its panes (a notice, a card), which a native page there must leave free.</summary>
internal interface IOverNativePages
{
    IEnumerable<Visual> OverNativePages { get; }
}

/// <summary>
/// Holes in a native child window (#783). The Issueflow page's window always lies over what BoosterAI draws in the same window; where a
/// notice or a card overlaps it, its window region leaves that part out, so the card shows there and takes the clicks, and the rest of
/// the page goes on. What covers all panes hides the page instead (#781).
/// </summary>
internal static class NativeCutouts
{
    /// <summary>
    /// The parts of <paramref name="page"/> that <paramref name="over"/> covers, in device pixels from the page's own corner, rounded
    /// outwards; both are in the window's DIPs, <paramref name="scaling"/> is the screen's.
    /// </summary>
    internal static IReadOnlyList<PixelRect> Holes(Rect page, IEnumerable<Rect> over, double scaling)
    {
        var holes = new List<PixelRect>();
        // As Avalonia places the native window: the corner cut to whole pixels.
        var (left, top) = ((int)(page.X * scaling), (int)(page.Y * scaling));
        foreach (var rect in over)
        {
            var part = page.Intersect(rect);
            if (part.Width <= 0 || part.Height <= 0) continue;
            var (x, y) = ((int)Math.Floor(part.X * scaling) - left, (int)Math.Floor(part.Y * scaling) - top);
            holes.Add(new PixelRect(x, y, (int)Math.Ceiling(part.Right * scaling) - left - x, (int)Math.Ceiling(part.Bottom * scaling) - top - y));
        }
        return holes;
    }

    /// <summary>Where <paramref name="visual"/> shows in <paramref name="root"/>, zoom included; null while it does not.</summary>
    internal static Rect? In(Visual visual, Visual root) => visual.IsEffectivelyVisible && visual.TransformToVisual(root) is { } transform
        ? new Rect(visual.Bounds.Size).TransformToAABB(transform) : null;

    /// <summary>Gives <paramref name="window"/> these holes, or its whole area back when there are none.</summary>
    internal static void Apply(nint window, IReadOnlyList<PixelRect> holes)
    {
        if (window == 0) return;
        if (holes.Count == 0) { SetWindowRgn(window, 0, true); return; }
        // Larger than any window: only the holes matter, so a resize needs no new region.
        var region = CreateRectRgn(0, 0, short.MaxValue, short.MaxValue);
        foreach (var hole in holes)
        {
            var cut = CreateRectRgn(hole.X, hole.Y, hole.Right, hole.Bottom);
            CombineRgn(region, region, cut, RgnDiff);
            DeleteObject(cut);
        }
        // The system owns the region once it is set.
        if (SetWindowRgn(window, region, true) == 0) DeleteObject(region);
    }

    private const int RgnDiff = 4;
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint window, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);
    [DllImport("user32.dll")] internal static extern nint GetParent(nint window);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint target, nint a, nint b, int mode);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(nint handle);
}
