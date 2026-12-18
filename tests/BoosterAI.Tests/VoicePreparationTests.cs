using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

[Collection(ConfigFileCollection.Name)]
public sealed class VoicePreparationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("booster-voice-prepare-").FullName;
    private readonly IVoiceRuntime? _previous = VoiceServices.Runtime;
    private readonly string _language = Loc.Language;
    public VoicePreparationTests() => ConfigStore.UseFile(Path.Combine(_folder, "config.json"));
    public void Dispose() { VoiceServices.Runtime = _previous; Loc.Use(_language); TestFolder.Delete(_folder); }
    private sealed class Runtime : IVoiceRuntime
    {
        internal int Calls;
        internal bool Cleaned;
        internal IProgress<VoicePreparationProgress>? Progress;
        internal TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ModelName => "Synthetic model";
        public bool IsPrepared => Completion.Task.IsCompletedSuccessfully;
        public IReadOnlyList<VoiceInputDevice> GetInputDevices() => [new("sample", "USB Microphone")];
        public IVoiceCapture CreateCapture() => throw new Exception("Microphone must not open");
        public IVoiceTranscriber CreateTranscriber(string distro) => throw new Exception("Inference must not start");
        public Task PrepareAsync(string distro, IProgress<string>? progress, CancellationToken cancellation) => PrepareDetailedAsync(distro, null, cancellation);
        public async Task PrepareDetailedAsync(string distro, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation)
        {
            Calls++; Cleaned = false; Progress = progress;
            try { await Completion.Task.WaitAsync(cancellation); }
            finally { Cleaned = true; }
        }
    }
    private static MainViewModel MainVm()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [], CheckForUpdates = false, CloseButton = CloseButtonPolicy.Exit });
        vm.ShowSampleAgents(); return vm;
    }
    private static SettingsWindow Open(MainViewModel vm)
    {
        var window = new SettingsWindow(vm) { SelectedTabIndex = 5, Width = 920, Height = 880 };
        window.Show(); Settle(window); return window;
    }
    private static void Settle(Window window) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }

    [Fact]
    public Task CloseAndReopenKeepsOneOwnedJobAndItsProgress() => UiSession.RunAsync(async () =>
    {
        var runtime = new Runtime(); VoiceServices.Runtime = runtime;
        using var vm = MainVm(); var first = Open(vm); SettingsWindow? second = null;
        var task = vm.PrepareVoiceAsync();
        try
        {
            Assert.Same(task, vm.PrepareVoiceAsync());
            runtime.Progress!.Report(new(VoicePreparationStage.Model, "encoder_model_quantized.onnx", 40L << 20, 100L << 20));
            Settle(first);
            Assert.Equal(40, vm.VoicePreparationPercent);
            first.Close(); Dispatcher.UIThread.RunJobs();
            Assert.True(vm.VoicePreparing); Assert.False(runtime.Cleaned); Assert.Equal(1, runtime.Calls);
            second = Open(vm); await second.RefreshVoiceDevicesAsync(); Settle(second);
            Assert.Equal(40, vm.VoicePreparationPercent); Assert.False(vm.VoicePreparationIndeterminate);
            Assert.Same(task, vm.PrepareVoiceAsync()); Assert.Equal(1, runtime.Calls);
            runtime.Completion.SetResult(); await task;
            Assert.True(runtime.Cleaned); Assert.False(vm.VoicePreparing); Assert.Equal(Loc.Get("voice.prepare.ready"), vm.VoicePreparation);
        }
        finally { first.Close(); second?.Close(); await vm.StopVoicePreparationAsync(); }
    });

    [Fact]
    public Task CancelAndFailureRemainVisibleAndAllowASeparateRetry() => UiSession.RunAsync(async () =>
    {
        var runtime = new Runtime(); VoiceServices.Runtime = runtime;
        using var vm = MainVm();
        var task = vm.PrepareVoiceAsync(); vm.CancelVoicePreparation(); await task;
        Assert.True(runtime.Cleaned); Assert.False(vm.VoicePreparing); Assert.Equal(Loc.Get("voice.prepare.cancelled"), vm.VoicePreparation);
        await vm.RefreshVoiceDevicesAsync(); Assert.Equal(Loc.Get("voice.prepare.cancelled"), vm.VoicePreparation);
        runtime.Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = vm.PrepareVoiceAsync(); Assert.Equal(2, runtime.Calls);
        runtime.Completion.SetException(new InvalidOperationException("Synthetic preparation failure")); await retry;
        Assert.True(vm.CanPrepareVoice); Assert.False(vm.VoicePreparing); Assert.Equal("Synthetic preparation failure", vm.VoicePreparation);
        await vm.StopVoicePreparationAsync();
    });

    [Fact]
    public Task TheBarIsIndeterminateOnlyWhileItShows() => UiSession.RunAsync(async () =>
    {
        // #625: Avalonia keeps animating a hidden indeterminate bar, and the window draws a frame for every step.
        var runtime = new Runtime(); VoiceServices.Runtime = runtime;
        using var vm = MainVm(); var window = Open(vm);
        var bar = window.FindControl<ProgressBar>("VoicePreparationProgressBar")!;
        try
        {
            Assert.False(vm.VoicePreparing); Assert.False(vm.VoicePreparationIndeterminate); Assert.False(bar.IsIndeterminate);
            var task = vm.PrepareVoiceAsync(); Settle(window);
            Assert.True(bar.IsVisible); Assert.True(vm.VoicePreparationIndeterminate); Assert.True(bar.IsIndeterminate);
            runtime.Completion.SetResult(); await task; Settle(window);
            Assert.False(bar.IsVisible); Assert.False(vm.VoicePreparationIndeterminate); Assert.False(bar.IsIndeterminate);
        }
        finally { window.Close(); await vm.StopVoicePreparationAsync(); }
    });

    [Fact]
    public Task DisposeCancelsOwnedJobAndShutdownCanAwaitItsCleanup() => UiSession.RunAsync(async () =>
    {
        var runtime = new Runtime(); VoiceServices.Runtime = runtime;
        var vm = MainVm(); var work = vm.PrepareVoiceAsync(); vm.Dispose();
        await vm.StopVoicePreparationAsync();
        Assert.True(runtime.Cleaned); Assert.False(vm.VoicePreparing); Assert.False(vm.CanPrepareVoice);
        await vm.PrepareVoiceAsync(); Assert.Equal(1, runtime.Calls);
    });

    [Theory]
    [InlineData("sv", true)] [InlineData("en", false)]
    public Task NeutralProgressStatesRenderWithKnownAndUnknownTotals(string language, bool known) => UiSession.RunAsync(async () =>
    {
        Loc.Use(language); var runtime = new Runtime(); VoiceServices.Runtime = runtime;
        using var vm = MainVm(); var window = Open(vm); var task = vm.PrepareVoiceAsync();
        try
        {
            runtime.Progress!.Report(new(VoicePreparationStage.Model, "encoder_model_quantized.onnx", 48L << 20, known ? 120L << 20 : null));
            Settle(window);
            Assert.Equal(!known, vm.VoicePreparationIndeterminate);
            var bar = window.FindControl<ProgressBar>("VoicePreparationProgressBar")!;
            Assert.Equal(!known, bar.IsIndeterminate);
            Assert.Equal(known ? 40 : 0, bar.Value);
            Assert.Contains("48", vm.VoicePreparationDetail);
            Assert.Equal(known, vm.VoicePreparationDetail.Contains('%'));
            if (Environment.GetEnvironmentVariable("BOOSTERAI_VOICE_PREPARATION_EVIDENCE") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory); window.InvalidateVisual(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(3); Dispatcher.UIThread.RunJobs();
                using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame);
                frame.Save(Path.Combine(directory, $"voice-preparation-{language}.png"));
            }
        }
        finally { window.Close(); vm.CancelVoicePreparation(); await task; }
    });

    [Theory]
    [InlineData("{\"type\":\"progress\",\"stage\":\"model\",\"file\":\"onnx/encoder.onnx\",\"loaded\":50,\"total\":100}", 50d)]
    [InlineData("{\"type\":\"progress\",\"stage\":\"model\",\"loaded\":50}", null)]
    [InlineData("{\"type\":\"progress\",\"stage\":\"model\",\"loaded\":150,\"total\":100}", null)]
    [InlineData("{\"type\":\"progress\",\"stage\":\"dependencies\"}", null)]
    public void ProtocolUsesOnlyRealByteTotals(string line, double? expected)
    {
        var reply = VoiceTranscriberProcess.ParsePreparation(line);
        Assert.Equal(expected, reply.Progress!.Percent);
        Assert.Equal(expected is null, reply.Progress.IsIndeterminate);
        if (reply.Progress.File is { } file) Assert.DoesNotContain('/', file);
    }
    [LinuxTheory]
    [InlineData(false)] [InlineData(true)]
    public async Task FailedAndCancelledPreparationKeepCompletedCacheButNeverAReadyMarker(bool cancel)
    {
        var cache = Directory.CreateDirectory(Path.Combine(_folder, "model-cache")).FullName;
        var completed = Path.Combine(cache, "completed-model-file");
        await File.WriteAllTextAsync(completed, "synthetic completed download");
        await File.WriteAllTextAsync(Path.Combine(cache, VoiceSpeechModels.Small.PreparedMarkerName), "previous marker");
        await File.WriteAllTextAsync(Path.Combine(cache, VoiceSpeechModels.Base.PreparedMarkerName), VoiceSpeechModels.Base.PreparedVersion);
        var runtime = new LocalVoiceRuntime(cache, _ =>
        {
            var info = new ProcessStartInfo("bash") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(cancel
                ? "printf '%s\\n' '{\"type\":\"progress\",\"stage\":\"model\",\"loaded\":10,\"total\":20}'; while IFS= read -r line; do :; done"
                : "printf '%s\\n' '{\"type\":\"error\"}'; exit 1");
            return info;
        });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new VoiceProgressReporter<VoicePreparationProgress>(value => { if (value.Stage == VoicePreparationStage.Model) began.TrySetResult(); });
        var job = runtime.PrepareDetailedAsync("", progress, cancellation.Token);
        try
        {
            if (cancel)
            {
                await began.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job);
            }
            else await Assert.ThrowsAsync<InvalidOperationException>(() => job);
            Assert.False(File.Exists(Path.Combine(cache, VoiceSpeechModels.Small.PreparedMarkerName)));
            Assert.True(File.Exists(Path.Combine(cache, VoiceSpeechModels.Base.PreparedMarkerName)));
            Assert.False(runtime.IsPrepared);
            Assert.Equal("synthetic completed download", await File.ReadAllTextAsync(completed));
        }
        finally
        {
            cancellation.Cancel();
            try { await job; } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
        }
    }

    [Theory]
    [InlineData("{\"type\":\"progress\",\"stage\":\"unknown\"}")]
    [InlineData("{\"type\":\"progress\",\"stage\":\"model\",\"loaded\":\"private diagnostic\"}")]
    public void MalformedProgressNeverBecomesUiText(string line) => Assert.Throws<InvalidOperationException>(() => VoiceTranscriberProcess.ParsePreparation(line));
}
