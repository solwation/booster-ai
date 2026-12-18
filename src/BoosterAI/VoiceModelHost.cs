namespace BoosterAI;

/// <summary>One app-owned model, leased by dialogs. Every load/inference/disposal shares the same gate.</summary>
internal sealed class VoiceModelHost(Func<string, bool> prepared, Func<string, string, IVoiceTranscriber> create)
{
    private readonly object state = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<Epoch> retired = [];
    private Epoch? current;
    private string? distro;
    private string? modelId;
    private bool keepWarm, suspended, stopped;

    internal VoiceModelHost(Func<bool> prepared, Func<string, IVoiceTranscriber> create)
        : this(_ => prepared(), (d, _) => create(d)) { }

    private sealed class Epoch
    {
        internal Epoch(string distro, string modelId) { Distro = distro; ModelId = modelId; Token = Stop.Token; }
        internal readonly string Distro;
        internal readonly string ModelId;
        internal readonly CancellationTokenSource Stop = new();
        internal readonly CancellationToken Token;
        internal IVoiceTranscriber? Model;
        internal Task? Warming;
        internal int Leases;
        internal bool Retired;
    }

    internal IVoiceTranscriber Lease(string requestedDistro, string? requestedModel = null)
    {
        lock (state)
        {
            var targetModel = VoiceSpeechModels.Normalize(requestedModel ?? modelId);
            if (stopped || suspended
                || distro is not null && distro != requestedDistro
                || modelId is not null && modelId != targetModel)
                throw Changed();
            distro = requestedDistro;
            modelId = targetModel;
            current ??= new Epoch(distro, modelId);
            current.Leases++;
            return new Handle(this, current);
        }
    }

    internal Task ConfigureAsync(string requestedDistro, bool enabled, string? requestedModel = null)
    {
        lock (state)
        {
            if (stopped) return DrainAsync();
            var targetModel = VoiceSpeechModels.Normalize(requestedModel ?? modelId);
            if (distro != requestedDistro || modelId != targetModel) RetireCurrent();
            distro = requestedDistro;
            modelId = targetModel;
            keepWarm = enabled;
            if (!enabled && current?.Leases == 0) RetireCurrent();
            if (!suspended && enabled)
            {
                current ??= new Epoch(distro, modelId);
                return ScheduleWarm(current);
            }
            return DrainAsync();
        }
    }

    internal Task SuspendAsync()
    {
        lock (state) { suspended = true; RetireCurrent(); return DrainAsync(); }
    }

    internal void Resume()
    {
        lock (state)
        {
            if (stopped) return;
            suspended = false;
            if (keepWarm && distro is not null && modelId is not null)
            {
                current ??= new Epoch(distro, modelId);
                _ = ScheduleWarm(current);
            }
        }
    }

    internal Task StopAsync()
    {
        lock (state) { stopped = true; RetireCurrent(); return DrainAsync(); }
    }

    private void RetireCurrent()
    {
        if (current is not { } epoch) return;
        current = null; epoch.Retired = true;
        epoch.Stop.Cancel(); retired.Add(epoch);
    }

    private Task ScheduleWarm(Epoch epoch, bool retry = false)
    {
        if (epoch.Warming is null || retry && epoch.Warming.IsCompleted)
            epoch.Warming = Task.Run(async () =>
            {
                try { await UseAsync(epoch, null, CancellationToken.None).ConfigureAwait(false); }
                catch { /* Optional early warmup must not prevent a normal recording from retrying. */ }
            });
        return epoch.Warming;
    }

    private Task DrainAsync() => Task.Run(async () =>
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { await DrainRetiredAsync().ConfigureAwait(false); }
        finally { gate.Release(); }
    });

    private async Task DrainRetiredAsync()
    {
        Epoch[] pending;
        lock (state) { pending = retired.ToArray(); retired.Clear(); }
        foreach (var epoch in pending)
        {
            try { if (epoch.Model is { } model) { epoch.Model = null; await model.DisposeAsync().ConfigureAwait(false); } }
            finally { epoch.Stop.Dispose(); }
        }
    }

    private Task<string> RunAsync(Epoch epoch, float[]? samples, CancellationToken cancellation) =>
        Task.Run(() => UseAsync(epoch, samples, cancellation));

    private async Task<string> UseAsync(Epoch epoch, float[]? samples, CancellationToken cancellation)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation, epoch.Token);
        var entered = false;
        try
        {
            await gate.WaitAsync(request.Token).ConfigureAwait(false); entered = true;
            await DrainRetiredAsync().ConfigureAwait(false);
            lock (state)
                if (stopped || suspended || epoch.Retired || current != epoch) throw Changed();
            request.Token.ThrowIfCancellationRequested();
            if (!prepared(epoch.ModelId)) throw LocalVoiceRuntime.Error("voice.error.prepare");
            epoch.Model ??= create(epoch.Distro, epoch.ModelId);
            if (samples is null) { await epoch.Model.WarmAsync(request.Token).ConfigureAwait(false); return ""; }
            return await epoch.Model.TranscribeAsync(samples, request.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (epoch.Token.IsCancellationRequested && !cancellation.IsCancellationRequested)
        { throw Changed(); }
        finally { if (entered) gate.Release(); }
    }

    private Task ReleaseAsync(Epoch epoch)
    {
        lock (state)
        {
            epoch.Leases--;
            if (current != epoch || epoch.Retired) return DrainAsync();
            if (epoch.Leases == 0)
            {
                if (!keepWarm || suspended || stopped) { RetireCurrent(); return DrainAsync(); }
                _ = ScheduleWarm(epoch, retry: true);
            }
            return Task.CompletedTask;
        }
    }

    private static InvalidOperationException Changed() => LocalVoiceRuntime.Error("voice.error.runtimeChanged");

    private sealed class Handle(VoiceModelHost owner, Epoch epoch) : IVoiceTranscriber
    {
        private readonly CancellationTokenSource lifetime = new();
        private int disposed;
        public async Task WarmAsync(CancellationToken cancellation) => await RunAsync(null, cancellation).ConfigureAwait(false);
        public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellation) => RunAsync(samples, cancellation);
        private async Task<string> RunAsync(float[]? samples, CancellationToken cancellation)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
            return await owner.RunAsync(epoch, samples, request.Token).ConfigureAwait(false);
        }
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lifetime.Cancel();
            await owner.ReleaseAsync(epoch).ConfigureAwait(false);
            lifetime.Dispose();
        }
    }
}
