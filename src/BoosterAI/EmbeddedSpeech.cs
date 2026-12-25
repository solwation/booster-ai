using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace BoosterAI;

/// <summary>
/// Download state of one embedded voice: prepared, or how much is still missing. Incomplete (#774): the voice was prepared (its
/// marker is current) but a file has since gone missing or turned out damaged, so it needs downloading again.
/// </summary>
internal sealed record EmbeddedSpeechStatus(string Language, bool IsPrepared, bool EngineReady, long RemainingBytes, long TotalBytes,
    bool IsIncomplete = false);

/// <summary>The embedded read-aloud voice (#706); tests replace it so nothing is downloaded or played.</summary>
internal interface IEmbeddedSpeech
{
    bool IsPrepared(string language);
    EmbeddedSpeechStatus GetStatus(string language);
    Task PrepareAsync(string wslDistro, string language, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation);
    Task<SpeechResult> SpeakAsync(string wslDistro, string text, string language, int volume, CancellationToken cancellation);
    /// <summary>Ends the synthesis worker; the next message starts a new one.</summary>
    Task StopAsync();
    /// <summary>Removes one downloaded voice's own files (#719) and returns the bytes freed; refuses while a preparation runs.</summary>
    Task<long> RemoveAsync(string voiceId, CancellationToken cancellation) => Task.FromException<long>(new NotSupportedException());
}

internal static class EmbeddedSpeechServices
{
    internal static IEmbeddedSpeech Speech { get; set; } = new EmbeddedSpeech();
}

/// <summary>
/// Pinned Piper voices run by sherpa-onnx in a local Node.js process (in WSL on Windows, like voice input), downloaded only after
/// an explicit approval. The text goes to the worker on stdin only; it is never put on a command line, logged or written to disk,
/// and the audio comes back on stdout and is played from memory. A worker stays loaded for <see cref="IdleTimeout"/> so that
/// several messages in a row do not each load the voice.
/// </summary>
internal sealed partial class EmbeddedSpeech : IEmbeddedSpeech
{
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SynthesisTimeout = TimeSpan.FromMinutes(2);
    /// <summary>Longest text sent at once; the worker refuses longer input.</summary>
    internal const int MaxText = 20000;
    /// <summary>About 10 minutes of 22 kHz audio as base64: anything longer is a broken worker.</summary>
    private const int MaxReplyChars = 40_000_000;
    private static readonly string[] Resources = ["speech-host.mjs", "speech-prepare.mjs", "speech-package.json", "speech-package-lock.json"];

    internal string DirectoryPath { get; }
    private readonly Func<bool, string, ProcessStartInfo>? _startOverride;
    private readonly Func<byte[], int, CancellationToken, Task<bool>> _play;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _preparation = new(1, 1);
    private Worker? _worker;
    private Timer? _idle;
    /// <summary>Voices whose worker found a file missing or damaged at start (#774); a successful preparation clears the entry.</summary>
    private readonly ConcurrentDictionary<string, bool> _incomplete = new();

    internal EmbeddedSpeech(string? directory = null, Func<bool, string, ProcessStartInfo>? start = null,
        Func<byte[], int, CancellationToken, Task<bool>>? play = null)
    {
        DirectoryPath = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BoosterAI", "speech", "v1");
        _startOverride = start;
        _play = play ?? EmbeddedSpeechPlayer.PlayAsync;
    }

    private bool EngineReady() => File.Exists(Path.Combine(DirectoryPath, "node_modules", "sherpa-onnx-node", "package.json"));

    internal string ModelFilePath(EmbeddedSpeechVoice voice, string relativePath) =>
        Path.Combine(new[] { DirectoryPath, "models" }.Concat(voice.Repo.Split('/')).Append(voice.Revision).Concat(relativePath.Split('/')).ToArray());

    public bool IsPrepared(string language)
    {
        if (EmbeddedSpeechVoices.Find(language) is not { } voice) return false;
        try
        {
            return MarkerIsCurrent(voice) && EngineReady() && !_incomplete.ContainsKey(voice.Id)
                && voice.Files.All(file => File.Exists(ModelFilePath(voice, file.RelativePath)));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>The voice's prepared marker names the current revision and runtime: it was prepared by this version.</summary>
    private bool MarkerIsCurrent(EmbeddedSpeechVoice voice)
    {
        var marker = Path.Combine(DirectoryPath, voice.PreparedMarkerName);
        return File.Exists(marker) && File.ReadAllText(marker) == voice.PreparedVersion;
    }

    public EmbeddedSpeechStatus GetStatus(string language)
    {
        var voice = EmbeddedSpeechVoices.Find(language) ?? EmbeddedSpeechVoices.Swedish;
        var prepared = IsPrepared(voice.Id);
        bool engine = false, incomplete = false;
        long remaining = 0;
        try
        {
            engine = EngineReady();
            if (!prepared)
            {
                foreach (var file in voice.Files)
                {
                    var info = new FileInfo(ModelFilePath(voice, file.RelativePath));
                    if (!info.Exists || info.Length != file.Bytes) remaining += file.Bytes;
                }
                // Prepared once, and a file has gone or was found damaged since (#774): not the same as never downloaded.
                incomplete = MarkerIsCurrent(voice) && (remaining > 0 || _incomplete.ContainsKey(voice.Id));
            }
        }
        catch (IOException) { remaining = voice.TotalBytes; }
        catch (UnauthorizedAccessException) { remaining = voice.TotalBytes; }
        return new(voice.Id, prepared, engine, remaining, voice.TotalBytes, incomplete);
    }

    internal void Extract()
    {
        Directory.CreateDirectory(DirectoryPath);
        var assembly = typeof(EmbeddedSpeech).Assembly;
        foreach (var resource in Resources)
        {
            using var stream = assembly.GetManifestResourceStream(resource) ?? throw new InvalidOperationException(resource);
            using var reader = new StreamReader(stream);
            var content = reader.ReadToEnd();
            var name = resource.StartsWith("speech-package", StringComparison.Ordinal) ? resource["speech-".Length..] : resource;
            var path = Path.Combine(DirectoryPath, name);
            if (!File.Exists(path) || File.ReadAllText(path) != content) File.WriteAllText(path, content);
        }
    }

    internal ProcessStartInfo StartInfo(string distro, bool prepare, string language)
    {
        if (_startOverride is not null) return _startOverride(prepare, language);
        var windows = OperatingSystem.IsWindows();
        return BuildStartInfo(windows, distro, windows ? PathMapping.ToWslPath(DirectoryPath) : DirectoryPath, prepare, language);
    }

    internal static ProcessStartInfo BuildStartInfo(bool windows, string distro, string directory, bool prepare, string language) =>
        LocalVoiceRuntime.BuildNodeStartInfo(windows, distro, directory, "speech-host.mjs", prepare ? "prepare" : "run",
            (EmbeddedSpeechVoices.Find(language) ?? throw new ArgumentException(language, nameof(language))).Id);

    public async Task PrepareAsync(string wslDistro, string language, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation)
    {
        var voice = EmbeddedSpeechVoices.Find(language) ?? throw new ArgumentException(language, nameof(language));
        progress?.Report(new(VoicePreparationStage.Checking));
        await _preparation.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await StopAsync().ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            var marker = Path.Combine(DirectoryPath, voice.PreparedMarkerName);
            Extract();
            File.Delete(marker);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(25));
            await using var process = new VoiceTranscriberProcess(StartInfo(wslDistro, true, voice.Id));
            try
            {
                await process.StartAsync(timeout.Token).ConfigureAwait(false);
                while (true)
                {
                    var reply = await process.ReadPreparationAsync(timeout.Token).ConfigureAwait(false);
                    if (reply.Type == "prepared") break;
                    if (reply.Type == "node") throw Error("assistant.speech.embedded.node");
                    if (reply.Type != "progress") throw Error("assistant.speech.embedded.failed");
                    if (reply.Progress is { } update) progress?.Report(update);
                }
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                await File.WriteAllTextAsync(marker + ".tmp", voice.PreparedVersion, cancellation).ConfigureAwait(false);
                File.Move(marker + ".tmp", marker, true);
                _incomplete.TryRemove(voice.Id, out _);
                progress?.Report(new(VoicePreparationStage.Ready));
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw Error("assistant.speech.embedded.failed"); }
            catch (System.ComponentModel.Win32Exception) { throw Error("assistant.speech.embedded.node"); }
        }
        // Messages of the shared preparation reader speak of the dictation model; this is the read-aloud voice.
        catch (Exception ex) when (ex is not (OperationCanceledException or EmbeddedSpeechException)) { throw Error("assistant.speech.embedded.failed"); }
        finally { _preparation.Release(); }
    }

    public async Task<SpeechResult> SpeakAsync(string wslDistro, string text, string language, int volume, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (EmbeddedSpeechVoices.Find(language) is null) return SpeechResult.MissingVoice;
        if (!IsPrepared(language)) return SpeechResult.NotPrepared;
        text = text.Trim();
        if (text.Length == 0) return SpeechResult.Failed;
        if (text.Length > MaxText) text = text[..MaxText];
        (byte[] Pcm, int Rate) audio;
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            _idle?.Dispose();
            _idle = null;
            try { audio = await SynthesizeAsync(wslDistro, text, language, cancellation).ConfigureAwait(false); }
            catch (IncompleteVoiceException)
            {
                // The worker found a file missing or damaged (#774): the voice needs downloading again, which Settings now shows.
                await StopWorkerAsync().ConfigureAwait(false);
                _incomplete[language] = true;
                return SpeechResult.NotPrepared;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // A cancelled synthesis may still be running: end the worker instead of reading a stale reply later.
                await StopWorkerAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await StopWorkerAsync().ConfigureAwait(false);
                return SpeechResult.Failed;
            }
            catch (OperationCanceledException)
            {
                await StopWorkerAsync().ConfigureAwait(false);
                return SpeechResult.Failed;
            }
            _idle = new Timer(_ => _ = StopAsync(), null, IdleTimeout, Timeout.InfiniteTimeSpan);
        }
        finally { _gate.Release(); }
        AssistantSpeech.ApplyVolume(audio.Pcm, volume);
        var played = await _play(audio.Pcm, audio.Rate, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        return played ? SpeechResult.Spoken : SpeechResult.Failed;
    }

    private async Task<(byte[] Pcm, int Rate)> SynthesizeAsync(string distro, string text, string language, CancellationToken cancellation)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        request.CancelAfter(SynthesisTimeout);
        if (_worker is { } old && (old.Language != language || old.Distro != distro || !old.IsRunning))
            await StopWorkerAsync().ConfigureAwait(false);
        if (_worker is null)
        {
            var worker = new Worker(StartInfo(distro, false, language), language, distro);
            _worker = worker;
            await worker.StartAsync().ConfigureAwait(false);
            var ready = Parse(await worker.ReadLineAsync(request.Token).ConfigureAwait(false));
            if (ready.Type == "incomplete") throw new IncompleteVoiceException();
            if (ready.Type != "ready") throw new InvalidOperationException(ready.Type);
        }
        await _worker.WriteSpeakAsync(text, request.Token).ConfigureAwait(false);
        var reply = Parse(await _worker.ReadLineAsync(request.Token).ConfigureAwait(false));
        if (reply.Type != "audio" || reply.Pcm is null) throw new InvalidOperationException(reply.Type);
        return (reply.Pcm, reply.Rate);
    }

    /// <summary>One worker reply: ready, audio (16-bit mono PCM and its sample rate), error, node or incomplete (#774).</summary>
    internal static (string Type, byte[]? Pcm, int Rate) Parse(string? line)
    {
        if (line is null || line.Length > MaxReplyChars) throw new InvalidOperationException("reply");
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var type = root.GetProperty("type").GetString() ?? "";
            if (type != "audio") return type is "ready" or "error" or "node" or "cancelled" or "incomplete" ? (type, null, 0) : throw new InvalidOperationException(type);
            var rate = root.GetProperty("rate").GetInt32();
            var pcm = root.GetProperty("pcm").GetBytesFromBase64();
            if (rate is < 8000 or > 96000 || pcm.Length == 0 || pcm.Length % 2 != 0) throw new InvalidOperationException("audio");
            return (type, pcm, rate);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException)
        { throw new InvalidOperationException("reply", ex); }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _idle?.Dispose();
            _idle = null;
            await StopWorkerAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task StopWorkerAsync()
    {
        var worker = _worker;
        _worker = null;
        if (worker is not null) await worker.DisposeAsync().ConfigureAwait(false);
    }

    internal bool HasWorker => _worker is not null;

    private static EmbeddedSpeechException Error(string key) => new(Loc.Get(key));

    /// <summary>The synthesis process. Closing its stdin ends it (and the WSL side); a worker that ignores that is killed.</summary>
    private sealed class Worker(ProcessStartInfo start, string language, string distro) : IAsyncDisposable
    {
        private Process? _process;
        private Task? _stderr;
        internal string Language { get; } = language;
        internal string Distro { get; } = distro;
        internal bool IsRunning => _process is { HasExited: false };

        internal Task StartAsync()
        {
            start.StandardInputEncoding ??= LocalVoiceRuntime.Utf8NoBom;
            start.StandardOutputEncoding ??= Encoding.UTF8;
            start.StandardErrorEncoding ??= Encoding.UTF8;
            _process = new Process { StartInfo = start };
            if (!_process.Start()) throw new InvalidOperationException("start");
            // Never read: the worker writes nothing about the text, and anything it does write is discarded.
            _stderr = _process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            return Task.CompletedTask;
        }

        internal Task<string?> ReadLineAsync(CancellationToken cancellation) =>
            _process!.StandardOutput.ReadLineAsync(cancellation).AsTask();

        internal async Task WriteSpeakAsync(string text, CancellationToken cancellation)
        {
            using var buffer = new MemoryStream();
            using (var json = new Utf8JsonWriter(buffer))
            {
                json.WriteStartObject();
                json.WriteString("type", "speak");
                json.WriteString("text", text);
                json.WriteEndObject();
            }
            var line = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            await _process!.StandardInput.WriteLineAsync(line.AsMemory(), cancellation).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(cancellation).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (_process is not { } process) return;
            _process = null;
            try
            {
                try { process.StandardInput.Close(); } catch (IOException) { }
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    await process.WaitForExitAsync().ConfigureAwait(false);
                }
                if (_stderr is not null) { try { await _stderr.ConfigureAwait(false); } catch (IOException) { } catch (ObjectDisposedException) { } }
            }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); }
        }
    }
}

/// <summary>The synthesis worker found one of the voice's files missing or damaged and deleted nothing (#774).</summary>
internal sealed class IncompleteVoiceException() : InvalidOperationException("incomplete");

/// <summary>A read-aloud preparation error whose message is already shown as it is.</summary>
internal sealed class EmbeddedSpeechException(string message) : InvalidOperationException(message);
