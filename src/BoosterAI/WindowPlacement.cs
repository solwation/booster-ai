namespace BoosterAI;

/// <summary>A screen in physical pixels: full bounds (its identity), working area and scaling factor.</summary>
internal sealed record ScreenArea(int X, int Y, int Width, int Height,
    int WorkX, int WorkY, int WorkWidth, int WorkHeight, double Scaling, bool Primary = false)
{
    internal bool SameBounds(ScreenArea other) => X == other.X && Y == other.Y && Width == other.Width && Height == other.Height;
}

/// <summary>Where to open the main window: size in device-independent pixels, top-left in physical pixels (null: let the OS choose).</summary>
internal readonly record struct WindowPlacement(int? X, int? Y, double Width, double Height, bool Maximized)
{
    /// <summary>How far a frame may reach past the working area before it counts as off-screen (Windows' invisible resize borders).</summary>
    private const int Tolerance = 16;

    /// <summary>
    /// Pure decision from the saved state and the current screens. The saved screen is found by its bounds; when it is gone
    /// the window is centred on the primary screen. Offsets follow a changed scaling, and a frame that reaches outside the
    /// working area (so the title bar could be unreachable) is pulled in. State without a position keeps the OS position.
    /// </summary>
    internal static WindowPlacement Decide(MainWindowSize saved, IReadOnlyList<ScreenArea> screens, double minWidth, double minHeight)
    {
        var primary = screens.FirstOrDefault(s => s.Primary) ?? screens.FirstOrDefault();
        if (primary is null) return new(null, null, saved.Width, saved.Height, saved.Maximized);
        var from = saved.Screen;
        var hasPosition = saved is { X: not null, Y: not null } && from is not null;
        var target = hasPosition ? screens.FirstOrDefault(s => s.SameBounds(from!)) : null;
        var screen = target ?? primary;
        var scale = screen.Scaling > 0 ? screen.Scaling : 1;
        var width = Math.Clamp(saved.Width, minWidth, Math.Max(minWidth, screen.WorkWidth / scale));
        var height = Math.Clamp(saved.Height, minHeight, Math.Max(minHeight, screen.WorkHeight / scale));
        if (!hasPosition) return new(null, null, width, height, saved.Maximized);
        var pixelWidth = (int)Math.Round(width * scale);
        var pixelHeight = (int)Math.Round(height * scale);
        int x, y;
        if (target is null)
        {
            x = screen.WorkX + (screen.WorkWidth - pixelWidth) / 2;
            y = screen.WorkY + (screen.WorkHeight - pixelHeight) / 2;
        }
        else
        {
            var ratio = from!.Scaling > 0 ? scale / from.Scaling : 1;
            x = target.X + (int)Math.Round((saved.X!.Value - from.X) * ratio);
            y = target.Y + (int)Math.Round((saved.Y!.Value - from.Y) * ratio);
        }
        return new(Fit(x, pixelWidth, screen.WorkX, screen.WorkWidth), Fit(y, pixelHeight, screen.WorkY, screen.WorkHeight),
            width, height, saved.Maximized);
    }

    private static int Fit(int start, int length, int workStart, int workLength) =>
        start < workStart - Tolerance || start + length > workStart + workLength + Tolerance
            ? Math.Clamp(start, workStart, Math.Max(workStart, workStart + workLength - length))
            : start;
}
