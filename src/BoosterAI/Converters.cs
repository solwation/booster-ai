using Avalonia.Data.Converters;
using Avalonia.Media;

namespace BoosterAI;

public static class Converters
{
    public static Func<string, bool>? IsCliMissing { get; set; }

    private static bool Missing(string? id) => id is not null && id != Catalog.ShellOnly && IsCliMissing is { } check && check(id);

    /// <summary>Localised name of an AI CLI id (only "skal"/shell differs from its id).</summary>
    public static readonly IValueConverter LlmName =
        new FuncValueConverter<string?, string?>(id => id is null ? null : Loc.Display("llm", id));

    /// <summary>The CLI is not installed where the tabs run: the agent shows a warning marker after its name (#152).</summary>
    public static readonly IValueConverter LlmMissing = new FuncValueConverter<string?, bool>(Missing);

    /// <summary>The marker's tooltip and accessible name: "codex saknas".</summary>
    public static readonly IValueConverter LlmMissingName =
        new FuncValueConverter<string?, string?>(id => id is null ? null : Loc.Format("agent.missing", Loc.Display("llm", id)));

    /// <summary>#649: a pane drag handle filled with <paramref name="fill"/> draws its dots in <paramref name="light"/> when that
    /// contrasts at least as much as <paramref name="dark"/> (WCAG contrast), else in <paramref name="dark"/>.</summary>
    public static bool WantsLightGripDots(Color fill, Color light, Color dark) =>
        TerminalPalette.Contrast(light, fill) >= TerminalPalette.Contrast(dark, fill);

    /// <summary>The same with the GripDotLightBrush and GripDotDarkBrush tokens from App.axaml (white and black without an app).</summary>
    public static bool WantsLightGripDots(Color fill) =>
        WantsLightGripDots(fill, TokenColor("GripDotLightBrush", Colors.White), TokenColor("GripDotDarkBrush", Colors.Black));

    private static Color TokenColor(string key, Color fallback) =>
        ThemeBrushes.Get(key) is ISolidColorBrush { Color.A: > 0 } b ? b.Color : fallback;

    /// <summary>The handle's <c>light-dots</c> class from the tab colour brush; false for none or a non-solid brush.</summary>
    public static readonly IValueConverter LightGripDots =
        new FuncValueConverter<IBrush?, bool>(b => b is ISolidColorBrush s && WantsLightGripDots(s.Color));
}
