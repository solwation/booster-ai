using BoosterAI;
using Xunit;

public sealed class VoicePromptTests : IDisposable
{
    // #702: the context is built on the thread pool and awaited at most ContextWait; under load the 2 s production default
    // let success-path tests give up before the build ran. Raise it for every test here (only this class uses the setting,
    // and tests within a class run sequentially); the slow-context test lowers it itself.
    private readonly TimeSpan _contextWait = VoicePromptViewModel.ContextWait;
    public VoicePromptTests() => VoicePromptViewModel.ContextWait = TimeSpan.FromSeconds(30);
    public void Dispose() => VoicePromptViewModel.ContextWait = _contextWait;

    private sealed class Capture : IVoiceCapture
    {
        internal int Started, Stopped, Disposed;
        internal TaskCompletionSource? StartGate, StartEntered;
        public double Level => .4;
        public async Task StartAsync(string deviceId, CancellationToken cancellation) { Started++; StartEntered?.TrySetResult(); if (StartGate is not null) await StartGate.Task.WaitAsync(cancellation); }
        public float[] Snapshot() => [0.2f, 0.4f];
        public Task<float[]> StopAsync(CancellationToken cancellation) { Stopped++; return Task.FromResult(Snapshot()); }
        public ValueTask DisposeAsync() { Disposed++; return ValueTask.CompletedTask; }
    }
    private sealed class Transcriber : IVoiceTranscriber
    {
        internal int Calls, Active, Peak, Disposed, Warms;
        internal TaskCompletionSource? WarmGate;
        public async Task WarmAsync(CancellationToken cancellation) { Warms++; if (WarmGate is not null) await WarmGate.Task.WaitAsync(cancellation); }
        internal Func<int, CancellationToken, Task<string>> Response = (n, _) => Task.FromResult(n == 1 ? "original" : "final");
        public async Task<string> TranscribeAsync(float[] samples, CancellationToken cancellation)
        {
            var call = ++Calls; Peak = Math.Max(Peak, ++Active);
            try { return await Response(call, cancellation); } finally { Active--; }
        }
        public ValueTask DisposeAsync() { Disposed++; return ValueTask.CompletedTask; }
    }
    private sealed class Runtime : IVoiceRuntime
    {
        internal Capture Capture = new(); internal Transcriber Transcriber = new();
        internal int Creates, TranscriberCreates;
        public string ModelName => "sample";
        public bool IsPrepared { get; set; } = true;
        public IReadOnlyList<VoiceInputDevice> GetInputDevices() => [new("mic", "Sample microphone")];
        public IVoiceCapture CreateCapture() { Creates++; return Capture; }
        public IVoiceTranscriber CreateTranscriber(string distro) { TranscriberCreates++; return Transcriber; }
        public Task PrepareAsync(string distro, IProgress<string>? progress, CancellationToken cancellation) => Task.CompletedTask;
    }
    private sealed class Refiner : IVoicePromptRefiner
    {
        internal TaskCompletionSource<string> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal VoiceRewriteRequest? Request;
        internal readonly List<VoiceRewriteRequest> Requests = [];
        /// <summary>Answers at once when set (#568), e.g. with a question; otherwise the prompt from <see cref="Result"/>.</summary>
        internal Func<VoiceRewriteRequest, VoiceRewriteResult>? Reply;
        public async Task<VoiceRewriteResult> RewriteAsync(VoiceRewriteRequest request, CancellationToken cancellation)
        {
            Request = request; Requests.Add(request);
            return Reply is { } reply ? reply(request) : VoiceRewriteResult.Prompt(await Result.Task);
        }
    }
    private static VoicePromptOptions Options(bool auto = false, bool rewrite = false, string device = "mic") => new(device, "Ubuntu", rewrite, auto, "codex", "gpt-test", "~/.codex-work");
    private static VoiceRecipient Recipient(Func<bool>? valid = null, Func<string, CancellationToken, Task<bool>>? send = null) => new("Atlas › Review · codex", valid ?? (() => true), send ?? ((_, _) => Task.FromResult(true)));

    [Theory]
    [InlineData("gone")][InlineData("")]
    public async Task MissingOrUnselectedDeviceNeverOpensAnotherMicrophone(string device)
    {
        var runtime = new Runtime(); await using var model = new VoicePromptViewModel(runtime, null, Options(device: device), [Recipient()]);
        await model.StartAsync(); Assert.Equal(0, runtime.Creates); Assert.True(model.HasError); Assert.False(model.IsBusy);
    }
    [Fact]
    public async Task UnpreparedRuntimeIsActionableAndNeverCaptures()
    {
        var runtime = new Runtime { IsPrepared = false }; await using var model = new VoicePromptViewModel(runtime, null, Options(), [Recipient()]);
        await model.StartAsync(); Assert.Equal(0, runtime.Creates); Assert.Equal(Loc.Format("voice.error.prepareNamed", VoiceSpeechModels.Small.DisplayName), model.Error);
    }
    [Fact]
    public async Task PreviewsAreSerialAndFinalWaitsForTheCancelledPreview()
    {
        var runtime = new Runtime(); var now = DateTimeOffset.UtcNow;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Transcriber.Response = async (n, token) => { if (n == 1) { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); } return "settled final"; };
        await using var model = new VoicePromptViewModel(runtime, null, Options(), [Recipient()], clock: () => now);
        await model.StartAsync(); now = now.AddSeconds(3); model.Tick(); await entered.Task; model.Tick(); model.Tick();
        await model.StopAsync(); Assert.Equal(2, runtime.Transcriber.Calls); Assert.Equal(1, runtime.Transcriber.Peak);
        Assert.Equal("settled final", model.Text); Assert.Equal(model.Text, model.Original); Assert.True(model.CanEdit);
        Assert.Equal(1, runtime.Capture.Stopped); Assert.Equal(1, runtime.Capture.Disposed); Assert.Equal(0, runtime.Transcriber.Disposed);
        await model.DisposeAsync(); Assert.Equal(1, runtime.Transcriber.Disposed);
    }
    [Fact]
    public async Task ModelWarmsWhileCaptureRunsAndStoppedWarmPreviewDoesNotDecodeOldAudio()
    {
        var runtime = new Runtime(); var now = DateTimeOffset.UtcNow;
        runtime.Transcriber.WarmGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var model = new VoicePromptViewModel(runtime, null, Options(), [Recipient()], clock: () => now);
        await model.StartAsync();
        Assert.Equal(1, runtime.Transcriber.Warms); Assert.Equal(1, runtime.Capture.Started); Assert.True(model.IsListening);
        now = now.Add(VoiceSpeechModels.Default.PreviewInterval); model.Tick(); Assert.Equal(0, runtime.Transcriber.Calls);
        var stop = model.StopAsync(); Assert.Equal(1, runtime.Capture.Stopped);
        runtime.Transcriber.WarmGate.SetResult(); await stop;
        Assert.Equal(1, runtime.Transcriber.Calls); Assert.Equal("original", model.Text); Assert.True(model.CanEdit);
    }
    [Fact]
    public async Task ReleaseCancelsTheRunningPreviewAtOnceAndKeepsTheWarmModel()
    {
        // #613: the preview's text is replaced by the final pass, so release stops it instead of waiting for it.
        var runtime = new Runtime(); var now = DateTimeOffset.UtcNow;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken previewToken = default;
        runtime.Transcriber.Response = async (n, token) =>
        {
            if (n != 1) return "full recording";
            previewToken = token; entered.SetResult();
            await Task.Delay(Timeout.Infinite, token); return "old preview";
        };
        await using var model = new VoicePromptViewModel(runtime, null, Options(), [Recipient()], clock: () => now);
        await model.StartAsync(); now = now.Add(VoiceSpeechModels.Default.PreviewInterval); model.Tick(); await entered.Task;
        // The stuck preview would never finish by itself: the final text arrives only because release cancelled it.
        await model.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(previewToken.IsCancellationRequested); Assert.Equal(2, runtime.Transcriber.Calls);
        Assert.Equal(1, runtime.Transcriber.Peak); Assert.Equal("full recording", model.Text);
        Assert.Equal(0, runtime.Transcriber.Disposed);
    }
    [Fact]
    public async Task ClosingDuringWarmupCancelsAndDisposesTheWorker()
    {
        var runtime = new Runtime(); runtime.Transcriber.WarmGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new VoicePromptViewModel(runtime, null, Options(), [Recipient()]);
        await model.StartAsync(); await model.DisposeAsync();
        Assert.Equal(1, runtime.Transcriber.Disposed); Assert.Equal(1, runtime.Capture.Disposed);
        Assert.Equal(0, runtime.Transcriber.Calls); Assert.Equal(VoicePromptState.Cancelled, model.State);
    }
    [Fact]
    public async Task ReleaseWhileStartingStopsAfterCaptureStarts()
    {
        var runtime = new Runtime(); runtime.Capture.StartGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var model = new VoicePromptViewModel(runtime, null, Options(), [Recipient()]);
        var starting = model.StartAsync(); var stopping = model.StopAsync(); runtime.Capture.StartGate.SetResult();
        await Task.WhenAll(starting, stopping); Assert.Equal(1, runtime.Capture.Stopped); Assert.True(model.CanSend);
    }
    [Fact]
    public async Task CountdownBeginsOnlyAfterAutomaticRewriteAndSendsExactlyOnce()
    {
        var runtime = new Runtime(); var refiner = new Refiner(); var now = DateTimeOffset.UtcNow; var sent = 0;
        await using var model = new VoicePromptViewModel(runtime, refiner, Options(auto: true, rewrite: true), [Recipient(send: (_, _) => { sent++; return Task.FromResult(true); })], clock: () => now);
        await model.StartAsync(); Assert.False(model.HasCountdown); var stopping = model.StopAsync();
        Assert.Equal(VoicePromptState.Rewriting, model.State); now = now.AddSeconds(30); model.Tick(); Assert.Equal(0, sent); Assert.False(model.HasCountdown);
        refiner.Result.SetResult("corrected"); await stopping; Assert.Equal(5, model.Countdown); Assert.Equal("~/.codex-work", refiner.Request!.AccountDirectory);
        now = now.AddSeconds(4); model.Tick(); Assert.Equal(1, model.Countdown); Assert.Equal(0, sent);
        now = now.AddSeconds(1); model.Tick(); await model.SendAsync(); model.Tick(); Assert.Equal(1, sent); Assert.Equal(VoicePromptState.Sent, model.State);
    }
    [Theory]
    [InlineData("edit")][InlineData("key")][InlineData("recipient")]
    public async Task InteractionCancelsCountdownForTheEntireMessage(string interaction)
    {
        var now = DateTimeOffset.UtcNow; var sent = 0; var runtime = new Runtime();
        await using var model = new VoicePromptViewModel(runtime, null, Options(auto: true), [Recipient(send: (_, _) => { sent++; return Task.FromResult(true); })], clock: () => now);
        await model.StartAsync(); await model.StopAsync(); Assert.True(model.HasCountdown);
        if (interaction == "edit") model.Text = "edited"; else if (interaction == "recipient") model.Recipient = Recipient(); else model.UserInteracted();
        now = now.AddMinutes(1); model.Tick(); Assert.False(model.HasCountdown); Assert.Equal(0, sent); Assert.True(model.CanSend);
        model.Text = "more edits"; model.Tick(); Assert.False(model.HasCountdown);
    }
    [Fact]
    public async Task ReadyTicksOnlyNotifyWhenRecipientValidityChanges()
    {
        var now = DateTimeOffset.UtcNow;
        var valid = true;
        await using var model = new VoicePromptViewModel(null, null, Options(), [Recipient(() => valid)], clock: () => now);
        Assert.Equal(VoicePromptState.Ready, model.State);
        Assert.False(model.HasRecipientWarning);
        var changes = new List<string?>();
        model.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        for (var i = 0; i < 10; i++)
        {
            now = now.AddMilliseconds(100);
            model.Tick();
            Assert.False(model.HasRecipientWarning);
            Assert.Empty(changes);
        }
        Assert.Equal(3, model.ValidityReads); // Initial binding plus two 500 ms refreshes.
        valid = false;
        now = now.AddMilliseconds(500);
        model.Tick();
        Assert.True(model.HasRecipientWarning);
        Assert.Equal(4, model.ValidityReads);
        Assert.Equal(["RecipientWarning", "HasRecipientWarning", "CanSend", "KeyHints"], changes);
    }

    [Fact]
    public async Task CountdownTicksUpdateTheFillAndOnlyChangeTheLabelOnWholeSeconds()
    {
        var now = DateTimeOffset.UtcNow;
        await using var model = new VoicePromptViewModel(new Runtime(), null, Options(auto: true), [Recipient()], clock: () => now);
        await model.StartAsync(); await model.StopAsync();
        var changes = new List<string?>();
        model.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        now = now.AddMilliseconds(100);
        model.Tick();
        Assert.Equal(["CountdownProgress"], changes);
        changes.Clear();
        now = now.AddMilliseconds(900);
        model.Tick();
        Assert.Equal(["SendText", "SendAccessibleText", "CountdownProgress"], changes);
        changes.Clear();
        now = now.AddMilliseconds(700);
        model.Tick();
        Assert.Equal(["ShowsDoneMark", "ShowsMicrophone", "CountdownProgress"], changes);
    }

    [Fact]
    public async Task SendChecksTheRecipientEvenBetweenValidityRefreshes()
    {
        var valid = true;
        var sent = 0;
        var now = DateTimeOffset.UtcNow;
        await using var model = new VoicePromptViewModel(new Runtime(), null, Options(),
            [Recipient(() => valid, (_, _) => { sent++; return Task.FromResult(true); })], clock: () => now);
        await model.StartAsync(); await model.StopAsync();
        Assert.True(model.CanSend);
        valid = false;
        now = now.AddMilliseconds(100);
        model.Tick();
        Assert.False(await model.SendAsync());
        Assert.Equal(0, sent);
    }

    [Fact]
    public async Task InvalidRecipientStopsCountdownAndCannotReceiveOldMessage()
    {
        var valid = true; var sent = 0; var now = DateTimeOffset.UtcNow;
        await using var model = new VoicePromptViewModel(new Runtime(), null, Options(auto: true), [Recipient(() => valid, (_, _) => { sent++; return Task.FromResult(true); })], clock: () => now);
        await model.StartAsync(); await model.StopAsync(); valid = false; now = now.AddSeconds(6); model.Tick();
        Assert.False(await model.SendAsync()); Assert.Equal(0, sent); Assert.False(model.HasCountdown);
        valid = true; model.Tick(); Assert.False(model.HasCountdown);
    }
    [Fact]
    public async Task TheRefinedTextShowsMutedUntilEditedRestoredOrReplaced()
    {
        var refiner = new Refiner(); await using var model = new VoicePromptViewModel(new Runtime(), refiner, Options(auto: false, rewrite: true), [Recipient()]);
        await model.StartAsync(); Assert.False(model.IsRefined);
        var stopping = model.StopAsync(); Assert.False(model.IsRefined); refiner.Result.SetResult("corrected"); await stopping;
        Assert.True(model.IsRefined); Assert.Equal(Loc.Get("voice.refined"), model.Status); Assert.Equal(Loc.Get("voice.refined"), model.TextHelp);
        model.Text = "corrected by hand"; Assert.False(model.IsRefined); Assert.Equal("", model.TextHelp); Assert.NotEqual(Loc.Get("voice.refined"), model.Status);
        model.Text = "corrected"; Assert.False(model.IsRefined);
        refiner.Result = new(TaskCreationOptions.RunContinuationsAsynchronously); var again = model.RewriteAsync(); refiner.Result.SetResult("corrected twice"); await again;
        Assert.True(model.IsRefined); model.Restore(); Assert.False(model.IsRefined); Assert.Equal("original", model.Text);
        var third = model.RewriteAsync(); refiner.Result = new(TaskCreationOptions.RunContinuationsAsynchronously); await third;
        model.Clear(); Assert.False(model.IsRefined); Assert.Equal("", model.Text);
    }
    [Fact]
    public async Task RewriteFailurePreservesEditableOriginalAndDisablesCountdown()
    {
        var refiner = new Refiner(); refiner.Result.SetException(new IOException("synthetic failure"));
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Options(auto: true, rewrite: true), [Recipient()]);
        await model.StartAsync(); await model.StopAsync(); Assert.Equal("original", model.Text); Assert.True(model.HasError); Assert.True(model.CanEdit); Assert.False(model.HasCountdown);
        model.Text = "edited"; model.Restore(); Assert.Equal("original", model.Text);
    }
    [Fact]
    public async Task CancelledRewriteCannotReplaceTextOrSend()
    {
        var refiner = new Refiner(); var model = new VoicePromptViewModel(new Runtime(), refiner, Options(auto: true, rewrite: true), [Recipient()]);
        await model.StartAsync(); var stop = model.StopAsync(); var dispose = model.DisposeAsync().AsTask();
        refiner.Result.SetResult("late stale result"); await Task.WhenAll(stop, dispose);
        Assert.Equal("original", model.Text); Assert.Equal(VoicePromptState.Cancelled, model.State); Assert.False(model.CanSend); Assert.False(model.HasCountdown);
    }
    [Fact]
    public async Task RecordingCapFinalizesAndReleasesResources()
    {
        var now = DateTimeOffset.UtcNow; var runtime = new Runtime();
        await using var model = new VoicePromptViewModel(runtime, null, Options(), [Recipient()], clock: () => now);
        await model.StartAsync(); now = now.AddSeconds(120); model.Tick(); await model.StopAsync();
        Assert.Equal(1, runtime.Capture.Stopped); Assert.Equal(1, runtime.Capture.Disposed); Assert.True(model.CanEdit);
    }
    [Fact]
    public async Task RedoReplacesTextAndResetsCountdownOptIn()
    {
        var runtime = new Runtime(); var recipient = Recipient();
        await using var model = new VoicePromptViewModel(runtime, null, Options(auto: true), [recipient]);
        await model.StartAsync(); await model.StopAsync(); model.Text = "manual";
        // With text in the box the next recording is a correction (#572); Start over empties it for a new prompt.
        model.Clear(); Assert.Equal("", model.Text); Assert.False(model.CanRestore);
        runtime.Capture = new(); runtime.Transcriber.Response = (_, _) => Task.FromResult("replacement");
        await model.StartAsync(); Assert.Equal("", model.Text); Assert.False(model.HasCorrection); Assert.Same(recipient, model.Recipient); await model.StopAsync();
        Assert.Equal("replacement", model.Text); Assert.Equal(5, model.Countdown);
        Assert.Equal(1, runtime.TranscriberCreates); Assert.Equal(0, runtime.Transcriber.Disposed);
    }
    [Fact]
    public async Task FailedTransportIsNotRepeatedByReturnOrTimer()
    {
        var sends = 0;
        await using var model = new VoicePromptViewModel(new Runtime(), null, Options(), [Recipient(send: (_, _) => { sends++; return Task.FromResult(false); })]);
        await model.StartAsync(); await model.StopAsync(); Assert.False(await model.SendAsync()); Assert.False(await model.SendAsync()); model.Tick(); Assert.Equal(1, sends); Assert.True(model.HasError);
    }

    [Fact]
    public async Task ReentrantStartWhileOldCaptureDisposesKeepsOnlyNewestRun()
    {
        var runtime = new Runtime(); var refiner = new Refiner();
        await using var model = new VoicePromptViewModel(runtime, refiner, Options(rewrite: true), [Recipient()]);
        await model.StartAsync(); var oldStop = model.StopAsync();
        var firstRedo = model.StartAsync(); var secondRedo = model.StartAsync();
        runtime.Capture = new(); runtime.Transcriber = new();
        refiner.Result.SetResult("old result"); await Task.WhenAll(oldStop, firstRedo, secondRedo);
        Assert.Equal(2, runtime.Creates); Assert.Equal(VoicePromptState.Listening, model.State); Assert.Equal("", model.Text);
    }
    [Fact]
    public async Task SendCompletionAfterCloseCannotResurrectDialog()
    {
        var sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously); var events = 0;
        var model = new VoicePromptViewModel(new Runtime(), null, Options(), [Recipient(send: (_, _) => sent.Task)]);
        model.Sent += () => events++;
        await model.StartAsync(); await model.StopAsync(); var sending = model.SendAsync();
        Assert.False(model.CanSelectRecipient); var closing = model.DisposeAsync().AsTask(); sent.SetResult(true);
        await Task.WhenAll(sending, closing); Assert.False(await sending); Assert.Equal(VoicePromptState.Cancelled, model.State); Assert.Equal(0, events);
    }
    [Fact]
    public async Task RestoreWhileAQuestionWaitsClearsThePendingCountdownResume()
    {
        var refiner = new Refiner { Reply = r => r.IsCorrection ? VoiceRewriteResult.Ask("Vilken fil?") : VoiceRewriteResult.Prompt("Klar prompt.") };
        var runtime = new Runtime();
        await using var model = new VoicePromptViewModel(runtime, refiner, Asking(auto: true), [Recipient()]);
        await model.StartAsync(); await model.StopAsync(); Assert.Equal("Klar prompt.", model.Text);
        runtime.Capture = new(); runtime.Transcriber.Response = (_, _) => Task.FromResult("menade filen Program.cs");
        await model.StartAsync(); await model.StopAsync();
        Assert.True(model.HasQuestion); Assert.True(model.CanRestore);
        // The flag is private and the notice of an unapplied correction hides its effect, so read it directly.
        var flag = typeof(VoicePromptViewModel).GetField("_resumeCountdown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Assert.True((bool)flag.GetValue(model)!);
        model.Restore(); Assert.Equal("original", model.Text); Assert.False((bool)flag.GetValue(model)!);
    }
    [Theory]
    [InlineData(true)][InlineData(false)]
    public async Task ARewriteThatCannotStartRaisesChangeNotifications(bool account)
    {
        var options = Options(auto: true, rewrite: true) with { AccountAvailable = account };
        await using var model = new VoicePromptViewModel(new Runtime(), account ? null : new Refiner(), options, [Recipient()]);
        await model.StartAsync(); await model.StopAsync();
        var raised = new List<string?>(); model.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        await model.RewriteAsync();
        Assert.True(model.HasError); Assert.Contains(nameof(VoicePromptViewModel.HasError), raised); Assert.Contains(nameof(VoicePromptViewModel.Error), raised);
    }
    [Fact]
    public async Task MissingRewriteAccountNeverFallsBackToDefault()
    {
        var refiner = new Refiner();
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Options(auto: true, rewrite: true) with { AccountAvailable = false }, [Recipient()]);
        await model.StartAsync(); await model.StopAsync(); Assert.Null(refiner.Request); Assert.True(model.CanEdit); Assert.Equal("original", model.Text); Assert.False(model.HasCountdown); Assert.True(model.HasError);
    }

    // #567: the recipient's context is built from the start of the recording, rebuilt for a new recipient, reaches the
    // rewrite request, and a slow or invalid one never holds the rewrite back.
    private static VoiceRecipient ContextRecipient(string name, Func<CancellationToken, Task<string?>> context, Func<bool>? valid = null) =>
        new(name, valid ?? (() => true), (_, _) => Task.FromResult(true), "codex", "", "", context);

    [Fact]
    public async Task ContextIsBuiltWhenRecordingStartsAndReachesTheRewrite()
    {
        var builds = 0; var refiner = new Refiner(); var built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recipient = ContextRecipient("Atlas", _ => { builds++; built.TrySetResult(); return Task.FromResult<string?>("Tab: Atlas\nLast lines on the tab's screen:\nOrionPipeline ready"); });
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Options(rewrite: true) with { SendContext = true }, [recipient]);
        await model.StartAsync(); await built.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(1, builds);
        var stopping = model.StopAsync(); refiner.Result.SetResult("corrected"); await stopping;
        Assert.Equal(1, builds); Assert.Contains("OrionPipeline", refiner.Request!.Context); Assert.Equal("original", refiner.Request.Text);
    }
    [Fact]
    public async Task ChangingRecipientRebuildsTheContextForTheNewTab()
    {
        // #711: builds run on the thread pool, so the test waits for each one's signal and reads the list under its lock.
        // A build cancelled before it starts never runs, so the first must have run before the recipient changes.
        var refiner = new Refiner(); var calls = new List<string>(); var now = DateTimeOffset.UnixEpoch;
        var signals = new Dictionary<string, TaskCompletionSource>
        {
            ["First"] = new(TaskCreationOptions.RunContinuationsAsynchronously), ["Second"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        VoiceRecipient Make(string name) => ContextRecipient(name, _ => { lock (calls) calls.Add(name); signals[name].TrySetResult(); return Task.FromResult<string?>("Tab: " + name); });
        string[] Calls() { lock (calls) return calls.ToArray(); }
        var first = Make("First"); var second = Make("Second");
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Options(rewrite: true) with { SendContext = true }, [first, second], clock: () => now);
        await model.StartAsync(); await signals["First"].Task.WaitAsync(TimeSpan.FromSeconds(30));
        model.Recipient = second; await signals["Second"].Task.WaitAsync(TimeSpan.FromSeconds(30));
        // The recipient check twice a second (#691) and a refreshed list keep the selection and never rebuild its context.
        for (var i = 0; i < 4; i++) { now += TimeSpan.FromSeconds(1); model.Tick(); _ = model.RecipientWarning; }
        model.UpdateRecipients([first, second]); Assert.Same(second, model.Recipient);
        var stopping = model.StopAsync(); refiner.Result.SetResult("corrected"); await stopping;
        for (var i = 0; i < 4; i++) { now += TimeSpan.FromSeconds(1); model.Tick(); _ = model.RecipientWarning; }
        Assert.Equal(new[] { "First", "Second" }, Calls()); Assert.Equal("Tab: Second", refiner.Request!.Context);
    }
    [Fact]
    public async Task NoContextForAnInvalidRecipientOrWhenTheSettingIsOff()
    {
        var builds = 0; Task<string?> Build(CancellationToken _) { builds++; return Task.FromResult<string?>("Tab: secretless"); }
        var refiner = new Refiner();
        await using (var model = new VoicePromptViewModel(new Runtime(), refiner, Options(rewrite: true) with { SendContext = true }, [ContextRecipient("Gone", Build, () => false)]))
        {
            await model.StartAsync(); var stopping = model.StopAsync(); refiner.Result.SetResult("corrected"); await stopping;
            Assert.Equal("", refiner.Request!.Context);
        }
        refiner = new Refiner();
        await using (var model = new VoicePromptViewModel(new Runtime(), refiner, Options(rewrite: true), [ContextRecipient("Atlas", Build)]))
        {
            await model.StartAsync(); var stopping = model.StopAsync(); refiner.Result.SetResult("corrected"); await stopping;
            Assert.Equal("", refiner.Request!.Context);
        }
        Assert.Equal(0, builds);
    }
    [Fact]
    public async Task ASlowOrFailingContextDoesNotHoldTheRewriteBack()
    {
        var wait = VoicePromptViewModel.ContextWait; VoicePromptViewModel.ContextWait = TimeSpan.FromMilliseconds(50);
        try
        {
            var refiner = new Refiner(); var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<string?> Slow(CancellationToken token) { try { await Task.Delay(Timeout.Infinite, token); } catch (OperationCanceledException) { cancelled.TrySetResult(); throw; } return null; }
            await using (var model = new VoicePromptViewModel(new Runtime(), refiner, Options(rewrite: true) with { SendContext = true }, [ContextRecipient("Slow", Slow)]))
            {
                await model.StartAsync(); var stopping = model.StopAsync(); refiner.Result.SetResult("corrected");
                await stopping.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal("", refiner.Request!.Context); Assert.Equal("corrected", model.Text);
            }
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            refiner = new Refiner();
            await using (var model = new VoicePromptViewModel(new Runtime(), refiner, Options(rewrite: true) with { SendContext = true }, [ContextRecipient("Broken", _ => throw new IOException("unreadable"))]))
            {
                await model.StartAsync(); var stopping = model.StopAsync(); refiner.Result.SetResult("corrected"); await stopping;
                Assert.Equal("", refiner.Request!.Context); Assert.False(model.HasError);
            }
        }
        finally { VoicePromptViewModel.ContextWait = wait; }
    }
    [Fact]
    public async Task AManualRewriteBuildsTheContextWhenTheRecordingDidNot()
    {
        var refiner = new Refiner(); var builds = 0;
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Options() with { SendContext = true },
            [ContextRecipient("Atlas", _ => { builds++; return Task.FromResult<string?>("Tab: Atlas"); })]);
        await model.StartAsync(); await model.StopAsync(); Assert.Equal(0, builds);
        var rewriting = model.RewriteAsync(); refiner.Result.SetResult("corrected"); await rewriting;
        Assert.Equal(1, builds); Assert.Equal("Tab: Atlas", refiner.Request!.Context);
    }

    // Clarifying questions (#568).
    private static VoicePromptOptions Asking(bool auto = false) => Options(auto: auto, rewrite: true) with { AllowQuestions = true };
    private static Func<VoiceRewriteRequest, VoiceRewriteResult> AskThen(params VoiceRewriteResult[] replies)
    {
        var next = 0; return _ => replies[Math.Min(next++, replies.Length - 1)];
    }
    [Fact]
    public async Task AQuestionShowsAndATypedAnswerRerunsTheCorrectionWithTheHistory()
    {
        var refiner = new Refiner { Reply = AskThen(VoiceRewriteResult.Ask("Vilken fil?"), VoiceRewriteResult.Prompt("Ändra ProjectList.axaml.")) };
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Asking(), [Recipient()]);
        await model.StartAsync(); await model.StopAsync();
        Assert.True(model.HasQuestion); Assert.Equal("Vilken fil?", model.Question); Assert.Equal("original", model.Text);
        Assert.Equal(VoicePromptRefiner.MaxQuestions, refiner.Requests[0].QuestionsLeft); Assert.Null(refiner.Requests[0].History);
        Assert.Equal(Loc.Format("voice.question.label", 1, 3), model.QuestionLabel); Assert.Equal(Loc.Get("voice.question.voice"), model.MicName); Assert.Equal(VoiceMicAction.Answer, model.MicAction);
        Assert.False(model.CanRewrite); Assert.False(model.CanAnswer);
        model.Answer = "Projektlistan"; Assert.True(model.CanAnswer);
        await model.AnswerAsync();
        Assert.Equal(2, refiner.Requests.Count);
        Assert.Equal("original", refiner.Requests[1].Text); Assert.Equal(2, refiner.Requests[1].QuestionsLeft);
        Assert.Equal([new VoiceExchange("Vilken fil?", "Projektlistan")], refiner.Requests[1].History!);
        Assert.False(model.HasQuestion); Assert.Equal("Ändra ProjectList.axaml.", model.Text); Assert.Empty(model.History);
        Assert.Equal(Loc.Get("voice.correction.again"), model.MicName); Assert.True(model.CanRewrite);
    }
    [Fact]
    public async Task WhileAQuestionWaitsTheNextRecordingIsTheAnswerAndKeepsTheText()
    {
        var runtime = new Runtime();
        var refiner = new Refiner { Reply = AskThen(VoiceRewriteResult.Ask("Vilken variant?"), VoiceRewriteResult.Prompt("Ta variant B.")) };
        await using var model = new VoicePromptViewModel(runtime, refiner, Asking(), [Recipient()]);
        await model.StartAsync(); await model.StopAsync(); Assert.True(model.HasQuestion);
        await model.StartAsync();
        Assert.True(model.IsListening); Assert.True(model.HasQuestion); Assert.Equal("original", model.Text);
        Assert.Equal(Loc.Get("voice.question.listening"), model.Status);
        await model.StopAsync();
        Assert.Equal("original", model.Original);
        Assert.Equal([new VoiceExchange("Vilken variant?", "final")], refiner.Requests[1].History!);
        Assert.Equal("original", refiner.Requests[1].Text);
        Assert.Equal("Ta variant B.", model.Text); Assert.False(model.HasQuestion);
        // The dialogue is over: the next recording corrects the text (#572), and after Start over it is a new prompt again.
        refiner.Reply = _ => VoiceRewriteResult.Prompt("Ta variant C.");
        await model.StartAsync(); Assert.True(model.HasCorrection); Assert.Equal("Ta variant B.", model.Text); await model.StopAsync();
        Assert.Equal("Ta variant B.", refiner.Requests[^1].Text); Assert.Equal("final", refiner.Requests[^1].Correction); Assert.Equal("Ta variant C.", model.Text);
        model.Clear(); refiner.Reply = _ => VoiceRewriteResult.Prompt("Ny prompt.");
        await model.StartAsync(); Assert.Equal("", model.Text); Assert.False(model.HasCorrection); await model.StopAsync();
        Assert.Null(refiner.Requests[^1].History); Assert.Equal(3, refiner.Requests[^1].QuestionsLeft); Assert.Equal("", refiner.Requests[^1].Correction);
    }
    [Fact]
    public async Task TheDialogueStopsAfterThreeQuestionsAndKeepsTheLatestText()
    {
        var refiner = new Refiner { Reply = request => VoiceRewriteResult.Ask("Fråga " + ((request.History?.Count ?? 0) + 1)) };
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Asking(), [Recipient()]);
        await model.StartAsync(); await model.StopAsync();
        for (var round = 1; round <= 3; round++)
        {
            Assert.True(model.HasQuestion); Assert.Equal("Fråga " + round, model.Question);
            Assert.Equal(Loc.Format("voice.question.label", round, 3), model.QuestionLabel);
            model.Answer = "svar " + round; await model.AnswerAsync();
        }
        Assert.Equal(4, refiner.Requests.Count);
        Assert.Equal(0, refiner.Requests[3].QuestionsLeft); Assert.Equal(3, refiner.Requests[3].History!.Count);
        Assert.False(model.HasQuestion); Assert.Equal("original", model.Text); Assert.False(model.HasError); Assert.True(model.CanSend);
    }
    [Fact]
    public async Task WithQuestionsOffTheCorrectionMayNotAskAndAQuestionIsIgnored()
    {
        var refiner = new Refiner { Reply = _ => VoiceRewriteResult.Ask("Vilken fil?") };
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Options(rewrite: true), [Recipient()]);
        await model.StartAsync(); await model.StopAsync();
        Assert.Equal(0, refiner.Request!.QuestionsLeft); Assert.Null(refiner.Request.History); Assert.False(refiner.Request.IsDialogue);
        Assert.False(model.HasQuestion); Assert.Equal("original", model.Text);
    }
    [Fact]
    public async Task SendWorksWhileAQuestionWaits()
    {
        string? sent = null;
        var refiner = new Refiner { Reply = _ => VoiceRewriteResult.Ask("Vilken fil?") };
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Asking(), [Recipient(send: (text, _) => { sent = text; return Task.FromResult(true); })]);
        await model.StartAsync(); await model.StopAsync();
        Assert.True(model.HasQuestion); Assert.True(model.CanSend);
        Assert.True(await model.SendAsync()); Assert.Equal("original", sent); Assert.Equal(VoicePromptState.Sent, model.State);
    }
    [Fact]
    public async Task TheCountdownPausesWhileAQuestionWaitsAndResumesAfterTheAnswer()
    {
        var now = DateTimeOffset.UtcNow; string? sent = null;
        var refiner = new Refiner { Reply = AskThen(VoiceRewriteResult.Ask("Vilken fil?"), VoiceRewriteResult.Prompt("Klar prompt.")) };
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Asking(auto: true),
            [Recipient(send: (text, _) => { sent = text; return Task.FromResult(true); })], clock: () => now);
        await model.StartAsync(); await model.StopAsync();
        Assert.True(model.HasQuestion); Assert.False(model.HasCountdown);
        now = now.AddSeconds(30); model.Tick(); Assert.Null(sent); Assert.False(model.HasCountdown);
        // Typing the answer is part of the dialogue, not a cancellation of automatic sending.
        model.UserInteracted(); model.Answer = "Projektlistan"; await model.AnswerAsync();
        Assert.Equal("Klar prompt.", model.Text); Assert.True(model.HasCountdown); Assert.Equal(VoiceAutoSubmitDelay.DefaultSeconds, model.Countdown);
        now = now.AddSeconds(VoiceAutoSubmitDelay.DefaultSeconds); model.Tick(); await Task.Yield();
        Assert.Equal("Klar prompt.", sent);
    }
    [Fact]
    public async Task SkippingTheQuestionKeepsTheTextAndResumesTheCountdown()
    {
        var refiner = new Refiner { Reply = _ => VoiceRewriteResult.Ask("Vilken fil?") };
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Asking(auto: true), [Recipient()]);
        await model.StartAsync(); await model.StopAsync();
        Assert.True(model.CanSkipQuestion); Assert.False(model.HasCountdown);
        model.SkipQuestion();
        Assert.False(model.HasQuestion); Assert.Empty(model.History); Assert.Equal("original", model.Text); Assert.True(model.HasCountdown);
    }
    [Fact]
    public async Task EditingTheTextWhileAQuestionWaitsKeepsAutomaticSendingCancelled()
    {
        var refiner = new Refiner { Reply = AskThen(VoiceRewriteResult.Ask("Vilken fil?"), VoiceRewriteResult.Prompt("Klar prompt.")) };
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Asking(auto: true), [Recipient()]);
        await model.StartAsync(); await model.StopAsync();
        model.Text = "original, ändrad"; model.Answer = "Projektlistan"; await model.AnswerAsync();
        Assert.Equal("original, ändrad", refiner.Requests[1].Text);
        Assert.Equal("Klar prompt.", model.Text); Assert.False(model.HasCountdown); Assert.True(model.CanSend);
    }

    // Spoken correction (#572): with text in the box the next recording corrects it instead of replacing it.
    private static async Task<VoicePromptViewModel> Corrected(Runtime runtime, Refiner refiner, VoicePromptOptions options,
        Func<DateTimeOffset>? clock = null, VoiceRecipient? recipient = null)
    {
        var model = new VoicePromptViewModel(runtime, refiner, options, [recipient ?? Recipient()], clock: clock);
        await model.StartAsync(); await model.StopAsync();
        return model;
    }
    [Fact]
    public async Task ARecordingWithTextInTheBoxIsACorrectionThatKeepsTheTextAndReachesTheRefiner()
    {
        var runtime = new Runtime(); var now = DateTimeOffset.UtcNow;
        var refiner = new Refiner { Reply = r => VoiceRewriteResult.Prompt(r.IsCorrection ? "Öppna Program.cs." : "Öppna programmet.") };
        await using var model = await Corrected(runtime, refiner, Options(rewrite: true), () => now);
        Assert.Equal("Öppna programmet.", model.Text); Assert.Equal("original", model.Original);
        Assert.Equal(Loc.Get("voice.correction.again"), model.MicName); Assert.Equal(VoiceMicAction.Correct, model.MicAction);
        runtime.Capture = new();
        runtime.Transcriber.Response = (n, _) => Task.FromResult(n == 2 ? "nej, jag menade" : "nej, jag menade filen Program.cs");
        await model.StartAsync();
        Assert.True(model.IsListening); Assert.True(model.HasCorrection); Assert.Equal("Öppna programmet.", model.Text);
        Assert.Equal(Loc.Get("voice.correction.listening"), model.Status); Assert.Equal(Loc.Format("voice.quote", "…"), model.Quote); Assert.True(model.HasQuote);
        // The live preview goes to the correction line, never into the text.
        now = now.Add(VoiceSpeechModels.Default.PreviewInterval); model.Tick();
        Assert.Equal("nej, jag menade", model.CorrectionText); Assert.Equal("Öppna programmet.", model.Text);
        await model.StopAsync();
        var request = refiner.Requests[^1];
        Assert.Equal("Öppna programmet.", request.Text); Assert.Equal("nej, jag menade filen Program.cs", request.Correction); Assert.True(request.IsCorrection);
        Assert.Equal("codex", request.Agent); Assert.Equal("~/.codex-work", request.AccountDirectory);
        Assert.Equal("Öppna Program.cs.", model.Text); Assert.False(model.HasCorrection); Assert.False(model.HasError); Assert.Equal("", model.Notice);
        Assert.Equal(2, runtime.Creates); Assert.Equal(1, runtime.Capture.Stopped); Assert.Equal(1, runtime.TranscriberCreates);
    }
    [Fact]
    public async Task OriginalRestoresTheTextFromBeforeTheCorrection()
    {
        var runtime = new Runtime(); var refiner = new Refiner { Reply = r => VoiceRewriteResult.Prompt(r.IsCorrection ? "efter" : "före") };
        await using var model = await Corrected(runtime, refiner, Options(rewrite: true));
        runtime.Capture = new(); await model.StartAsync(); await model.StopAsync();
        Assert.Equal("efter", model.Text); Assert.Equal("före", model.Original); Assert.True(model.CanRestore);
        model.Restore(); Assert.Equal("före", model.Text);
    }
    [Theory]
    [InlineData("off")][InlineData("refiner")][InlineData("account")][InlineData("failure")]
    public async Task WithoutTheAiCorrectionTheCorrectionIsAppendedWithAStatus(string reason)
    {
        var runtime = new Runtime(); var refiner = new Refiner(); var now = DateTimeOffset.UtcNow; var sent = 0;
        var options = Options(auto: true, rewrite: reason != "off") with { AccountAvailable = reason != "account" };
        if (reason == "failure") refiner.Reply = r => r.IsCorrection ? throw new VoiceRewriteException("voice.rewrite.failed") : VoiceRewriteResult.Prompt("original");
        else refiner.Reply = _ => VoiceRewriteResult.Prompt("original");
        var recipient = Recipient(send: (_, _) => { sent++; return Task.FromResult(true); });
        await using var model = reason == "refiner"
            ? new VoicePromptViewModel(runtime, null, options, [recipient], clock: () => now)
            : new VoicePromptViewModel(runtime, refiner, options, [recipient], clock: () => now);
        await model.StartAsync(); await model.StopAsync(); Assert.Equal("original", model.Text);
        runtime.Capture = new(); runtime.Transcriber.Response = (_, _) => Task.FromResult(" menade filen Program.cs ");
        var before = refiner.Requests.Count;
        await model.StartAsync(); await model.StopAsync();
        Assert.Equal("original\nmenade filen Program.cs", model.Text); Assert.Equal("original", model.Original);
        Assert.Contains(Loc.Get("voice.correction.appended"), model.StatusDetail); Assert.False(model.HasCorrection); Assert.True(model.CanEdit);
        Assert.Equal(reason == "off" ? VoiceTone.Warning : VoiceTone.Error, model.Tone);
        Assert.Equal(reason == "failure" ? before + 1 : before, refiner.Requests.Count);
        // An unapplied correction never sends itself.
        Assert.False(model.HasCountdown); now = now.AddMinutes(1); model.Tick(); Assert.Equal(0, sent);
        model.Restore(); Assert.Equal("original", model.Text);
    }
    [Fact]
    public async Task AnEmptyBoxRecordsANewPromptAsBefore()
    {
        var runtime = new Runtime(); var refiner = new Refiner { Reply = _ => VoiceRewriteResult.Prompt("rättad") };
        await using var model = new VoicePromptViewModel(runtime, refiner, Options(rewrite: true), [Recipient()]);
        Assert.Equal(Loc.Get("voice.record"), model.MicName); Assert.Equal(VoiceMicAction.Record, model.MicAction);
        await model.StartAsync(); Assert.False(model.HasCorrection); Assert.Equal(Loc.Get("voice.listening"), model.Status); await model.StopAsync();
        Assert.Equal("", refiner.Request!.Correction); Assert.Equal("original", refiner.Request.Text); Assert.Equal("rättad", model.Text);
        // Emptying the box by hand works like Start over.
        model.Text = "  "; runtime.Capture = new(); await model.StartAsync();
        Assert.False(model.HasCorrection); Assert.Equal("", model.Text); await model.StopAsync(); Assert.Equal("", refiner.Request!.Correction);
    }
    [Fact]
    public async Task TheCountdownStopsDuringTheCorrectionAndStartsAgainOnceApplied()
    {
        var runtime = new Runtime(); var now = DateTimeOffset.UtcNow; var sent = new List<string>();
        var refiner = new Refiner { Reply = r => VoiceRewriteResult.Prompt(r.IsCorrection ? "rättad text" : "text") };
        await using var model = await Corrected(runtime, refiner, Options(auto: true, rewrite: true), () => now,
            Recipient(send: (text, _) => { sent.Add(text); return Task.FromResult(true); }));
        Assert.True(model.HasCountdown);
        runtime.Capture = new(); await model.StartAsync();
        Assert.True(model.HasCorrection); Assert.False(model.HasCountdown);
        now = now.AddMinutes(1); model.Tick(); Assert.Empty(sent);
        await model.StopAsync();
        Assert.Equal("rättad text", model.Text); Assert.True(model.HasCountdown); Assert.Equal(VoiceAutoSubmitDelay.DefaultSeconds, model.Countdown);
        now = now.AddSeconds(VoiceAutoSubmitDelay.DefaultSeconds); model.Tick(); await Task.Yield();
        Assert.Equal(["rättad text"], sent);
    }
    [Fact]
    public async Task APendingQuestionStillTakesTheRecordingAsItsAnswer()
    {
        var runtime = new Runtime();
        var refiner = new Refiner { Reply = AskThen(VoiceRewriteResult.Prompt("Ändra filen."), VoiceRewriteResult.Ask("Vilken fil?"), VoiceRewriteResult.Prompt("Ändra Program.cs.")) };
        await using var model = await Corrected(runtime, refiner, Asking());
        Assert.Equal("Ändra filen.", model.Text);
        // A correction that the agent asks about: the question waits, and the correction stays pending on its line.
        runtime.Capture = new(); runtime.Transcriber.Response = (_, _) => Task.FromResult("nej, den andra filen");
        await model.StartAsync(); await model.StopAsync();
        Assert.True(model.HasQuestion); Assert.True(model.HasCorrection); Assert.Equal("Ändra filen.", model.Text);
        runtime.Capture = new(); runtime.Transcriber.Response = (_, _) => Task.FromResult("Program.cs");
        await model.StartAsync(); Assert.Equal(Loc.Get("voice.question.listening"), model.Status); await model.StopAsync();
        var last = refiner.Requests[^1];
        Assert.Equal("Ändra filen.", last.Text); Assert.Equal("nej, den andra filen", last.Correction);
        Assert.Equal([new VoiceExchange("Vilken fil?", "Program.cs")], last.History!);
        Assert.Equal("Ändra Program.cs.", model.Text); Assert.Equal("Ändra filen.", model.Original); Assert.False(model.HasQuestion); Assert.False(model.HasCorrection);
    }
    [Fact]
    public async Task SkippingAQuestionAboutACorrectionKeepsItsWordsAtTheEnd()
    {
        var runtime = new Runtime();
        var refiner = new Refiner { Reply = AskThen(VoiceRewriteResult.Prompt("Ändra filen."), VoiceRewriteResult.Ask("Vilken fil?")) };
        await using var model = await Corrected(runtime, refiner, Asking());
        runtime.Capture = new(); runtime.Transcriber.Response = (_, _) => Task.FromResult("den andra");
        await model.StartAsync(); await model.StopAsync(); Assert.True(model.HasQuestion);
        model.SkipQuestion();
        Assert.Equal("Ändra filen.\nden andra", model.Text); Assert.Equal(Loc.Get("voice.correction.appended"), model.StatusDetail); Assert.Equal(Loc.Get("voice.correction.appended.title"), model.Status); Assert.False(model.HasCorrection);
    }
    [Fact]
    public async Task StartOverEmptiesTheBoxAndEndsADialogue()
    {
        var refiner = new Refiner { Reply = _ => VoiceRewriteResult.Ask("Vilken fil?") };
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Asking(), [Recipient()]);
        Assert.False(model.CanClear);
        await model.StartAsync(); await model.StopAsync(); Assert.True(model.HasQuestion); Assert.True(model.CanClear);
        model.Clear();
        Assert.Equal("", model.Text); Assert.Equal("", model.Original); Assert.False(model.HasQuestion); Assert.Empty(model.History);
        Assert.False(model.CanClear); Assert.Equal(Loc.Get("voice.record"), model.MicName);
    }

    // #581: malformed or over-limit dialogue replies must not look refined, auto-submit, or discard a spoken correction.
    [Theory]
    [InlineData("Använd variant B.")]
    [InlineData("PROMPT: Använd variant B.\nQUESTION: Eller A?")]
    [InlineData("PROMPT:   ")]
    public async Task MalformedDialogueReplyKeepsTextUnrefinedWithoutCountdown(string rawReply)
    {
        var now = DateTimeOffset.UtcNow; var sent = 0;
        var refiner = new Refiner { Reply = r => VoicePromptRefiner.Parse(rawReply, r) };
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Asking(auto: true),
            [Recipient(send: (_, _) => { sent++; return Task.FromResult(true); })], clock: () => now);
        await model.StartAsync(); await model.StopAsync();
        Assert.Equal("original", model.Text); Assert.False(model.IsRefined); Assert.False(model.HasQuestion);
        Assert.False(model.HasError); Assert.True(model.CanSend); Assert.True(model.CanEdit);
        Assert.False(model.HasCountdown); now = now.AddMinutes(1); model.Tick(); Assert.Equal(0, sent);
    }
    [Theory]
    [InlineData("Öppna Program.cs.")]
    [InlineData("PROMPT: Öppna Program.cs.\nQUESTION: Eller A?")]
    [InlineData("PROMPT:   ")]
    public async Task MalformedDialogueReplyDuringCorrectionAppendsCorrectionWithoutCountdown(string rawReply)
    {
        var runtime = new Runtime(); var now = DateTimeOffset.UtcNow; var sent = 0;
        var refiner = new Refiner
        {
            Reply = r => r.IsCorrection ? VoicePromptRefiner.Parse(rawReply, r) : VoiceRewriteResult.Prompt("Öppna programmet."),
        };
        var recipient = Recipient(send: (_, _) => { sent++; return Task.FromResult(true); });
        await using var model = await Corrected(runtime, refiner, Asking(auto: true), () => now, recipient);
        Assert.Equal("Öppna programmet.", model.Text); Assert.True(model.IsRefined);
        runtime.Capture = new(); runtime.Transcriber.Response = (_, _) => Task.FromResult("nej, jag menade filen Program.cs");
        await model.StartAsync(); await model.StopAsync();
        Assert.Equal("Öppna programmet.\nnej, jag menade filen Program.cs", model.Text);
        Assert.Equal("Öppna programmet.", model.Original); Assert.False(model.IsRefined);
        Assert.Equal(Loc.Get("voice.correction.appended"), model.Notice);
        Assert.Equal(Loc.Get("voice.correction.appended"), model.StatusDetail); Assert.Equal(VoiceTone.Warning, model.Tone);
        Assert.False(model.HasCorrection); Assert.False(model.HasQuestion); Assert.False(model.HasError);
        Assert.False(model.HasCountdown); now = now.AddMinutes(1); model.Tick(); Assert.Equal(0, sent);
        model.Restore(); Assert.Equal("Öppna programmet.", model.Text);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverLimitQuestionParsedAsUnchangedNeverMarksRefinedAndPreservesCorrection(bool correcting)
    {
        var runtime = new Runtime(); var now = DateTimeOffset.UtcNow; var sent = 0;
        var refiner = new Refiner
        {
            Reply = r => correcting && !r.IsCorrection
                ? VoiceRewriteResult.Prompt("Ändra filen.")
                : VoicePromptRefiner.Parse("QUESTION: Fråga " + ((r.History?.Count ?? 0) + 1) + "?", r),
        };
        var recipient = Recipient(send: (_, _) => { sent++; return Task.FromResult(true); });
        await using var model = await Corrected(runtime, refiner, Asking(auto: true), () => now, recipient);
        if (correcting)
        {
            runtime.Capture = new(); runtime.Transcriber.Response = (_, _) => Task.FromResult("nej, den andra filen");
            await model.StartAsync(); await model.StopAsync();
        }
        for (var round = 1; round <= VoicePromptRefiner.MaxQuestions; round++)
        {
            Assert.True(model.HasQuestion);
            model.Answer = "svar " + round; await model.AnswerAsync();
        }
        Assert.Equal(0, refiner.Requests[^1].QuestionsLeft);
        Assert.False(model.HasQuestion); Assert.False(model.IsRefined); Assert.False(model.HasError);
        Assert.False(model.HasCountdown); now = now.AddMinutes(1); model.Tick(); Assert.Equal(0, sent);
        if (correcting)
        {
            Assert.Equal("Ändra filen.\nnej, den andra filen", model.Text);
            Assert.Equal("Ändra filen.", model.Original);
            Assert.Equal(Loc.Get("voice.correction.appended"), model.Notice);
            Assert.False(model.HasCorrection);
        }
        else
        {
            Assert.Equal("original", model.Text);
        }
    }
    // #583: DisposeAsync waits for any in-flight StartAsync / EndRunAsync before disposing the transcriber, and never deadlocks.
    [Fact]
    public async Task DisposeDuringInFlightEndRunWaitsBeforeDisposingTranscriber()
    {
        var runtime = new Runtime();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Transcriber.Response = async (_, _) => { entered.TrySetResult(); return await release.Task; };
        var model = new VoicePromptViewModel(runtime, null, Options(), [Recipient()]);
        await model.StartAsync();
        var stop = model.StopAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // StartAsync acquires _starts and moves _run into EndRunAsync while TranscribeAsync is still active.
        var redo = model.StartAsync();
        var dispose = model.DisposeAsync().AsTask();
        var disposeAgain = model.DisposeAsync().AsTask();
        Assert.False(dispose.IsCompleted); Assert.False(disposeAgain.IsCompleted);
        Assert.Equal(0, runtime.Transcriber.Disposed); Assert.Equal(1, runtime.Transcriber.Active);
        release.SetResult("late");
        await Task.WhenAll(stop, redo, dispose, disposeAgain).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, runtime.Transcriber.Active); Assert.Equal(1, runtime.Transcriber.Disposed);
        Assert.Equal(1, runtime.Creates); Assert.Equal(VoicePromptState.Cancelled, model.State);
        // Repeated disposal after completion is idempotent.
        await model.DisposeAsync();
        Assert.Equal(1, runtime.Transcriber.Disposed);
    }
    [Fact]
    public async Task DisposeDuringStartCancelsPromptlyWithoutDeadlock()
    {
        var runtime = new Runtime();
        runtime.Capture.StartGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Capture.StartEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new VoicePromptViewModel(runtime, null, Options(), [Recipient()]);
        var starting = model.StartAsync();
        await runtime.Capture.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposing = model.DisposeAsync().AsTask();
        await Task.WhenAll(starting, disposing).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, runtime.Capture.Disposed); Assert.Equal(1, runtime.Transcriber.Disposed);
        Assert.Equal(VoicePromptState.Cancelled, model.State);
    }

    // #590: the voice area's heading, detail, tone, timer and microphone button follow the state table in #589.
    [Fact]
    public async Task VoiceAreaFollowsTheRecordingFromReadyToDone()
    {
        var runtime = new Runtime(); var now = DateTimeOffset.UtcNow;
        await using var model = new VoicePromptViewModel(runtime, null, Options() with { PushToTalkKey = "F9" }, [Recipient()], clock: () => now);
        Assert.Equal(VoiceTone.Neutral, model.Tone); Assert.Equal(Loc.Get("voice.ready"), model.Status);
        Assert.Equal(Loc.Format("voice.ready.detail", "F9"), model.StatusDetail); Assert.Contains("F9", model.StatusDetail);
        Assert.Equal(VoiceMicAction.Record, model.MicAction); Assert.Equal(Loc.Get("voice.record"), model.MicName); Assert.True(model.IsMicProminent);
        Assert.True(model.ShowsMicrophone); Assert.False(model.IsListening);

        await model.ToggleRecordingAsync();
        Assert.True(model.IsListening); Assert.Equal(VoiceTone.Recording, model.Tone); Assert.Equal(Loc.Get("voice.listening"), model.Status);
        Assert.Equal(VoiceMicAction.Stop, model.MicAction); Assert.Equal(Loc.Get("voice.stop"), model.MicName); Assert.True(model.ShowsStop); Assert.False(model.ShowsMicrophone);
        Assert.Equal(Loc.Format("voice.listening.detail", "F9"), model.StatusDetail);
        Assert.Equal("0:00 / 2:00", model.ElapsedText);
        now = now.AddSeconds(12.4); model.Tick();
        Assert.Equal(12, model.Elapsed); Assert.Equal("0:12 / 2:00", model.ElapsedText); Assert.False(model.IsEndingSoon);
        Assert.True(model.LevelBars[^1].Height > VoicePromptViewModel.LevelBarMin); Assert.Equal(VoicePromptViewModel.LevelBarCount, model.LevelBars.Count);
        now = now.AddSeconds(92); model.Tick();
        Assert.Equal("1:44 / 2:00", model.ElapsedText); Assert.False(model.IsEndingSoon);
        now = now.AddSeconds(1); model.Tick();
        Assert.Equal("1:45 / 2:00", model.ElapsedText); Assert.True(model.IsEndingSoon);
        Assert.Equal(Loc.Format("voice.listening.endingSoon", "F9", "2:00"), model.StatusDetail);
        // The two-minute limit stops the recording by itself.
        now = now.AddSeconds(15); model.Tick(); Assert.False(model.IsListening); await model.StopAsync();
        Assert.Equal(1, runtime.Capture.Stopped);

        Assert.Equal(VoicePromptState.Ready, model.State); Assert.Equal(VoiceTone.Done, model.Tone); Assert.Equal(Loc.Get("voice.done"), model.Status);
        Assert.Equal(Loc.Format("voice.done.detail", "F9"), model.StatusDetail); Assert.Equal(0, model.Elapsed); Assert.False(model.IsEndingSoon);
        Assert.True(model.ShowsDoneMark); Assert.False(model.ShowsMicrophone);
        Assert.Equal(VoiceMicAction.Correct, model.MicAction); Assert.Equal(Loc.Get("voice.correction.again"), model.MicName); Assert.False(model.IsMicProminent);
        now = now + VoicePromptViewModel.DoneMarkTime; model.Tick();
        Assert.False(model.ShowsDoneMark); Assert.True(model.ShowsMicrophone); Assert.Equal(VoiceTone.Done, model.Tone);
        // An edit makes it the user's text again: the area offers a spoken correction.
        model.Text = "Edited"; Assert.Equal(VoiceTone.Neutral, model.Tone); Assert.Equal(Loc.Get("voice.correction.again"), model.Status);
        Assert.Equal(Loc.Format("voice.correction.detail", "F9"), model.StatusDetail);
    }
    [Fact]
    public async Task TheMicrophoneButtonStartsStopsAndDoesNothingWhileBusy()
    {
        var runtime = new Runtime(); var refiner = new Refiner();
        await using var model = new VoicePromptViewModel(runtime, refiner, Options(rewrite: true), [Recipient()]);
        await model.ToggleRecordingAsync(); Assert.True(model.IsListening); Assert.Equal(1, runtime.Creates);
        var stopping = model.ToggleRecordingAsync();
        Assert.Equal(VoicePromptState.Rewriting, model.State);
        Assert.Equal(VoiceTone.Busy, model.Tone); Assert.True(model.ShowsSpinner); Assert.False(model.ShowsMicrophone);
        Assert.Equal(VoiceMicAction.None, model.MicAction); Assert.False(model.CanUseMic); Assert.Equal(Loc.Get("voice.rewriting"), model.Status);
        Assert.Equal(Loc.Format("voice.rewriting.detail", Loc.Display("llm", "codex")), model.StatusDetail);
        await model.ToggleRecordingAsync(); Assert.Equal(1, runtime.Creates); Assert.Equal(VoicePromptState.Rewriting, model.State);
        refiner.Result.SetResult("refined"); await stopping;
        Assert.Equal(VoiceTone.Done, model.Tone); Assert.Equal(Loc.Get("voice.refined"), model.Status); Assert.True(model.CanUseMic);
    }
    [Fact]
    public async Task ACorrectionShowsItsWordsAsAQuoteWhileItIsRecordedAndApplied()
    {
        var runtime = new Runtime(); var refiner = new Refiner { Reply = _ => VoiceRewriteResult.Prompt("first") };
        await using var model = new VoicePromptViewModel(runtime, refiner, Options(rewrite: true), [Recipient()]);
        await model.StartAsync(); await model.StopAsync(); Assert.False(model.HasQuote);
        refiner.Reply = null; runtime.Capture = new(); runtime.Transcriber.Response = (_, _) => Task.FromResult("nej, den andra");
        await model.ToggleRecordingAsync(); Assert.True(model.HasQuote); Assert.Equal(Loc.Get("voice.correction.listening"), model.Status);
        var stopping = model.ToggleRecordingAsync();
        Assert.Equal(VoicePromptState.Rewriting, model.State); Assert.True(model.HasQuote);
        Assert.Equal(Loc.Format("voice.quote", "nej, den andra"), model.Quote); Assert.Equal(Loc.Get("voice.correction.rewriting"), model.Status);
        Assert.False(model.HasStatusDetail);
        refiner.Result.SetResult("second"); await stopping;
        Assert.False(model.HasQuote); Assert.Equal("second", model.Text);
    }
    [Fact]
    public async Task ErrorsShowInTheVoiceAreaWithAHeadingForTheStepThatFailed()
    {
        var unprepared = new VoicePromptViewModel(new Runtime { IsPrepared = false }, null, Options(), [Recipient()]);
        await using (unprepared)
        {
            await unprepared.StartAsync();
            Assert.Equal(VoiceTone.Error, unprepared.Tone); Assert.Equal(Loc.Get("voice.error.title.model"), unprepared.Status);
            Assert.Equal(Loc.Format("voice.error.prepareNamed", VoiceSpeechModels.Small.DisplayName), unprepared.StatusDetail); Assert.True(unprepared.ShowsErrorMark); Assert.True(unprepared.ShowsMicrophone);
            Assert.Equal(VoiceMicAction.Record, unprepared.MicAction);
        }
        var runtime = new Runtime(); runtime.Transcriber.Response = (_, _) => Task.FromResult(" ");
        await using var empty = new VoicePromptViewModel(runtime, null, Options(), [Recipient()]);
        await empty.StartAsync(); await empty.StopAsync();
        Assert.Equal(Loc.Get("voice.error.title.empty"), empty.Status); Assert.Equal(Loc.Get("voice.error.empty"), empty.StatusDetail);

        await using var failing = new VoicePromptViewModel(new Runtime(), null, Options(), [Recipient(send: (_, _) => Task.FromResult(false))]);
        await failing.StartAsync(); await failing.StopAsync(); await failing.SendAsync();
        Assert.Equal(VoiceTone.Error, failing.Tone); Assert.Equal(Loc.Get("voice.error.title.send"), failing.Status); Assert.Equal(Loc.Get("voice.error.send"), failing.StatusDetail);

        await using var rewrite = new VoicePromptViewModel(new Runtime(), new Refiner { Reply = _ => throw new VoiceRewriteException("voice.rewrite.quota") }, Options(rewrite: true), [Recipient()]);
        await rewrite.StartAsync(); await rewrite.StopAsync();
        Assert.Equal(Loc.Get("voice.error.title.rewrite"), rewrite.Status); Assert.Equal(Loc.Get("voice.rewrite.quota"), rewrite.StatusDetail);
        // A new recording clears the error.
        await rewrite.StartAsync(); Assert.Equal(VoiceTone.Recording, rewrite.Tone); Assert.False(rewrite.ShowsErrorMark);
    }
    [Fact]
    public async Task AQuestionAsksForAVoiceAnswerInTheAccentTone()
    {
        var refiner = new Refiner { Reply = _ => VoiceRewriteResult.Ask("Vilken fil?") };
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Asking() with { PushToTalkKey = "F10" }, [Recipient()]);
        await model.StartAsync(); await model.StopAsync();
        Assert.Equal(VoiceTone.Question, model.Tone); Assert.Equal(Loc.Get("voice.question.voice"), model.Status);
        Assert.Equal(Loc.Format("voice.question.detail", "F10"), model.StatusDetail); Assert.Equal(VoiceMicAction.Answer, model.MicAction);
    }
    [Fact]
    public void TheRecordingLimitIsTheCapturesTwoMinutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(VoiceAudioBuffer.MaxSeconds), VoicePromptViewModel.MaxRecording);
        Assert.Equal(TimeSpan.FromMinutes(2), VoicePromptViewModel.MaxRecording);
    }

    // #591: Original | AI switches both ways; an edit becomes the current version and nothing is lost.
    [Fact]
    public async Task TheVersionToggleSwitchesBothWaysAndKeepsEdits()
    {
        var refiner = new Refiner { Reply = _ => VoiceRewriteResult.Prompt("AI text") }; var now = DateTimeOffset.UtcNow; var landed = 0;
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Options(rewrite: true), [Recipient()], clock: () => now);
        model.TextLanded += () => landed++;
        await model.StartAsync(); Assert.False(model.HasVersions); await model.StopAsync();
        Assert.Equal("AI text", model.Text); Assert.Equal("original", model.Original); Assert.True(model.HasVersions); Assert.True(model.IsRefined);
        Assert.True(model.ShowsOther); Assert.Equal(Loc.Get("voice.version.ai"), model.OtherLabel); Assert.True(landed >= 2); // the transcript, then the AI text
        landed = 0;
        model.ShowsOriginal = true;
        Assert.Equal("original", model.Text); Assert.True(model.ShowsOriginal); Assert.False(model.IsRefined); Assert.True(model.HasVersions);
        Assert.Equal(Loc.Get("voice.receipt.original"), model.Receipt); Assert.True(model.HasReceipt); Assert.Equal(1, landed);
        model.ShowsOther = true;
        Assert.Equal("AI text", model.Text); Assert.True(model.IsRefined); Assert.Equal(Loc.Get("voice.receipt.ai"), model.Receipt); Assert.Equal(2, landed);
        // The receipt is short.
        now += VoicePromptViewModel.ReceiptTime; model.Tick(); Assert.False(model.HasReceipt);
        // An edit of the AI text becomes the current version; switching away and back keeps it.
        model.Text = "AI text, edited"; Assert.False(model.IsRefined); Assert.Equal(Loc.Get("voice.version.changed"), model.OtherLabel);
        model.Restore(); Assert.Equal("original", model.Text);
        model.ShowOther(); Assert.Equal("AI text, edited", model.Text); Assert.Equal(Loc.Get("voice.receipt.changed"), model.Receipt);
        // An edit of the original becomes the current version too; the original stays as it came.
        model.Restore(); model.Text = "original, edited";
        Assert.False(model.ShowsOriginal); Assert.Equal("original", model.Original);
        model.Restore(); Assert.Equal("original", model.Text); model.ShowOther(); Assert.Equal("original, edited", model.Text);
        // Editing back to the original leaves one version: the toggle hides.
        model.Text = "original"; Assert.False(model.HasVersions); Assert.False(model.CanRestore); Assert.False(model.CanShowOther);
    }
    [Fact]
    public async Task SwitchingVersionsStopsTheCountdownAndAPendingResume()
    {
        var now = DateTimeOffset.UtcNow; var refiner = new Refiner { Reply = _ => VoiceRewriteResult.Prompt("AI text") };
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Options(auto: true, rewrite: true), [Recipient()], clock: () => now);
        await model.StartAsync(); await model.StopAsync(); Assert.True(model.HasCountdown);
        model.Restore(); Assert.False(model.HasCountdown);
        now = now.AddMinutes(1); model.Tick(); Assert.NotEqual(VoicePromptState.Sent, model.State);
        var flag = typeof(VoicePromptViewModel).GetField("_resumeCountdown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        flag.SetValue(model, true); model.ShowOther(); Assert.False((bool)flag.GetValue(model)!);
    }
    [Fact]
    public async Task ActionsThatCannotBeDoneAreHidden()
    {
        var refiner = new Refiner { Reply = _ => VoiceRewriteResult.Prompt("AI text") };
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Options(rewrite: true), [Recipient()]);
        // An empty box: only the menu of the Förbättra button (the automatic setting) shows.
        Assert.False(model.CanRewrite); Assert.True(model.ShowsRewriteMenuOnly); Assert.False(model.CanClear); Assert.False(model.HasVersions); Assert.False(model.IsRefined);
        await model.StartAsync();
        Assert.False(model.CanRewrite); Assert.False(model.ShowsRewriteMenuOnly); Assert.False(model.CanClear); Assert.False(model.HasVersions);
        await model.StopAsync();
        Assert.True(model.CanRewrite); Assert.False(model.ShowsRewriteMenuOnly); Assert.True(model.CanClear); Assert.True(model.HasVersions);
        model.Clear();
        Assert.Equal("", model.Text); Assert.False(model.HasVersions); Assert.False(model.CanClear); Assert.True(model.ShowsRewriteMenuOnly);
        Assert.Equal(Loc.Get("voice.receipt.cleared"), model.Receipt);
    }
    [Fact]
    public async Task TheAutomaticSettingFromTheMenuGivesAReceiptAndRefinesTheText()
    {
        var refiner = new Refiner { Reply = _ => VoiceRewriteResult.Prompt("AI text") };
        await using var model = new VoicePromptViewModel(new Runtime(), refiner, Options(rewrite: false), [Recipient()]);
        await model.StartAsync(); await model.StopAsync(); Assert.Equal("original", model.Text); Assert.Empty(refiner.Requests);
        model.AutoRewrite = true; await Task.Yield();
        Assert.Equal(Loc.Get("voice.receipt.autoOn"), model.Receipt); Assert.Single(refiner.Requests); Assert.Equal("AI text", model.Text);
        model.AutoRewrite = false; Assert.Equal(Loc.Get("voice.receipt.autoOff"), model.Receipt);
    }

    // #592: the footer's key hints follow the state and the key; the countdown fills Skicka; the receipt names the recipient.
    [Fact]
    public async Task TheFooterHintsTheCountdownFillAndTheSentReceiptFollowTheState()
    {
        var now = DateTimeOffset.UtcNow; var sent = 0;
        await using var model = new VoicePromptViewModel(new Runtime(), null, Options(auto: true) with { PushToTalkKey = "F12", AutoSubmitSeconds = 4 },
            [Recipient(send: (_, _) => { sent++; return Task.FromResult(true); })], clock: () => now);
        Assert.Equal(Loc.Format("voice.hints.ready", "F12"), model.KeyHints); Assert.Equal(Loc.Get("voice.send"), model.SendText);
        await model.StartAsync(); Assert.Equal(Loc.Format("voice.hints.listening", "F12"), model.KeyHints);
        await model.StopAsync();
        Assert.True(model.HasCountdown); Assert.Equal(Loc.Get("voice.hints.countdown"), model.KeyHints);
        Assert.Equal(Loc.Format("voice.sendCountdown", 4), model.SendText); Assert.Equal(0, model.CountdownProgress);
        Assert.Equal(Loc.FormatCount("voice.sendCountdownAccessible", 4), model.SendAccessibleText);
        now = now.AddSeconds(1); model.Tick(); Assert.Equal(0.25, model.CountdownProgress, 3); Assert.Equal(Loc.Format("voice.sendCountdown", 3), model.SendText);
        now = now.AddSeconds(1); model.Tick(); Assert.Equal(0.5, model.CountdownProgress, 3);
        // Any key or click stops it: the fill and the hint go, the label is Skicka again.
        model.UserInteracted(VoiceAutoStop.Key); Assert.Equal(0, model.CountdownProgress);
        Assert.Equal(Loc.Format("voice.hints.reviewStopped", "F12", Loc.Get("voice.autoStop.key")), model.KeyHints); Assert.Equal(Loc.Get("voice.send"), model.SendText);
        Assert.True(await model.SendAsync()); Assert.Equal(1, sent);
        Assert.True(model.IsSent); Assert.Equal(Loc.Format("voice.sent.to", "Atlas › Review · codex"), model.Status); Assert.Equal(Loc.Get("voice.sentButton"), model.SendText);
        Assert.True(model.ShowsDoneMark); Assert.Equal(VoiceTone.Done, model.Tone); Assert.Equal("", model.KeyHints);
    }
}
