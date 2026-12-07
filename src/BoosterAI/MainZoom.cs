using Avalonia;
using Avalonia.Input;

namespace BoosterAI;

/// <summary>What a key press asks of the window zoom (#298, #304).</summary>
public enum ZoomKey { None, In, Out, Reset }

/// <summary>
/// The window zoom (#298), shared by every BoosterAI window (#304): the whole window content scales in fixed steps, saved as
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
    /// Ctrl+numpad Subtract zoom out, Ctrl+0 and Ctrl+numpad 0 reset. Alt or Meta with them is someone else's shortcut (e.g. AltGr).
    /// Checks <paramref name="keySymbol"/> first so layouts whose "+", "=" or "-" sit on a different virtual key still work (#403).
    /// </summary>
    public static ZoomKey Command(Key key, KeyModifiers modifiers) => Command(key, modifiers, null);

    public static ZoomKey Command(Key key, KeyModifiers modifiers, string? keySymbol)
    {
        if (!modifiers.HasFlag(KeyModifiers.Control) || (modifiers & (KeyModifiers.Alt | KeyModifiers.Meta)) != 0) return ZoomKey.None;
        var shift = modifiers.HasFlag(KeyModifiers.Shift);
        var bySymbol = keySymbol switch
        {
            "+" => ZoomKey.In,
            "=" when !shift => ZoomKey.In,
            "-" or "\u2212" when !shift => ZoomKey.Out,
            "0" when !shift => ZoomKey.Reset,
            _ => ZoomKey.None,
        };
        if (bySymbol != ZoomKey.None) return bySymbol;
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
        new(LayoutLength(viewport.Width, scale, minimum.Width), LayoutLength(viewport.Height, scale, minimum.Height));

    /// <summary>One direction of <see cref="LayoutSize"/>.</summary>
    public static double LayoutLength(double viewport, double scale, double minimum) => Math.Max(minimum, Math.Floor(viewport / scale + 1e-9));

    /// <summary>The automatic factor never zooms out further than this (#301): the text must stay readable.</summary>
    public const double AutoFloor = 0.67;

    /// <summary>
    /// A factor this close to 1 counts as 1 (#301): screens a few percent apart in density read alike, and a 97 % zoom would
    /// only blur the text slightly for no visible gain.
    /// </summary>
    public const double AutoDeadBand = 0.95;

    /// <summary>Raw DPI outside this range is a placeholder some projectors and virtual displays report, not a measurement.</summary>
    public const double MinPlausibleDpi = 50, MaxPlausibleDpi = 600;

    /// <summary>
    /// A screen's physical density in logical pixels per inch (#301): its raw DPI (physical pixels per inch) divided by its
    /// scaling (1.5 at 150 %). Null, meaning unknown, when either value is missing or implausible.
    /// </summary>
    public static double? Density(double? rawDpi, double scaling) =>
        rawDpi is { } dpi && dpi >= MinPlausibleDpi && dpi <= MaxPlausibleDpi && scaling > 0 && double.IsFinite(scaling)
            ? dpi / scaling : null;

    /// <summary>
    /// The automatic zoom factor for the screen the window is on (#301): its density over the densest connected screen's, so
    /// text keeps about the same physical size as there. It only zooms out (at most 1), never below <paramref name="floor"/>,
    /// and is 1 when the current screen's density is unknown or no other screen with a known density is denser.
    /// </summary>
    /// <param name="current">The current screen's density (logical pixels per inch), null when unknown.</param>
    /// <param name="densities">Every connected screen's density, the current one included; unknown ones are null.</param>
    public static double AutoFactor(double? current, IEnumerable<double?> densities, double floor = AutoFloor)
    {
        if (current is not { } here || here <= 0) return 1;
        var densest = densities.Where(d => d is > 0).Select(d => d!.Value).DefaultIfEmpty(here).Max();
        var factor = here / Math.Max(densest, here);
        return factor >= AutoDeadBand ? 1 : Math.Clamp(factor, floor, 1);
    }

    /// <summary>
    /// The level the window shows (#301): the user's own step times the automatic factor, in whole percent so the shown
    /// percentage is the real scale, kept within <see cref="Min"/>–<see cref="Max"/>. With a factor of 1 it is the step itself.
    /// </summary>
    public static int Effective(int manualPercent, double autoFactor)
    {
        var factor = autoFactor is > 0 and < 1 ? autoFactor : 1;
        return Math.Clamp((int)Math.Round(Normalize(manualPercent) * factor, MidpointRounding.AwayFromZero), Min, Max);
    }
}
