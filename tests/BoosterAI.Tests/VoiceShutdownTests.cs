using Avalonia.Controls;
using Avalonia.Threading;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

[Collection(ConfigFileCollection.Name)]
public sealed class VoiceShutdownTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-voice-shutdown-").FullName;
    public VoiceShutdownTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    public void Dispose() => TestFolder.Delete(_root);
    private sealed class Runtime : IVoiceRuntime
    {
        public string ModelName => "Synthetic";
        public bool IsPrepared => false;
        public TaskCompletionSource Cleanup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Cancelled { get; private set; }
        public IReadOnlyList<VoiceInputDevice> GetInputDevices() => [];
        public IVoiceCapture CreateCapture() => throw new NotSupportedException();
        public IVoiceTranscriber CreateTranscriber(string distro) => throw new NotSupportedException();
        public async Task PrepareAsync(string distro, IProgress<string>? progress, CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { Cancelled = true; await Cleanup.Task; }
        }
    }

    [Fact]
    public Task ActualExitAwaitsCleanupButAnEarlierCloseDeferralLeavesPreparationRunning() => UiSession.RunAsync(async () =>
    {
        var previous = VoiceServices.Runtime; var runtime = new Runtime(); VoiceServices.Runtime = runtime;
        using var vm = new MainViewModel(new AppConfig()); var window = new Window(); var defer = true;
        window.Closing += (_, e) => { if (defer) e.Cancel = true; };
        App.AttachVoicePreparationShutdown(window, vm); window.Show();
        var job = vm.PrepareVoiceAsync();
        try
        {
            window.Close(); Assert.True(window.IsVisible); Assert.False(runtime.Cancelled); Assert.True(vm.VoicePreparing);
            defer = false; window.Close(); Dispatcher.UIThread.RunJobs();
            Assert.True(window.IsVisible); Assert.True(runtime.Cancelled); Assert.False(job.IsCompleted);
            window.Close(); Assert.True(window.IsVisible);
            runtime.Cleanup.SetResult(); await job; Dispatcher.UIThread.RunJobs();
            Assert.False(window.IsVisible); Assert.False(vm.CanPrepareVoice);
        }
        finally { runtime.Cleanup.TrySetResult(); await vm.StopVoicePreparationAsync(); window.Close(); VoiceServices.Runtime = previous; }
    });
}
