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
    bool SendContext = false, bool AllowQuestions = false);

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
    private Task? _dispose;
    private bool _disposed, _sendAttempted, _autoCancelled;
    private DateTimeOffset? _deadline;
    private string _text = "", _original = "", _error = "";
    // The text in the box is the AI correction's result (#571): shown muted until the user changes or restores it.
    private bool _refined;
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
    // The clarifying dialogue (#568): the pending question, the answer being typed or recorded, and the earlier exchanges.
    private string _question = "", _answer = "";
    private readonly List<VoiceExchange> _history = [];
    // Whether automatic sending was still live when the first question paused it; answering resumes it.
    private bool _resumeCountdown;
    // A spoken correction of the text (#572): whether one is being recorded or applied, and its preview or final words.
    private bool _correcting;
    private string _correction = "", _notice = "";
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
        /// <summary>This recording answers the pending question (#568); it never replaces the prompt text.</summary>
        internal bool Answer;
        /// <summary>This recording corrects the existing text (#572); its preview shows on its own line, never in the text.</summary>
        internal bool Correction;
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
    public VoiceRecipient? Recipient { get => _recipient; set { if (Set(ref _recipient, value)) { UserInteracted(); _resumeCountdown = false; if (_contextWanted) PrepareContext(); Notify(); } } }
    public string Text { get => _text; set { if (Set(ref _text, value ?? "")) { UserInteracted(); _resumeCountdown = false; _refined = false; Notify(); } } }
    /// <summary>The box holds the AI correction's result as it came (#571): the text shows in the muted colour until it is edited or restored.</summary>
    public bool IsRefined => _refined && State == VoicePromptState.Ready && !HasQuestion;
    /// <summary>Said in words beside the colour (#571): the box's accessible help text while the text is the correction's.</summary>
    public string TextHelp => IsRefined ? Loc.Get("voice.refined") : "";
    /// <summary>The correction's pending clarifying question (#568), empty without one.</summary>
    public string Question => _question;
    public bool HasQuestion => _question.Length > 0;
    public string QuestionLabel => Loc.Format("voice.question.label", _history.Count + 1, VoicePromptRefiner.MaxQuestions);
    /// <summary>The typed answer, or the preview of a recorded one. Typing here does not edit the prompt.</summary>
    public string Answer { get => _answer; set { if (Set(ref _answer, value ?? "")) Raise(nameof(CanAnswer)); } }
    public bool CanAnswer => HasQuestion && CanEdit && !string.IsNullOrWhiteSpace(Answer) && _run is not null;
    public bool CanSkipQuestion => HasQuestion && CanEdit;
    public string AgainText => Loc.Get(HasQuestion ? "voice.question.voice" : WillCorrect ? "voice.correction.again" : "voice.again");
    /// <summary>The next recording corrects the text (#572): it is not empty and no question waits for an answer.</summary>
    private bool WillCorrect => !HasQuestion && !string.IsNullOrWhiteSpace(Text);
    /// <summary>A spoken correction is being recorded or applied (#572); <see cref="CorrectionLine"/> shows its words.</summary>
    public bool HasCorrection => _correcting;
    public string CorrectionLine => Loc.Format("voice.correction.line", _correction.Length > 0 ? _correction : "…");
    internal string CorrectionText => _correction;
    /// <summary>A neutral note for the status line, e.g. that a correction was appended instead of applied (#572).</summary>
    internal string Notice => _notice;
    public bool CanClear => CanEdit && (Text.Length > 0 || Original.Length > 0 || HasQuestion);
    internal IReadOnlyList<VoiceExchange> History => _history;
    public string Original => _original;
    public bool AutoRewrite { get => _autoRewrite; set { if (Set(ref _autoRewrite, value)) { UserInteracted(); if (value && CanRewrite) _ = RewriteAsync(); } } }
    public VoicePromptState State => _state;
    public bool IsListening => State is VoicePromptState.Starting or VoicePromptState.Listening;
    public bool IsBusy => State is VoicePromptState.Starting or VoicePromptState.Listening or VoicePromptState.Transcribing or VoicePromptState.Rewriting or VoicePromptState.Sending;
    public bool CanSelectRecipient => State is not (VoicePromptState.Sending or VoicePromptState.Sent or VoicePromptState.Cancelled);
    public bool CanEdit => !IsBusy && State == VoicePromptState.Ready;
    public bool CanRewrite => CanEdit && !HasQuestion && !string.IsNullOrWhiteSpace(Text);
    public bool CanRestore => CanEdit && Original.Length > 0 && Text != Original;
    public bool CanSend => CanEdit && !_sendAttempted && !string.IsNullOrWhiteSpace(Text) && Recipient?.IsValid() == true;
    public double Level => _level * 100;
    public string Error => _error;
    public bool HasError => Error.Length > 0;
    public string RecipientWarning => Recipient?.IsValid() == true ? "" : Loc.Get("voice.recipient.invalid");
    public string Status => State == VoicePromptState.Ready && !HasQuestion && _notice.Length > 0 ? _notice : IsRefined ? Loc.Get("voice.refined") : Loc.Get(State switch
    {
        VoicePromptState.Starting => "voice.starting",
        VoicePromptState.Listening => HasQuestion ? "voice.question.listening" : _correcting ? "voice.correction.listening" : "voice.listening",
        VoicePromptState.Transcribing => "voice.transcribing",
        VoicePromptState.Rewriting => _correcting ? "voice.correction.rewriting" : "voice.rewriting",
        _ => HasQuestion ? "voice.question.status" : "voice.review",
    });
    public string SendText => _countdown > 0 ? Loc.Format("voice.sendCountdown", _countdown) : Loc.Get("voice.send");
    public string SendAccessibleText => _countdown > 0 ? Loc.FormatCount("voice.sendCountdownAccessible", _countdown) : Loc.Get("voice.send");
    public bool HasCountdown => _countdown > 0;
    internal int Countdown => _countdown;
    internal event Action? Sent;

    private void Notify()
    {
        foreach (var name in new[] { nameof(State), nameof(CanSelectRecipient), nameof(IsListening), nameof(IsBusy), nameof(CanEdit), nameof(CanRewrite), nameof(CanRestore), nameof(CanSend), nameof(Level), nameof(Error), nameof(HasError), nameof(RecipientWarning), nameof(Status), nameof(SendText), nameof(SendAccessibleText), nameof(HasCountdown), nameof(Text), nameof(Original), nameof(Question), nameof(HasQuestion), nameof(QuestionLabel), nameof(Answer), nameof(CanAnswer), nameof(CanSkipQuestion), nameof(AgainText), nameof(HasCorrection), nameof(CorrectionLine), nameof(CanClear), nameof(IsRefined), nameof(TextHelp) }) Raise(name);
    }
    private bool Current(Run run, int generation) => !_disposed && _run == run && _generation == generation && !run.Cancel.IsCancellationRequested;
    private void SetText(string text) { _text = text; Raise(nameof(Text)); }
    private void SetAnswer(string text) { _answer = text; Raise(nameof(Answer)); }
    public void UserInteracted() { _autoCancelled = true; _deadline = null; _countdown = 0; Raise(nameof(SendText)); Raise(nameof(SendAccessibleText)); Raise(nameof(HasCountdown)); }

    public async Task StartAsync()
    {
        if (_disposed) return;
        // Decided from the state the user saw when pressing: a start that interrupts busy work records a new prompt.
        var correctable = State == VoicePromptState.Ready && WillCorrect;
        var generation = ++_generation;
        Cancel(_run);
        await _starts.WaitAsync();
        try
        {
            if (_disposed || generation != _generation) return;
            await EndRunAsync();
            if (_disposed || generation != _generation) return;
            // While a question waits, the next recording is its answer (#568): the prompt text and the dialogue stay.
            // Otherwise, with text already reviewed in the box, it is a spoken correction of that text (#572); it never
            // replaces the text while the user speaks. An empty box (or a start while busy) records a new prompt.
            var answering = HasQuestion;
            var correcting = !answering && correctable;
            _sendAttempted = false; _deadline = null; _countdown = 0; _error = ""; _notice = ""; _level = 0;
            // An answer keeps a correction the question is about (#568, #572); anything else starts afresh.
            if (!answering) EndCorrection();
            if (answering) SetAnswer("");
            // A correction cancels a running countdown like any interaction, and arms a new one once it is applied.
            else if (correcting) { _autoCancelled = false; EndDialogue(); }
            else { _autoCancelled = false; _original = ""; SetText(""); EndDialogue(); }
            if (_runtime?.IsPrepared != true) { _run = new Run { Answer = answering }; _error = Loc.Get("voice.error.prepare"); _state = VoicePromptState.Ready; Notify(); return; }
            var run = _run = new Run { Answer = answering, Correction = correcting };
            if (correcting) _correcting = true;
            _state = VoicePromptState.Starting; Notify();
            // While the user speaks, so the rewrite seldom waits for it.
            if (AutoRewrite && !answering) PrepareContext();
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
        catch (Exception ex) { if (Current(run, generation)) { _error = ex.Message; _state = VoicePromptState.Ready; if (run.Correction) EndCorrection(); Notify(); } await ReleaseResourcesAsync(run); }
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
            if (Current(run, generation) && State == VoicePromptState.Listening)
            {
                if (run.Answer) SetAnswer(text);
                else if (run.Correction) { _correction = text.Trim(); Raise(nameof(CorrectionLine)); }
                else SetText(text);
            }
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
            if (run.Answer)
            {
                SetAnswer(text); _state = VoicePromptState.Ready;
                if (string.IsNullOrWhiteSpace(text)) _error = Loc.Get("voice.error.empty");
                else if (HasQuestion) await ContinueDialogueAsync(run, generation, text.Trim());
                return;
            }
            if (run.Correction)
            {
                _state = VoicePromptState.Ready;
                var spoken = text.Trim();
                if (spoken.Length > VoicePromptRefiner.CorrectionLimit) spoken = spoken[..VoicePromptRefiner.CorrectionLimit];
                if (spoken.Length == 0) { EndCorrection(); _error = Loc.Get("voice.error.empty"); }
                else
                {
                    _correction = spoken;
                    // Without automatic correction the words are kept at the end of the text for the user to apply.
                    if (AutoRewrite) await RewriteCoreAsync(run, generation);
                    else AppendCorrection();
                }
                if (Current(run, generation)) ArmCountdown();
                return;
            }
            _original = text; SetText(text); _refined = false; _state = VoicePromptState.Ready;
            if (string.IsNullOrWhiteSpace(text)) _error = Loc.Get("voice.error.empty");
            else if (AutoRewrite) await RewriteCoreAsync(run, generation);
            if (Current(run, generation)) ArmCountdown();
        }
        catch (OperationCanceledException) when (run.Cancel.IsCancellationRequested) { }
        // A failed correction recording leaves the text as it was; there are no words to keep.
        catch (Exception ex) { if (Current(run, generation)) { _error = ex.Message; _state = VoicePromptState.Ready; if (run.Correction && !HasQuestion) EndCorrection(); } }
        finally { await ReleaseResourcesAsync(run); if (Current(run, generation)) { _level = 0; Notify(); } }
    }

    public Task RewriteAsync()
    {
        if (!CanRewrite || _run is not { } run) return Task.CompletedTask;
        UserInteracted(); run.Rewrite = RewriteCoreAsync(run, _generation); return run.Rewrite;
    }
    private async Task RewriteCoreAsync(Run run, int generation)
    {
        if (!_options.AccountAvailable) { _error = Loc.Get("voice.rewrite.accountMissing"); EndDialogue(); AppendCorrection(); Notify(); return; }
        if (_refiner is null) { _error = Loc.Get("voice.error.rewrite"); EndDialogue(); AppendCorrection(); Notify(); return; }
        _state = VoicePromptState.Rewriting; _error = ""; _notice = ""; Notify();
        var text = Text;
        try
        {
            var questionsLeft = _options.AllowQuestions ? Math.Max(0, VoicePromptRefiner.MaxQuestions - _history.Count) : 0;
            var history = _history.ToArray();
            var context = await ContextForRewriteAsync(run.Cancel.Token);
            if (!Current(run, generation)) return;
            var result = await _refiner.RewriteAsync(new(text, _options.Agent, _options.Model, _options.AccountDirectory, _options.Distro, context ?? "",
                questionsLeft, history.Length > 0 ? history : null, _correcting ? _correction : ""), run.Cancel.Token);
            if (!Current(run, generation)) return;
            if (result.IsQuestion && questionsLeft > 0) { AskQuestion(result.Question); return; }
            // A prompt ends the dialogue. A question beyond the limit or a malformed dialogue reply leaves the text unchanged (#581).
            EndDialogue();
            if (result.IsQuestion || result.IsUnchanged) { _resumeCountdown = false; UserInteracted(); AppendCorrection(); return; }
            if (string.IsNullOrWhiteSpace(result.Text)) { _error = Loc.Get("voice.error.rewrite"); AppendCorrection(); }
            else
            {
                // An applied correction (#572): Original restores the text as it was before the correction.
                if (_correcting) { _original = text; EndCorrection(); }
                SetText(result.Text); _refined = true;
            }
        }
        catch (OperationCanceledException) when (run.Cancel.IsCancellationRequested) { }
        catch (VoiceRewriteException ex) { if (Current(run, generation)) { _error = Loc.Get(ex.MessageKey); AppendCorrection(); } }
        catch { if (Current(run, generation)) { _error = Loc.Get("voice.error.rewrite"); AppendCorrection(); } }
        // A failed round ends the dialogue too; the text stays as it was (with an unapplied correction kept at its end).
        finally { if (Current(run, generation)) { if (!HasQuestion) { _history.Clear(); if (_correcting) AppendCorrection(); } _state = VoicePromptState.Ready; Notify(); } }
    }
    /// <summary>
    /// Keeps a correction that could not be applied (#572): its words go on a new last line so nothing is lost, the status
    /// line says so, and automatic sending stays off for this text. Original restores the text before the correction.
    /// </summary>
    private void AppendCorrection()
    {
        if (!_correcting) return;
        var correction = _correction; EndCorrection();
        if (correction.Length == 0) return;
        _original = Text; SetText(Text.TrimEnd() + "\n" + correction); _refined = false; _notice = Loc.Get("voice.correction.appended");
    }
    private void EndCorrection() { _correcting = false; _correction = ""; }
    /// <summary>Shows a clarifying question and pauses automatic sending until the dialogue ends (#568).</summary>
    private void AskQuestion(string question)
    {
        if (_history.Count == 0) _resumeCountdown = _options.AutoSubmit && !_autoCancelled;
        _question = question.Trim(); SetAnswer(""); _deadline = null; _countdown = 0;
    }
    private void EndDialogue() { _question = ""; _answer = ""; _history.Clear(); }
    /// <summary>Sends a typed answer back to the correction with the earlier exchanges.</summary>
    public Task AnswerAsync()
    {
        if (!CanAnswer || _run is not { } run) return Task.CompletedTask;
        run.Rewrite = ContinueDialogueAsync(run, _generation, Answer.Trim()); return run.Rewrite;
    }
    private async Task ContinueDialogueAsync(Run run, int generation, string answer)
    {
        _history.Add(new(_question, answer.Length > VoicePromptRefiner.AnswerLimit ? answer[..VoicePromptRefiner.AnswerLimit] : answer));
        _question = ""; SetAnswer("");
        await RewriteCoreAsync(run, generation);
        if (Current(run, generation) && !HasQuestion) ResumeCountdown();
    }
    /// <summary>Drops the pending question and keeps the text as it is; Send was available all along.</summary>
    public void SkipQuestion()
    {
        if (!CanSkipQuestion) return;
        // A skipped question about a correction keeps the correction's words at the end of the text (#572).
        EndDialogue(); _error = ""; AppendCorrection(); ResumeCountdown(); Notify();
    }
    private void ResumeCountdown()
    {
        if (!_resumeCountdown) return;
        _resumeCountdown = false; _autoCancelled = false; ArmCountdown();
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
    public void Restore() { if (!CanRestore) return; UserInteracted(); SetText(Original); _refined = false; _resumeCountdown = false; _error = ""; _notice = ""; Notify(); }
    /// <summary>Start over (#572): empties the box so the next recording is a new prompt instead of a correction.</summary>
    public void Clear()
    {
        if (!CanClear) return;
        UserInteracted(); _resumeCountdown = false; EndDialogue(); EndCorrection();
        _original = ""; SetText(""); _refined = false; _error = ""; _notice = ""; Notify();
    }
    private void ArmCountdown()
    {
        if (!_options.AutoSubmit || _autoCancelled || HasError || HasQuestion || _notice.Length > 0 || !CanSend) return;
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
    private static void Cancel(Run? run)
    {
        if (run is null) return;
        try { run.Cancel.Cancel(); } catch (ObjectDisposedException) { }
        try { run.PreviewCancel.Cancel(); } catch (ObjectDisposedException) { }
    }
    private async Task EndRunAsync()
    {
        if (_run is not { } run) return;
        _run = null; Cancel(run);
        await Task.WhenAll(run.Start, run.Warm, run.Preview, run.Finish, run.Rewrite, run.Sending);
        await ReleaseResourcesAsync(run); run.Cancel.Dispose(); run.PreviewCancel.Dispose();
    }
    public ValueTask DisposeAsync()
    {
        if (_dispose is { } disposing) return new(disposing);
        _disposed = true; _generation++; _autoCancelled = true; _deadline = null; _countdown = 0; _state = VoicePromptState.Cancelled;
        _contextCancel?.Cancel(); _contextCancel = null;
        Cancel(_run);
        _dispose = DisposeCoreAsync();
        Notify();
        return new(_dispose);
    }
    private async Task DisposeCoreAsync()
    {
        await _starts.WaitAsync();
        try
        {
            await EndRunAsync();
            if (_transcriber is { } transcriber) { _transcriber = null; await transcriber.DisposeAsync(); }
        }
        finally { _starts.Release(); }
    }

    internal void ShowSample(bool listening, bool question = false, bool correction = false)
    {
        _original = Loc.Get(question ? "voice.sample.ambiguous" : "voice.sample.text"); SetText(_original); _refined = !listening && !question && !correction; _state = listening || correction ? VoicePromptState.Listening : VoicePromptState.Ready;
        if (correction) { _correcting = true; _correction = Loc.Get("voice.sample.correction"); }
        if (question) { _run ??= new Run(); AskQuestion(Loc.Get("voice.sample.question")); SetAnswer(Loc.Get("voice.sample.answer")); }
        _level = .58; if (!listening) ArmCountdown(); Notify();
    }
}
