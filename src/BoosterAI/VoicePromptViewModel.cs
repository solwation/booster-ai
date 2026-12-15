namespace BoosterAI;

internal enum VoicePromptState { Ready, Starting, Listening, Transcribing, Rewriting, Sending, Sent, Cancelled }

/// <summary>
/// A frozen recipient. Validity includes the exact CLI generation, not merely the tab's stable ID. <paramref name="Context"/>
/// reads the tab's trimmed background for the AI rewrite (#567, <see cref="VoiceContext"/>); it never writes to the tab.
/// </summary>
internal sealed record VoiceRecipient(string Name, Func<bool> IsValid, Func<string, CancellationToken, Task<bool>> Send,
    string Agent = "", string Model = "", string Color = "", Func<CancellationToken, Task<string?>>? Context = null)
{
    public bool HasAgent => Agent.Length > 0;
    public string DisplayName => Name + (HasAgent ? " · " + Loc.Display("llm", Agent) : "") + (Model.Length > 0 ? " · " + Model : "");
    public Avalonia.Media.IBrush ColorBrush => Avalonia.Media.Color.TryParse(Color, out var color) ? new Avalonia.Media.SolidColorBrush(color) : Avalonia.Media.Brushes.Transparent;
}

internal sealed record VoicePromptOptions(string Device, string Distro, bool AutoRewrite, bool AutoSubmit,
    string Agent, string Model, string AccountDirectory, bool AccountAvailable = true, int AutoSubmitSeconds = VoiceAutoSubmitDelay.DefaultSeconds,
    bool SendContext = false);

/// <summary>One dialog owns capture, previews and rewrite. All state changes run on the UI context; inference is serial.</summary>
internal sealed class VoicePromptViewModel : Observable, IAsyncDisposable
{
    private readonly IVoiceRuntime? _runtime;
    private readonly IVoicePromptRefiner? _refiner;
    private readonly VoicePromptOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private Run? _run;
    private IVoiceTranscriber? _transcriber;
    private int _generation;
    private readonly SemaphoreSlim _starts = new(1, 1);
    private bool _disposed, _sendAttempted, _autoCancelled;
    private DateTimeOffset? _deadline;
    private string _text = "", _original = "", _error = "";
    private VoicePromptState _state = VoicePromptState.Ready;
    private VoiceRecipient? _recipient;
    private bool _autoRewrite;
    private double _level;
    private int _countdown;
    // The recipient's context (#567): built in the background from the start of a recording, rebuilt for a new recipient.
    private Task<string?>? _context;
    private VoiceRecipient? _contextFor;
    private CancellationTokenSource? _contextCancel;
    private bool _contextWanted;
    /// <summary>How long a rewrite waits at most for a context that is still being built; then it runs without one.</summary>
    internal static TimeSpan ContextWait { get; set; } = TimeSpan.FromSeconds(2);

    private sealed class Run
    {
        internal readonly CancellationTokenSource Cancel = new();
        internal readonly CancellationTokenSource PreviewCancel = new();
        internal IVoiceCapture? Capture;
        internal IVoiceTranscriber? Transcriber;
        internal Task Sending = Task.CompletedTask;
        internal Task Warm = Task.CompletedTask;
        internal Exception? WarmError;
        internal Task Start = Task.CompletedTask, Preview = Task.CompletedTask, Finish = Task.CompletedTask, Rewrite = Task.CompletedTask;
        internal DateTimeOffset Started, LastPreview;
    }

    internal VoicePromptViewModel(IVoiceRuntime? runtime, IVoicePromptRefiner? refiner, VoicePromptOptions options,
        IReadOnlyList<VoiceRecipient> recipients, VoiceRecipient? selected = null, Func<DateTimeOffset>? clock = null)
    {
        _runtime = runtime; _refiner = refiner; _options = options; Recipients = recipients;
        _recipient = selected ?? recipients.FirstOrDefault(); _autoRewrite = options.AutoRewrite;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public IReadOnlyList<VoiceRecipient> Recipients { get; private set; }
    internal void UpdateRecipients(IReadOnlyList<VoiceRecipient> recipients)
    {
        var previous = Recipient;
        // Keep the exact frozen selection. A restarted session appears as a separate choice.
        Recipients = previous is null ? recipients : new[] { previous }.Concat(recipients.Where(r => r.Name != previous.Name || !previous.IsValid())).ToList();
        Raise(nameof(Recipients)); Notify();
    }
    public VoiceRecipient? Recipient { get => _recipient; set { if (Set(ref _recipient, value)) { UserInteracted(); if (_contextWanted) PrepareContext(); Notify(); } } }
    public string Text { get => _text; set { if (Set(ref _text, value ?? "")) { UserInteracted(); Notify(); } } }
    public string Original => _original;
    public bool AutoRewrite { get => _autoRewrite; set { if (Set(ref _autoRewrite, value)) { UserInteracted(); if (value && CanRewrite) _ = RewriteAsync(); } } }
    public VoicePromptState State => _state;
    public bool IsListening => State is VoicePromptState.Starting or VoicePromptState.Listening;
    public bool IsBusy => State is VoicePromptState.Starting or VoicePromptState.Listening or VoicePromptState.Transcribing or VoicePromptState.Rewriting or VoicePromptState.Sending;
    public bool CanSelectRecipient => State is not (VoicePromptState.Sending or VoicePromptState.Sent or VoicePromptState.Cancelled);
    public bool CanEdit => !IsBusy && State == VoicePromptState.Ready;
    public bool CanRewrite => CanEdit && !string.IsNullOrWhiteSpace(Text);
    public bool CanRestore => CanEdit && Original.Length > 0 && Text != Original;
    public bool CanSend => CanEdit && !_sendAttempted && !string.IsNullOrWhiteSpace(Text) && Recipient?.IsValid() == true;
    public double Level => _level * 100;
    public string Error => _error;
    public bool HasError => Error.Length > 0;
    public string RecipientWarning => Recipient?.IsValid() == true ? "" : Loc.Get("voice.recipient.invalid");
    public string Status => Loc.Get(State switch { VoicePromptState.Starting => "voice.starting", VoicePromptState.Listening => "voice.listening", VoicePromptState.Transcribing => "voice.transcribing", VoicePromptState.Rewriting => "voice.rewriting", _ => "voice.review" });
    public string SendText => _countdown > 0 ? Loc.Format("voice.sendCountdown", _countdown) : Loc.Get("voice.send");
    public string SendAccessibleText => _countdown > 0 ? Loc.FormatCount("voice.sendCountdownAccessible", _countdown) : Loc.Get("voice.send");
    public bool HasCountdown => _countdown > 0;
    internal int Countdown => _countdown;
    internal event Action? Sent;

    private void Notify()
    {
        foreach (var name in new[] { nameof(State), nameof(CanSelectRecipient), nameof(IsListening), nameof(IsBusy), nameof(CanEdit), nameof(CanRewrite), nameof(CanRestore), nameof(CanSend), nameof(Level), nameof(Error), nameof(HasError), nameof(RecipientWarning), nameof(Status), nameof(SendText), nameof(SendAccessibleText), nameof(HasCountdown), nameof(Text), nameof(Original) }) Raise(name);
    }
    private bool Current(Run run, int generation) => !_disposed && _run == run && _generation == generation && !run.Cancel.IsCancellationRequested;
    private void SetText(string text) { _text = text; Raise(nameof(Text)); }
    public void UserInteracted() { _autoCancelled = true; _deadline = null; _countdown = 0; Raise(nameof(SendText)); Raise(nameof(SendAccessibleText)); Raise(nameof(HasCountdown)); }

    public async Task StartAsync()
    {
        if (_disposed) return;
        var generation = ++_generation;
        _run?.Cancel.Cancel(); _run?.PreviewCancel.Cancel();
        await _starts.WaitAsync();
        try
        {
            if (_disposed || generation != _generation) return;
            await EndRunAsync();
            if (_disposed || generation != _generation) return;
            _autoCancelled = false; _sendAttempted = false; _deadline = null; _countdown = 0;
            _error = ""; _original = ""; SetText(""); _level = 0;
            if (_runtime?.IsPrepared != true) { _run = new Run(); _error = Loc.Get("voice.error.prepare"); _state = VoicePromptState.Ready; Notify(); return; }
            var run = _run = new Run();
            _state = VoicePromptState.Starting; Notify();
            // While the user speaks, so the rewrite seldom waits for it.
            if (AutoRewrite) PrepareContext();
            run.Start = StartCoreAsync(run, generation);
            await run.Start;
        }
        finally { _starts.Release(); }
    }

    private async Task StartCoreAsync(Run run, int generation)
    {
        try
        {
            if (string.IsNullOrEmpty(_options.Device)) throw new InvalidOperationException(Loc.Get("voice.error.selectDevice"));
            var devices = await Task.Run(() => _runtime!.GetInputDevices(), run.Cancel.Token);
            if (!Current(run, generation)) return;
            var device = devices.FirstOrDefault(d => d.Id == _options.Device);
            if (device is null) throw new InvalidOperationException(Loc.Get("voice.error.deviceMissing"));
            run.Transcriber = _transcriber ??= _runtime!.CreateTranscriber(_options.Distro);
            run.Warm = WarmAsync(run);
            run.Capture = _runtime!.CreateCapture();
            await run.Capture.StartAsync(device.Id, run.Cancel.Token);
            if (!Current(run, generation)) return;
            run.Started = run.LastPreview = _clock(); _state = VoicePromptState.Listening; Notify();
        }
        catch (OperationCanceledException) when (run.Cancel.IsCancellationRequested) { }
        catch (Exception ex) { if (Current(run, generation)) { _error = ex.Message; _state = VoicePromptState.Ready; Notify(); } await ReleaseResourcesAsync(run); }
    }

    private static async Task WarmAsync(Run run)
    {
        try { await run.Transcriber!.WarmAsync(run.Cancel.Token); }
        catch (Exception ex) { run.WarmError = ex; }
    }

    /// <summary>Driven by a 100 ms UI timer. Previews never overlap and a stopped preview cannot overwrite the final text.</summary>
    public void Tick()
    {
        if (_disposed) return;
        if (_run is { } run && State == VoicePromptState.Listening)
        {
            _level = Math.Clamp(run.Capture?.Level ?? 0, 0, 1); Raise(nameof(Level));
            if (_clock() - run.Started >= TimeSpan.FromSeconds(120)) { _ = StopAsync(); return; }
            if (run.Preview.IsCompleted && _clock() - run.LastPreview >= TimeSpan.FromSeconds(1))
            {
                run.LastPreview = _clock(); run.Preview = PreviewAsync(run, _generation);
            }
        }
        if (_deadline is { } deadline)
        {
            if (!CanSend || HasError) UserInteracted();
            else { _countdown = Math.Max(0, (int)Math.Ceiling((deadline - _clock()).TotalSeconds)); if (_countdown == 0) _ = SendAsync(); }
        }
        Notify();
    }

    private async Task PreviewAsync(Run run, int generation)
    {
        try
        {
            await run.Warm;
            if (!Current(run, generation) || State != VoicePromptState.Listening || run.WarmError is not null) return;
            var samples = run.Capture!.Snapshot();
            if (samples.Length == 0) return;
            var text = await run.Transcriber!.TranscribeAsync(samples, run.PreviewCancel.Token);
            if (Current(run, generation) && State == VoicePromptState.Listening) SetText(text);
        }
        catch (OperationCanceledException) when (run.PreviewCancel.IsCancellationRequested) { }
        catch { /* The final pass reports inference errors; transient preview failure must not stop recording. */ }
        finally { run.LastPreview = _clock(); }
    }

    public Task StopAsync()
    {
        if (_run is not { } run || !IsListening) return _run?.Finish ?? Task.CompletedTask;
        _state = VoicePromptState.Transcribing; Notify();
        run.Finish = FinishAsync(run, _generation);
        return run.Finish;
    }

    private async Task FinishAsync(Run run, int generation)
    {
        try
        {
            await run.Start;
            if (!Current(run, generation) || run.Capture is null) return;
            _state = VoicePromptState.Transcribing; Notify();
            var samples = await run.Capture.StopAsync(run.Cancel.Token);
            await run.Warm;
            if (!Current(run, generation)) return;
            if (run.WarmError is not null) throw run.WarmError;
            // Most previews finish quickly. Let them finish without destroying the warm model;
            // a slow or stuck preview is still bounded and cancellation remains immediate.
            try { await run.Preview.WaitAsync(TimeSpan.FromSeconds(2), run.Cancel.Token); }
            catch (TimeoutException) { run.PreviewCancel.Cancel(); await run.Preview; }
            if (!Current(run, generation)) return;
            var text = await run.Transcriber!.TranscribeAsync(samples, run.Cancel.Token);
            if (!Current(run, generation)) return;
            _original = text; SetText(text); _state = VoicePromptState.Ready;
            if (string.IsNullOrWhiteSpace(text)) _error = Loc.Get("voice.error.empty");
            else if (AutoRewrite) await RewriteCoreAsync(run, generation);
            if (Current(run, generation)) ArmCountdown();
        }
        catch (OperationCanceledException) when (run.Cancel.IsCancellationRequested) { }
        catch (Exception ex) { if (Current(run, generation)) { _error = ex.Message; _state = VoicePromptState.Ready; } }
        finally { await ReleaseResourcesAsync(run); if (Current(run, generation)) { _level = 0; Notify(); } }
    }

    public Task RewriteAsync()
    {
        if (!CanRewrite || _run is not { } run) return Task.CompletedTask;
        UserInteracted(); run.Rewrite = RewriteCoreAsync(run, _generation); return run.Rewrite;
    }
    private async Task RewriteCoreAsync(Run run, int generation)
    {
        if (!_options.AccountAvailable) { _error = Loc.Get("voice.rewrite.accountMissing"); return; }
        if (_refiner is null) { _error = Loc.Get("voice.error.rewrite"); return; }
        _state = VoicePromptState.Rewriting; _error = ""; Notify();
        try
        {
            var text = Text;
            var context = await ContextForRewriteAsync(run.Cancel.Token);
            if (!Current(run, generation)) return;
            text = await _refiner.RewriteAsync(new(text, _options.Agent, _options.Model, _options.AccountDirectory, _options.Distro, context ?? ""), run.Cancel.Token);
            if (!Current(run, generation)) return;
            if (string.IsNullOrWhiteSpace(text)) _error = Loc.Get("voice.error.rewrite"); else SetText(text);
        }
        catch (OperationCanceledException) when (run.Cancel.IsCancellationRequested) { }
        catch (VoiceRewriteException ex) { if (Current(run, generation)) _error = Loc.Get(ex.MessageKey); }
        catch { if (Current(run, generation)) _error = Loc.Get("voice.error.rewrite"); }
        finally { if (Current(run, generation)) { _state = VoicePromptState.Ready; Notify(); } }
    }
    /// <summary>Starts building the selected recipient's context, replacing one for an earlier choice. Never for an invalid recipient.</summary>
    private void PrepareContext()
    {
        if (!_options.SendContext || _disposed) return;
        _contextWanted = true;
        _contextCancel?.Cancel();
        _contextCancel = null; _context = null;
        var recipient = _contextFor = Recipient;
        if (recipient?.Context is not { } build || !recipient.IsValid()) return;
        var cancel = _contextCancel = new CancellationTokenSource();
        _context = BuildContextAsync(build, cancel.Token);
    }
    private static async Task<string?> BuildContextAsync(Func<CancellationToken, Task<string?>> build, CancellationToken cancellation)
    {
        try { return await Task.Run(() => build(cancellation), cancellation); }
        catch { return null; /* Context is optional: a failed read rewrites as without it. */ }
    }
    /// <summary>The context for the current recipient, waited for at most <see cref="ContextWait"/>; null without one.</summary>
    private async Task<string?> ContextForRewriteAsync(CancellationToken cancellation)
    {
        if (!_options.SendContext || Recipient?.IsValid() != true) return null;
        if (_context is null || !ReferenceEquals(_contextFor, Recipient)) PrepareContext();
        if (_context is not { } building) return null;
        try
        {
            var context = await building.WaitAsync(ContextWait, cancellation);
            return string.IsNullOrWhiteSpace(context) || context.Length > VoiceContext.Budget ? null : context;
        }
        catch (TimeoutException) { return null; }
    }
    public void Restore() { if (!CanRestore) return; UserInteracted(); SetText(Original); _error = ""; Notify(); }
    private void ArmCountdown()
    {
        if (!_options.AutoSubmit || _autoCancelled || HasError || !CanSend) return;
        _countdown = VoiceAutoSubmitDelay.Normalize(_options.AutoSubmitSeconds); _deadline = _clock().AddSeconds(_countdown); Notify();
    }
    public Task<bool> SendAsync()
    {
        if (!CanSend || _run is null) return Task.FromResult(false);
        var recipient = Recipient!; var text = Text.Trim(); var generation = _generation; var run = _run;
        UserInteracted(); _sendAttempted = true; _state = VoicePromptState.Sending; Notify();
        var sending = SendCoreAsync(run, generation, recipient, text); run.Sending = sending; return sending;
    }
    private async Task<bool> SendCoreAsync(Run run, int generation, VoiceRecipient recipient, string text)
    {
        try
        {
            var sent = recipient.IsValid() && await recipient.Send(text, run.Cancel.Token);
            if (!Current(run, generation)) return false;
            if (sent) { _state = VoicePromptState.Sent; Notify(); Sent?.Invoke(); return true; }
            _error = Loc.Get("voice.error.send");
        }
        catch { if (!Current(run, generation)) return false; _error = Loc.Get("voice.error.send"); }
        // A failed/uncertain transport must never be retried automatically or by a repeated Enter.
        _state = VoicePromptState.Ready; Notify(); return false;
    }
    private static async Task ReleaseResourcesAsync(Run run)
    {
        if (run.Capture is { } capture) { run.Capture = null; try { await capture.DisposeAsync(); } catch { } }
    }
    private async Task EndRunAsync()
    {
        if (_run is not { } run) return;
        _run = null; run.Cancel.Cancel(); run.PreviewCancel.Cancel();
        await Task.WhenAll(run.Start, run.Warm, run.Preview, run.Finish, run.Rewrite, run.Sending);
        await ReleaseResourcesAsync(run); run.Cancel.Dispose(); run.PreviewCancel.Dispose();
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true; _generation++; UserInteracted(); _state = VoicePromptState.Cancelled; Notify();
        _contextCancel?.Cancel(); _contextCancel = null;
        await EndRunAsync();
        if (_transcriber is { } transcriber) { _transcriber = null; await transcriber.DisposeAsync(); }
    }

    internal void ShowSample(bool listening)
    {
        _original = Loc.Get("voice.sample.text"); SetText(_original); _state = listening ? VoicePromptState.Listening : VoicePromptState.Ready;
        _level = .58; if (!listening) ArmCountdown(); Notify();
    }
}
