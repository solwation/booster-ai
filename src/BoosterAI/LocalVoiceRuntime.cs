using System.Diagnostics;
using System.Text;

namespace BoosterAI;

/// <summary>Explicit installation and host-native capture with a local-only, reusable ASR worker.</summary>
internal sealed class LocalVoiceRuntime : IVoiceRuntime
{
    internal const string Revision = "1499d2d2f0c7ed545bd6f2eec85287cf8d8c8b38";
    internal static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private const string PreparedVersion = Revision + ":transformers-4.3.2:1";
    private static readonly SemaphoreSlim preparation = new(1, 1);
    internal string DirectoryPath { get; }
    private readonly Func<bool, ProcessStartInfo>? _startOverride;
    private readonly VoiceModelHost _models;
    public string ModelName => "KB-Whisper base";
    public bool IsPrepared
    {
        get
        {
            try
            {
                return File.ReadAllText(Path.Combine(DirectoryPath, "prepared")) == PreparedVersion
                    && File.Exists(Path.Combine(DirectoryPath, "node_modules", "@huggingface", "transformers", "package.json"))
                    && new[] { "config.json", "tokenizer.json", "tokenizer_config.json", "preprocessor_config.json",
                        "generation_config.json", "onnx/encoder_model_quantized.onnx", "onnx/decoder_model_merged_quantized.onnx" }
                        .All(file => File.Exists(Path.Combine(DirectoryPath, "models", "KBLab", "kb-whisper-base", Revision, file)));
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
    internal LocalVoiceRuntime(string? directory = null, Func<bool, ProcessStartInfo>? start = null)
    {
        DirectoryPath = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BoosterAI", "voice", "v1");
        _startOverride = start;
        _models = new VoiceModelHost(() => IsPrepared, distro =>
        {
            Extract();
            return new VoiceTranscriber(() => StartInfo(distro, false));
        });
    }
    public IReadOnlyList<VoiceInputDevice> GetInputDevices() => OperatingSystem.IsWindows()
        ? VoiceAudioWindows.Devices() : VoiceAudioLinux.Devices();
    public IVoiceCapture CreateCapture() => OperatingSystem.IsWindows() ? new VoiceAudioWindows() : new VoiceAudioLinux();
    public IVoiceTranscriber CreateTranscriber(string wslDistro)
    {
        if (!IsPrepared) throw Error("voice.error.prepare");
        return _models.Lease(wslDistro);
    }
    public Task ConfigureWarmupAsync(string wslDistro, bool enabled) => _models.ConfigureAsync(wslDistro, enabled);
    public Task StopWarmupAsync() => _models.StopAsync();
    public Task PrepareAsync(string wslDistro, IProgress<string>? progress, CancellationToken cancellation) =>
        PrepareDetailedAsync(wslDistro, progress is null ? null : new VoiceProgressReporter<VoicePreparationProgress>(value =>
            progress.Report(value.StatusText)), cancellation);

    public async Task PrepareDetailedAsync(string wslDistro, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation)
    {
        progress?.Report(new(VoicePreparationStage.Checking));
        await preparation.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await _models.SuspendAsync().ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            Directory.CreateDirectory(DirectoryPath);
            File.Delete(Path.Combine(DirectoryPath, "prepared"));
            Extract();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            await using var process = new VoiceTranscriberProcess(StartInfo(wslDistro, true));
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
                var marker = Path.Combine(DirectoryPath, "prepared.tmp");
                await File.WriteAllTextAsync(marker, PreparedVersion, cancellation).ConfigureAwait(false);
                File.Move(marker, Path.Combine(DirectoryPath, "prepared"), true);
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
        foreach (var resource in new[] { "voice-model.mjs", "voice-prepare.mjs", "voice-confidence.mjs", "voice-worker.mjs", "voice-supervisor.mjs", "voice-package.json", "voice-package-lock.json" })
        {
            using var stream = assembly.GetManifestResourceStream(resource) ?? throw new InvalidOperationException(resource);
            using var reader = new StreamReader(stream);
            var content = reader.ReadToEnd();
            var name = resource.StartsWith("voice-package", StringComparison.Ordinal) ? resource[6..] : resource;
            var path = Path.Combine(DirectoryPath, name);
            if (!File.Exists(path) || File.ReadAllText(path) != content) File.WriteAllText(path, content);
        }
    }
    internal ProcessStartInfo StartInfo(string distro, bool prepare)
    {
        if (_startOverride is not null) return _startOverride(prepare);
        var windows = OperatingSystem.IsWindows();
        return BuildStartInfo(windows, distro, windows ? PathMapping.ToWslPath(DirectoryPath) : DirectoryPath, prepare);
    }
    internal static ProcessStartInfo BuildStartInfo(bool windows, string distro, string directory, bool prepare)
    {
        if (windows && string.IsNullOrWhiteSpace(distro)) throw Error("voice.error.node");
        var info = new ProcessStartInfo(windows ? "wsl.exe" : "bash")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (windows) foreach (var arg in new[] { "-d", distro, "--exec", "bash" }) info.ArgumentList.Add(arg);
        // Positional parameters preserve spaces and shell metacharacters. NVM is commonly used by the CLI installer.
        const string script = """
voice_node_ready() {
  command -v node >/dev/null 2>&1 && node -e 'process.exit(Number(process.versions.node.split(".")[0]) >= 22 ? 0 : 1)' >/dev/null 2>&1
}
if ! voice_node_ready && [ -s "${NVM_DIR:-$HOME/.nvm}/nvm.sh" ]; then . "${NVM_DIR:-$HOME/.nvm}/nvm.sh" >/dev/null 2>&1; fi
if ! voice_node_ready; then printf '%s\n' '{"type":"node"}'; exit 1; fi
exec node --max-old-space-size=128 "$1/voice-supervisor.mjs" "$2"
""";
        foreach (var arg in new[] { "-c", script, "booster-voice", directory, prepare ? "prepare" : "run" }) info.ArgumentList.Add(arg);
        return info;
    }
    internal static InvalidOperationException Error(string key) => new(Loc.Get(key));
}
