using BoosterAI;
using Xunit;

public sealed class VoiceRewriteErrorTests
{
    private sealed class Runtime : IVoiceRuntime
    {
        public string ModelName => "Synthetic";
        public bool IsPrepared => true;
        public IReadOnlyList<VoiceInputDevice> GetInputDevices() => [new("mic", "Synthetic microphone")];
        public IVoiceCapture CreateCapture() => new Capture();
        public IVoiceTranscriber CreateTranscriber(string distro) => new Transcriber();
        public Task PrepareAsync(string distro, IProgress<string>? progress, CancellationToken cancellation) => Task.CompletedTask;
    }
    private sealed class Capture : IVoiceCapture
    {
        public double Level => 0;
        public Task StartAsync(string deviceId, CancellationToken cancellation) => Task.CompletedTask;
        public float[] Snapshot() => [0.2f];
        public Task<float[]> StopAsync(CancellationToken cancellation) => Task.FromResult(Snapshot());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class Transcriber : IVoiceTranscriber
    {
        public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellation) => Task.FromResult("Original text");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class Failure(Exception error) : IVoicePromptRefiner
    {
        public Task<VoiceRewriteResult> RewriteAsync(VoiceRewriteRequest request, CancellationToken cancellation) => Task.FromException<VoiceRewriteResult>(error);
    }
    [Theory]
    [InlineData("voice.rewrite.missing")]
    [InlineData("voice.rewrite.quota")]
    [InlineData(null)]
    public async Task KnownRewriteFailureIsActionableAndNeverSendsOrChangesOriginal(string? key)
    {
        var now = DateTimeOffset.UtcNow;
        var sent = 0;
        Exception failure = key is not null ? new VoiceRewriteException(key) : new IOException("private path and account details");
        var options = new VoicePromptOptions("mic", "Ubuntu", true, true, "codex", "Standard", "");
        var recipient = new VoiceRecipient("Sample recipient", () => true, (_, _) => { sent++; return Task.FromResult(true); });
        await using var model = new VoicePromptViewModel(new Runtime(), new Failure(failure), options, [recipient], clock: () => now);
        await model.StartAsync();
        await model.StopAsync();
        Assert.Equal(Loc.Get(key ?? "voice.error.rewrite"), model.Error);
        Assert.DoesNotContain("private path", model.Error);
        Assert.Equal("Original text", model.Text);
        Assert.Equal("Original text", model.Original);
        Assert.True(model.CanEdit);
        Assert.False(model.HasCountdown);
        now = now.AddMinutes(1);
        model.Tick();
        Assert.Equal(0, sent);
    }
}
