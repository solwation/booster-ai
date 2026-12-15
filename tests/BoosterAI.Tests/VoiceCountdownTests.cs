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

}
