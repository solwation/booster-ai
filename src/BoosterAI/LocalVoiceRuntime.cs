using System.Diagnostics;
using System.Text;

namespace BoosterAI;

/// <summary>Explicit installation and host-native capture with a local-only, reusable ASR worker.</summary>
internal sealed partial class LocalVoiceRuntime : IVoiceRuntime
{
    internal const string LegacyBaseRevision = "1499d2d2f0c7ed545bd6f2eec85287cf8d8c8b38";
    internal static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly SemaphoreSlim preparation = new(1, 1);
    internal string DirectoryPath { get; }
    private readonly Func<bool, string, ProcessStartInfo>? _startOverride;
    private readonly VoiceModelHost _models;
    private string _selectedModelId = VoiceSpeechModels.DefaultId;

    public string SelectedModelId => Volatile.Read(ref _selectedModelId);
    public string ModelName => VoiceSpeechModels.Find(SelectedModelId).DisplayName;
    public bool IsPrepared => IsModelPrepared(SelectedModelId);

    internal LocalVoiceRuntime(string? directory = null, Func<bool, ProcessStartInfo>? start = null)
        : this(directory, start is null ? null : (prepare, _) => start(prepare)) { }

    internal LocalVoiceRuntime(string? directory, Func<bool, string, ProcessStartInfo>? startWithModel)
    {
        DirectoryPath = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BoosterAI", "voice", "v1");
        _startOverride = startWithModel;
        _models = new VoiceModelHost(IsModelPrepared, (distro, modelId) =>
        {
            Extract();
            return CreateModelTranscriber(() => StartInfo(distro, false, modelId), modelId);
        });
    }

    /// <summary>A transcriber that waits the model's own <see cref="VoiceSpeechModelInfo.CancelGrace"/> for a cancelled preview (#646).</summary>
    internal static VoiceTranscriber CreateModelTranscriber(Func<ProcessStartInfo> startInfo, string modelId) =>
        new(startInfo, VoiceSpeechModels.Find(modelId).CancelGrace);

    private bool DependenciesReady() => File.Exists(Path.Combine(DirectoryPath, "node_modules", "@huggingface", "transformers", "package.json"));

    internal string ModelFilePath(VoiceSpeechModelInfo spec, string relativePath) =>
        Path.Combine(new[] { DirectoryPath, "models" }.Concat(spec.Repo.Split('/')).Append(spec.Revision).Concat(relativePath.Split('/')).ToArray());

    private bool HasPreparedMarker(VoiceSpeechModelInfo spec)
    {
        var marker = Path.Combine(DirectoryPath, spec.PreparedMarkerName);
        if (File.Exists(marker) && File.ReadAllText(marker) == spec.PreparedVersion) return true;
        // Pre-#605 installs wrote a single "prepared" marker for KB-Whisper Base; keep recognizing it without re-downloading.
        if (spec.Id == VoiceSpeechModels.BaseId)
        {
            var legacy = Path.Combine(DirectoryPath, "prepared");
            if (File.Exists(legacy) && File.ReadAllText(legacy) == spec.PreparedVersion) return true;
        }
        return false;
    }

    public bool IsModelPrepared(string modelId)
    {
        var spec = VoiceSpeechModels.Find(modelId);
        try
        {
            return HasPreparedMarker(spec)
                && DependenciesReady()
                && spec.Files.All(file => File.Exists(ModelFilePath(spec, file.RelativePath)));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public VoiceModelStatus GetModelStatus(string modelId)
    {
        var spec = VoiceSpeechModels.Find(modelId);
        var prepared = IsModelPrepared(spec.Id);
        var dependencies = false;
        long remaining = 0;
        try
        {
            dependencies = DependenciesReady();
            if (!prepared)
            {
                foreach (var file in spec.Files)
                {
                    var info = new FileInfo(ModelFilePath(spec, file.RelativePath));
                    if (!info.Exists || info.Length != file.Bytes) remaining += file.Bytes;
                }
            }
        }
        catch (IOException) { remaining = spec.TotalBytes; }
        catch (UnauthorizedAccessException) { remaining = spec.TotalBytes; }
        return new(spec.Id, prepared, dependencies, remaining, spec.TotalBytes);
    }

    public IReadOnlyList<VoiceInputDevice> GetInputDevices() => OperatingSystem.IsWindows() ? VoiceAudioWindows.Devices()
        : OperatingSystem.IsMacOS() ? VoiceAudioMac.Devices() : VoiceAudioLinux.Devices();
    public IVoiceCapture CreateCapture() => OperatingSystem.IsWindows() ? new VoiceAudioWindows()
        : OperatingSystem.IsMacOS() ? new VoiceAudioMac() : new VoiceAudioLinux();
    public IVoiceTranscriber CreateTranscriber(string wslDistro) => CreateTranscriber(wslDistro, SelectedModelId);
    public IVoiceTranscriber CreateTranscriber(string wslDistro, string modelId)
    {
        var spec = VoiceSpeechModels.Find(modelId);
        if (!IsModelPrepared(spec.Id)) throw Error("voice.error.prepare");
        return _models.Lease(wslDistro, spec.Id);
    }
    public Task ConfigureWarmupAsync(string wslDistro, bool enabled) => ConfigureWarmupAsync(wslDistro, enabled, SelectedModelId);
    public Task ConfigureWarmupAsync(string wslDistro, bool enabled, string modelId)
    {
        var spec = VoiceSpeechModels.Find(modelId);
        Volatile.Write(ref _selectedModelId, spec.Id);
        return _models.ConfigureAsync(wslDistro, enabled, spec.Id);
    }
    public Task StopWarmupAsync() => _models.StopAsync();
    public Task PrepareAsync(string wslDistro, IProgress<string>? progress, CancellationToken cancellation) =>
        PrepareDetailedAsync(wslDistro, SelectedModelId, progress is null ? null : new VoiceProgressReporter<VoicePreparationProgress>(value =>
            progress.Report(value.StatusText)), cancellation);
    public Task PrepareDetailedAsync(string wslDistro, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation) =>
        PrepareDetailedAsync(wslDistro, SelectedModelId, progress, cancellation);

    public async Task PrepareDetailedAsync(string wslDistro, string modelId, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation)
    {
        var spec = VoiceSpeechModels.Find(modelId);
        progress?.Report(new(VoicePreparationStage.Checking));
        await preparation.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _selectedModelId, spec.Id);
            await _models.SuspendAsync().ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            Directory.CreateDirectory(DirectoryPath);
            var markerPath = Path.Combine(DirectoryPath, spec.PreparedMarkerName);
            File.Delete(markerPath);
            if (spec.Id == VoiceSpeechModels.BaseId) File.Delete(Path.Combine(DirectoryPath, "prepared"));
            Extract();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(25));
            await using var process = new VoiceTranscriberProcess(StartInfo(wslDistro, true, spec.Id));
            try
            {
                await process.StartAsync(timeout.Token).ConfigureAwait(false);
                while (true)
                {
                    var reply = await process.ReadPreparationAsync(timeout.Token).ConfigureAwait(false);
                    if (reply.Type == "prepared") break;
                    if (reply.Type == "node") throw Error("voice.error.node");
                    if (reply.Type != "progress") throw Error("voice.error.prepareFailed");
                    if (reply.Progress is { } update) progress?.Report(update);
                }
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                var tempMarker = markerPath + ".tmp";
                await File.WriteAllTextAsync(tempMarker, spec.PreparedVersion, cancellation).ConfigureAwait(false);
                File.Move(tempMarker, markerPath, true);
                progress?.Report(new(VoicePreparationStage.Ready));
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw Error("voice.error.timeout"); }
            catch (System.ComponentModel.Win32Exception) { throw Error("voice.error.node"); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw Error("voice.error.prepareFailed"); }
        finally { _models.Resume(); preparation.Release(); }
    }

    internal void Extract()
    {
        Directory.CreateDirectory(DirectoryPath);
        var assembly = typeof(LocalVoiceRuntime).Assembly;
        foreach (var resource in new[] { "voice-model.mjs", "voice-prepare.mjs", "voice-confidence.mjs", "voice-segment.mjs", "voice-worker.mjs", "voice-supervisor.mjs", "voice-package.json", "voice-package-lock.json" })
        {
            using var stream = assembly.GetManifestResourceStream(resource) ?? throw new InvalidOperationException(resource);
            using var reader = new StreamReader(stream);
            var content = reader.ReadToEnd();
            var name = resource.StartsWith("voice-package", StringComparison.Ordinal) ? resource[6..] : resource;
            var path = Path.Combine(DirectoryPath, name);
            if (!File.Exists(path) || File.ReadAllText(path) != content) File.WriteAllText(path, content);
        }
    }

    internal ProcessStartInfo StartInfo(string distro, bool prepare, string modelId = VoiceSpeechModels.DefaultId)
    {
        var spec = VoiceSpeechModels.Find(modelId);
        if (_startOverride is not null) return _startOverride(prepare, spec.Id);
        var windows = OperatingSystem.IsWindows();
        return BuildStartInfo(windows, distro, windows ? PathMapping.ToWslPath(DirectoryPath) : DirectoryPath, prepare, spec.Id);
    }

    internal static ProcessStartInfo BuildStartInfo(bool windows, string distro, string directory, bool prepare, string modelId = VoiceSpeechModels.DefaultId) =>
        BuildNodeStartInfo(windows, distro, directory, "voice-supervisor.mjs", prepare ? "prepare" : "run", VoiceSpeechModels.Find(modelId).Id);

    /// <summary>
    /// Runs <paramref name="entry"/> in <paramref name="directory"/> with Node.js 22 or newer: in the chosen WSL distro on Windows,
    /// natively elsewhere. Shared by voice input and the embedded read-aloud voice (#706).
    /// </summary>
    internal static ProcessStartInfo BuildNodeStartInfo(bool windows, string distro, string directory, string entry, string mode, string id)
    {
        if (windows && string.IsNullOrWhiteSpace(distro)) throw Error("voice.error.node");
        var info = new ProcessStartInfo(windows ? "wsl.exe" : "bash")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (windows) foreach (var arg in new[] { "-d", distro, "--exec", "bash" }) info.ArgumentList.Add(arg);
        // Positional parameters preserve spaces and shell metacharacters. NVM is commonly used by the CLI installer. A macOS app
        // started from Finder gets only the system PATH, so Homebrew's node is the last resort (#636).
        var script = $$"""
voice_node_ready() {
  command -v node >/dev/null 2>&1 && node -e 'process.exit(Number(process.versions.node.split(".")[0]) >= 22 ? 0 : 1)' >/dev/null 2>&1
}
if ! voice_node_ready && [ -s "${NVM_DIR:-$HOME/.nvm}/nvm.sh" ]; then . "${NVM_DIR:-$HOME/.nvm}/nvm.sh" >/dev/null 2>&1; fi
if ! voice_node_ready; then PATH="$PATH:{{string.Join(':', MacShellPath.HomebrewDirs)}}"; fi
if ! voice_node_ready; then printf '%s\n' '{"type":"node"}'; exit 1; fi
exec node --max-old-space-size=128 "$1/$2" "$3" "$4"
""";
        foreach (var arg in new[] { "-c", script, "booster-voice", directory, entry, mode, id }) info.ArgumentList.Add(arg);
        return info;
    }

    internal static InvalidOperationException Error(string key) => new(Loc.Get(key));
}
