using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

[Collection(ConfigFileCollection.Name)]
public sealed class InstallWizardVoiceTests : IDisposable
{
    private readonly string _language = Loc.Language;
    public void Dispose() => Loc.Use(_language);
    private static InstallWizardViewModel Wizard() => new(Installer.SamplePlan(), new AppConfig { WslDistro = "ExampleLinux" }, false, _ => { }) { Current = InstallWizardViewModel.Step.Install };
    private static readonly Func<InstallPlan, SetupSettings?, IReadOnlyList<FoundProject>, string?, IProgress<string>, string?> Install = (_, _, _, _, _) => "Base install note";

    [Fact]
    public async Task PreparationIsOptInEvenWhenSettingsAreSkipped()
    {
        var vm = Wizard(); vm.Current = InstallWizardViewModel.Step.Welcome; vm.Skip();
        vm.PrepareVoiceRuntime = (_, _, _) => throw new Xunit.Sdk.XunitException("Unexpected voice preparation");
        Assert.False(vm.PrepareVoiceInput); await vm.InstallAsync(Install);
        Assert.True(vm.IsDone); Assert.Equal("Base install note", vm.DoneNote);
    }

    [Fact]
    public async Task VoiceFailureDoesNotUndoSuccessfulInstallationOrExposeRawDiagnostics()
    {
        var vm = Wizard(); vm.PrepareVoiceInput = true;
        vm.PrepareVoiceRuntime = (distro, _, _) => { Assert.Equal("ExampleLinux", distro); throw new IOException("private diagnostic"); };
        await vm.InstallAsync(Install);
        Assert.True(vm.IsDone); Assert.False(vm.HasError); Assert.Contains("Base install note", vm.DoneNote);
        Assert.Contains(Loc.Get("setup.voice.failed"), vm.DoneNote); Assert.DoesNotContain("private diagnostic", vm.DoneNote);
    }

    [Fact]
    public async Task BaseFailureNeverStartsOptionalPreparation()
    {
        var vm = Wizard(); vm.PrepareVoiceInput = true;
        vm.PrepareVoiceRuntime = (_, _, _) => throw new Xunit.Sdk.XunitException("Unexpected voice preparation");
        await vm.InstallAsync((_, _, _, _, _) => throw new IOException("copy failed"));
        Assert.True(vm.IsInstall); Assert.True(vm.HasError); Assert.False(vm.IsPreparingVoice);
    }

    [Theory]
    [InlineData("sv", false)][InlineData("en", false)][InlineData("sv", true)][InlineData("en", true)]
    public Task ProgressIsVisibleAndCancellationWaitsForCleanup(string language, bool cancel) => UiSession.RunAsync(async () =>
    {
        Loc.Use(language); var vm = Wizard(); vm.PrepareVoiceInput = true;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false; var calls = 0; var appStarted = false;
        vm.PrepareVoiceRuntime = async (distro, progress, token) =>
        {
            calls++; Assert.Equal("ExampleLinux", distro); Assert.Contains("Base install note", vm.DoneNote);
            progress.Report(new(VoicePreparationStage.Model, "model.onnx", 50 * 1048576, 100 * 1048576));
            started.SetResult();
            try { await release.Task.WaitAsync(token); }
            finally { finished = true; }
        };
        var window = new InstallWizardWindow(vm); window.Show();
        try
        {
            Save(window, "setup-voice-choice-" + language + ".png");
            var install = vm.InstallAsync(Install, () => { Assert.True(finished); appStarted = true; return null; }); await started.Task; Dispatcher.UIThread.RunJobs();
            Assert.False(appStarted); Assert.True(vm.IsWorking); Assert.True(vm.IsPreparingVoice); Assert.False(vm.IsVoiceIndeterminate); Assert.Equal(50, vm.VoicePercent);
            Assert.Contains("50%", vm.VoiceDetail);
            var view = (InstallWizardView)window.Content!;
            Assert.False(view.FindControl<CheckBox>("PrepareVoiceCheck")!.IsEffectivelyEnabled);
            Assert.Equal(50, view.FindControl<ProgressBar>("VoiceProgress")!.Value);
            Assert.False(view.FindControl<ProgressBar>("VoiceProgress")!.IsIndeterminate);
            // Let the indeterminate-to-determinate theme transition settle in evidence captures.
            if (Environment.GetEnvironmentVariable("BOOSTERAI_VOICE_FOLLOWUP_EVIDENCE") is { Length: > 0 }) await Task.Delay(300);
            Save(window, "setup-voice-progress-" + language + ".png");
            vm.PrepareVoiceInput = false; Assert.True(vm.PrepareVoiceInput);
            await vm.InstallAsync(Install); Assert.Equal(1, calls);
            window.Close(); Assert.True(window.IsVisible);
            if (cancel) vm.CancelVoicePreparation(); else release.SetResult();
            await install;
            Assert.True(finished); Assert.True(appStarted); Assert.True(vm.IsDone); Assert.False(vm.IsWorking); Assert.False(vm.IsPreparingVoice);
            Assert.Contains(Loc.Get(cancel ? "setup.voice.cancelled" : "setup.voice.ready"), vm.DoneNote);
        }
        finally { release.TrySetResult(); vm.CancelVoicePreparation(); window.Close(); }
    });

    private static void Save(Window window, string name)
    {
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        if (Environment.GetEnvironmentVariable("BOOSTERAI_VOICE_FOLLOWUP_EVIDENCE") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory);
        using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame); frame.Save(Path.Combine(directory, name));
    }
}
