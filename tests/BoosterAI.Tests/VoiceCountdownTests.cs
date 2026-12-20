using Avalonia;
using Avalonia.Input;
using Avalonia.Automation;
using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

[Collection(ConfigFileCollection.Name)]
public sealed class VoiceCountdownTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-voice-delay-").FullName;
    private readonly string _language = Loc.Language;
    public VoiceCountdownTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    public void Dispose() { Loc.Use(_language); TestFolder.Delete(_root); }
    private static VoicePromptOptions Options(int seconds) => new("fake", "Ubuntu", false, true, "codex", "standard", "", AutoSubmitSeconds: seconds);
    private static VoiceRecipient Recipient(Func<string, CancellationToken, Task<bool>>? send = null) => new("Atlas · codex", () => true, send ?? ((_, _) => Task.FromResult(true)));

    private sealed class Runtime : IVoiceRuntime
    {
        public string ModelName => "Synthetic model";
        public bool IsPrepared => true;
        public IReadOnlyList<VoiceInputDevice> GetInputDevices() => [new("fake", "Synthetic microphone")];
        public IVoiceCapture CreateCapture() => new Capture();
        public IVoiceTranscriber CreateTranscriber(string distro) => new Transcriber();
        public Task PrepareAsync(string distro, IProgress<string>? progress, CancellationToken cancellation) => Task.CompletedTask;
        private sealed class Capture : IVoiceCapture
        {
            public double Level => .4;
            public Task StartAsync(string deviceId, CancellationToken cancellation) => Task.CompletedTask;
            public float[] Snapshot() => [.2f];
            public Task<float[]> StopAsync(CancellationToken cancellation) => Task.FromResult(Snapshot());
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
        private sealed class Transcriber : IVoiceTranscriber
        {
            public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellation) => Task.FromResult("Synthetic transcript");
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(1)][InlineData(5)][InlineData(17)][InlineData(60)]
    public async Task ConfiguredDeadlineStartsAfterFinalTextAndSendsExactlyOnce(int seconds)
    {
        var now = DateTimeOffset.UtcNow; var sent = 0;
        await using var model = new VoicePromptViewModel(new Runtime(), null, Options(seconds), [Recipient((_, _) => { sent++; return Task.FromResult(true); })], clock: () => now);
        await model.StartAsync(); Assert.False(model.HasCountdown); now = now.AddSeconds(35); await model.StopAsync();
        Assert.Equal(seconds, model.Countdown); Assert.Contains(seconds.ToString(), model.SendText);
        var deadline = now.AddSeconds(seconds); now = deadline.AddTicks(-1); model.Tick(); Assert.Equal(1, model.Countdown); Assert.Equal(0, sent);
        now = deadline; model.Tick(); model.Tick(); Assert.Equal(1, sent); Assert.Equal(VoicePromptState.Sent, model.State);
    }

    [Theory]
    [InlineData("countdown", 5, 0.4, 3)][InlineData("countdown", 17, 0.4, 11)][InlineData("review", 5, 0.0, 5)]
    public async Task ASampleStillsCountdownDoesNotFollowRealTime(string section, int seconds, double progress, int left)
    {
        // #624: a still is never ticked, so however long rendering takes, its fill and number stay put.
        var now = DateTimeOffset.UtcNow;
        await using var model = new VoicePromptViewModel(null, null, Options(seconds), [Recipient()], clock: () => now);
        model.ShowSample(section);
        foreach (var later in new[] { 0, 1, 2, 30 })
        {
            now = now.AddSeconds(later);
            Assert.Equal(progress, model.CountdownProgress); Assert.Equal(left, model.Countdown); Assert.True(model.HasCountdown);
        }
    }

    [Theory]
    [InlineData(-5, 1)][InlineData(0, 1)][InlineData(90, 60)]
    public async Task InvalidStoredAndInjectedValuesAreBounded(int requested, int expected)
    {
        var config = new AppConfig { VoiceAutoSubmitSeconds = requested }; Assert.Equal(expected, config.VoiceAutoSubmitSeconds);
        await using var model = new VoicePromptViewModel(null, null, Options(requested), [Recipient()]);
        model.ShowSample(false); Assert.Equal(expected, model.Countdown);
    }

    [Fact]
    public void DefaultAndPersistenceAndMergeKeepTheConfiguredValue() => UiSession.Run(() =>
    {
        using var vm = new MainViewModel(new AppConfig()); Assert.False(vm.VoiceAutoSubmit); Assert.Equal(5, vm.VoiceAutoSubmitSeconds);
        vm.VoiceAutoSubmitSeconds = 23; vm.Save(); Assert.Equal(23, ConfigStore.Load().VoiceAutoSubmitSeconds); Assert.Equal(23, vm.VoiceOptions.AutoSubmitSeconds);
        var baseline = new AppConfig(); var own = new AppConfig(); var disk = new AppConfig { VoiceAutoSubmitSeconds = 18 };
        Assert.True(ConfigMerge.TakeOthers(own, baseline, disk)); Assert.Equal(18, own.VoiceAutoSubmitSeconds);
        own.VoiceAutoSubmitSeconds = 9; disk.VoiceAutoSubmitSeconds = 30; ConfigMerge.TakeOthers(own, baseline, disk); Assert.Equal(9, own.VoiceAutoSubmitSeconds);
        File.WriteAllText(ConfigStore.PathOnDisk, "{}"); Assert.Equal(5, ConfigStore.Load().VoiceAutoSubmitSeconds);
    });

    [Theory]
    [InlineData("sv")][InlineData("en")]
    public void CountdownIsOnTheSendButtonAndInteractionRestoresManualLabel(string language) => UiSession.Run(() =>
    {
        Loc.Use(language); var model = new VoicePromptViewModel(null, null, Options(12), [Recipient()]); model.ShowSample(false);
        var window = new VoicePromptWindow(model) { Sample = true }; window.Show(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        try
        {
            var button = window.FindControl<Button>("SendButton")!;
            var label = window.FindControl<TextBlock>("SendLabel")!; Assert.Equal(model.SendText, label.Text); Assert.Contains("12", label.Text);
            Assert.Equal(model.SendAccessibleText, AutomationProperties.GetName(button));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == model.SendAccessibleText);
            model.UserInteracted(); Dispatcher.UIThread.RunJobs(); Assert.Equal(Loc.Get("voice.send"), label.Text); Assert.False(model.HasCountdown);
            model.Text = "edited"; model.Tick(); Assert.False(model.HasCountdown);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("sv")][InlineData("en")]
    public Task SettingsExposeSecondsRangeWithoutEnablingAutomaticSend(string language) => UiSession.RunAsync(async () =>
    {
        Loc.Use(language); var previous = VoiceServices.Runtime; VoiceServices.Runtime = new Runtime();
        using var vm = new MainViewModel(new AppConfig()); var window = new SettingsWindow(vm) { SelectedTabIndex = 5, Height = 820 }; window.Show();
        await window.RefreshVoiceDevicesAsync();
        try
        {
            Dispatcher.UIThread.RunJobs(); var seconds = window.FindControl<NumericUpDown>("VoiceAutoSubmitSecondsBox")!;
            Assert.Equal(1, seconds.Minimum); Assert.Equal(60, seconds.Maximum); Assert.Equal(5, seconds.Value); Assert.False(seconds.IsEffectivelyEnabled);
            vm.VoiceAutoSubmit = true; Dispatcher.UIThread.RunJobs(); Assert.True(seconds.IsEffectivelyEnabled);
            seconds.Value = 19; Dispatcher.UIThread.RunJobs(); Assert.Equal(19, vm.VoiceAutoSubmitSeconds);
            if (Environment.GetEnvironmentVariable("BOOSTERAI_VOICE_FOLLOWUP_EVIDENCE") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory); window.UpdateLayout(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
                using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame); frame.Save(Path.Combine(directory, "voice-delay-settings-" + language + ".png"));
            }
        }
        finally { window.Close(); VoiceServices.Runtime = previous; }
    });
    [Theory]
    [InlineData("sv")][InlineData("en")]
    public Task ManualClickAtButtonEdgeDuringCountdownSendsExactlyOnce(string language) => UiSession.RunAsync(async () =>
    {
        Loc.Use(language); var sent = 0;
        var model = new VoicePromptViewModel(new Runtime(), null, Options(60), [Recipient((_, _) => { sent++; return Task.FromResult(true); })]);
        await model.StartAsync(); await model.StopAsync();
        var window = new VoicePromptWindow(model) { Sample = true, SentReceiptTime = TimeSpan.Zero }; window.Show(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        try
        {
            var button = window.FindControl<Button>("SendButton")!; var width = button.Bounds.Width;
            var point = button.TranslatePoint(new Point(2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.False(model.HasCountdown); Assert.Equal(width, button.Bounds.Width);
            window.MouseUp(point, MouseButton.Left); Dispatcher.UIThread.RunJobs(); await window.Cleanup;
            Assert.Equal(1, sent); Assert.False(window.IsVisible);
        }
        finally { if (window.IsVisible) window.Close(); await window.Cleanup; }
    });

    [VoiceFact]
    public Task CountdownArmsAndDisplaysAcrossConsecutiveVoiceWindows() => UiSession.RunAsync(async () =>
    {
        var previousRuntime = VoiceServices.Runtime;
        var previousRefiner = VoiceServices.Refiner;
        try
        {
            VoiceServices.Runtime = new Runtime();
            VoiceServices.Refiner = new Refiner(r => VoiceRewriteResult.Prompt("Refined: " + r.Text));
            using var vm = new MainViewModel(new AppConfig
            {
                Tabs = [new() { Name = "Atlas", Directory = "/work/atlas" }],
                VoiceInputDevice = "fake",
                VoiceAutoSubmit = true,
                VoiceAutoSubmitSeconds = 5,
                VoiceAutoRewrite = true,
                AssistantVoice = true,
                CheckForUpdates = false,
                CloseButton = CloseButtonPolicy.Exit
            });
            var tab = vm.Tabs[0];
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.Session = new TabSession(_root, DateTime.UtcNow);
            tab.Track = tab.Session.NewTrack();
            File.WriteAllText(Path.Combine(tab.Session.Directory, tab.Track!.Id + ".log"),
                "1 start pid=42 starttime=1\n2 cli-start\n3 mirror-ready protocol=1\n4 ready\n");
            File.WriteAllText(Path.Combine(tab.Session.Directory, TabMirror.ScreenFile(tab.Track.Id)),
                new MirrorHeader("stream-1", 0, 80, 24, false, null, 0).Format());
            tab.SetState(TabState.Running, null);
            tab.RefreshInputState(tab.Session.ReadLog(tab.Track.Id), DateTime.UtcNow);

            var main = new MainWindow(vm);
            main.Show(); Dispatcher.UIThread.RunJobs(); main.UpdateLayout();
            try
            {
                for (var round = 1; round <= 4; round++)
                {
                    main.KeyPress(Key.F8, RawInputModifiers.None, PhysicalKey.F8, null);
                    Dispatcher.UIThread.RunJobs();
                    var popup = main.OwnedWindows.OfType<VoicePromptWindow>().Single();
                    popup.SentReceiptTime = TimeSpan.Zero;
                    for (var i = 0; i < 200 && !popup.Model.IsListening; i++) { await Task.Delay(5); Dispatcher.UIThread.RunJobs(); }
                    popup.KeyRelease(Key.F8, RawInputModifiers.None, PhysicalKey.F8, null);
                    Dispatcher.UIThread.RunJobs();
                    for (var i = 0; i < 200 && popup.Model.State != VoicePromptState.Ready; i++) { await Task.Delay(5); Dispatcher.UIThread.RunJobs(); }
                    Dispatcher.UIThread.RunJobs(); popup.UpdateLayout();

                    Assert.True(popup.Model.HasCountdown, $"Round {round}: countdown did not arm");
                    Assert.Equal(5, popup.Model.Countdown);
                    Assert.Equal(popup.Model.SendText, popup.FindControl<TextBlock>("SendLabel")!.Text);
                    Assert.Contains("5", popup.FindControl<TextBlock>("SendLabel")!.Text);
                    Assert.True(popup.FindControl<Border>("CountdownFill")!.IsVisible, $"Round {round}: countdown fill not visible");

                    popup.Close(); Dispatcher.UIThread.RunJobs(); await popup.Cleanup;
                }
            }
            finally { main.Close(); }
        }
        finally { VoiceServices.Runtime = previousRuntime; VoiceServices.Refiner = previousRefiner; }
    });

    [Fact]
    public Task CountdownArmsAndDisplaysAcrossRepeatedRecordingsAndAnswersInSameWindow() => UiSession.RunAsync(async () =>
    {
        var round = 0;
        var refiner = new Refiner(r =>
        {
            if (r.History is { Count: > 0 }) return VoiceRewriteResult.Prompt("Final after answer");
            round++;
            if (round == 3) return VoiceRewriteResult.Ask("Which file?");
            return VoiceRewriteResult.Prompt($"Prompt {round}");
        });
        var first = Recipient();
        var second = new VoiceRecipient("Boreal · claude", () => true, (_, _) => Task.FromResult(true));
        var model = new VoicePromptViewModel(new Runtime(), refiner,
            new("fake", "Ubuntu", AutoRewrite: true, AutoSubmit: true, "codex", "standard", "", AutoSubmitSeconds: 5, AllowQuestions: true),
            [first, second], second);
        var window = new VoicePromptWindow(model)
        {
            SentReceiptTime = TimeSpan.Zero,
            RefreshRecipients = () => [Recipient(), new VoiceRecipient("Boreal · claude", () => true, (_, _) => Task.FromResult(true))]
        };
        window.Show(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        try
        {
            var mic = window.FindControl<Button>("MicButton")!;
            var sendLabel = window.FindControl<TextBlock>("SendLabel")!;
            var fill = window.FindControl<Border>("CountdownFill")!;
            void ClickMic()
            {
                var pt = mic.TranslatePoint(new Point(mic.Bounds.Width / 2, mic.Bounds.Height / 2), window)!.Value;
                window.MouseDown(pt, MouseButton.Left); Dispatcher.UIThread.RunJobs();
                window.MouseUp(pt, MouseButton.Left); Dispatcher.UIThread.RunJobs();
            }

            // Recording 1 (initial)
            for (var i = 0; i < 200 && !model.IsListening; i++) { await Task.Delay(5); Dispatcher.UIThread.RunJobs(); }
            ClickMic();
            for (var i = 0; i < 200 && model.State != VoicePromptState.Ready; i++) { await Task.Delay(5); Dispatcher.UIThread.RunJobs(); }
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.True(model.HasCountdown); Assert.Equal(5, model.Countdown); Assert.Contains("5", sendLabel.Text); Assert.True(fill.IsVisible);

            // Recording 2 (spoken correction via MicButton with RefreshRecipients)
            ClickMic();
            for (var i = 0; i < 200 && !model.IsListening; i++) { await Task.Delay(5); Dispatcher.UIThread.RunJobs(); }
            ClickMic();
            for (var i = 0; i < 200 && model.State != VoicePromptState.Ready; i++) { await Task.Delay(5); Dispatcher.UIThread.RunJobs(); }
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.True(model.HasCountdown); Assert.Equal(5, model.Countdown); Assert.Contains("5", sendLabel.Text); Assert.True(fill.IsVisible);

            // Recording 3 triggers a clarifying question, then recording 4 answers it via MicButton (with RefreshRecipients)
            ClickMic();
            for (var i = 0; i < 200 && !model.IsListening; i++) { await Task.Delay(5); Dispatcher.UIThread.RunJobs(); }
            ClickMic();
            for (var i = 0; i < 200 && model.State != VoicePromptState.Ready; i++) { await Task.Delay(5); Dispatcher.UIThread.RunJobs(); }
            Dispatcher.UIThread.RunJobs();
            Assert.True(model.HasQuestion); Assert.False(model.HasCountdown);

            ClickMic();
            for (var i = 0; i < 200 && !model.IsListening; i++) { await Task.Delay(5); Dispatcher.UIThread.RunJobs(); }
            ClickMic();
            for (var i = 0; i < 200 && model.State != VoicePromptState.Ready; i++) { await Task.Delay(5); Dispatcher.UIThread.RunJobs(); }
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.False(model.HasQuestion);
            Assert.Same(second, model.Recipient);
            Assert.True(model.HasCountdown); Assert.Equal(5, model.Countdown); Assert.Contains("5", sendLabel.Text); Assert.True(fill.IsVisible);
        }
        finally { if (window.IsVisible) window.Close(); await window.Cleanup; }
    });

    [Fact]
    public Task TransientScreenCutbackDuringCountdownDoesNotCancelAutoSubmit() => UiSession.RunAsync(async () =>
    {
        using var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Llm = "codex" }] });
        var row = vm.Tabs[0];
        row.LaunchedAs = row.ToConfig(forLaunch: true);
        row.Session = new TabSession(_root, DateTime.UtcNow);
        row.Track = row.Session.NewTrack();
        var logPath = Path.Combine(row.Session.Directory, row.Track!.Id + ".log");
        var screenPath = Path.Combine(row.Session.Directory, TabMirror.ScreenFile(row.Track.Id));
        File.WriteAllText(logPath, "1 start pid=42 starttime=1\n2 cli-start\n3 mirror-ready protocol=1\n4 ready\n");
        var header = new MirrorHeader("stream-1", 0, 80, 24, false, null, 0).Format();
        File.WriteAllText(screenPath, header);
        row.SetState(TabState.Running, null);
        row.RefreshInputState(row.Session.ReadLog(row.Track.Id), DateTime.UtcNow);

        var recipient = vm.VoiceRecipientFor(row)!;
        var now = DateTimeOffset.UtcNow;
        await using var model = new VoicePromptViewModel(new Runtime(), null, Options(5), [recipient], clock: () => now);
        await model.StartAsync(); await model.StopAsync();
        Assert.True(model.HasCountdown);

        // Simulate a brief screen cutback (file exists but header is momentarily empty) during a countdown tick.
        File.WriteAllText(screenPath, "");
        now = now.AddMilliseconds(500);
        model.Tick();
        Assert.True(model.HasCountdown);

        // Once the cutback completes with the same stream, countdown continues normally.
        File.WriteAllText(screenPath, header);
        now = now.AddSeconds(1);
        model.Tick();
        Assert.True(model.HasCountdown);
        Assert.Equal(4, model.Countdown);

        // A genuine restart (different stream) cancels the countdown at the next validity check.
        File.WriteAllText(screenPath, new MirrorHeader("stream-2", 0, 80, 24, false, null, 0).Format());
        now = now.AddMilliseconds(500);
        model.Tick();
        Assert.False(model.HasCountdown);
        Assert.False(model.CanSend);
    });

    private sealed class SlowRefiner : IVoicePromptRefiner
    {
        internal readonly TaskCompletionSource<VoiceRewriteResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<VoiceRewriteResult> RewriteAsync(VoiceRewriteRequest request, CancellationToken cancellation) { Entered.TrySetResult(); return Result.Task; }
    }
    private static VoicePromptOptions RewriteOptions(int seconds) => new("fake", "Ubuntu", true, true, "codex", "standard", "", AutoSubmitSeconds: seconds);

    [Fact]
    public Task FocusLossWhileTheAiRefinesNoLongerSilentlyStopsAutomaticSending() => UiSession.RunAsync(async () =>
    {
        // #610: the window lost focus (another window, or the terminal taking it back) after the recording ended.
        var refiner = new SlowRefiner();
        var model = new VoicePromptViewModel(new Runtime(), refiner, RewriteOptions(5), [Recipient()]);
        var window = new VoicePromptWindow(model) { Sample = true }; window.Show(); Dispatcher.UIThread.RunJobs();
        try
        {
            await model.StartAsync(); var stop = model.StopAsync(); await refiner.Entered.Task;
            Assert.Equal(VoicePromptState.Rewriting, model.State);
            var focusLoss = window.StopForFocusLossAsync(); // returns the running finish, which waits for the refinement
            refiner.Result.SetResult(VoiceRewriteResult.Prompt("Refined prompt")); await stop; await focusLoss;
            Assert.True(model.IsRefined); Assert.True(model.HasCountdown); Assert.Equal(5, model.Countdown);
            Assert.False(model.AutoSubmitStopped);
        }
        finally { window.Close(); await window.Cleanup; }
    });

    [Theory]
    [InlineData("sv")][InlineData("en")]
    public Task AnInteractionWhileTheAiRefinesSaysThatAutomaticSendingStopped(string language) => UiSession.RunAsync(async () =>
    {
        Loc.Use(language);
        var refiner = new SlowRefiner();
        var model = new VoicePromptViewModel(new Runtime(), refiner, RewriteOptions(5), [Recipient()]);
        var window = new VoicePromptWindow(model) { Sample = true }; window.Show(); Dispatcher.UIThread.RunJobs();
        try
        {
            await model.StartAsync(); var stop = model.StopAsync(); await refiner.Entered.Task;
            window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a"); Dispatcher.UIThread.RunJobs();
            refiner.Result.SetResult(VoiceRewriteResult.Prompt("Refined prompt")); await stop;
            Assert.False(model.HasCountdown); Assert.True(model.AutoSubmitStopped); Assert.Equal(VoiceAutoStop.Key, model.AutoStop);
            Assert.Equal(Loc.Format("voice.hints.reviewStopped", "F8", Loc.Get("voice.autoStop.key")), model.KeyHints);
        }
        finally { window.Close(); await window.Cleanup; }
    });

    [Fact]
    public async Task FocusLossDuringTheRecordingStillStopsItAndSaysWhy()
    {
        await using var model = new VoicePromptViewModel(new Runtime(), null, Options(5), [Recipient()]);
        await model.StartAsync(); Assert.True(model.IsListening);
        model.UserInteracted(VoiceAutoStop.Focus); await model.StopAsync();
        Assert.False(model.HasCountdown); Assert.True(model.AutoSubmitStopped); Assert.Equal(VoiceAutoStop.Focus, model.AutoStop);
        // A later interaction does not overwrite the first reason; a new recording clears it.
        model.UserInteracted(VoiceAutoStop.Key); Assert.Equal(VoiceAutoStop.Focus, model.AutoStop);
        model.Clear(); await model.StartAsync(); await model.StopAsync();
        Assert.True(model.HasCountdown); Assert.False(model.AutoSubmitStopped);
    }

    private sealed class Refiner(Func<VoiceRewriteRequest, VoiceRewriteResult> reply) : IVoicePromptRefiner
    {
        public Task<VoiceRewriteResult> RewriteAsync(VoiceRewriteRequest request, CancellationToken cancellation) => Task.FromResult(reply(request));
    }

}
