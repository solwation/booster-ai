using Avalonia;
using Avalonia.Input;

namespace BoosterAI;

/// <summary>What a key press asks of the main window zoom (#298).</summary>
public enum ZoomKey { None, In, Out, Reset }

/// <summary>
/// The main window's own zoom (#298): the whole window content scales in fixed steps, saved as
/// <see cref="AppConfig.MainZoomPercent"/>. Separate from <see cref="AppConfig.ZoomPercent"/>, the CLI font size in the tabs.
/// </summary>
public static class MainZoom
{
    public const int Default = 100;

    /// <summary>The fixed steps, browser-like; the first and last are the limits.</summary>
    public static IReadOnlyList<int> Steps { get; } = [50, 67, 75, 80, 90, 100, 110, 125, 150, 175, 200];

    public static int Min => Steps[0];
    public static int Max => Steps[^1];

    /// <summary>A saved or hand-written value as a step: out of range clamps to the limits, anything else takes the nearest step.</summary>
    public static int Normalize(int percent)
    {
        if (percent <= 0) return Default;
        var clamped = Math.Clamp(percent, Min, Max);
        return Steps.MinBy(s => Math.Abs(s - clamped));
    }

    /// <summary>The next larger step, or the largest when already there.</summary>
    public static int In(int percent)
    {
        var current = Normalize(percent);
        return Steps.FirstOrDefault(s => s > current, Max);
    }

    /// <summary>The next smaller step, or the smallest when already there.</summary>
    public static int Out(int percent)
    {
        var current = Normalize(percent);
        return Steps.LastOrDefault(s => s < current, Min);
    }

    /// <summary>
    /// Ctrl+Plus, Ctrl+= and Ctrl+numpad Add zoom in (Shift allowed, as "+" needs it on some layouts), Ctrl+Minus and
    /// Ctrl+numpad Subtract zoom out, Ctrl+0 and Ctrl+numpad 0 reset. Alt or Meta with them is someone else's shortcut.
    /// </summary>
    public static ZoomKey Command(Key key, KeyModifiers modifiers)
    {
        if (!modifiers.HasFlag(KeyModifiers.Control) || (modifiers & (KeyModifiers.Alt | KeyModifiers.Meta)) != 0) return ZoomKey.None;
        var shift = modifiers.HasFlag(KeyModifiers.Shift);
        return key switch
        {
            Key.OemPlus or Key.Add => ZoomKey.In,
            Key.OemMinus or Key.Subtract when !shift => ZoomKey.Out,
            Key.D0 or Key.NumPad0 when !shift => ZoomKey.Reset,
            _ => ZoomKey.None,
        };
    }

    /// <summary>
    /// The size the content is laid out at before scaling: the visible area divided by the zoom, but never smaller than
    /// <paramref name="minimum"/> (the window's 100 % minimum), so at a high zoom the content scrolls instead of being squeezed or clipped.
    /// Whole pixels, rounded down: layout rounding of a fraction could make the scaled content a pixel larger than the window,
    /// which would scroll by that pixel and show a scroll bar.
    /// </summary>
    public static Size LayoutSize(Size viewport, double scale, Size minimum) =>
        new(Math.Max(minimum.Width, Fit(viewport.Width, scale)), Math.Max(minimum.Height, Fit(viewport.Height, scale)));

    private static double Fit(double length, double scale) => Math.Floor(length / scale + 1e-9);
}
