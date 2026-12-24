using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// #705: the system voices' status per language (with a fake inventory), the install path, and the notice when read-aloud found no
/// voice, shown once per source and language in a session and never replaced by another language's voice.
/// </summary>
[Collection(ConfigFileCollection.Name)] // EmbeddedSpeechServices.Speech is process-wide; tests here replace it (#758).
public sealed class SystemVoiceTests
{
    private static IReadOnlySet<string> Set(params string[] languages) => languages.ToHashSet(StringComparer.Ordinal);

    private static MainViewModel SystemVm(string language = "auto", params string[] installed)
    {
        var vm = new MainViewModel(new AppConfig
        {
            CheckForUpdates = false, AssistantReadAloud = true, AssistantSpeechLanguage = language, AssistantSpeechLanguageChosen = true,
            AssistantSpeechSource = EmbeddedSpeechVoices.System,
        });
        vm.ListSystemVoices = _ => Task.FromResult<IReadOnlySet<string>?>(Set(installed));
        return vm;
    }

    [Fact]
    public void WindowsInventoryBecomesLanguagesAndOnlyEnglishMeansSwedishIsMissing()
    {
        // The user's machine (#705): OneCore David, Zira and Mark, SAPI David and Zira Desktop, all en-US.
        var english = SystemVoices.ParseWindows("voice:en-US\r\nvoice:en-US\r\nvoice:en-US\r\nvoice:en-US\r\nvoice:en-US\r\n");
        Assert.Equal(Set("en"), english);
        Assert.Equal(Set("sv", "en", "de"), SystemVoices.ParseWindows("Warning: noise\nvoice:sv-SE\nvoice:EN-gb\nvoice:de_DE\nvoice:\nvoice:x-1\n"));
        Assert.Empty(SystemVoices.ParseWindows(""));
    }

    [Fact]
    public void MacAndLinuxReadTheSameVoicesTheSpeechWouldUse()
    {
        const string listing = "Samantha            en_US    # Hello! My name is Samantha.\nDaniel              en_GB    # Hello!\n";
        Assert.Equal(Set("en", "en:male", "en:female"), SystemVoices.MacLanguages(listing));
        Assert.Equal(Set("sv", "sv:female", "en", "en:male", "en:female"), SystemVoices.MacLanguages(listing + "Alva                sv_SE    # Hej!\n"));

        var dir = Directory.CreateTempSubdirectory("booster-piper-").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "sv.onnx"), []);
            File.WriteAllText(Path.Combine(dir, "sv.onnx.json"), """{"language":{"code":"sv_SE"},"audio":{"sample_rate":22050}}""");
            Assert.Equal(Set("sv"), SystemVoices.LinuxLanguages(piper: true, player: true, [dir]));
            // Without piper or a player nothing can be read aloud, whatever voices lie in the folder.
            Assert.Empty(SystemVoices.LinuxLanguages(piper: false, player: true, [dir]));
            Assert.Empty(SystemVoices.LinuxLanguages(piper: true, player: false, [dir]));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task ExplicitVoiceChoicesReportMissingMatchesWithoutChangingLanguage()
    {
        var found = SystemVoices.ParseWindows("voice:en-US:Male\nvoice:en-GB:Female\nvoice:sv-SE:Male");
        Assert.Equal(Set("sv", "sv:male", "en", "en:male", "en:female"), found);
        var vm = new MainViewModel(new AppConfig { CheckForUpdates = false, AssistantSpeechSource = "system" });
        vm.ListSystemVoices = _ => Task.FromResult<IReadOnlySet<string>?>(found);
        await vm.RefreshSystemVoicesAsync();
        vm.SpeechGender = new("female");
        Assert.True(vm.SystemVoiceRows.Single(r => r.Language == "sv").IsMissing);
        Assert.True(vm.SystemVoiceRows.Single(r => r.Language == "en").IsAvailable);
        vm.SpeechGender = new("male");
        Assert.All(vm.SystemVoiceRows, r => Assert.True(r.IsAvailable));
        Assert.Null(AssistantSpeech.MacVoice("Alva sv_SE # Hej", "sv", "male"));
    }

    [Fact]
    public void InstructionsNameEachPlatformsWayToAVoice()
    {
        foreach (var language in new[] { "sv", "en" })
        {
            var table = Loc.Table(language);
            Assert.Contains(language == "sv" ? "Tid och språk → Tal → Lägg till röster" : "Time & language → Speech → Add voices",
                table[SystemVoices.HelpKey(windows: true, mac: false)]);
            Assert.Contains("~/.local/share/piper-voices", table[SystemVoices.HelpKey(windows: false, mac: false)]);
            Assert.Contains(language == "sv" ? "Talat innehåll" : "Spoken Content", table[SystemVoices.HelpKey(windows: false, mac: true)]);
        }
        Assert.Equal("ms-settings:speech", SystemVoices.WindowsSpeechSettings);
    }

    [Fact]
    public async Task AutomaticShowsBothLanguagesAndAFixedLanguageOnlyItsOwn()
    {
        using var vm = SystemVm("auto", "en");
        // Nothing is checked until Settings shows the status.
        Assert.All(vm.SystemVoiceRows, r => Assert.True(r.IsPending));
        await vm.RefreshSystemVoicesAsync();
        Assert.Equal(["sv", "en"], vm.SystemVoiceRows.Select(r => r.Language));
        var sv = vm.SystemVoiceRows[0]; var en = vm.SystemVoiceRows[1];
        Assert.True(sv.IsMissing); Assert.Equal(Loc.Get("assistant.speech.system.missing"), sv.Status);
        Assert.True(en.IsAvailable); Assert.Equal(Loc.Get("assistant.speech.system.available"), en.Status);
        Assert.True(vm.SystemVoiceNeedsHelp);
        Assert.Equal(OperatingSystem.IsWindows(), vm.CanOpenSystemSpeechSettings);

        vm.SpeechLanguage = new("en");
        await vm.SystemVoicesRun;
        Assert.Equal("en", Assert.Single(vm.SystemVoiceRows).Language);
        Assert.False(vm.SystemVoiceNeedsHelp);
        Assert.False(vm.CanOpenSystemSpeechSettings);
        vm.SpeechLanguage = new("sv");
        await vm.SystemVoicesRun;
        Assert.True(Assert.Single(vm.SystemVoiceRows).IsMissing);
    }

    [Fact]
    public async Task TheCheckRunsOnlyForSystemVoicesAndRefreshesOnSourceAndLanguageChanges()
    {
        if (!PlatformSupport.Voice) return; // Without the embedded voice the source is always System.
        var vm = new MainViewModel(new AppConfig { CheckForUpdates = false, AssistantSpeechSource = EmbeddedSpeechVoices.Embedded });
        using var _ = vm;
        var calls = 0;
        IReadOnlySet<string>? answer = Set("en");
        vm.ListSystemVoices = _ => { calls++; return Task.FromResult<IReadOnlySet<string>?>(answer); };
        vm.SpeechLanguage = new("sv");
        Assert.Equal(0, calls);
        await vm.RefreshSystemVoicesAsync();
        Assert.Equal(0, calls); // Built-in voice: no inventory check.
        vm.SpeechSourceSystem = true;
        await vm.SystemVoicesRun;
        Assert.Equal(1, calls);
        Assert.True(Assert.Single(vm.SystemVoiceRows).IsMissing);
        // A voice installed meanwhile shows after the next refresh: here a language change.
        answer = Set("sv", "en");
        vm.SpeechLanguage = new("auto");
        await vm.SystemVoicesRun;
        Assert.Equal(2, calls);
        Assert.All(vm.SystemVoiceRows, r => Assert.True(r.IsAvailable));
        // A failed check says so and still shows how to install a voice.
        answer = null;
        await vm.RefreshSystemVoicesAsync();
        Assert.All(vm.SystemVoiceRows, r => Assert.Equal(Loc.Get("assistant.speech.system.unknown"), r.Status));
        Assert.True(vm.SystemVoiceNeedsHelp);
    }

    [Fact]
    public async Task ACheckStillRunningIsReusedAndNeverBlocksTheCaller()
    {
        using var vm = SystemVm();
        var gate = new TaskCompletionSource<IReadOnlySet<string>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        vm.ListSystemVoices = _ => { calls++; return gate.Task; };
        var first = vm.RefreshSystemVoicesAsync();
        Assert.False(first.IsCompleted);
        Assert.True(vm.SystemVoicesChecking);
        Assert.False(vm.CanCheckSystemVoices);
        Assert.All(vm.SystemVoiceRows, r => Assert.Equal(Loc.Get("assistant.speech.system.checking"), r.Status));
        Assert.Same(first, vm.RefreshSystemVoicesAsync());
        Assert.Equal(1, calls);
        gate.SetResult(Set("sv", "en"));
        await first;
        Assert.False(vm.SystemVoicesChecking);
        Assert.All(vm.SystemVoiceRows, r => Assert.True(r.IsAvailable));
    }

    [Fact]
    public void TheButtonOpensWindowsSpeechSettingsWithoutStartingAnythingInTests()
    {
        using var vm = SystemVm();
        List<string> opened = [];
        vm.OpenLink = url => { opened.Add(url); return true; };
        vm.OpenSystemSpeechSettings();
        Assert.Equal(["ms-settings:speech"], opened);
        Assert.False(vm.Error.IsVisible);
        vm.OpenLink = url => { opened.Add(url); return false; };
        vm.OpenSystemSpeechSettings();
        Assert.True(vm.Error.IsVisible);
        Assert.Equal(ErrorKind.Link, vm.Error.Kind);
        Assert.Contains("ms-settings:speech", vm.Error.Text);
        // #757: a link that fails is a link, not a folder.
        Assert.Equal(Loc.Format("status.linkOpenFailed", "ms-settings:speech"), vm.Error.Text);
    }

    [Fact]
    public async Task AMissingVoiceShowsTheNoticeOncePerLanguageAndNeverUsesAnotherLanguagesVoice()
    {
        using var vm = SystemVm("auto", "en");
        await vm.RefreshSystemVoicesAsync();
        List<(string Text, string Language)> heard = [];
        vm.Speak = (text, language, _) =>
        {
            heard.Add((text, language));
            return Task.FromResult(language == "en" ? SpeechResult.Spoken : SpeechResult.MissingVoice);
        };
        const string swedish = "Testerna är klara och en flik väntar på ditt svar.";
        vm.ApplyMonitorAnswer(new MonitorAnswer(swedish, []), [], "auto");
        await vm.SpeechRun;
        Assert.Equal([(swedish, "sv")], heard);
        Assert.True(vm.VoiceNotice.IsVisible);
        Assert.True(vm.VoiceNotice.IsSystem);
        Assert.Equal(["sv"], vm.VoiceNotice.Languages);
        Assert.Contains(new LanguageChoice("sv").Label, vm.VoiceNotice.Text);
        Assert.Contains(Loc.Get(SystemVoices.HelpKey()), vm.VoiceNotice.Text);
        Assert.Equal(OperatingSystem.IsWindows(), vm.VoiceNotice.CanOpenWindowsSettings);
        // A later status line does not take the notice away; only the user does.
        vm.ShowStatus("Sparat.");
        Assert.True(vm.VoiceNotice.IsVisible);
        vm.VoiceNotice.Hide();

        // Every later monitoring round in Swedish stays silent as before, without the notice coming back.
        for (var i = 0; i < 3; i++)
        {
            vm.ApplyMonitorAnswer(new MonitorAnswer(swedish, []), [], "auto");
            await vm.SpeechRun;
        }
        Assert.False(vm.VoiceNotice.IsVisible);
        Assert.Equal(4, heard.Count);
        Assert.All(heard, h => Assert.Equal("sv", h.Language));
        Assert.Equal(Loc.Format("assistant.speech.missing", new LanguageChoice("sv").Label), vm.SpeechError);
        // English still reads with its own voice.
        vm.ApplyMonitorAnswer(new MonitorAnswer("The tests are done and one tab is waiting for your reply.", []), [], "auto");
        await vm.SpeechRun;
        Assert.Equal("en", heard[^1].Language);
        Assert.False(vm.VoiceNotice.IsVisible);
    }

    [Fact]
    public async Task ASecondMissingLanguageJoinsTheOpenNoticeAndTheSamplePreviewNeverShowsIt()
    {
        using var vm = SystemVm("auto");
        await vm.RefreshSystemVoicesAsync();
        vm.Speak = (_, _, _) => Task.FromResult(SpeechResult.MissingVoice);
        vm.PreviewSpeech();
        await vm.SpeechRun;
        Assert.NotNull(vm.SpeechError); // Settings shows the error beside Provlyssna...
        Assert.False(vm.VoiceNotice.IsVisible); // ...but the main window's notice is only for monitoring.

        vm.ApplyMonitorAnswer(new MonitorAnswer("Testerna är klara och fliken väntar.", []), [], "auto");
        await vm.SpeechRun;
        Assert.Equal(["sv"], vm.VoiceNotice.Languages);
        vm.ApplyMonitorAnswer(new MonitorAnswer("The tests are done and the tab is waiting.", []), [], "auto");
        await vm.SpeechRun;
        Assert.Equal(["sv", "en"], vm.VoiceNotice.Languages);
        Assert.Contains(new LanguageChoice("en").Label, vm.VoiceNotice.Text);
    }

    [Fact]
    public async Task WithTheBuiltInVoiceTheNoticeLeadsToItsDownload()
    {
        if (!PlatformSupport.Voice) return;
        var previous = EmbeddedSpeechServices.Speech;
        var fake = new EmbeddedSpeechTests.FakeSpeech();
        EmbeddedSpeechServices.Speech = fake;
        try
        {
            using var vm = new MainViewModel(new AppConfig { WslDistro = "Ubuntu", CheckForUpdates = false, AssistantReadAloud = true, AssistantSpeechLanguage = "auto", AssistantSpeechLanguageChosen = true });
            Assert.True(vm.SpeechSourceEmbedded);
            var checks = 0;
            vm.ListSystemVoices = _ => { checks++; return Task.FromResult<IReadOnlySet<string>?>(Set()); };
            vm.ApplyMonitorAnswer(new MonitorAnswer("Testerna är klara och fliken väntar.", []), [], "auto");
            await vm.SpeechRun;
            Assert.Equal(Loc.Format("assistant.speech.embedded.missing",
                Loc.Format("assistant.speech.embedded.voice", Loc.Get("language.sv"), EmbeddedSpeechVoices.Swedish.DisplayName)), vm.SpeechError);
            Assert.True(vm.VoiceNotice.IsVisible);
            Assert.True(vm.VoiceNotice.IsEmbedded);
            Assert.False(vm.VoiceNotice.CanOpenWindowsSettings);
            Assert.Equal(Loc.Format("assistant.speech.notice.embedded", new LanguageChoice("sv").Label), vm.VoiceNotice.Text);
            Assert.Empty(fake.Prepared); // Nothing downloads before the click.

            await vm.DownloadNoticeVoiceAsync();
            Assert.Equal(["sv"], fake.Prepared);
            Assert.False(vm.VoiceNotice.IsVisible);
            Assert.Equal(0, checks);
            // Switching to System voices is a different cause: its own notice may show once.
            vm.SpeechSourceSystem = true;
            vm.Speak = (_, _, _) => Task.FromResult(SpeechResult.MissingVoice);
            vm.ApplyMonitorAnswer(new MonitorAnswer("Testerna är klara och fliken väntar.", []), [], "auto");
            await vm.SpeechRun;
            Assert.True(vm.VoiceNotice.IsSystem);
            await vm.StopEmbeddedSpeechAsync();
        }
        finally { EmbeddedSpeechServices.Speech = previous; }
    }

    private static void Settle(Window window) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }

    [Fact]
    public void SettingsShowAMissingSystemVoiceWithoutPreviewAndHowToInstallIt() => UiSession.Run(() =>
    {
        using var vm = SystemVm("auto", "en");
        var opened = new List<string>();
        vm.OpenLink = url => { opened.Add(url); return true; };
        var window = new SettingsWindow(vm) { SelectedTabIndex = SettingsWindow.AssistantTabIndex, Width = 900, Height = 1400 };
        window.Show(); Settle(window);
        try
        {
            Assert.True(window.GetVisualDescendants().OfType<RadioButton>().Single(r => r.Name == "SpeechSourceSystemRadio").IsChecked);
            var panel = window.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "SystemVoicePanel");
            Assert.True(panel.IsEffectivelyVisible);
            var texts = panel.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains(Loc.Get("language.sv"), texts);
            Assert.Contains(Loc.Get("assistant.speech.system.missing"), texts);
            Assert.Contains(Loc.Get("assistant.speech.system.available"), texts);
            var help = panel.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SystemVoiceHelpText");
            Assert.True(help.IsEffectivelyVisible);
            Assert.Equal(vm.SystemVoiceHelp, help.Text);
            var open = panel.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "OpenSpeechSettingsButton");
            Assert.Equal(OperatingSystem.IsWindows(), open.IsEffectivelyVisible);
            Assert.True(panel.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CheckSystemVoicesButton").IsEffectivelyVisible);
            Assert.Empty(opened);
            Assert.Null(vm.SpeechError); // Shown without Provlyssna.

            vm.SpeechLanguage = new("en"); Settle(window);
            Assert.False(help.IsEffectivelyVisible);
            Assert.False(open.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    });
}
