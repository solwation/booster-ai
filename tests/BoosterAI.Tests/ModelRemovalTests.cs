using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// Removing one downloaded speech-recognition model or embedded voice (#719), against temporary folders: only that entry's files go,
/// the other entries, the shared runtime and anything outside the models folder stay, removal never runs beside a preparation, and
/// Settings asks first, then shows the model as downloadable again.
/// </summary>
[Collection(ConfigFileCollection.Name)] // LocalVoiceRuntime's preparation gate is process-wide; Loc and the services are global.
public sealed class ModelRemovalTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("booster-model-removal-").FullName;
    private readonly IVoiceRuntime? _previousRuntime = VoiceServices.Runtime;
    private readonly IEmbeddedSpeech _previousSpeech = EmbeddedSpeechServices.Speech;
    private readonly string _previousLanguage = Loc.Language;

    public ModelRemovalTests() => ConfigStore.UseFile(Path.Combine(_folder, "config.json"));

    public void Dispose()
    {
        VoiceServices.Runtime = _previousRuntime;
        EmbeddedSpeechServices.Speech = _previousSpeech;
        ModelRemovalPrompt.Override = null;
        Loc.Use(_previousLanguage);
        TestFolder.Delete(_folder);
    }

    private string Root(string name) => Directory.CreateDirectory(Path.Combine(_folder, name)).FullName;

    private static long Seed(string path, int bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        return bytes;
    }

    /// <summary>A prepared model with small synthetic files; returns the bytes written to its folder.</summary>
    private static long SeedModel(LocalVoiceRuntime runtime, VoiceSpeechModelInfo spec)
    {
        long total = 0;
        var size = 10;
        foreach (var file in spec.Files) total += Seed(runtime.ModelFilePath(spec, file.RelativePath), size++);
        File.WriteAllText(Path.Combine(runtime.DirectoryPath, spec.PreparedMarkerName), spec.PreparedVersion);
        return total;
    }

    private static void SeedVoiceRuntime(LocalVoiceRuntime runtime)
    {
        Seed(Path.Combine(runtime.DirectoryPath, "node_modules", "@huggingface", "transformers", "package.json"), 2);
        Seed(Path.Combine(runtime.DirectoryPath, "node_modules", "onnxruntime-node", "lib", "binding.node"), 64);
        File.WriteAllText(Path.Combine(runtime.DirectoryPath, "dependencies-ready"), "fingerprint");
        runtime.Extract();
    }

    private static long SeedVoice(EmbeddedSpeech speech, EmbeddedSpeechVoice voice)
    {
        long total = 0;
        foreach (var file in voice.Files) total += Seed(speech.ModelFilePath(voice, file.RelativePath), 7);
        File.WriteAllText(Path.Combine(speech.DirectoryPath, voice.PreparedMarkerName), voice.PreparedVersion);
        return total;
    }

    private static string[] Snapshot(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(root, f)).Order(StringComparer.Ordinal).ToArray();

    private static ProcessStartInfo Bash(string script, params string[] args)
    {
        var info = new ProcessStartInfo("bash") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        info.ArgumentList.Add("fixture");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    private static async Task WaitGone(int pid)
    {
        for (var i = 0; i < 200 && Directory.Exists("/proc/" + pid); i++) await Task.Delay(25);
        Assert.False(Directory.Exists("/proc/" + pid), "process " + pid + " is still running");
    }

    [Fact]
    public async Task RemovingOneSpeechModelKeepsTheOtherModelsTheRuntimeAndForeignFiles()
    {
        var root = Root("voice");
        var outside = Path.Combine(_folder, "user-files", "notes.txt");
        Seed(outside, 5);
        var runtime = new LocalVoiceRuntime(root, (_, _) => throw new InvalidOperationException("no process in this test"));
        SeedVoiceRuntime(runtime);
        var smallBytes = SeedModel(runtime, VoiceSpeechModels.Small);
        SeedModel(runtime, VoiceSpeechModels.Base);
        SeedModel(runtime, VoiceSpeechModels.Medium);
        Seed(Path.Combine(root, "models", "Other", "unrelated", "keep.bin"), 3);
        var before = Snapshot(root);
        Assert.True(runtime.IsModelPrepared(VoiceSpeechModels.SmallId));

        var freed = await runtime.RemoveModelAsync(VoiceSpeechModels.SmallId, CancellationToken.None);

        Assert.Equal(smallBytes, freed);
        Assert.False(runtime.IsModelPrepared(VoiceSpeechModels.SmallId));
        Assert.True(runtime.IsModelPrepared(VoiceSpeechModels.BaseId));
        Assert.True(runtime.IsModelPrepared(VoiceSpeechModels.MediumId));
        Assert.False(Directory.Exists(Path.Combine(root, "models", "KBLab", "kb-whisper-small")));
        Assert.True(File.Exists(outside));
        // Only the Small folder and its marker are gone: shared dependencies, scripts and the other folders are untouched.
        var expected = before.Where(f => !f.StartsWith(Path.Combine("models", "KBLab", "kb-whisper-small") + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && f != VoiceSpeechModels.Small.PreparedMarkerName).ToArray();
        Assert.Equal(expected, Snapshot(root));
        // The status offers the full download again, with the shared dependencies still in place.
        var status = runtime.GetModelStatus(VoiceSpeechModels.SmallId);
        Assert.False(status.IsPrepared);
        Assert.True(status.DependenciesReady);
        Assert.Equal(VoiceSpeechModels.Small.TotalBytes, status.RemainingModelBytes);
        // Removing again is harmless.
        Assert.Equal(0, await runtime.RemoveModelAsync(VoiceSpeechModels.SmallId, CancellationToken.None));
    }

    [Fact]
    public async Task RemovingBaseAlsoRemovesItsLegacyMarkerAndTheLastModelLeavesTheModelsFolder()
    {
        var root = Root("voice-base");
        var runtime = new LocalVoiceRuntime(root, (_, _) => throw new InvalidOperationException());
        SeedVoiceRuntime(runtime);
        SeedModel(runtime, VoiceSpeechModels.Base);
        File.Delete(Path.Combine(root, VoiceSpeechModels.Base.PreparedMarkerName));
        File.WriteAllText(Path.Combine(root, "prepared"), VoiceSpeechModels.Base.PreparedVersion);
        Assert.True(runtime.IsModelPrepared(VoiceSpeechModels.BaseId));

        await runtime.RemoveModelAsync(VoiceSpeechModels.BaseId, CancellationToken.None);

        Assert.False(runtime.IsModelPrepared(VoiceSpeechModels.BaseId));
        Assert.False(File.Exists(Path.Combine(root, "prepared")));
        // The empty owner folder goes too, the models folder and the runtime stay.
        Assert.False(Directory.Exists(Path.Combine(root, "models", "KBLab")));
        Assert.True(Directory.Exists(Path.Combine(root, "models")));
        Assert.True(File.Exists(Path.Combine(root, "node_modules", "@huggingface", "transformers", "package.json")));
        Assert.True(File.Exists(Path.Combine(root, "voice-worker.mjs")));
    }

    [Fact]
    public async Task RemovingOneEmbeddedVoiceKeepsTheOtherVoiceAndTheEngine()
    {
        var root = Root("speech");
        var speech = new EmbeddedSpeech(root, (_, _) => throw new InvalidOperationException(), (_, _, _) => Task.FromResult(true));
        Seed(Path.Combine(root, "node_modules", "sherpa-onnx-node", "package.json"), 2);
        speech.Extract();
        var svBytes = SeedVoice(speech, EmbeddedSpeechVoices.Swedish);
        SeedVoice(speech, EmbeddedSpeechVoices.English);
        var english = Snapshot(Path.Combine(root, "models", "csukuangfj", "vits-piper-en_US-ljspeech-medium"));

        var freed = await speech.RemoveAsync("sv", CancellationToken.None);

        Assert.Equal(svBytes, freed);
        Assert.False(speech.IsPrepared("sv"));
        Assert.True(speech.IsPrepared("en"));
        Assert.False(Directory.Exists(Path.Combine(root, "models", "csukuangfj", "vits-piper-sv_SE-nst-medium")));
        // The English voice keeps its own copy of espeak-ng-data and every other file; the engine and scripts stay.
        Assert.Equal(english, Snapshot(Path.Combine(root, "models", "csukuangfj", "vits-piper-en_US-ljspeech-medium")));
        Assert.True(File.Exists(Path.Combine(root, "node_modules", "sherpa-onnx-node", "package.json")));
        Assert.True(File.Exists(Path.Combine(root, "speech-host.mjs")));
        var status = speech.GetStatus("sv");
        Assert.True(status.EngineReady);
        Assert.Equal(EmbeddedSpeechVoices.Swedish.TotalBytes, status.RemainingBytes);
    }

    [Theory]
    [InlineData("KBLab/kb-whisper-small", "..")]
    [InlineData("../kb-whisper-small", "r1")]
    [InlineData("KBLab/..", "r1")]
    [InlineData("KBLab", "r1")]
    [InlineData("KBLab/a/b", "r1")]
    [InlineData("KBLab/kb\\..\\..", "r1")]
    [InlineData("C:/x", "r1")]
    [InlineData("/etc", "r1")]
    [InlineData("KBLab/ ", "r1")]
    [InlineData("KBLab/x", "a/b")]
    public void RemovalRefusesNamesThatCouldLeaveTheModelsFolder(string repo, string revision)
    {
        var root = Root("refuse");
        Seed(Path.Combine(root, "keep.txt"), 1);
        Assert.Throws<LocalModelRemovalException>(() => LocalModelRemoval.TargetDirectory(root, repo, revision, []));
        Assert.Throws<LocalModelRemovalException>(() => LocalModelRemoval.Remove(root, [], repo, revision, []));
        Assert.True(File.Exists(Path.Combine(root, "keep.txt")));
    }

    [Theory]
    [InlineData("../prepared-small")]
    [InlineData("..")]
    [InlineData("sub/prepared")]
    [InlineData("")]
    public void RemovalRefusesMarkersOutsideTheRootAndFolders(string marker)
    {
        var root = Root("markers");
        Seed(Path.Combine(_folder, "prepared-small"), 1);
        Seed(Path.Combine(root, "models", "keep", "x", "f"), 1);
        Assert.ThrowsAny<IOException>(() => LocalModelRemoval.Remove(root, [marker], "a/b", "r1", []));
        Assert.True(File.Exists(Path.Combine(_folder, "prepared-small")));
        Assert.True(File.Exists(Path.Combine(root, "models", "keep", "x", "f")));
    }

    [Fact]
    public void ContainmentIsStrictlyBelowTheFolder()
    {
        var models = Path.GetFullPath(Path.Combine(_folder, "models"));
        Assert.True(LocalModelRemoval.IsInside(models, Path.Combine(models, "a")));
        Assert.False(LocalModelRemoval.IsInside(models, models));
        Assert.False(LocalModelRemoval.IsInside(models, models + "-other"));
        Assert.False(LocalModelRemoval.IsInside(models, Path.GetDirectoryName(models)!));
    }

    [Fact]
    public void ARepositoryUsedByAnotherEntryLosesOnlyThisRevisionAndASharedRevisionIsKept()
    {
        var root = Root("shared");
        Seed(Path.Combine(root, "models", "a", "b", "r1", "f"), 4);
        Seed(Path.Combine(root, "models", "a", "b", "r2", "f"), 4);
        File.WriteAllText(Path.Combine(root, "prepared-x"), "v");

        Assert.Equal(4, LocalModelRemoval.Remove(root, ["prepared-x"], "a/b", "r1", [("a/b", "r2")]));
        Assert.False(Directory.Exists(Path.Combine(root, "models", "a", "b", "r1")));
        Assert.True(File.Exists(Path.Combine(root, "models", "a", "b", "r2", "f")));
        Assert.False(File.Exists(Path.Combine(root, "prepared-x")));

        // The same revision in another entry: the files are that entry's too, only the marker goes.
        File.WriteAllText(Path.Combine(root, "prepared-y"), "v");
        Assert.Equal(0, LocalModelRemoval.Remove(root, ["prepared-y"], "a/b", "r2", [("a/b", "r2")]));
        Assert.True(File.Exists(Path.Combine(root, "models", "a", "b", "r2", "f")));
        Assert.False(File.Exists(Path.Combine(root, "prepared-y")));
    }

    [LinuxFact]
    public void LinkedFoldersAreNeverFollowed()
    {
        var root = Root("links");
        var foreign = Path.Combine(_folder, "foreign");
        Seed(Path.Combine(foreign, "kb-whisper-small", "precious.txt"), 9);
        Seed(Path.Combine(foreign, "precious-2.txt"), 9);
        Directory.CreateDirectory(Path.Combine(root, "models"));
        // A linked owner folder would lead outside: refused, nothing deleted.
        Directory.CreateSymbolicLink(Path.Combine(root, "models", "KBLab"), foreign);
        Assert.Throws<LocalModelRemovalException>(() => LocalModelRemoval.Remove(root, [], "KBLab/kb-whisper-small", "r1", []));
        Assert.True(File.Exists(Path.Combine(foreign, "kb-whisper-small", "precious.txt")));

        // A linked model folder: only the link goes.
        Directory.CreateDirectory(Path.Combine(root, "models", "Owner"));
        Directory.CreateSymbolicLink(Path.Combine(root, "models", "Owner", "model"), foreign);
        Assert.Equal(0, LocalModelRemoval.Remove(root, [], "Owner/model", "r1", []));
        Assert.False(Directory.Exists(Path.Combine(root, "models", "Owner", "model")));
        Assert.True(File.Exists(Path.Combine(foreign, "precious-2.txt")));

        // A link inside the model folder is removed as a link; its target stays.
        Seed(Path.Combine(root, "models", "Owner", "real", "r1", "own.bin"), 3);
        File.CreateSymbolicLink(Path.Combine(root, "models", "Owner", "real", "r1", "link.txt"), Path.Combine(foreign, "precious-2.txt"));
        Directory.CreateSymbolicLink(Path.Combine(root, "models", "Owner", "real", "r1", "dirlink"), foreign);
        Assert.Equal(3, LocalModelRemoval.Remove(root, [], "Owner/real", "r1", []));
        Assert.False(Directory.Exists(Path.Combine(root, "models", "Owner", "real")));
        Assert.True(File.Exists(Path.Combine(foreign, "precious-2.txt")));
        Assert.True(File.Exists(Path.Combine(foreign, "kb-whisper-small", "precious.txt")));
    }

    [LinuxFact]
    public async Task ASpeechModelIsNotRemovedWhilePreparingAndCanBePreparedAgainAfterwards()
    {
        var root = Root("voice-busy");
        var pidPath = Path.Combine(_folder, "voice-pid");
        var slow = true;
        const string slowScript = """echo $$ > "$1"; printf '%s\n' '{"type":"progress","stage":"dependencies"}'; exec sleep 600""";
        const string readyScript = """printf '%s\n' '{"type":"progress","stage":"verifying"}' '{"type":"prepared"}'""";
        var runtime = new LocalVoiceRuntime(root, (_, _) => slow ? Bash(slowScript, pidPath) : Bash(readyScript));
        SeedVoiceRuntime(runtime);
        SeedModel(runtime, VoiceSpeechModels.Medium);
        var before = Snapshot(root);
        using var cancel = new CancellationTokenSource();
        var preparing = runtime.PrepareDetailedAsync("", VoiceSpeechModels.SmallId, null, cancel.Token);
        try
        {
            while (!File.Exists(pidPath) || new FileInfo(pidPath).Length == 0) await Task.Delay(10);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RemoveModelAsync(VoiceSpeechModels.MediumId, CancellationToken.None));
            Assert.Equal(Loc.Get("voice.remove.busy"), error.Message);
            Assert.True(runtime.IsModelPrepared(VoiceSpeechModels.MediumId));
            Assert.Equal(before, Snapshot(root));
        }
        finally
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparing);
            await WaitGone(int.Parse(File.ReadAllText(pidPath)));
        }

        await runtime.RemoveModelAsync(VoiceSpeechModels.MediumId, CancellationToken.None);
        Assert.False(runtime.IsModelPrepared(VoiceSpeechModels.MediumId));
        // Downloading it again goes through the same gate, now free, and writes the marker anew.
        slow = false;
        await runtime.PrepareDetailedAsync("", VoiceSpeechModels.MediumId, null, CancellationToken.None);
        Assert.Equal(VoiceSpeechModels.Medium.PreparedVersion, File.ReadAllText(Path.Combine(root, VoiceSpeechModels.Medium.PreparedMarkerName)));
    }

    [LinuxFact]
    public async Task AnEmbeddedVoiceIsNotRemovedWhilePreparing()
    {
        var root = Root("speech-busy");
        var pidPath = Path.Combine(_folder, "speech-pid");
        const string slow = """echo $$ > "$1"; printf '%s\n' '{"type":"progress","stage":"dependencies"}'; exec sleep 600""";
        var speech = new EmbeddedSpeech(root, (_, _) => Bash(slow, pidPath), (_, _, _) => Task.FromResult(true));
        Seed(Path.Combine(root, "node_modules", "sherpa-onnx-node", "package.json"), 2);
        SeedVoice(speech, EmbeddedSpeechVoices.Swedish);
        using var cancel = new CancellationTokenSource();
        var preparing = speech.PrepareAsync("", "en", null, cancel.Token);
        try
        {
            while (!File.Exists(pidPath) || new FileInfo(pidPath).Length == 0) await Task.Delay(10);
            var error = await Assert.ThrowsAsync<EmbeddedSpeechException>(() => speech.RemoveAsync("sv", CancellationToken.None));
            Assert.Equal(Loc.Get("assistant.speech.embedded.remove.busy"), error.Message);
            Assert.True(speech.IsPrepared("sv"));
        }
        finally
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparing);
            await WaitGone(int.Parse(File.ReadAllText(pidPath)));
        }
        await speech.RemoveAsync("sv", CancellationToken.None);
        Assert.False(speech.IsPrepared("sv"));
    }

    /// <summary>A runtime whose downloads and removals wait for the test, recording what was asked.</summary>
    private sealed class GatedRuntime : IVoiceRuntime
    {
        internal readonly HashSet<string> Prepared = [VoiceSpeechModels.BaseId, VoiceSpeechModels.SmallId];
        internal readonly List<string> Removed = [], PreparedCalls = [];
        internal TaskCompletionSource? RemoveGate, PrepareGate;
        internal Exception? RemoveError;
        public string ModelName => "";
        public bool IsPrepared => true;
        public bool IsModelPrepared(string modelId) => Prepared.Contains(VoiceSpeechModels.Find(modelId).Id);
        public VoiceModelStatus GetModelStatus(string modelId)
        {
            var spec = VoiceSpeechModels.Find(modelId);
            var ok = IsModelPrepared(spec.Id);
            return new(spec.Id, ok, true, ok ? 0 : spec.TotalBytes, spec.TotalBytes);
        }
        public IReadOnlyList<VoiceInputDevice> GetInputDevices() => [];
        public IVoiceCapture CreateCapture() => throw new NotSupportedException();
        public IVoiceTranscriber CreateTranscriber(string wslDistro) => throw new NotSupportedException();
        public Task PrepareAsync(string wslDistro, IProgress<string>? progress, CancellationToken cancellation) => throw new NotSupportedException();
        public async Task PrepareDetailedAsync(string wslDistro, string modelId, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation)
        {
            PreparedCalls.Add(VoiceSpeechModels.Find(modelId).Id);
            if (PrepareGate is { } gate) await gate.Task.WaitAsync(cancellation);
            Prepared.Add(VoiceSpeechModels.Find(modelId).Id);
        }
        public async Task<long> RemoveModelAsync(string modelId, CancellationToken cancellation)
        {
            Removed.Add(modelId);
            if (RemoveGate is { } gate) await gate.Task;
            if (RemoveError is { } error) throw error;
            Prepared.Remove(modelId);
            return VoiceSpeechModels.Find(modelId).TotalBytes;
        }
    }

    private static MainViewModel MainVm() =>
        new(new AppConfig { Tabs = [], CheckForUpdates = false, CloseButton = CloseButtonPolicy.Exit, VoiceSpeechModel = VoiceSpeechModels.SmallId, VoiceSpeechModelChosen = true });

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void SaveFrame(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("BOOSTERAI_MODEL_REMOVAL_EVIDENCE") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory);
        window.InvalidateVisual();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(3);
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame.Save(Path.Combine(directory, name));
    }

    [VoiceTheory]
    [InlineData("sv")]
    [InlineData("en")]
    public Task SettingsAsksBeforeRemovingAModelAndThenOffersItsDownloadAgain(string language) => UiSession.RunAsync(async () =>
    {
        Loc.Use(language);
        var runtime = new GatedRuntime();
        VoiceServices.Runtime = runtime;
        using var vm = MainVm();
        var window = new SettingsWindow(vm) { SelectedTabIndex = 5, Width = 920, Height = 1040 };
        window.Show();
        Settle(window);
        try
        {
            var buttons = window.GetVisualDescendants().OfType<Button>().Where(b => b.DataContext is VoiceSpeechModelOption && b.Content as string == Loc.Get("model.remove.button")).ToList();
            Assert.Equal(3, buttons.Count);
            Button For(string id) => buttons.Single(b => ((VoiceSpeechModelOption)b.DataContext!).Id == id);
            // Only downloaded models offer removal.
            Assert.True(For("base").IsVisible);
            Assert.True(For("small").IsVisible);
            Assert.False(For("medium").IsVisible);
            Assert.Equal(Loc.Format("model.remove.accessible", Loc.Get("voice.model.choice.small.title")),
                Avalonia.Automation.AutomationProperties.GetName(For("small")));

            // Declining the confirmation removes nothing; the question names the model and its size.
            ChoiceQuestion? asked = null;
            ModelRemovalPrompt.Override = q => { asked = q; return Task.FromResult(false); };
            For("small").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(window);
            Assert.NotNull(asked);
            Assert.Contains("KB-Whisper Small", asked!.Heading);
            Assert.Contains("411", asked.Body);
            Assert.Equal(Loc.Get("cancel"), asked.Cancel);
            Assert.False(asked.ConfirmIsDefault);
            Assert.Empty(runtime.Removed);

            // Confirmed: while it runs nothing can be downloaded, then the model shows as downloadable again.
            runtime.RemoveGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ModelRemovalPrompt.Override = _ => Task.FromResult(true);
            For("small").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(window);
            Assert.True(vm.VoiceModelRemoving);
            Assert.False(vm.CanPrepareVoice);
            Assert.False(For("base").IsEffectivelyEnabled);
            await vm.PrepareVoiceAsync();
            Assert.Empty(runtime.PreparedCalls);
            runtime.RemoveGate.SetResult();
            await vm.VoiceModelRemovalTask;
            Settle(window);
            Assert.Equal(["small"], runtime.Removed);
            Assert.False(vm.VoiceModelRemoving);
            Assert.True(vm.CanPrepareVoice);
            Assert.False(For("small").IsVisible);
            Assert.True(For("base").IsEffectivelyEnabled);
            Assert.Equal(Loc.Format("model.remove.done", "KB-Whisper Small", "~411 MB"), vm.VoicePreparation);
            Assert.True(vm.VoiceSelectedModelNeedsDownload);
            Assert.Contains("411", vm.VoicePrepareButtonText);
            Assert.Equal(VoiceSpeechModels.SmallId, vm.VoiceSpeechModel);
            SaveFrame(window, $"settings-voice-removed-{language}.png");

            // Downloading it again works as before.
            await vm.PrepareVoiceAsync();
            Settle(window);
            Assert.Equal(["small"], runtime.PreparedCalls);
            Assert.True(For("small").IsVisible);

            // While a download runs, removal is neither offered nor run.
            runtime.PrepareGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.VoiceSpeechModel = VoiceSpeechModels.MediumId;
            var preparing = vm.PrepareVoiceAsync();
            Settle(window);
            Assert.False(vm.VoiceSpeechModelOptions.Single(o => o.Id == "base").CanRemove);
            Assert.Null(vm.VoiceModelRemovalQuestion("base"));
            await vm.RemoveVoiceModelAsync("base");
            Assert.Equal(["small"], runtime.Removed);
            runtime.PrepareGate.SetResult();
            await preparing;

            // A failure shows its message and keeps the model.
            runtime.RemoveError = LocalVoiceRuntime.Error("voice.remove.busy");
            await vm.RemoveVoiceModelAsync("base");
            Assert.Equal(Loc.Get("voice.remove.busy"), vm.VoicePreparation);
            runtime.RemoveError = new IOException("disk said no");
            await vm.RemoveVoiceModelAsync("base");
            Assert.Equal(Loc.Format("voice.remove.failed", "KB-Whisper Base"), vm.VoicePreparation);
            Assert.True(vm.VoiceSpeechModelOptions.Single(o => o.Id == "base").HasLocalFiles);
        }
        finally { window.Close(); await vm.StopVoicePreparationAsync(); }
    });

    /// <summary>An embedded speech fake whose removal waits for the test.</summary>
    private sealed class GatedSpeech : IEmbeddedSpeech
    {
        internal readonly HashSet<string> Prepared = ["sv", "en"];
        /// <summary>Voices with half their files on disk.</summary>
        internal readonly HashSet<string> Partial = [];
        internal readonly List<string> Removed = [];
        internal TaskCompletionSource? RemoveGate, PrepareGate;
        public bool IsPrepared(string language) => Prepared.Contains(language);
        public EmbeddedSpeechStatus GetStatus(string language) =>
            new(language, Prepared.Contains(language), true, Prepared.Contains(language) ? 0 : Partial.Contains(language) ? 32_000_000 : 64_000_000, 64_000_000);
        public async Task PrepareAsync(string wslDistro, string language, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation)
        {
            if (PrepareGate is { } gate) await gate.Task.WaitAsync(cancellation);
            Prepared.Add(language);
        }
        public Task<SpeechResult> SpeakAsync(string wslDistro, string text, string language, int volume, CancellationToken cancellation) =>
            Task.FromResult(SpeechResult.Failed);
        public Task StopAsync() => Task.CompletedTask;
        public async Task<long> RemoveAsync(string language, CancellationToken cancellation)
        {
            Removed.Add(language);
            if (RemoveGate is { } gate) await gate.Task;
            Prepared.Remove(language);
            Partial.Remove(language);
            return 64_000_000;
        }
    }

    [VoiceFact]
    public Task ReadAloudAsksBeforeRemovingAVoiceAndKeepsDownloadsApart() => UiSession.RunAsync(async () =>
    {
        Loc.Use("sv");
        var speech = new GatedSpeech();
        EmbeddedSpeechServices.Speech = speech;
        using var vm = MainVm();
        var window = new SettingsWindow(vm) { SelectedTabIndex = SettingsWindow.AssistantTabIndex, Width = 920, Height = 1040 };
        window.Show();
        Settle(window);
        try
        {
            // The list is rebuilt after a download or removal (#719), so look the buttons up each time.
            List<Button> Buttons() => RemoveButtons(window);
            Assert.Equal(2, Buttons().Count);
            Button For(string language) => Buttons().Single(b => ((EmbeddedSpeechVoiceOption)b.DataContext!).Voice.Id == language);
            Assert.All(Buttons(), b => Assert.True(b.IsVisible));

            ChoiceQuestion? asked = null;
            ModelRemovalPrompt.Override = q => { asked = q; return Task.FromResult(false); };
            For("sv").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(window);
            Assert.Contains("NST (Piper)", asked!.Heading);
            Assert.Empty(speech.Removed);

            speech.RemoveGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ModelRemovalPrompt.Override = _ => Task.FromResult(true);
            For("sv").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(window);
            Assert.True(vm.EmbeddedSpeechRemoving);
            // No download beside a removal.
            await vm.PrepareEmbeddedSpeechAsync("sv");
            Assert.False(vm.EmbeddedSpeechPreparing);
            Assert.False(For("en").IsEffectivelyEnabled);
            speech.RemoveGate.SetResult();
            await vm.EmbeddedSpeechRemovalTask;
            Settle(window);
            Assert.Equal(["sv"], speech.Removed);
            var sv = vm.EmbeddedSpeechVoiceOptions.Single(o => o.Language == "sv");
            Assert.False(sv.IsPrepared);
            Assert.True(sv.CanDownload);
            Assert.False(For("sv").IsVisible);
            Assert.Equal(Loc.Format("model.remove.done", sv.Title, "~64 MB"), vm.EmbeddedSpeechPreparation);

            // No removal beside a download.
            speech.PrepareGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var preparing = vm.PrepareEmbeddedSpeechAsync("sv");
            Settle(window);
            Assert.Null(vm.EmbeddedSpeechRemovalQuestion("en"));
            await vm.RemoveEmbeddedSpeechAsync("en");
            Assert.Equal(["sv"], speech.Removed);
            speech.PrepareGate.SetResult();
            await preparing;
            Assert.True(vm.EmbeddedSpeechVoiceOptions.Single(o => o.Language == "sv").IsPrepared);
        }
        finally { window.Close(); await vm.StopVoicePreparationAsync(); }
    });

    private static List<Button> RemoveButtons(Window window) => window.GetVisualDescendants().OfType<Button>()
        .Where(b => b.DataContext is EmbeddedSpeechVoiceOption && b.Content as string == Loc.Get("model.remove.button")).ToList();

    private static List<Button> DownloadButtons(Window window) => window.GetVisualDescendants().OfType<Button>()
        .Where(b => b.DataContext is EmbeddedSpeechVoiceOption && b.Content as string == Loc.Get("assistant.speech.embedded.download")).ToList();

    private static string[] Ids(MainViewModel vm) => vm.EmbeddedSpeechVoiceOptions.Select(o => o.Voice.Id).ToArray();

    /// <summary>
    /// After a gender change (#718) the voice of the other gender is no longer chosen; while it has files on disk it stays listed with
    /// Remove only, so its space can still be freed, and it goes from the list once removed. The chosen voices behave as before.
    /// </summary>
    [VoiceFact]
    public Task DownloadedVoicesThatAreNotChosenAreListedForRemovalOnly() => UiSession.RunAsync(async () =>
    {
        Loc.Use("sv");
        var speech = new GatedSpeech();
        speech.Prepared.Add("sv-female");
        speech.Partial.Add("en-male");
        EmbeddedSpeechServices.Speech = speech;
        using var vm = MainVm();
        var window = new SettingsWindow(vm) { SelectedTabIndex = SettingsWindow.AssistantTabIndex, Width = 920, Height = 1300 };
        window.Show();
        Settle(window);
        try
        {
            // Default gender: NST and LJ Speech are chosen, Alma (downloaded) and Joe (partly downloaded) follow their language.
            Assert.Equal(["sv", "sv-female", "en", "en-male"], Ids(vm));
            EmbeddedSpeechVoiceOption Option(string id) => vm.EmbeddedSpeechVoiceOptions.Single(o => o.Voice.Id == id);
            foreach (var id in new[] { "sv", "en" })
            {
                Assert.True(Option(id).IsChosen);
                Assert.Equal(Loc.Get("assistant.speech.embedded.ready"), Option(id).Status);
                Assert.False(Option(id).ShowDownload);
                Assert.True(Option(id).CanRemove);
            }
            Assert.False(Option("sv-female").IsChosen);
            Assert.Contains("Alma (Piper)", Option("sv-female").Title);
            Assert.Equal(Loc.Get("assistant.speech.embedded.unused"), Option("sv-female").Status);
            Assert.Equal(Loc.Get("assistant.speech.embedded.unusedPartial"), Option("en-male").Status);
            foreach (var id in new[] { "sv-female", "en-male" })
            {
                Assert.False(Option(id).ShowDownload);
                Assert.False(Option(id).CanDownload);
                Assert.True(Option(id).CanRemove);
            }
            Assert.Equal(4, RemoveButtons(window).Count(b => b.IsVisible));
            Assert.DoesNotContain(DownloadButtons(window), b => b.IsVisible);
            Assert.Equal(32_000_000, Option("en-male").LocalBytes);
            SaveFrame(window, "settings-read-aloud-unused-sv.png");

            // Removing Alma asks first, naming it, and then drops it from the list; the chosen voices are untouched.
            ChoiceQuestion? asked = null;
            ModelRemovalPrompt.Override = q => { asked = q; return Task.FromResult(true); };
            RemoveButtons(window).Single(b => ((EmbeddedSpeechVoiceOption)b.DataContext!).Voice.Id == "sv-female").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await vm.EmbeddedSpeechRemovalTask;
            Settle(window);
            Assert.Contains("Alma (Piper)", asked!.Heading);
            Assert.Equal(["sv-female"], speech.Removed);
            Assert.Equal(["sv", "en", "en-male"], Ids(vm));
            Assert.True(Option("sv").IsPrepared);
            Assert.True(Option("en").IsPrepared);
            Assert.Equal(3, RemoveButtons(window).Count);

            // A gender change chooses Alma (now missing: Download) and lists NST, still downloaded, for removal only.
            vm.SpeechGender = new("female");
            Settle(window);
            Assert.Equal(["sv-female", "sv", "en", "en-male"], Ids(vm));
            Assert.True(Option("sv-female").IsChosen);
            Assert.True(Option("sv-female").ShowDownload);
            Assert.True(Option("sv-female").CanDownload);
            Assert.False(Option("sv").IsChosen);
            Assert.False(Option("sv").ShowDownload);

            // Under the system voices downloads are off, but downloaded voices can still be removed.
            vm.SpeechSourceSystem = true;
            Settle(window);
            Assert.False(Option("sv-female").CanDownload);
            Assert.All(RemoveButtons(window).Where(b => b.IsVisible), b => Assert.True(b.IsEffectivelyEnabled));
            await vm.RemoveEmbeddedSpeechAsync("en-male");
            Settle(window);
            Assert.Equal(["sv-female", "sv", "en"], Ids(vm));

            // A download rebuilds the list too: Alma is chosen and downloaded.
            vm.SpeechSourceEmbedded = true;
            await vm.PrepareEmbeddedSpeechAsync("sv-female");
            Settle(window);
            Assert.Equal(["sv-female", "sv", "en"], Ids(vm));
            Assert.True(Option("sv-female").IsPrepared);
            Assert.False(Option("sv-female").ShowDownload);
        }
        finally { window.Close(); await vm.StopVoicePreparationAsync(); }
    });

    [Theory]
    [InlineData("sv")]
    [InlineData("en")]
    public Task TheConfirmationNamesTheModelAndKeepsCancelAsTheDefault(string language) => UiSession.RunAsync(() =>
    {
        Loc.Use(language);
        var question = ModelRemovalPrompt.Question("KB-Whisper Small", VoiceSpeechModels.Small.TotalBytes);
        Assert.Equal(Loc.Format("model.remove.heading", "KB-Whisper Small"), question.Heading);
        Assert.Contains("~411 MB", question.Body);
        Assert.Equal(Loc.Get("model.remove.confirm"), question.Confirm);
        var window = new ConfirmChoiceWindow(question);
        window.Show();
        Settle(window);
        try
        {
            Assert.True(window.FindControl<Button>("CancelChoice")!.IsDefault);
            Assert.False(window.FindControl<Button>("ConfirmChoice")!.IsDefault);
            SaveFrame(window, $"confirm-remove-model-{language}.png");
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });
}
