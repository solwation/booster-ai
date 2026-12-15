using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public sealed class VoiceModelHostTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Model : IVoiceTranscriber
    {
        internal int WarmCalls, Transcriptions, Active, Peak;
        internal bool Disposed;
        internal bool FailFirstWarm;
        internal TaskCompletionSource Entered = Signal();
        internal TaskCompletionSource? Hold;
        public async Task WarmAsync(CancellationToken cancellation)
        {
            WarmCalls++;
            if (FailFirstWarm && WarmCalls == 1) throw new InvalidOperationException("synthetic warm failure");
            await Run(cancellation);
        }
        public async Task<string> TranscribeAsync(float[] samples, CancellationToken cancellation)
        { Transcriptions++; await Run(cancellation); return "Synthetic text"; }
        private async Task Run(CancellationToken cancellation)
        {
            Assert.False(Disposed); Peak = Math.Max(Peak, ++Active); Entered.TrySetResult();
            try { if (Hold is { } hold) await hold.Task.WaitAsync(cancellation); }
            finally { Active--; }
        }
        public ValueTask DisposeAsync() { Assert.Equal(0, Active); Disposed = true; return ValueTask.CompletedTask; }
    }
    [Fact]
    public async Task UnpreparedOrDisabledStartupNeverLoadsAnything()
    {
        var starts = 0;
        var host = new VoiceModelHost(() => false, _ => { starts++; throw new Exception("must not create"); });
        try { await host.ConfigureAsync("test", true); Assert.Equal(0, starts); }
        finally { await host.StopAsync(); }
        var disabled = new VoiceModelHost(() => true, _ => { starts++; throw new Exception("must not create"); });
        try { await disabled.ConfigureAsync("test", false); Assert.Equal(0, starts); }
        finally { await disabled.StopAsync(); }
    }
    [Fact]
    public async Task FirstPopupAndReopenedPopupReuseThePrewarmedModelAndSerializeRequests()
    {
        var model = new Model { Hold = Signal() }; var starts = 0;
        var host = new VoiceModelHost(() => true, _ => { starts++; return model; });
        try
        {
            var warming = host.ConfigureAsync("test", true);
            await model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using (var first = host.Lease("test"))
            {
                var warm = first.WarmAsync(default); var preview = first.TranscribeAsync([.1f], default);
                Assert.False(warm.IsCompleted); Assert.False(preview.IsCompleted);
                model.Hold.SetResult(); await Task.WhenAll(warming, warm, preview);
                Assert.Equal("Synthetic text", await first.TranscribeAsync([.2f], default));
            }
            await using (var reopened = host.Lease("test"))
                Assert.Equal("Synthetic text", await reopened.TranscribeAsync([.3f], default));
            Assert.Equal(1, starts); Assert.Equal(1, model.Peak); Assert.False(model.Disposed);
        }
        finally { await host.StopAsync(); }
        Assert.True(model.Disposed);
    }
    [Fact]
    public async Task DisablingKeepsActiveLeaseUntilReleaseThenReturnsToColdLifecycle()
    {
        var models = new List<Model>();
        var host = new VoiceModelHost(() => true, _ => { var m = new Model(); models.Add(m); return m; });
        try
        {
            await host.ConfigureAsync("test", true);
            var first = host.Lease("test");
            await host.ConfigureAsync("test", false); Assert.False(models[0].Disposed);
            await first.TranscribeAsync([.1f], default); await first.DisposeAsync(); Assert.True(models[0].Disposed);
            await using (var second = host.Lease("test")) await second.WarmAsync(default);
            Assert.Equal(2, models.Count); Assert.True(models[1].Disposed);
        }
        finally { await host.StopAsync(); }
    }
    [Fact]
    public async Task DistroSwitchCancelsAndDisposesOldModelBeforeCreatingTheNext()
    {
        var first = new Model { Hold = Signal() }; var second = new Model();
        var host = new VoiceModelHost(() => true, distro =>
        {
            if (distro == "first") return first;
            Assert.True(first.Disposed); return second;
        });
        try
        {
            var warming = host.ConfigureAsync("first", true);
            await first.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var old = host.Lease("first");
            await host.ConfigureAsync("second", true).WaitAsync(TimeSpan.FromSeconds(5)); await warming;
            Assert.True(first.Disposed); Assert.False(second.Disposed);
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.WarmAsync(default));
            Assert.Throws<InvalidOperationException>(() => host.Lease("first"));
            await using var next = host.Lease("second"); await next.WarmAsync(default);
        }
        finally { await host.StopAsync(); }
        Assert.True(second.Disposed);
    }
    [Fact]
    public async Task PreparationDrainsAndSuspendsWarmupAndOnlyReloadsWhenPreparedAgain()
    {
        var ready = true; var models = new List<Model>();
        var host = new VoiceModelHost(() => ready, _ => { var m = new Model(); models.Add(m); return m; });
        try
        {
            await host.ConfigureAsync("test", true);
            await using var stale = host.Lease("test");
            await host.SuspendAsync(); Assert.True(models[0].Disposed);
            Assert.Throws<InvalidOperationException>(() => host.Lease("test"));
            await host.ConfigureAsync("test", true); Assert.Single(models);
            ready = false; host.Resume(); await host.ConfigureAsync("test", true); Assert.Single(models);
            await host.SuspendAsync(); ready = true; host.Resume(); await host.ConfigureAsync("test", true);
            Assert.Equal(2, models.Count);
            await Assert.ThrowsAsync<InvalidOperationException>(() => stale.TranscribeAsync([.1f], default));
            await using var next = host.Lease("test"); await next.WarmAsync(default);
        }
        finally { await host.StopAsync(); }
        Assert.All(models, model => Assert.True(model.Disposed));
    }
    [Fact]
    public async Task FailedOptionalWarmupIsRetriedByTheForegroundLease()
    {
        var model = new Model { FailFirstWarm = true };
        var host = new VoiceModelHost(() => true, _ => model);
        try
        {
            await host.ConfigureAsync("test", true); Assert.Equal(1, model.WarmCalls);
            await using var lease = host.Lease("test"); await lease.WarmAsync(default);
            Assert.Equal(2, model.WarmCalls); Assert.Equal("Synthetic text", await lease.TranscribeAsync([.1f], default));
        }
        finally { await host.StopAsync(); }
    }
    [Fact]
    public async Task ShutdownCancelsBlockedWarmupAndPreventsFurtherLoads()
    {
        var model = new Model { Hold = Signal() };
        var host = new VoiceModelHost(() => true, _ => model);
        try
        {
            var warming = host.ConfigureAsync("test", true);
            await model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); await warming;
            Assert.True(model.Disposed); Assert.Throws<InvalidOperationException>(() => host.Lease("test"));
            await host.ConfigureAsync("test", true); host.Resume(); Assert.Equal(1, model.WarmCalls);
        }
        finally { await host.StopAsync(); }
    }
    [Fact]
    public async Task CancellingPreviewAllowsFinalTranscriptionAndLeaseDisposalCancelsItsCalls()
    {
        var model = new Model(); var host = new VoiceModelHost(() => true, _ => model);
        try
        {
            await host.ConfigureAsync("test", true);
            var lease = host.Lease("test"); model.Entered = Signal(); model.Hold = Signal();
            using var cancel = new CancellationTokenSource(); var preview = lease.TranscribeAsync([.1f], cancel.Token);
            await model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preview);
            model.Hold = null; Assert.Equal("Synthetic text", await lease.TranscribeAsync([.2f], default));
            model.Entered = Signal(); model.Hold = Signal(); var active = lease.TranscribeAsync([.1f], default);
            await model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); await lease.DisposeAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        }
        finally { await host.StopAsync(); }
        Assert.True(model.Disposed);
    }
}
