using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public sealed class VoiceSpeechModelTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("booster-voice-models-").FullName;
    private readonly IVoiceRuntime? _previousRuntime = VoiceServices.Runtime;
    private readonly string _previousLanguage = Loc.Language;

    public VoiceSpeechModelTests() => ConfigStore.UseFile(Path.Combine(_folder, "config.json"));

    public void Dispose()
    {
        VoiceServices.Runtime = _previousRuntime;
        Loc.Use(_previousLanguage);
        TestFolder.Delete(_folder);
    }

    private static MainViewModel MainVm(AppConfig? config = null)
    {
        var vm = new MainViewModel(config ?? new AppConfig { Tabs = [], CheckForUpdates = false, CloseButton = CloseButtonPolicy.Exit });
        vm.ShowSampleAgents();
        return vm;
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void SeedPreparedModel(LocalVoiceRuntime runtime, VoiceSpeechModelInfo spec, bool legacyMarker = false, bool exactSizes = false)
    {
        var transformersPkg = Path.Combine(runtime.DirectoryPath, "node_modules", "@huggingface", "transformers", "package.json");
        Directory.CreateDirectory(Path.GetDirectoryName(transformersPkg)!);
        File.WriteAllText(transformersPkg, "{}");
        foreach (var file in spec.Files)
        {
            var path = runtime.ModelFilePath(spec, file.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (exactSizes && file.Bytes <= 4_000_000)
                File.WriteAllBytes(path, new byte[file.Bytes]);
            else
                File.WriteAllText(path, "synthetic-cached-file");
        }
        var markerPath = Path.Combine(runtime.DirectoryPath, legacyMarker ? "prepared" : spec.PreparedMarkerName);
        File.WriteAllText(markerPath, spec.PreparedVersion);
    }

    private sealed class MultiModelRuntime : IVoiceRuntime
    {
        internal readonly HashSet<string> Prepared = [];
        internal bool DependenciesReady = true;
        internal readonly List<(string Distro, bool Enabled, string ModelId)> WarmupCalls = [];
        internal readonly List<(string Distro, string ModelId)> PreparedCalls = [];
        internal readonly List<(string Distro, string ModelId)> TranscriberCalls = [];
        internal string ActiveModelId = VoiceSpeechModels.DefaultId;
        internal readonly Dictionary<string, FakeTranscriber> Transcribers = new();
        internal readonly FakeCapture Capture = new();

        public string SelectedModelId => ActiveModelId;
        public string ModelName => VoiceSpeechModels.Find(ActiveModelId).DisplayName;
        public bool IsPrepared => Prepared.Contains(VoiceSpeechModels.Normalize(ActiveModelId));
        public bool IsModelPrepared(string modelId) => Prepared.Contains(VoiceSpeechModels.Normalize(modelId));
        public VoiceModelStatus GetModelStatus(string modelId)
        {
            var spec = VoiceSpeechModels.Find(modelId);
            var ok = Prepared.Contains(spec.Id);
            return new(spec.Id, ok, DependenciesReady, ok ? 0 : spec.TotalBytes, spec.TotalBytes);
        }
        public IReadOnlyList<VoiceInputDevice> GetInputDevices() => [new("mic-1", "Example Microphone")];
        public IVoiceCapture CreateCapture() => Capture;
        public IVoiceTranscriber CreateTranscriber(string wslDistro) => CreateTranscriber(wslDistro, ActiveModelId);
        public IVoiceTranscriber CreateTranscriber(string wslDistro, string modelId)
        {
            var normalized = VoiceSpeechModels.Normalize(modelId);
            TranscriberCalls.Add((wslDistro, normalized));
            if (!TranscriberCalls.Any()) throw new InvalidOperationException();
            if (!Transcribers.TryGetValue(normalized, out var transcriber))
                Transcribers[normalized] = transcriber = new FakeTranscriber(normalized);
            return transcriber;
        }
        public Task ConfigureWarmupAsync(string wslDistro, bool enabled) => ConfigureWarmupAsync(wslDistro, enabled, ActiveModelId);
        public Task ConfigureWarmupAsync(string wslDistro, bool enabled, string modelId)
        {
            ActiveModelId = VoiceSpeechModels.Normalize(modelId);
            WarmupCalls.Add((wslDistro, enabled, ActiveModelId));
            return Task.CompletedTask;
        }
        public Task PrepareAsync(string wslDistro, IProgress<string>? progress, CancellationToken cancellation) =>
            PrepareDetailedAsync(wslDistro, ActiveModelId, null, cancellation);
        public Task PrepareDetailedAsync(string wslDistro, string modelId, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation)
        {
            var normalized = VoiceSpeechModels.Normalize(modelId);
            ActiveModelId = normalized;
            PreparedCalls.Add((wslDistro, normalized));
            Prepared.Add(normalized);
            DependenciesReady = true;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCapture : IVoiceCapture
    {
        public double Level => 0.25;
        public Task StartAsync(string deviceId, CancellationToken cancellation) => Task.CompletedTask;
        public float[] Snapshot() => Enumerable.Repeat(0.2f, 16000).ToArray();
        public Task<float[]> StopAsync(CancellationToken cancellation) => Task.FromResult(Enumerable.Repeat(0.2f, 32000).ToArray());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeTranscriber(string modelId) : IVoiceTranscriber
    {
        internal int Calls;
        internal readonly List<int> SampleLengths = [];
        internal Func<int, CancellationToken, Task<string>>? Handler;
        public Task WarmAsync(CancellationToken cancellation) => Task.CompletedTask;
        public async Task<string> TranscribeAsync(float[] samples, CancellationToken cancellation)
        {
            var call = ++Calls;
            SampleLengths.Add(samples.Length);
            if (Handler is not null) return await Handler(call, cancellation);
            return $"{modelId}:pass-{call}";
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void ConfigDefaultsToSmallAndPersistsExplicitChoiceAcrossRestartsAndMerge()
    {
        // Legacy config without VoiceSpeechModel records no explicit choice (#611); the effective model is resolved at runtime.
        var parsedLegacy = ConfigStore.Parse("{\"Language\":\"sv\"}");
        Assert.NotNull(parsedLegacy);
        Assert.Equal("", parsedLegacy!.VoiceSpeechModel);

        // Unknown values count as no choice.
        var parsedUnknown = ConfigStore.Parse("{\"VoiceSpeechModel\":\"unknown-model\"}");
        Assert.Equal("", parsedUnknown!.VoiceSpeechModel);

        // Resolution: explicit wins; no choice keeps an installed Base unless Small is there; new installs get Small.
        Assert.Equal(VoiceSpeechModels.BaseId, VoiceSpeechModels.Resolve("", false, id => id == VoiceSpeechModels.BaseId));
        Assert.Equal(VoiceSpeechModels.SmallId, VoiceSpeechModels.Resolve("small", true, id => id == VoiceSpeechModels.BaseId));
        Assert.Equal(VoiceSpeechModels.SmallId, VoiceSpeechModels.Resolve("", false, _ => true));
        Assert.Equal(VoiceSpeechModels.SmallId, VoiceSpeechModels.Resolve("", false, _ => false));
        Assert.Equal(VoiceSpeechModels.MediumId, VoiceSpeechModels.Resolve("medium", true, _ => false));

        // Explicit choice survives save, load, copy and ConfigMerge.
        foreach (var choice in new[] { VoiceSpeechModels.BaseId, VoiceSpeechModels.SmallId, VoiceSpeechModels.MediumId })
        {
            var cfg = new AppConfig { VoiceSpeechModel = choice };
            ConfigStore.Save(cfg);
            Assert.Equal(choice, ConfigStore.Load().VoiceSpeechModel);
            Assert.Equal(choice, ConfigStore.Copy(cfg).VoiceSpeechModel);
        }

        var baseline = new AppConfig { VoiceSpeechModel = VoiceSpeechModels.SmallId };
        Assert.Equal("", new AppConfig().VoiceSpeechModel);
        Assert.False(new AppConfig().VoiceSpeechModelChosen);
        var mine = ConfigStore.Copy(baseline);
        var fromDisk = new AppConfig { VoiceSpeechModel = VoiceSpeechModels.MediumId };
        Assert.True(ConfigMerge.TakeOthers(mine, baseline, fromDisk));
        Assert.Equal(VoiceSpeechModels.MediumId, mine.VoiceSpeechModel);
    }

    [Fact]
    public async Task EachModelsTranscriberWaitsItsOwnCancelGrace()
    {
        // #646: a preview cancelled at key release first finishes its encoder pass, up to 15 s for Medium under load.
        // Reaping it after the 5 s default reloaded the model at release, so Medium waits longer than Base and Small.
        Assert.Equal(VoiceTranscriber.CancelGrace, VoiceSpeechModels.Base.CancelGrace);
        Assert.Equal(VoiceTranscriber.CancelGrace, VoiceSpeechModels.Small.CancelGrace);
        Assert.Equal(TimeSpan.FromSeconds(20), VoiceSpeechModels.Medium.CancelGrace);
        foreach (var spec in VoiceSpeechModels.All)
        {
            await using var transcriber = LocalVoiceRuntime.CreateModelTranscriber(() => new ProcessStartInfo("true"), spec.Id);
            Assert.Equal(spec.CancelGrace, transcriber.Grace);
        }
    }

    [Fact]
    public void LocalRuntimeRecognizesLegacyBaseInstallAndCalculatesPerModelRemainingBytes()
    {
        var cache = Path.Combine(_folder, "voice-cache");
        var runtime = new LocalVoiceRuntime(cache);

        // Fresh directory: nothing prepared, full download sizes reported.
        Assert.Equal(VoiceSpeechModels.SmallId, runtime.SelectedModelId);
        Assert.Equal("KB-Whisper Small", runtime.ModelName);
        Assert.False(runtime.IsPrepared);
        Assert.Equal(VoiceSpeechModels.Base.TotalBytes, runtime.GetModelStatus(VoiceSpeechModels.BaseId).RemainingModelBytes);
        Assert.Equal(VoiceSpeechModels.Small.TotalBytes, runtime.GetModelStatus(VoiceSpeechModels.SmallId).RemainingModelBytes);
        Assert.Equal(VoiceSpeechModels.Medium.TotalBytes, runtime.GetModelStatus(VoiceSpeechModels.MediumId).RemainingModelBytes);

        // Existing pre-#605 Base installation (legacy "prepared" marker) is recognized immediately with 0 MB to download.
        SeedPreparedModel(runtime, VoiceSpeechModels.Base, legacyMarker: true);
        var baseStatus = runtime.GetModelStatus(VoiceSpeechModels.BaseId);
        var smallStatus = runtime.GetModelStatus(VoiceSpeechModels.SmallId);
        var mediumStatus = runtime.GetModelStatus(VoiceSpeechModels.MediumId);
        Assert.True(baseStatus.IsPrepared);
        Assert.True(baseStatus.DependenciesReady);
        Assert.Equal(0, baseStatus.RemainingModelBytes);
        Assert.False(smallStatus.IsPrepared);
        Assert.True(smallStatus.DependenciesReady);
        Assert.Equal(VoiceSpeechModels.Small.TotalBytes, smallStatus.RemainingModelBytes);
        Assert.False(mediumStatus.IsPrepared);
        Assert.Equal(VoiceSpeechModels.Medium.TotalBytes, mediumStatus.RemainingModelBytes);

        // Partial cache reduces the remaining bytes accurately.
        var cachedConfig = runtime.ModelFilePath(VoiceSpeechModels.Small, "tokenizer.json");
        Directory.CreateDirectory(Path.GetDirectoryName(cachedConfig)!);
        var tokenizerFile = VoiceSpeechModels.Small.Files.Single(f => f.RelativePath == "tokenizer.json");
        File.WriteAllBytes(cachedConfig, new byte[tokenizerFile.Bytes]);
        var partialSmall = runtime.GetModelStatus(VoiceSpeechModels.SmallId);
        Assert.False(partialSmall.IsPrepared);
        Assert.Equal(VoiceSpeechModels.Small.TotalBytes - tokenizerFile.Bytes, partialSmall.RemainingModelBytes);

        // StartInfo forwards the exact selected model id.
        foreach (var spec in VoiceSpeechModels.All)
        {
            var info = LocalVoiceRuntime.BuildStartInfo(false, "", cache, prepare: false, modelId: spec.Id);
            Assert.Equal(spec.Id, info.ArgumentList[^1]);
        }
    }

    [Fact]
    public async Task ModelHostCleanlyDisposesOldWorkerBeforeCreatingNextModelOnSwitch()
    {
        var disposed = new List<string>();
        var created = new List<string>();
        var holdBase = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredBase = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        IVoiceTranscriber Create(string distro, string modelId)
        {
            created.Add(modelId);
            if (modelId == VoiceSpeechModels.SmallId) Assert.Contains(VoiceSpeechModels.BaseId, disposed);
            return new SwitchingModel(modelId, modelId == VoiceSpeechModels.BaseId ? enteredBase : null, modelId == VoiceSpeechModels.BaseId ? holdBase : null, () => disposed.Add(modelId));
        }

        var host = new VoiceModelHost(_ => true, Create);
        try
        {
            var warmBase = host.ConfigureAsync("Ubuntu", true, VoiceSpeechModels.BaseId);
            await enteredBase.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var oldLease = host.Lease("Ubuntu", VoiceSpeechModels.BaseId);

            // Switch from Base to Small: must cancel/dispose Base first, then warm Small.
            await host.ConfigureAsync("Ubuntu", true, VoiceSpeechModels.SmallId).WaitAsync(TimeSpan.FromSeconds(5));
            await warmBase;

            Assert.Contains(VoiceSpeechModels.BaseId, disposed);
            Assert.DoesNotContain(VoiceSpeechModels.SmallId, disposed);
            Assert.Equal([VoiceSpeechModels.BaseId, VoiceSpeechModels.SmallId], created);
            await Assert.ThrowsAsync<InvalidOperationException>(() => oldLease.TranscribeAsync([0.1f], default));

            await using var smallLease = host.Lease("Ubuntu", VoiceSpeechModels.SmallId);
            Assert.Equal("small", await smallLease.TranscribeAsync([0.1f], default));
        }
        finally
        {
            await host.StopAsync();
        }
        Assert.Contains(VoiceSpeechModels.SmallId, disposed);
    }

    private sealed class SwitchingModel(string modelId, TaskCompletionSource? entered, TaskCompletionSource? hold, Action onDispose) : IVoiceTranscriber
    {
        public async Task WarmAsync(CancellationToken cancellation)
        {
            entered?.TrySetResult();
            if (hold is not null) await hold.Task.WaitAsync(cancellation);
        }
        public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellation) => Task.FromResult(modelId);
        public ValueTask DisposeAsync() { onDispose(); return ValueTask.CompletedTask; }
    }

    [VoiceTheory]
    [InlineData("sv")]
    [InlineData("en")]
    public Task SettingsUiShowsAllThreeModelsComparisonsLocalStatusAndBaseContinuation(string locale) => UiSession.RunAsync(async () =>
    {
        Loc.Use(locale);
        var runtime = new MultiModelRuntime();
        runtime.Prepared.Add(VoiceSpeechModels.BaseId);
        VoiceServices.Runtime = runtime;

        // An explicit Small choice with only Base installed: Small stays selected and nothing is downloaded (#611).
        using var vm = MainVm(new AppConfig { Tabs = [], CheckForUpdates = false, CloseButton = CloseButtonPolicy.Exit, VoiceSpeechModel = VoiceSpeechModels.SmallId, VoiceSpeechModelChosen = true });
        await vm.StartVoiceWarmupAsync();
        var window = new SettingsWindow(vm) { SelectedTabIndex = 5, Width = 920, Height = 1040 };
        window.Show();
        await window.RefreshVoiceDevicesAsync();
        Settle(window);

        try
        {
            // The explicit selection is Small; no download started automatically!
            Assert.Equal(VoiceSpeechModels.SmallId, vm.VoiceSpeechModel);
            Assert.Empty(runtime.PreparedCalls);
            Assert.True(vm.CanUseInstalledBase);
            Assert.True(vm.VoiceSelectedModelNeedsDownload);

            var radios = window.GetVisualDescendants().OfType<RadioButton>().Where(r => r.GroupName == "VoiceSpeechModel").ToList();
            Assert.Equal(3, radios.Count);
            Assert.False(radios.Single(r => (string?)r.Tag == "base").IsChecked);
            Assert.True(radios.Single(r => (string?)r.Tag == "small").IsChecked);
            Assert.False(radios.Single(r => (string?)r.Tag == "medium").IsChecked);

            // Verify comparison details & sizes are shown for all 3 models.
            Assert.Contains("186", vm.VoiceSpeechModelOptions[0].SizeDetail);
            Assert.True(vm.VoiceSpeechModelOptions[0].IsLocallyAvailable);
            Assert.Contains("411", vm.VoiceSpeechModelOptions[1].SizeDetail);
            Assert.False(vm.VoiceSpeechModelOptions[1].IsLocallyAvailable);
            Assert.Contains("990", vm.VoiceSpeechModelOptions[2].SizeDetail);
            Assert.False(vm.VoiceSpeechModelOptions[2].IsLocallyAvailable);

            var useBaseButton = window.FindControl<Button>("VoiceUseInstalledBaseButton")!;
            Assert.True(useBaseButton.IsVisible);

            if (Environment.GetEnvironmentVariable("BOOSTERAI_VOICE_MODELS_EVIDENCE") is { Length: > 0 } evidenceDir)
            {
                Directory.CreateDirectory(evidenceDir);
                window.InvalidateVisual();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
                Dispatcher.UIThread.RunJobs();
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(evidenceDir, $"settings-voice-upgrade-base-{locale}.png"));
            }

            // User chooses to continue with already installed Base: zero downloads, saved in config, warmup switches to Base.
            vm.UseInstalledBaseVoiceModel();
            Settle(window);
            Assert.Equal(VoiceSpeechModels.BaseId, vm.VoiceSpeechModel);
            Assert.Empty(runtime.PreparedCalls);
            Assert.False(vm.CanUseInstalledBase);
            Assert.False(vm.VoiceSelectedModelNeedsDownload);
            Assert.Equal(VoiceSpeechModels.BaseId, runtime.WarmupCalls[^1].ModelId);
            vm.Save();
            Assert.Equal(VoiceSpeechModels.BaseId, ConfigStore.Load().VoiceSpeechModel);

            // User switches to Medium and explicitly approves downloading Medium.
            vm.VoiceSpeechModel = VoiceSpeechModels.MediumId;
            Settle(window);
            Assert.Empty(runtime.PreparedCalls);
            Assert.True(vm.CanUseInstalledBase);
            Assert.Contains("990", vm.VoicePrepareButtonText);

            await vm.PrepareVoiceAsync();
            Settle(window);
            Assert.Single(runtime.PreparedCalls);
            Assert.Equal(VoiceSpeechModels.MediumId, runtime.PreparedCalls[0].ModelId);
            Assert.True(vm.VoiceSpeechModelOptions[2].IsLocallyAvailable);
            Assert.False(vm.VoiceSelectedModelNeedsDownload);
            vm.Save();
            Assert.Equal(VoiceSpeechModels.MediumId, ConfigStore.Load().VoiceSpeechModel);
        }
        finally
        {
            window.Close();
            await vm.StopVoicePreparationAsync();
        }
    });

    [Fact]
    public async Task Release0113ConfigWithStoredSmallAndInstalledBaseKeepsBaseWithoutDownload()
    {
        var parsed = ConfigStore.Parse("{\"VoiceSpeechModel\":\"small\"}")!;
        Assert.False(parsed.VoiceSpeechModelChosen);
        Assert.True(ConfigStore.Parse("{\"VoiceSpeechModel\":\"base\"}")!.VoiceSpeechModelChosen);
        Assert.True(ConfigStore.Parse("{\"VoiceSpeechModel\":\"medium\"}")!.VoiceSpeechModelChosen);
        Assert.False(ConfigStore.Parse("{\"VoiceSpeechModel\":\"small\",\"VoiceSpeechModelChosen\":false}")!.VoiceSpeechModelChosen);
        Assert.True(ConfigStore.Parse("{\"VoiceSpeechModel\":\"small\",\"VoiceSpeechModelChosen\":true}")!.VoiceSpeechModelChosen);

        var runtime = new MultiModelRuntime();
        runtime.Prepared.Add(VoiceSpeechModels.BaseId);
        VoiceServices.Runtime = runtime;
        parsed.Tabs = []; parsed.CheckForUpdates = false; parsed.CloseButton = CloseButtonPolicy.Exit;
        using var vm = MainVm(parsed);
        Assert.Equal(VoiceSpeechModels.BaseId, vm.VoiceSpeechModel);
        Assert.True(vm.VoiceOffersSmall);
        await vm.StartVoiceWarmupAsync();
        Assert.Empty(runtime.PreparedCalls);

        // Approving a download makes that model the explicit choice.
        vm.VoiceSpeechModel = VoiceSpeechModels.SmallId;
        await vm.PrepareVoiceAsync();
        Assert.Single(runtime.PreparedCalls);
        vm.Save();
        var saved = ConfigStore.Load();
        Assert.True(saved.VoiceSpeechModelChosen);
        Assert.Equal(VoiceSpeechModels.SmallId, saved.VoiceSpeechModel);
    }

    [VoiceFact]
    public async Task LegacyBaseWithoutChoiceKeepsBaseWithoutDownloadAndOffersSmall()
    {
        var runtime = new MultiModelRuntime();
        runtime.Prepared.Add(VoiceSpeechModels.BaseId);
        VoiceServices.Runtime = runtime;
        using var vm = MainVm();

        Assert.Equal(VoiceSpeechModels.BaseId, vm.VoiceSpeechModel);
        Assert.Equal(VoiceSpeechModels.BaseId, vm.VoiceOptions.SpeechModel);
        Assert.True(vm.VoiceOffersSmall);
        Assert.False(vm.CanUseInstalledBase);
        Assert.False(vm.VoiceSelectedModelNeedsDownload);
        await vm.StartVoiceWarmupAsync();
        Assert.Equal(VoiceSpeechModels.BaseId, runtime.WarmupCalls[^1].ModelId);
        Assert.Empty(runtime.PreparedCalls);
        vm.Save();
        Assert.False(ConfigStore.Load().VoiceSpeechModelChosen); // still no explicit choice

        // Dictation works right away with Base.
        await using var prompt = new VoicePromptViewModel(runtime, null, vm.VoiceOptions with { Device = "mic-1" }, [new("Atlas", () => true, (_, _) => Task.FromResult(true))]);
        await prompt.StartAsync();
        Assert.False(prompt.HasError);
        Assert.Contains(runtime.TranscriberCalls, c => c.ModelId == VoiceSpeechModels.BaseId);
        await prompt.StopAsync();

        // Explicitly approving Small stores the choice; the download still needs its own approval.
        vm.VoiceSpeechModel = VoiceSpeechModels.SmallId;
        Assert.Equal(VoiceSpeechModels.SmallId, vm.VoiceSpeechModel);
        Assert.False(vm.VoiceOffersSmall);
        Assert.Empty(runtime.PreparedCalls);
        vm.Save();
        Assert.Equal(VoiceSpeechModels.SmallId, ConfigStore.Load().VoiceSpeechModel);
    }

    [Fact]
    public void ExplicitBaseChoiceAndNewInstallResolveAsExpected()
    {
        var runtime = new MultiModelRuntime();
        VoiceServices.Runtime = runtime;
        using (var fresh = MainVm()) // new install: nothing prepared, no choice
        {
            Assert.Equal(VoiceSpeechModels.SmallId, fresh.VoiceSpeechModel);
            Assert.False(fresh.VoiceOffersSmall);
            Assert.True(fresh.VoiceSelectedModelNeedsDownload);
        }
        runtime.Prepared.Add(VoiceSpeechModels.BaseId);
        runtime.Prepared.Add(VoiceSpeechModels.SmallId);
        using (var both = MainVm()) Assert.Equal(VoiceSpeechModels.SmallId, both.VoiceSpeechModel); // Small present, no choice
        using var chosen = MainVm(new AppConfig { Tabs = [], CheckForUpdates = false, CloseButton = CloseButtonPolicy.Exit });
        chosen.VoiceSpeechModel = VoiceSpeechModels.BaseId; // explicit Base is stored even if it equals the default resolution
        Assert.Equal(VoiceSpeechModels.BaseId, chosen.VoiceSpeechModel);
        chosen.Save();
        Assert.Equal(VoiceSpeechModels.BaseId, ConfigStore.Load().VoiceSpeechModel);
    }

    [Fact]
    public async Task ContinueWithInstalledBaseFromTheVoiceWindowSavesTheChoiceAndRecords()
    {
        var runtime = new MultiModelRuntime();
        runtime.Prepared.Add(VoiceSpeechModels.BaseId);
        var chosen = new List<string>();
        var options = new VoicePromptOptions("mic-1", "Ubuntu", false, false, "claude", "standard", "", SpeechModel: VoiceSpeechModels.SmallId);
        await using var prompt = new VoicePromptViewModel(runtime, null, options, [new("Atlas", () => true, (_, _) => Task.FromResult(true))]) { ModelChosen = chosen.Add };
        await prompt.StartAsync();
        Assert.True(prompt.CanUseBase);
        Assert.Equal(Loc.Get("voice.error.title.model"), prompt.Status);
        Assert.Contains(VoiceSpeechModels.Small.DisplayName, prompt.StatusDetail);

        await prompt.UseInstalledBaseAsync();
        Assert.Equal([VoiceSpeechModels.BaseId], chosen);
        Assert.False(prompt.HasError);
        Assert.True(prompt.IsListening);
        Assert.Contains(runtime.TranscriberCalls, c => c.ModelId == VoiceSpeechModels.BaseId);
        Assert.Empty(runtime.PreparedCalls);
        await prompt.StopAsync();
    }

    [Fact]
    public async Task MissingModelWithoutBasePointsToSettingsAndOffersNoFallback()
    {
        var runtime = new MultiModelRuntime();
        var options = new VoicePromptOptions("mic-1", "Ubuntu", false, false, "claude", "standard", "", SpeechModel: VoiceSpeechModels.MediumId);
        await using var prompt = new VoicePromptViewModel(runtime, null, options, [new("Atlas", () => true, (_, _) => Task.FromResult(true))]);
        await prompt.StartAsync();
        Assert.False(prompt.CanUseBase);
        Assert.Equal(Loc.Format("voice.error.prepareNamed", VoiceSpeechModels.Medium.DisplayName), prompt.StatusDetail);
    }

    [Fact]
    public async Task SelectedModelIsUsedForBothPreviewAndFinalAndPacingMatchesModelSize()
    {
        var runtime = new MultiModelRuntime();
        runtime.Prepared.Add(VoiceSpeechModels.BaseId);
        runtime.Prepared.Add(VoiceSpeechModels.SmallId);
        runtime.Prepared.Add(VoiceSpeechModels.MediumId);

        static VoiceRecipient Recipient() => new("Atlas", () => true, (_, _) => Task.FromResult(true));

        // 1. Small: quick 1.5s command skips preview so release goes straight to final transcription!
        var now = DateTimeOffset.UtcNow;
        var smallOptions = new VoicePromptOptions("mic-1", "Ubuntu", false, false, "claude", "standard", "", SpeechModel: VoiceSpeechModels.SmallId);
        await using (var prompt = new VoicePromptViewModel(runtime, null, smallOptions, [Recipient()], clock: () => now))
        {
            await prompt.StartAsync();
            now = now.AddSeconds(1.5);
            prompt.Tick();
            Assert.Equal(0, runtime.Transcribers[VoiceSpeechModels.SmallId].Calls);
            await prompt.StopAsync();
            Assert.Equal(1, runtime.Transcribers[VoiceSpeechModels.SmallId].Calls);
            Assert.Equal("small:pass-1", prompt.Text);
        }

        // 2. Medium: does not preview at 3s, previews at 4.5s using Medium, and final text also uses Medium!
        var mediumOptions = new VoicePromptOptions("mic-1", "Ubuntu", false, false, "claude", "standard", "", SpeechModel: VoiceSpeechModels.MediumId);
        var previewEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Transcribers[VoiceSpeechModels.MediumId] = new FakeTranscriber(VoiceSpeechModels.MediumId)
        {
            Handler = (call, _) =>
            {
                if (call == 1) previewEntered.TrySetResult();
                return Task.FromResult($"medium:pass-{call}");
            }
        };
        await using (var prompt = new VoicePromptViewModel(runtime, null, mediumOptions, [Recipient()], clock: () => now))
        {
            await prompt.StartAsync();
            now = now.AddSeconds(3);
            prompt.Tick();
            Assert.Equal(0, runtime.Transcribers[VoiceSpeechModels.MediumId].Calls);

            now = now.AddSeconds(2);
            prompt.Tick();
            await previewEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(30);
            Assert.Equal("medium:pass-1", prompt.Text);

            await prompt.StopAsync();
            Assert.Equal(2, runtime.Transcribers[VoiceSpeechModels.MediumId].Calls);
            Assert.Equal("medium:pass-2", prompt.Text);
        }
        Assert.Contains(("Ubuntu", VoiceSpeechModels.MediumId), runtime.TranscriberCalls);
    }

    [Fact]
    public async Task UnpreparedSelectedModelWithInstalledBaseGivesActionableMessageWithoutSilentFallback()
    {
        var runtime = new MultiModelRuntime();
        runtime.Prepared.Add(VoiceSpeechModels.BaseId); // Small is NOT prepared.

        var options = new VoicePromptOptions("mic-1", "Ubuntu", false, false, "claude", "standard", "", SpeechModel: VoiceSpeechModels.SmallId);
        await using var prompt = new VoicePromptViewModel(runtime, null, options, [new("Atlas", () => true, (_, _) => Task.FromResult(true))]);
        await prompt.StartAsync();

        Assert.Equal(VoiceTone.Error, prompt.Tone);
        Assert.Equal(Loc.Format("voice.error.prepareWithBase", VoiceSpeechModels.Small.DisplayName), prompt.StatusDetail);
        Assert.Empty(runtime.TranscriberCalls);
    }
}
