using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public sealed class VoiceWarmupUiTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("booster-voice-warmup-").FullName;
    private readonly IVoiceRuntime? previous = VoiceServices.Runtime;
    private readonly string language = Loc.Language;
    public VoiceWarmupUiTests() => ConfigStore.UseFile(Path.Combine(folder, "config.json"));
    public void Dispose() { VoiceServices.Runtime = previous; Loc.Use(language); TestFolder.Delete(folder); }
    private sealed class Runtime : IVoiceRuntime
    {
        internal readonly List<(string Distro, bool Enabled)> Configurations = [];
        internal TaskCompletionSource Warm = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cleaned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Stops;
        public string ModelName => "Synthetic model";
        public bool IsPrepared => true;
        public IReadOnlyList<VoiceInputDevice> GetInputDevices() => [new("sample", "USB Microphone")];
        public IVoiceCapture CreateCapture() => throw new Exception("Microphone must not open");
        public IVoiceTranscriber CreateTranscriber(string distro) => throw new Exception("Inference must not start");
        public Task PrepareAsync(string distro, IProgress<string>? progress, CancellationToken cancellation) => throw new Exception("Preparation must remain explicit");
        public Task ConfigureWarmupAsync(string distro, bool enabled) { Configurations.Add((distro, enabled)); return Warm.Task; }
        public Task StopWarmupAsync() { Stops++; Warm.TrySetResult(); return Cleaned.Task; }
    }
    private static MainViewModel MainVm(AppConfig? config = null)
    {
        var vm = new MainViewModel(config ?? new AppConfig { Tabs = [], CheckForUpdates = false, CloseButton = CloseButtonPolicy.Exit });
        vm.ShowSampleAgents(); return vm;
    }
    [VoiceFact]
    public Task AppStartupIsNonblockingAndOwnsWarmupUntilShutdownCompletes() => UiSession.RunAsync(async () =>
    {
        var runtime = new Runtime(); VoiceServices.Runtime = runtime;
        using var vm = MainVm(); Assert.Empty(runtime.Configurations);
        var startup = vm.StartVoiceWarmupAsync(); Assert.False(startup.IsCompleted); Assert.Single(runtime.Configurations);
        Assert.True(runtime.Configurations[0].Enabled); Assert.True(vm.VoiceKeepModelWarm);
        var window = new SettingsWindow(vm) { SelectedTabIndex = 5 }; window.Show(); window.Close();
        Assert.Equal(0, runtime.Stops);
        vm.VoiceKeepModelWarm = false; Assert.False(runtime.Configurations[^1].Enabled);
        vm.Save(); Assert.False(ConfigStore.Load().VoiceKeepModelWarm);
        vm.WslDistro = "Neutral distro"; Assert.Equal(("Neutral distro", false), runtime.Configurations[^1]);
        var shutdown = vm.StopVoicePreparationAsync(); Assert.False(shutdown.IsCompleted); Assert.Equal(1, runtime.Stops);
        runtime.Cleaned.SetResult(); await shutdown; await startup;
        vm.Dispose(); await vm.StopVoicePreparationAsync(); Assert.Equal(1, runtime.Stops);
        var count = runtime.Configurations.Count; vm.VoiceKeepModelWarm = true; await vm.StartVoiceWarmupAsync();
        Assert.Equal(count, runtime.Configurations.Count);
    });
    [VoiceFact]
    public Task DisabledPreferenceSurvivesConfigCopyAndPreventsEarlyWarmup() => UiSession.RunAsync(async () =>
    {
        var runtime = new Runtime(); runtime.Warm.SetResult(); runtime.Cleaned.SetResult(); VoiceServices.Runtime = runtime;
        var config = ConfigStore.Copy(new AppConfig { Tabs = [], CheckForUpdates = false, VoiceKeepModelWarm = false });
        Assert.False(config.VoiceKeepModelWarm);
        using var vm = MainVm(config); await vm.StartVoiceWarmupAsync();
        Assert.False(Assert.Single(runtime.Configurations).Enabled); await vm.StopVoicePreparationAsync();
    });
    [Theory]
    [InlineData("sv")] [InlineData("en")]
    public Task NeutralWarmupSettingsRender(string locale) => UiSession.RunAsync(async () =>
    {
        Loc.Use(locale); var runtime = new Runtime(); VoiceServices.Runtime = runtime;
        using var vm = MainVm(); var window = new SettingsWindow(vm) { SelectedTabIndex = 5, Width = 920, Height = 1000 };
        window.Show(); Dispatcher.UIThread.RunJobs(); await window.RefreshVoiceDevicesAsync();
        try
        {
            window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            Assert.True(window.FindControl<CheckBox>("VoiceKeepModelWarmCheckBox")!.IsChecked);
            Assert.Empty(runtime.Configurations);
            if (Environment.GetEnvironmentVariable("BOOSTERAI_VOICE_WARMUP_EVIDENCE") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory); window.InvalidateVisual(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(3); Dispatcher.UIThread.RunJobs();
                using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame);
                frame.Save(Path.Combine(directory, $"voice-warmup-{locale}.png"));
            }
        }
        finally { window.Close(); }
    });
}
