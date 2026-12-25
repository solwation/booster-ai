using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// Settings → AI assistance → Provlyssna (#722): the sample reaches the embedded engine with the voice the language and gender pick
/// (#718), a second click stops a sample that is still starting instead of restarting the engine, and a sample that cannot play
/// shows why, right below the button, instead of staying silent.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class SpeechPreviewTests : IDisposable
{
    private readonly string _language = Loc.Language;
    private readonly IEmbeddedSpeech _speech = EmbeddedSpeechServices.Speech;
    private readonly string _directory = Directory.CreateTempSubdirectory("booster-preview-").FullName;

    public void Dispose()
    {
        EmbeddedSpeechServices.Speech = _speech;
        Loc.Use(_language);
        Directory.Delete(_directory, true);
    }

    private static MainViewModel Vm(string language, string gender, string source = EmbeddedSpeechVoices.Embedded) => new(new AppConfig
    {
        WslDistro = "Ubuntu", CheckForUpdates = false, AssistantReadAloud = true, AssistantSpeechLanguage = language,
        AssistantSpeechLanguageChosen = true, AssistantSpeechGender = gender, AssistantSpeechSource = source,
    });

    /// <summary>The voice's name as Settings lists it, which the errors use.</summary>
    private static string Title(EmbeddedSpeechVoice voice) =>
        Loc.Format("assistant.speech.embedded.voice", Loc.Get("language." + voice.Language), voice.DisplayName);

    /// <summary>Marks a voice as prepared without downloading it: empty pinned files, the engine and the marker.</summary>
    private static void FakePrepared(EmbeddedSpeech speech, EmbeddedSpeechVoice voice)
    {
        foreach (var file in voice.Files)
        {
            var path = speech.ModelFilePath(voice, file.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, []);
        }
        var engine = Path.Combine(speech.DirectoryPath, "node_modules", "sherpa-onnx-node");
        Directory.CreateDirectory(engine);
        File.WriteAllText(Path.Combine(engine, "package.json"), "{}");
        File.WriteAllText(Path.Combine(speech.DirectoryPath, voice.PreparedMarkerName), voice.PreparedVersion);
    }

    /// <summary>A fake speech-host worker: ready, then for each speak line the reply in $2; the text it got goes to $1.</summary>
    private static ProcessStartInfo Worker(string log, string reply)
    {
        const string script = """
            printf '%s\n' '{"type":"ready"}'
            while IFS= read -r line; do printf '%s\n' "$line" >> "$1"; printf '%s\n' "$2"; done
            """;
        var info = new ProcessStartInfo("bash") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-c", script, "fixture", log, reply }) info.ArgumentList.Add(arg);
        return info;
    }

    private const string Audio = """{"type":"audio","rate":22050,"pcm":"AAABAAIA"}""";

    [LinuxTheory]
    [InlineData("sv", "sv", "default", "sv")]
    [InlineData("sv", "sv", "female", "sv-female")]
    [InlineData("sv", "sv", "male", "sv")]
    [InlineData("sv", "en", "default", "en")]
    [InlineData("sv", "en", "male", "en-male")]
    [InlineData("en", "en", "female", "en")]
    [InlineData("sv", "auto", "female", "sv-female")]
    [InlineData("en", "auto", "male", "en-male")]
    [InlineData("en", "auto", "default", "en")]
    public async Task PreviewReachesTheEmbeddedEngineWithTheChosenVoice(string ui, string language, string gender, string voiceId)
    {
        Loc.Use(ui);
        var log = Path.Combine(_directory, "lines");
        List<(bool Prepare, string Voice)> started = [];
        List<int> played = [];
        var speech = new EmbeddedSpeech(_directory, (prepare, voice) => { started.Add((prepare, voice)); return Worker(log, Audio); },
            (pcm, rate, _) => { played.Add(pcm.Length); return Task.FromResult(true); });
        foreach (var voice in EmbeddedSpeechVoices.All) FakePrepared(speech, voice);
        EmbeddedSpeechServices.Speech = speech;
        using var vm = Vm(language, gender);
        Assert.False(vm.SpeechPreviewing);
        Assert.Equal(Loc.Get("assistant.speech.preview"), vm.SpeechPreviewText);
        vm.PreviewSpeech();
        Assert.True(vm.SpeechPreviewing);
        Assert.Equal(Loc.Get("assistant.speech.preview.stop"), vm.SpeechPreviewText);
        await vm.SpeechRun;
        await vm.StopEmbeddedSpeechAsync();

        Assert.Null(vm.SpeechError);
        Assert.Equal((false, voiceId), Assert.Single(started));
        Assert.Equal([6], played);
        // In Automatiskt the sample is in the app's language; otherwise in the chosen one.
        var sampleLanguage = language == AppConfig.AutoSpeechLanguage ? ui : language;
        Assert.Equal(Loc.Table(sampleLanguage)["assistant.speech.sample"],
            JsonDocument.Parse(Assert.Single(File.ReadAllLines(log))).RootElement.GetProperty("text").GetString());
        Assert.False(vm.SpeechPreviewing);
        Assert.Equal(Loc.Get("assistant.speech.preview"), vm.SpeechPreviewText);
    }

    [LinuxFact]
    public async Task APreviewThatCannotPlayShowsWhyInsteadOfSilence()
    {
        Loc.Use("sv");
        var log = Path.Combine(_directory, "lines");
        var reply = Audio;
        var plays = true;
        List<string> started = [];
        var speech = new EmbeddedSpeech(_directory, (_, voice) => { started.Add(voice); return Worker(log, reply); },
            (_, _, _) => Task.FromResult(plays));
        FakePrepared(speech, EmbeddedSpeechVoices.English);
        EmbeddedSpeechServices.Speech = speech;
        using var vm = Vm("en", "male");
        try
        {
            // Only the standard English voice is downloaded: the error names the male voice the gender picked, and nothing starts.
            vm.PreviewSpeech();
            await vm.SpeechRun;
            Assert.Equal(Loc.Format("assistant.speech.embedded.missing", Title(EmbeddedSpeechVoices.Joe)), vm.SpeechError);
            Assert.Contains("English – Joe (Piper)", vm.SpeechError);
            Assert.Empty(started);
            Assert.False(vm.SpeechPreviewing);

            // The engine answers with an error, or the audio cannot be played: a message, never silence.
            FakePrepared(speech, EmbeddedSpeechVoices.Joe);
            reply = """{"type":"error"}""";
            vm.PreviewSpeech();
            await vm.SpeechRun;
            Assert.Equal(Loc.Format("assistant.speech.embedded.playFailed", Title(EmbeddedSpeechVoices.Joe)), vm.SpeechError);
            Assert.Equal(["en-male"], started);

            reply = Audio;
            plays = false;
            vm.PreviewSpeech();
            await vm.SpeechRun;
            Assert.Equal(Loc.Format("assistant.speech.embedded.playFailed", Title(EmbeddedSpeechVoices.Joe)), vm.SpeechError);

            plays = true;
            vm.PreviewSpeech();
            await vm.SpeechRun;
            Assert.Null(vm.SpeechError);
        }
        finally { await vm.StopEmbeddedSpeechAsync(); }
    }

    /// <summary>
    /// #774: Joe was prepared (its marker is current) but its model file has gone. Settings shows it as incomplete with a button that
    /// downloads what is missing, not as never downloaded, and reading aloud says it is incomplete instead of staying silent.
    /// </summary>
    [LinuxFact]
    public async Task AVoiceWhoseModelFileWentMissingIsShownAndReportedAsIncomplete()
    {
        Loc.Use("en");
        List<string> started = [];
        var speech = new EmbeddedSpeech(_directory, (_, voice) => { started.Add(voice); return Worker(Path.Combine(_directory, "lines"), Audio); },
            (_, _, _) => Task.FromResult(true));
        FakePrepared(speech, EmbeddedSpeechVoices.Joe);
        File.Delete(speech.ModelFilePath(EmbeddedSpeechVoices.Joe, EmbeddedSpeechVoices.Joe.Model));
        EmbeddedSpeechServices.Speech = speech;
        using var vm = Vm("en", "male");
        try
        {
            var joe = vm.EmbeddedSpeechVoiceOptions.Single(o => o.Voice == EmbeddedSpeechVoices.Joe);
            Assert.True(joe.IsIncomplete);
            Assert.False(joe.IsPrepared);
            Assert.False(joe.IsStatusMuted);
            Assert.StartsWith("Incomplete – ", joe.Status);
            Assert.DoesNotContain("Not downloaded", joe.Status);
            Assert.Equal(Loc.Get("assistant.speech.embedded.downloadMissing"), joe.DownloadText);
            Assert.True(joe.ShowDownload);
            Assert.True(joe.CanDownload);
            Assert.True(joe.HasLocalFiles);
            // A voice never downloaded is still "Not downloaded" with the plain Download button.
            var swedish = vm.EmbeddedSpeechVoiceOptions.Single(o => o.Voice == EmbeddedSpeechVoices.Swedish);
            Assert.False(swedish.IsIncomplete);
            Assert.True(swedish.IsStatusMuted);
            Assert.Equal(Loc.Get("assistant.speech.embedded.download"), swedish.DownloadText);

            vm.PreviewSpeech();
            await vm.SpeechRun;
            Assert.Equal(Loc.Format("assistant.speech.embedded.incompleteMissing", Title(EmbeddedSpeechVoices.Joe)), vm.SpeechError);
            Assert.Empty(started);
            // The main window's notice after a silent monitoring message says the same.
            vm.ShowMissingVoiceNotice(EmbeddedSpeechVoices.Embedded, "en");
            Assert.Equal(Loc.Format("assistant.speech.notice.embeddedIncomplete", new LanguageChoice("en").Label), vm.VoiceNotice.Text);
        }
        finally { await vm.StopEmbeddedSpeechAsync(); }
    }

    /// <summary>#774: the worker found a file damaged at start; the voice turns incomplete until a download, and nothing is deleted.</summary>
    [LinuxFact]
    public async Task AWorkerThatFindsADamagedFileMakesTheVoiceIncomplete()
    {
        Loc.Use("en");
        var incomplete = new ProcessStartInfo("bash") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-c", """printf '%s\n' '{"type":"incomplete"}'; exit 1""" }) incomplete.ArgumentList.Add(arg);
        var prepared = new ProcessStartInfo("bash") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-c", """printf '%s\n' '{"type":"prepared"}'""" }) prepared.ArgumentList.Add(arg);
        var speech = new EmbeddedSpeech(_directory, (prepare, _) => prepare ? prepared : incomplete, (_, _, _) => Task.FromResult(true));
        FakePrepared(speech, EmbeddedSpeechVoices.English);
        EmbeddedSpeechServices.Speech = speech;
        Assert.True(speech.IsPrepared("en"));
        Assert.Equal(SpeechResult.NotPrepared, await speech.SpeakAsync("", "Hello", "en", 100, CancellationToken.None));
        Assert.False(speech.HasWorker);
        Assert.False(speech.IsPrepared("en"));
        var status = speech.GetStatus("en");
        Assert.True(status.IsIncomplete);
        Assert.True(File.Exists(speech.ModelFilePath(EmbeddedSpeechVoices.English, EmbeddedSpeechVoices.English.Model)));
        using var vm = Vm("en", "default");
        try
        {
            var english = vm.EmbeddedSpeechVoiceOptions.Single(o => o.Voice == EmbeddedSpeechVoices.English);
            Assert.True(english.IsIncomplete);
            Assert.StartsWith("Incomplete", english.Status);
            // Downloading what is missing makes it ready again.
            await vm.PrepareEmbeddedSpeechAsync("en");
            Assert.True(speech.IsPrepared("en"));
            Assert.False(speech.GetStatus("en").IsIncomplete);
            Assert.True(vm.EmbeddedSpeechVoiceOptions.Single(o => o.Voice == EmbeddedSpeechVoices.English).IsPrepared);
        }
        finally { await vm.StopEmbeddedSpeechAsync(); }
    }

    [Fact]
    public async Task ASecondClickStopsAStartingPreviewInsteadOfRestartingIt()
    {
        if (!PlatformSupport.Voice) return;
        var fake = new EmbeddedSpeechTests.FakeSpeech { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        fake.Prepared.Add("sv-female");
        EmbeddedSpeechServices.Speech = fake;
        using var vm = Vm("sv", "female");
        vm.PreviewSpeech();
        Assert.True(vm.SpeechPreviewing);
        var first = fake.Token;
        vm.PreviewSpeech();
        Assert.True(first.IsCancellationRequested);
        Assert.False(vm.SpeechPreviewing);
        Assert.Equal(Loc.Get("assistant.speech.preview"), vm.SpeechPreviewText);
        fake.Gate.SetResult(SpeechResult.Failed);
        await vm.SpeechRun;
        Assert.Null(vm.SpeechError); // Stopped by the user: no error.
        Assert.Equal([("Ubuntu", Loc.Table("sv")["assistant.speech.sample"], "sv-female")], fake.Spoken);

        // The next click starts it again.
        fake.Gate = null;
        vm.PreviewSpeech();
        await vm.SpeechRun;
        Assert.Equal(2, fake.Spoken.Count);
        Assert.False(vm.SpeechPreviewing);
        Assert.Null(vm.SpeechError);
    }

    [Fact]
    public async Task TheSystemVoicePreviewKeepsItsOwnMessages()
    {
        var fake = new EmbeddedSpeechTests.FakeSpeech();
        EmbeddedSpeechServices.Speech = fake;
        using var vm = Vm("en", "male", EmbeddedSpeechVoices.System);
        vm.ListSystemVoices = _ => Task.FromResult<IReadOnlySet<string>?>(new HashSet<string>());
        List<(string Text, string Language)> heard = [];
        var result = SpeechResult.Failed;
        vm.Speak = (text, language, _) => { heard.Add((text, language)); return Task.FromResult(result); };
        vm.PreviewSpeech();
        await vm.SpeechRun;
        Assert.Equal(Loc.Format("assistant.speech.failed", Loc.Get("language.en")), vm.SpeechError);
        result = SpeechResult.Spoken;
        vm.PreviewSpeech();
        await vm.SpeechRun;
        Assert.Null(vm.SpeechError);
        Assert.Equal(2, heard.Count);
        Assert.All(heard, h => Assert.Equal("en", h.Language));
        Assert.Empty(fake.Spoken);
    }

    private static void Settle(Window window) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }

    [Fact]
    public Task SettingsShowTheStartingSampleAndItsErrorRightBelowTheButton() => UiSession.RunAsync(async () =>
    {
        var fake = new EmbeddedSpeechTests.FakeSpeech { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        EmbeddedSpeechServices.Speech = fake;
        using var vm = Vm("en", "male", PlatformSupport.Voice ? EmbeddedSpeechVoices.Embedded : EmbeddedSpeechVoices.System);
        vm.ListSystemVoices = _ => Task.FromResult<IReadOnlySet<string>?>(new HashSet<string>());
        var gate = new TaskCompletionSource<SpeechResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.Speak = (_, _, _) => gate.Task;
        var window = new SettingsWindow(vm) { SelectedTabIndex = SettingsWindow.AssistantTabIndex, Width = 900, Height = 1400 };
        window.Show(); Settle(window);
        try
        {
            T Find<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
            var button = Find<Button>("SpeechPreviewButton");
            var status = Find<TextBlock>("SpeechPreviewStatus");
            var error = Find<TextBlock>("SpeechErrorText");
            Assert.Equal(Loc.Get("assistant.speech.preview"), button.Content);
            Assert.False(status.IsEffectivelyVisible);
            Assert.False(error.IsEffectivelyVisible);

            vm.PreviewSpeech(); Settle(window);
            Assert.Equal(Loc.Get("assistant.speech.preview.stop"), button.Content);
            Assert.True(status.IsEffectivelyVisible);
            Assert.Equal(Loc.Get("assistant.speech.preview.playing"), status.Text);

            gate.SetResult(PlatformSupport.Voice ? SpeechResult.NotPrepared : SpeechResult.Failed);
            await vm.SpeechRun; Settle(window);
            Assert.Equal(Loc.Get("assistant.speech.preview"), button.Content);
            Assert.False(status.IsEffectivelyVisible);
            Assert.True(error.IsEffectivelyVisible);
            Assert.Equal(vm.SpeechError, error.Text);
            Assert.False(string.IsNullOrEmpty(error.Text));
            // Between the button and the voice list, so it shows without scrolling past the downloads.
            var below = button.TranslatePoint(new(0, button.Bounds.Height), window)!.Value.Y;
            var top = error.TranslatePoint(new(0, 0), window)!.Value.Y;
            var list = Find<EmbeddedSpeechSettingsView>("EmbeddedSpeechSettings").TranslatePoint(new(0, 0), window)!.Value.Y;
            Assert.InRange(top - below, 0, 80);
            Assert.True(top < list);
        }
        finally { window.Close(); }
    });
}
