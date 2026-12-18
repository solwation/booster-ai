using System.Globalization;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public class ConverterTests
{
    /// <summary>A missing CLI keeps its plain name; a warning marker after it says "codex saknas" (#152).</summary>
    [Fact]
    public void MissingCliGetsAMarkerInsteadOfATextSuffix()
    {
        var previousLanguage = Loc.Language;
        Loc.Use("sv");
        Converters.IsCliMissing = id => id is "codex" or Catalog.ShellOnly;
        try
        {
            object? Convert(Avalonia.Data.Converters.IValueConverter c, string id) => c.Convert(id, typeof(object), null, CultureInfo.InvariantCulture);
            Assert.Equal("codex", Convert(Converters.LlmName, "codex"));
            Assert.Equal(true, Convert(Converters.LlmMissing, "codex"));
            Assert.Equal("codex saknas", Convert(Converters.LlmMissingName, "codex"));

            Assert.Equal("claude", Convert(Converters.LlmName, "claude"));
            Assert.Equal(false, Convert(Converters.LlmMissing, "claude"));

            // The plain shell is never "missing".
            Assert.Equal("skal", Convert(Converters.LlmName, Catalog.ShellOnly));
            Assert.Equal(false, Convert(Converters.LlmMissing, Catalog.ShellOnly));
        }
        finally
        {
            Converters.IsCliMissing = null;
            Loc.Use(previousLanguage);
        }
    }

    /// <summary>#649: the pane drag handle filled with a tab colour draws its dots in whichever of the light or dark dot token
    /// contrasts more with it.</summary>
    [Theory]
    [InlineData("#1E66F5", true)]   // Standard blue
    [InlineData("#8839EF", true)]   // Standard purple
    [InlineData("#D20F39", true)]   // Standard red
    [InlineData("#E8A317", false)]  // Standard yellow
    [InlineData("#2E9E44", false)]  // Standard green: dark contrasts more than white
    [InlineData("#EA76CB", false)]  // Standard pink
    [InlineData("#00E5FF", false)]  // Neon cyan
    [InlineData("#277DA1", true)]   // Solnedgång blue
    [InlineData("#000000", true)]
    [InlineData("#FFFFFF", false)]
    public void GripDotsAreLightOnDarkTabColoursAndDarkOnLightOnes(string fill, bool light)
    {
        var (dots, converted) = UiSession.Run(() =>
        {
            var color = Avalonia.Media.Color.Parse(fill);
            return (Converters.WantsLightGripDots(color),
                Converters.LightGripDots.Convert(new Avalonia.Media.SolidColorBrush(color), typeof(bool), null, CultureInfo.InvariantCulture));
        });
        Assert.Equal(light, dots);
        Assert.Equal(light, converted);
    }

    /// <summary>Every colour of every tab colour theme gets dots with at least 3:1 (WCAG non-text contrast); no brush, no light dots.</summary>
    [Fact]
    public void GripDotsReachThreeToOneOnEveryThemeColour()
    {
        var r = UiSession.Run(() =>
        {
            Avalonia.Media.Color Token(string key) => ((Avalonia.Media.ISolidColorBrush)ThemeBrushes.Get(key)).Color;
            var (light, dark) = (Token("GripDotLightBrush"), Token("GripDotDarkBrush"));
            var weak = Catalog.Themes.SelectMany(t => t.Colors.Select(hex => (t.Name, hex))).Where(c =>
            {
                var fill = Avalonia.Media.Color.Parse(c.hex);
                var dot = Converters.WantsLightGripDots(fill) ? light : dark;
                return TerminalPalette.Contrast(dot, fill) < 3.0;
            }).Select(c => $"{c.Name} {c.hex}").ToArray();
            return (weak, none: Converters.LightGripDots.Convert(null, typeof(bool), null, CultureInfo.InvariantCulture));
        });
        Assert.Empty(r.weak);
        Assert.Equal(false, r.none);
    }
}
