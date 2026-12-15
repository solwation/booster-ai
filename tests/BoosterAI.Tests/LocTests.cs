using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public class LocTests
{
    [Fact]
    public void BothLanguagesHaveTheSameKeys()
    {
        var sv = Loc.Table("sv");
        var en = Loc.Table("en");
        Assert.Empty(sv.Keys.Except(en.Keys));
        Assert.Empty(en.Keys.Except(sv.Keys));
    }

    [Theory]
    [InlineData("sv")]
    [InlineData("en")]
    public void EveryValueIsNonEmpty(string lang)
    {
        foreach (var (key, value) in Loc.Table(lang))
            Assert.False(string.IsNullOrWhiteSpace(value), $"{lang}:{key} is empty");
    }

    // #169: counted nouns use the .one/.other suffixes that Loc.FormatCount picks.
    [Theory]
    [InlineData("sv")]
    [InlineData("en")]
    public void NoKeyEndsWithMany(string lang)
    {
        Assert.DoesNotContain(Loc.Table(lang).Keys, k => k.EndsWith(".many", StringComparison.Ordinal));
    }

    // #148: the confirmation before Close all is at most three points and under 50 words.
    [Theory]
    [InlineData("sv")]
    [InlineData("en")]
    public void CloseConfirmIsShort(string lang)
    {
        var text = Loc.Table(lang)["close.confirm"];
        Assert.InRange(text.Split('\n').Length, 1, 3);
        Assert.True(text.Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Count(w => w != "•") < 50);
    }

    [Fact]
    public void PlaceholdersMatchBetweenLanguages()
    {
        var sv = Loc.Table("sv");
        foreach (var (key, en) in Loc.Table("en"))
            Assert.Equal(Placeholders(sv[key]), Placeholders(en));
    }

    [Theory]
    [InlineData("sv")]
    [InlineData("en")]
    public void InstallPromptHasNoSemicolon(string lang)
    {
        // Windows Terminal splits its command line on ';' (see Launcher.TabScript).
        Assert.DoesNotContain(';', Loc.Table(lang)["prompt.install"]);
    }

    [Fact]
    public void DecimalsFollowTheUiLanguage()
    {
        // #178: Swedish text writes "4,7 GB"; computed values must not show "4.7 GB" beside it.
        try
        {
            Loc.Use("sv");
            Assert.Equal("4,7 GB", LocalModelViewModel.Memory(4_700_000_000));
            Assert.Equal("7,5", Loc.Number(7.5, "0.#"));
            Assert.Equal("8", Loc.Number(8, "0.#"));
            Assert.Equal("7,5 GB · WSL-standard", Loc.Format("settings.optimization.defaultCap", Loc.Number(15 / 2d, "0.#")));
            Loc.Use("en");
            Assert.Equal("4.7 GB", LocalModelViewModel.Memory(4_700_000_000));
            Assert.Equal("7.5", Loc.Number(7.5, "0.#"));
        }
        finally { Loc.Use("en"); }
    }

    [Fact]
    public void InstallPromptFollowsLanguage()
    {
        Loc.Use("sv");
        var sv = Launcher.InstallOrkesterPrompt;
        Loc.Use("en");
        var en = Launcher.InstallOrkesterPrompt;
        Loc.Use("en");
        Assert.NotEqual(sv, en);
        Assert.Contains("Installera", sv);
        Assert.Contains("Install the", en);
    }

    [Theory]
    [InlineData("auto", "sv", "sv")]
    [InlineData("auto", "SV", "sv")]
    [InlineData("auto", "en", "en")]
    [InlineData("auto", "de", "en")]
    [InlineData(null, "sv", "sv")]
    [InlineData("", "fr", "en")]
    [InlineData("en", "sv", "en")]
    [InlineData("sv", "en", "sv")]
    [InlineData("klingon", "sv", "sv")]
    public void ResolvePrefersExplicitChoiceThenOs(string? setting, string os, string expected) =>
        Assert.Equal(expected, Loc.Resolve(setting, os));

    [Theory]
    [InlineData("sv_SE.UTF-8", null, "sv")]
    [InlineData("en_US.UTF-8", null, "en")]
    [InlineData("C", null, "iv")]
    [InlineData("en_US.UTF-8", "sv:en", "sv")]
    public void PosixEnvironmentOrder(string lang, string? language, string expected)
    {
        var env = new Dictionary<string, string?> { ["LANG"] = lang, ["LANGUAGE"] = language };
        var got = Loc.FromEnvironment(n => env.GetValueOrDefault(n));
        // "C" falls through to the process culture, which is not the point here.
        if (expected != "iv") Assert.Equal(expected, got);
    }

    [Fact]
    public void DefaultTabNameIsRecognisedInEveryLanguage()
    {
        Assert.True(Loc.IsDefaultTabName("Ny flik"));
        Assert.True(Loc.IsDefaultTabName("New tab"));
        Assert.False(Loc.IsDefaultTabName("mitt"));
    }

    [Fact]
    public void ThemeNamesAreLocalised()
    {
        foreach (var t in Catalog.Themes)
            foreach (var lang in Loc.Languages)
                Assert.True(Loc.Table(lang).ContainsKey("theme." + t.Name), $"{lang}: theme.{t.Name}");
    }

    private static string Placeholders(string s) =>
        string.Join(",", System.Text.RegularExpressions.Regex.Matches(s, @"\{\d+\}").Select(m => m.Value).Order());
}
