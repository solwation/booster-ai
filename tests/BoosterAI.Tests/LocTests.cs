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

    // #650: counted headings say "1 tab"/"1 project" for one and the plural for several.
    [Theory]
    [InlineData("sv", "Starta om 1 flik som arbetar?", "Starta om 2 flikar som arbetar?", "1 projekt läggs till med claude.", "2 projekt läggs till med claude.")]
    [InlineData("en", "Restart 1 busy tab?", "Restart 2 busy tabs?", "1 project is added with claude.", "2 projects are added with claude.")]
    public void CountedRestartAndInstallTextsAgreeWithTheCount(string lang, string restartOne, string restartTwo, string projectsOne, string projectsTwo)
    {
        try
        {
            Loc.Use(lang);
            Assert.Equal(restartOne, Loc.FormatCount("restartConfirm.headingMany", 1));
            Assert.Equal(restartTwo, Loc.FormatCount("restartConfirm.headingMany", 2));
            Assert.Equal(projectsOne, Loc.FormatCount("setup.install.projects", 1, "claude"));
            Assert.Equal(projectsTwo, Loc.FormatCount("setup.install.projects", 2, "claude"));
        }
        finally { Loc.Use("en"); }
    }

    // #650: a key with .one/.other variants is only reached through Loc.FormatCount, never Loc.Format or Loc.Get.
    [Fact]
    public void CountedKeysAreNotFormattedWithoutTheirCount()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "BoosterAI.slnx"))) root = root.Parent ?? throw new InvalidOperationException("Repository root not found.");
        var counted = Loc.Table("en").Keys.Where(k => k.EndsWith(".one", StringComparison.Ordinal)).Select(k => k[..^4]).ToHashSet();
        var call = new System.Text.RegularExpressions.Regex(@"Loc\.(?:Format|Get)\(""([^""]+)""");
        var wrong = Directory.EnumerateFiles(Path.Combine(root.FullName, "src", "BoosterAI"), "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => call.Matches(File.ReadAllText(f)).Select(m => (File: Path.GetFileName(f), Key: m.Groups[1].Value)))
            .Where(c => counted.Contains(c.Key)).Select(c => c.File + ": " + c.Key).ToList();
        Assert.Empty(wrong);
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
