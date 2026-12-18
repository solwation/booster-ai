using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace BoosterAI;

/// <summary>
/// Serial previews reuse the model. Cancelling a running transcription asks the worker to stop at its next decoder step and keeps
/// the warm model (#613); only a worker that does not answer within <see cref="CancelGrace"/>, or a cancelled start, is reaped.
/// </summary>
internal sealed class VoiceTranscriber(Func<ProcessStartInfo> startInfo, TimeSpan? cancelGrace = null) : IVoiceTranscriber
{
    /// <summary>Default for how long a cancelled job may take to stop: the encoder pass in progress cannot be interrupted. Per model: <see cref="VoiceSpeechModelInfo.CancelGrace"/>.</summary>
    internal static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);
    private readonly TimeSpan grace = cancelGrace ?? CancelGrace;
    internal TimeSpan Grace => grace;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private VoiceTranscriberProcess? process;
    private bool disposed;
    public async Task WarmAsync(CancellationToken cancellation) => await RunAsync(null, cancellation).ConfigureAwait(false);
    public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellation) => RunAsync(samples, cancellation);
    private async Task<string> RunAsync(float[]? samples, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellation.ThrowIfCancellationRequested();
        if (samples is { Length: > VoiceAudioBuffer.MaxSamples }) throw LocalVoiceRuntime.Error("voice.error.audio");
        if (samples is not null && VoiceAudioBuffer.IsSilent(samples)) return "";
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        var kept = false;
        await gate.WaitAsync(request.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            request.CancelAfter(Timeout);
            if (process is not null && !process.IsRunning) await ResetAsync().ConfigureAwait(false);
            if (process is null)
            {
                process = new VoiceTranscriberProcess(startInfo());
                await process.StartAsync(request.Token).ConfigureAwait(false);
                var ready = await process.ReadAsync(request.Token).ConfigureAwait(false);
                if (ready.Type == "node") throw LocalVoiceRuntime.Error("voice.error.node");
                if (ready.Type != "ready") throw LocalVoiceRuntime.Error("voice.error.transcribe");
            }
            if (samples is null) return "";
            // A cancel should not cut the audio line in half: that desynchronises the pipe and forces a reload.
            // Only a worker that stops reading its input for the grace period is abandoned mid-line.
            using (var write = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                write.CancelAfter(Timeout);
                using var stop = cancellation.Register(() => { try { write.CancelAfter(grace); } catch (ObjectDisposedException) { } });
                await process.WriteAudioAsync(samples, write.Token).ConfigureAwait(false);
            }
            var result = await ReadResultAsync(process, cancellation).ConfigureAwait(false);
            // The worker answered the cancel (or had already finished): the pipe is in sync and the model stays loaded.
            if (cancellation.IsCancellationRequested && result.Type is "cancelled" or "result") { kept = true; cancellation.ThrowIfCancellationRequested(); }
            if (result.Type != "result") throw LocalVoiceRuntime.Error("voice.error.transcribe");
            return result.Text;
        }
        catch (OperationCanceledException) when (kept) { throw; }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            await ResetAsync().ConfigureAwait(false);
            throw LocalVoiceRuntime.Error("voice.error.timeout");
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            await ResetAsync().ConfigureAwait(false);
            throw LocalVoiceRuntime.Error(ex is System.ComponentModel.Win32Exception ? "voice.error.node" : "voice.error.transcribe");
        }
        catch
        {
            await ResetAsync().ConfigureAwait(false);
            throw;
        }
        finally { gate.Release(); }
    }
    /// <summary>
    /// Waits for the job's single reply. Caller cancellation does not abandon the pipe: it sends one cancel line and keeps reading,
    /// so the worker's reply ('cancelled', or a result that was already on its way) is consumed and the model stays loaded.
    /// The read itself is cancelled only by disposal, the overall timeout or the grace period after a cancel.
    /// </summary>
    private async Task<(string Type, string Text)> ReadResultAsync(VoiceTranscriberProcess owned, CancellationToken cancellation)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        read.CancelAfter(Timeout);
        Task cancelSent = Task.CompletedTask;
        var registration = cancellation.Register(() =>
        {
            try { read.CancelAfter(grace); } catch (ObjectDisposedException) { }
            cancelSent = owned.WriteCancelAsync();
        });
        try { return await owned.ReadAsync(read.Token).ConfigureAwait(false); }
        finally
        {
            await registration.DisposeAsync().ConfigureAwait(false);
            await cancelSent.ConfigureAwait(false);
        }
    }
    private async Task ResetAsync()
    {
        if (process is not null) { await process.DisposeAsync().ConfigureAwait(false); process = null; }
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        await gate.WaitAsync().ConfigureAwait(false);
        try { await ResetAsync().ConfigureAwait(false); }
        finally { gate.Release(); lifetime.Dispose(); }
    }
}

/// <summary>Only fixed JSON messages cross the pipe; model logs and audio are never displayed or persisted.</summary>
internal sealed class VoiceTranscriberProcess(ProcessStartInfo startInfo) : IAsyncDisposable
{
    private Process? process;
    private Task? stderr;
    internal bool IsRunning => process is { HasExited: false };
    internal Task StartAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (startInfo.RedirectStandardInput) startInfo.StandardInputEncoding ??= LocalVoiceRuntime.Utf8NoBom;
        if (startInfo.RedirectStandardOutput) startInfo.StandardOutputEncoding ??= Encoding.UTF8;
        if (startInfo.RedirectStandardError) startInfo.StandardErrorEncoding ??= Encoding.UTF8;
        process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw LocalVoiceRuntime.Error("voice.error.node");
        stderr = DrainAsync(process.StandardError);
        return Task.CompletedTask;
    }
    private static async Task DrainAsync(StreamReader reader)
    {
        var buffer = new char[1024];
        try { while (await reader.ReadAsync(buffer).ConfigureAwait(false) != 0) { } }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
    internal static (string Type, string Text) Parse(string line)
    {
        if (line.Length > 131072) throw LocalVoiceRuntime.Error("voice.error.transcribe");
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var type = root.GetProperty("type").GetString() ?? "";
            var text = type == "progress"
                ? root.GetProperty("stage").GetString() ?? ""
                : root.TryGetProperty("text", out var value) ? value.GetString() ?? "" : "";
            if (text.Length > 32000 || type is not ("ready" or "prepared" or "progress" or "result" or "cancelled" or "error" or "node"))
                throw LocalVoiceRuntime.Error("voice.error.transcribe");
            return (type, text);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        { throw LocalVoiceRuntime.Error("voice.error.transcribe"); }
    }
    internal async Task<(string Type, string Text)> ReadAsync(CancellationToken cancellation)
    {
        var line = await process!.StandardOutput.ReadLineAsync(cancellation).ConfigureAwait(false);
        if (line is null) throw LocalVoiceRuntime.Error("voice.error.transcribe");
        return Parse(line);
    }
    internal static (string Type, VoicePreparationProgress? Progress) ParsePreparation(string line)
    {
        var reply = Parse(line);
        if (reply.Type != "progress") return (reply.Type, null);
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            var stage = reply.Text switch
            {
                "checking" => VoicePreparationStage.Checking,
                "dependencies" => VoicePreparationStage.Dependencies,
                "model" => VoicePreparationStage.Model,
                "verifying" => VoicePreparationStage.Verifying,
                _ => throw LocalVoiceRuntime.Error("voice.error.prepareFailed"),
            };
            var file = root.TryGetProperty("file", out var name) ? name.GetString() : null;
            if (file is not null)
            {
                file = file.Replace('\\', '/').Split('/').Last();
                if (file.Length > 160 || file.Any(char.IsControl)) throw new JsonException();
            }
            long? Number(string key) => root.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null
                ? value.GetInt64() : null;
            var loaded = Number("loaded"); var total = Number("total");
            if (loaded is < 0 || total is <= 0 || total < loaded) total = null;
            if (loaded is < 0) loaded = null;
            return (reply.Type, new(stage, file, loaded, total));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException)
        { throw LocalVoiceRuntime.Error("voice.error.prepareFailed"); }
    }
    internal async Task<(string Type, VoicePreparationProgress? Progress)> ReadPreparationAsync(CancellationToken cancellation)
    {
        var line = await process!.StandardOutput.ReadLineAsync(cancellation).ConfigureAwait(false);
        if (line is null) throw LocalVoiceRuntime.Error("voice.error.prepareFailed");
        return ParsePreparation(line);
    }
    internal async Task WriteAudioAsync(float[] samples, CancellationToken cancellation)
    {
        var bytes = new byte[samples.Length * sizeof(float)];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("type", "transcribe");
            json.WriteBase64String("audio", bytes);
            json.WriteEndObject();
        }
        var message = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        await process!.StandardInput.WriteLineAsync(message.AsMemory(), cancellation).ConfigureAwait(false);
        await process.StandardInput.FlushAsync(cancellation).ConfigureAwait(false);
    }
    /// <summary>Asks the worker to stop its running job (#613). Never throws: a broken pipe is noticed by the pending read.</summary>
    internal async Task WriteCancelAsync()
    {
        try
        {
            await process!.StandardInput.WriteLineAsync("{\"type\":\"cancel\"}").ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or NullReferenceException) { }
    }
    internal async Task WaitForExitAsync(CancellationToken cancellation)
    {
        await process!.WaitForExitAsync(cancellation).ConfigureAwait(false);
        if (process.ExitCode != 0) throw LocalVoiceRuntime.Error("voice.error.prepareFailed");
    }
    public async ValueTask DisposeAsync()
    {
        if (process is null) return;
        try
        {
            // EOF lets the supervisor kill and reap its Linux child even when the host uses wsl.exe.
            try { process.StandardInput.Close(); } catch (IOException) { }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            if (stderr is not null) await stderr.ConfigureAwait(false);
        }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); process = null; }
    }
}
