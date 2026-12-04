using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// The embedded terminal view's colours (#367), from BoosterAI's theme tokens for the current theme: background (BackgroundBrush),
/// text (TextBrush), cursor (the accent, PrimaryFillBrush), selection (the accent over the background) and the 16 ANSI colours from
/// the status tokens (Danger, Success, Warning, Info, ApprovalDot and ResourceCpu for red, green, yellow, blue, magenta and cyan;
/// black, white and their bright variants from the surface and text tokens, so black is dark and white light in both themes).
/// The 256-colour cube and 24-bit colours stay as the CLI asked, but text never ends up unreadable: a foreground with less than
/// 4.5:1 contrast against its actual background (3:1 for dim text) is moved toward white or black until it has it.
/// </summary>
public sealed class TerminalPalette
{
    public const double MinContrast = 4.5, MinDimContrast = 3.0;

    private readonly Dictionary<(uint, uint, bool), Color> _fixed = [];

    public TerminalPalette(Color background, Color foreground, Color cursor, Color selection, IReadOnlyList<Color> ansi)
    {
        if (ansi.Count != 16) throw new ArgumentException("16 ANSI colours", nameof(ansi));
        Background = background;
        Foreground = foreground;
        Cursor = cursor;
        Selection = selection;
        Ansi = [.. ansi];
    }

    public Color Background { get; }
    public Color Foreground { get; }
    public Color Cursor { get; }
    public Color Selection { get; }
    public IReadOnlyList<Color> Ansi { get; }

    /// <summary>The palette for the running app's current theme (the fallback colours of the dark theme without an app, in tests).</summary>
    public static TerminalPalette FromTheme()
    {
        Color Token(string key, string fallback) =>
            ThemeBrushes.Get(key) is ISolidColorBrush { Color.A: > 0 } brush ? brush.Color : Color.Parse(fallback);
        var background = Token("BackgroundBrush", "#14151B");
        var text = Token("TextBrush", "#F2F3F7");
        var surfaceStrong = Token("SurfaceStrongBrush", "#262935");
        var muted = Token("MutedBrush", "#A9ADBC");
        var faint = Token("FaintBrush", "#8A8EA0");
        var accent = Token("PrimaryFillBrush", "#5B5FF2");
        var black = Luminance(surfaceStrong) < Luminance(text) ? surfaceStrong : text;
        var white = Luminance(muted) > Luminance(surfaceStrong) ? muted : surfaceStrong;
        var brightWhite = Luminance(text) > Luminance(background) ? text : background;
        Color[] normal =
        [
            black, Token("DangerBrush", "#FF6B6F"), Token("SuccessBrush", "#5BC26E"), Token("WarningBrush", "#E8A93A"),
            Token("InfoBrush", "#6FA4F0"), Token("ApprovalDotBrush", "#D946EF"), Token("ResourceCpuBrush", "#56B4E9"), white,
        ];
        Color[] bright = [faint, .. normal[1..7].Select(c => Mix(c, brightWhite, 0.25)), brightWhite];
        return new TerminalPalette(background, text, accent, Mix(background, accent, 0.35), [.. normal, .. bright]);
    }

    /// <summary>The colour of an indexed, 24-bit or default colour; <paramref name="foreground"/> picks the default.</summary>
    public Color Resolve(TermColor color, bool foreground) => color.Kind switch
    {
        TermColorKind.Rgb => Color.FromRgb((byte)(color.Value >> 16), (byte)(color.Value >> 8), (byte)color.Value),
        TermColorKind.Indexed => Indexed((int)color.Value),
        _ => foreground ? Foreground : Background,
    };

    private Color Indexed(int n)
    {
        if (n < 16) return Ansi[n];
        if (n < 232)
        {
            n -= 16;
            static byte Level(int v) => (byte)(v == 0 ? 0 : 55 + v * 40);
            return Color.FromRgb(Level(n / 36), Level(n / 6 % 6), Level(n % 6));
        }
        var gray = (byte)(8 + (n - 232) * 10);
        return Color.FromRgb(gray, gray, gray);
    }

    /// <summary>A cell's text and background colours as drawn: inverse swapped, dim faded, and the text readable on its background.</summary>
    public (Color Fg, Color Bg) Colors(in TermCell cell)
    {
        var fg = Resolve(cell.Fg, foreground: true);
        var bg = Resolve(cell.Bg, foreground: false);
        if ((cell.Flags & CellFlags.Inverse) != 0) (fg, bg) = (bg, fg);
        // Bold text in one of the 8 normal colours is shown in its bright variant, as most terminals do.
        if ((cell.Flags & CellFlags.Bold) != 0 && cell.Fg.Kind == TermColorKind.Indexed && cell.Fg.Value < 8 && (cell.Flags & CellFlags.Inverse) == 0)
            fg = Ansi[(int)cell.Fg.Value + 8];
        var dim = (cell.Flags & CellFlags.Dim) != 0;
        return (Readable(dim ? Mix(fg, bg, 0.4) : fg, bg, dim), bg);
    }

    /// <summary>
    /// <paramref name="fg"/> with at least <see cref="MinContrast"/> (dim: <see cref="MinDimContrast"/>) against <paramref name="bg"/>:
    /// unchanged when it has it, else mixed toward white (dark background) or black (light background) just enough.
    /// </summary>
    public Color Readable(Color fg, Color bg, bool dim = false)
    {
        var key = (fg.ToUInt32(), bg.ToUInt32(), dim);
        if (_fixed.TryGetValue(key, out var done)) return done;
        var result = EnsureContrast(fg, bg, dim ? MinDimContrast : MinContrast);
        if (_fixed.Count > 4096) _fixed.Clear();
        _fixed[key] = result;
        return result;
    }

    public static Color EnsureContrast(Color fg, Color bg, double min)
    {
        if (Contrast(fg, bg) >= min) return fg;
        var target = Luminance(bg) < 0.18 ? Avalonia.Media.Colors.White : Avalonia.Media.Colors.Black;
        double lo = 0, hi = 1;
        for (var i = 0; i < 12; i++)
        {
            var mid = (lo + hi) / 2;
            if (Contrast(Mix(fg, target, mid), bg) >= min) hi = mid; else lo = mid;
        }
        return Mix(fg, target, hi);
    }

    public static Color Mix(Color a, Color b, double t)
    {
        static byte L(byte x, byte y, double t) => (byte)Math.Round(x + (y - x) * t);
        return Color.FromRgb(L(a.R, b.R, t), L(a.G, b.G, t), L(a.B, b.B, t));
    }

    /// <summary>WCAG relative luminance.</summary>
    public static double Luminance(Color c)
    {
        static double Lin(byte v) { var s = v / 255.0; return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    /// <summary>WCAG contrast ratio, 1 to 21.</summary>
    public static double Contrast(Color a, Color b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }
}
