namespace BoosterAI;

internal enum VoicePromptState { Ready, Starting, Listening, Transcribing, Rewriting, Sending, Sent, Cancelled }
/// <summary>The voice area's tone (#590): the card's colour follows it, from the theme's tokens.</summary>
internal enum VoiceTone { Neutral, Question, Recording, Busy, Done, Warning, Error }
/// <summary>What the voice area's round microphone button does now (#590).</summary>
internal enum VoiceMicAction { Record, Correct, Answer, Stop, None }

/// <summary>One bar of the voice area's level meter (#590); <see cref="Height"/> in pixels, at most <see cref="VoicePromptViewModel.LevelBarMax"/>.</summary>
internal sealed class VoiceLevelBar : Observable
{
    private double _height = VoicePromptViewModel.LevelBarMin;
    public double Height { get => _height; set => Set(ref _height, value); }
}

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

/// <summary>
/// The popup's settings. <paramref name="Rewrite"/> is Röstförbättring (#665): off, the popup offers no AI improvement at all
/// (no Förbättra button or menu, no automatic improvement, and a spoken correction is kept at the end of the text).
/// </summary>
internal sealed record VoicePromptOptions(string Device, string Distro, bool AutoRewrite, bool AutoSubmit,
    string Agent, string Model, string AccountDirectory, bool AccountAvailable = true, int AutoSubmitSeconds = VoiceAutoSubmitDelay.DefaultSeconds,
    bool SendContext = false, bool AllowQuestions = false, string PushToTalkKey = "F8", string SpeechModel = VoiceSpeechModels.DefaultId,
    bool Rewrite = true, string Effort = Catalog.StandardEffort);

/// <summary>One dialog owns capture, previews and rewrite. All state changes run on the UI context; inference is serial.</summary>
internal sealed class VoicePromptViewModel : Observable, IAsyncDisposable
{
    private readonly IVoiceRuntime? _runtime;
    private readonly IVoicePromptRefiner? _refiner;
    private VoicePromptOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private Run? _run;
    private IVoiceTranscriber? _transcriber;
    private int _generation;
    private readonly SemaphoreSlim _starts = new(1, 1);
    private Task? _dispose;
    private bool _disposed, _sendAttempted, _autoCancelled, _updatingRecipients;
    /// <summary>What first stopped automatic sending for the current text (#610), shown in the footer so it never just fails to start.</summary>
    private VoiceAutoStop _autoStop;
    private DateTimeOffset? _deadline;
    private string _text = "", _original = "", _error = "";
    // Which step failed (record, empty, rewrite, send): the voice area's heading for the error (#590).
    private string _errorKind = "";
    // The text in the box is a result that just landed (a transcription or an AI correction) and is unchanged since (#590):
    // the voice area says it is ready to send, and shows a check for a moment from _doneAt.
    private bool _fresh;
    private DateTimeOffset _doneAt = DateTimeOffset.MinValue;
    // The two versions of the text that the Original | AI toggle switches between (#591): _original (the transcript, or the text
    // before an applied correction) and _other (the AI correction's result, or the user's own change). _otherIsAi: _other is the
    // AI result as it came. _showingOriginal: the box shows _original. Switching never loses either text: an edit updates the
    // version on show (an edit of the original becomes the other version, so the original stays as it came).
    private string _other = "";
    private bool _otherIsAi, _showingOriginal = true;
    // A short receipt in the voice area (#591), e.g. "Tömd" or "Original visas", until _receiptUntil.
    private string _receipt = "";
    private DateTimeOffset _receiptUntil;
    internal static readonly TimeSpan ReceiptTime = TimeSpan.FromSeconds(2.5);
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
        _recipient = selected ?? recipients.FirstOrDefault(); _autoRewrite = options.Rewrite && options.AutoRewrite;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public IReadOnlyList<VoiceRecipient> Recipients { get; private set; }
    internal void UpdateRecipients(IReadOnlyList<VoiceRecipient> recipients)
    {
        var previous = Recipient;
        ForgetValidity();
        // Keep the exact frozen selection. A restarted session appears as a separate choice.
        _updatingRecipients = true;
        try
        {
            Recipients = previous is null ? recipients : new[] { previous }.Concat(recipients.Where(r => r.Name != previous.Name || !previous.IsValid())).ToList();
            Raise(nameof(Recipients));
            // Replacing ItemsSource can make ComboBox transiently clear SelectedItem; restore the frozen selection without counting it as user interaction.
            if (!ReferenceEquals(_recipient, previous)) { _recipient = previous; Raise(nameof(Recipient)); }
        }
        finally { _updatingRecipients = false; }
        Notify();
    }
    public VoiceRecipient? Recipient
    {
        get => _recipient;
        set
        {
            if (!Set(ref _recipient, value) || _updatingRecipients) return;
            ForgetValidity();
            UserInteracted(VoiceAutoStop.Recipient); _resumeCountdown = false; if (_contextWanted) PrepareContext(); Notify();
        }
    }
    public string Text
    {
        get => _text;
        set
        {
            if (!Set(ref _text, value ?? "")) return;
            UserInteracted(VoiceAutoStop.Edit); _resumeCountdown = false; _fresh = false;
            // The edited text becomes the current version (#591); the original stays as it came.
            if (_showingOriginal && _original.Length > 0) { _showingOriginal = false; }
            if (!_showingOriginal) { _other = _text; _otherIsAi = false; }
            Notify();
        }
    }
    /// <summary>The box shows the AI correction's result as it came (#571, #591): the toolbar's badge says so.</summary>
    public bool IsRefined => !_showingOriginal && _otherIsAi && State == VoicePromptState.Ready && !HasQuestion;
    /// <summary>Two versions to switch between (#591): the original and the AI result or a change; hidden while busy or with one version.</summary>
    public bool HasVersions => CanEdit && _original.Length > 0 && _other.Length > 0 && _other != _original;
    /// <summary>The toggle's Original side. Setting it true shows the original, false the other version.</summary>
    public bool ShowsOriginal { get => _showingOriginal; set { if (value) Restore(); else ShowOther(); } }
    public bool ShowsOther { get => !_showingOriginal; set { if (value) ShowOther(); else Restore(); } }
    /// <summary>The toggle's second side: "AI" for the correction's result as it came, otherwise "Ändrad".</summary>
    public string OtherLabel => Loc.Get(_otherIsAi ? "voice.version.ai" : "voice.version.changed");
    public string Receipt => _receipt;
    public bool HasReceipt => _receipt.Length > 0 && !IsListening;
    /// <summary>Raised when new text lands in the box (a transcript, an AI result, a switched version, an appended correction); the card flashes.</summary>
    internal event Action? TextLanded;
    private void Landed() => TextLanded?.Invoke();
    private void ShowReceipt(string key) { _receipt = Loc.Get(key); _receiptUntil = _clock() + ReceiptTime; }
    /// <summary>Starts a new text: the given transcript is the original and the only version.</summary>
    private void ResetVersions(string original) { _original = original; _other = ""; _otherIsAi = false; _showingOriginal = true; }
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
    /// <summary>The next recording corrects the text (#572): it is not empty and no question waits for an answer.</summary>
    private bool WillCorrect => !HasQuestion && !string.IsNullOrWhiteSpace(Text);
    /// <summary>A spoken correction is being recorded or applied (#572); <see cref="Quote"/> shows its words.</summary>
    public bool HasCorrection => _correcting;
    internal string CorrectionText => _correction;
    /// <summary>A neutral note for the status line, e.g. that a correction was appended instead of applied (#572).</summary>
    internal string Notice => _notice;
    public bool CanClear => CanEdit && (Text.Length > 0 || Original.Length > 0 || HasQuestion);
    internal IReadOnlyList<VoiceExchange> History => _history;
    public string Original => _original;
    public bool AutoRewrite
    {
        get => _autoRewrite;
        set
        {
            if (!_options.Rewrite || !Set(ref _autoRewrite, value)) return;
            UserInteracted(); ShowReceipt(value ? "voice.receipt.autoOn" : "voice.receipt.autoOff"); Notify();
            if (value && CanRewrite) _ = RewriteAsync();
        }
    }
    public VoicePromptState State => _state;
    public bool IsListening => State is VoicePromptState.Starting or VoicePromptState.Listening;
    public bool IsBusy => State is VoicePromptState.Starting or VoicePromptState.Listening or VoicePromptState.Transcribing or VoicePromptState.Rewriting or VoicePromptState.Sending;
    public bool CanSelectRecipient => State is not (VoicePromptState.Sending or VoicePromptState.Sent or VoicePromptState.Cancelled);
    public bool CanEdit => !IsBusy && State == VoicePromptState.Ready;
    /// <summary>Röstförbättring is on (#665): the popup shows the AI improvement at all.</summary>
    public bool RewriteEnabled => _options.Rewrite;
    public bool CanRewrite => RewriteEnabled && CanEdit && !HasQuestion && !string.IsNullOrWhiteSpace(Text);
    /// <summary>Original can be shown: there are two versions and the other one is on show.</summary>
    public bool CanRestore => HasVersions && !_showingOriginal;
    public bool CanShowOther => HasVersions && _showingOriginal;
    /// <summary>The split Förbättra button shows with text to refine; without, only its menu (the automatic setting) shows.</summary>
    public bool ShowsRewriteMenuOnly => RewriteEnabled && CanEdit && !CanRewrite;
    public bool CanSend => CanEdit && !_sendAttempted && !string.IsNullOrWhiteSpace(Text) && RecipientValid();
    public double Level => _level * 100;
    public string Error => _error;
    public bool HasError => Error.Length > 0;
    /// <summary>Called with "base" when the user continues with the installed Base after the chosen model was missing (#611).</summary>
    internal Action<string>? ModelChosen { get; set; }
    private bool CanUseInstalledBase(string missingModelId) =>
        missingModelId != VoiceSpeechModels.BaseId && _runtime?.IsModelPrepared(VoiceSpeechModels.BaseId) == true;
    /// <summary>The missing-model error offers the installed Base (#611); never a silent fallback.</summary>
    private bool _sampleBase;
    public bool CanUseBase => _sampleBase || HasError && _errorKind == "model" && State == VoicePromptState.Ready && CanUseInstalledBase(VoiceSpeechModels.Normalize(_options.SpeechModel));
    public async Task UseInstalledBaseAsync()
    {
        if (!CanUseBase) return;
        _options = _options with { SpeechModel = VoiceSpeechModels.BaseId };
        ModelChosen?.Invoke(VoiceSpeechModels.BaseId);
        _error = ""; _errorKind = ""; Notify();
        await StartAsync();
    }
    private void Fail(string kind, string message) { _error = message; _errorKind = kind; _fresh = false; }
    public string RecipientWarning => RecipientValid() ? "" : Loc.Get("voice.recipient.invalid");
    private VoiceRecipient? _validityFor;
    private bool _validity;
    /// <summary>How often the selected recipient's files were read for its validity (#612); tests count it.</summary>
    internal int ValidityReads { get; private set; }
    private DateTimeOffset _validityAt;
    private static readonly TimeSpan ValidityInterval = TimeSpan.FromMilliseconds(500);
    /// <summary>Bindings share a check of the recipient's log and screen files. Sending still checks afresh.</summary>
    private bool RecipientValid()
    {
        var recipient = Recipient;
        if (recipient is null) return false;
        if (!ReferenceEquals(_validityFor, recipient))
        {
            ValidityReads++;
            _validity = recipient.IsValid();
            _validityAt = _clock();
            _validityFor = recipient;
        }
        return _validity;
    }
    private void ForgetValidity() => _validityFor = null;
    /// <summary>How long a recording may run (#590 shows it as <c>m:ss / 2:00</c>); the capture enforces the same limit.</summary>
    internal static TimeSpan MaxRecording => TimeSpan.FromSeconds(VoiceAudioBuffer.MaxSeconds);
    /// <summary>The last seconds of a recording in which the voice area warns that it is about to stop.</summary>
    internal const int EndingSoonSeconds = 15;
    internal const double LevelBarMin = 3, LevelBarMax = 22;
    internal const int LevelBarCount = 28;
    /// <summary>How long the check shows on the microphone button after a result lands, before it turns back into the microphone.</summary>
    internal static readonly TimeSpan DoneMarkTime = TimeSpan.FromSeconds(1.6);
    private readonly VoiceLevelBar[] _bars = Enumerable.Range(0, LevelBarCount).Select(_ => new VoiceLevelBar()).ToArray();
    /// <summary>The level meter's recent history, oldest first; it moves left by one bar per timer tick while listening.</summary>
    public IReadOnlyList<VoiceLevelBar> LevelBars => _bars;
    public string PushToTalkKey => _options.PushToTalkKey;
    /// <summary>Seconds recorded so far; 0 unless listening.</summary>
    public int Elapsed => State == VoicePromptState.Listening && _run is { } run && run.Started != default
        ? (int)Math.Clamp((_clock() - run.Started).TotalSeconds, 0, MaxRecording.TotalSeconds) : 0;
    public string ElapsedText => $"{Clock(Elapsed)} / {Clock((int)MaxRecording.TotalSeconds)}";
    private static string Clock(int seconds) => $"{seconds / 60}:{seconds % 60:00}";
    public bool IsEndingSoon => State == VoicePromptState.Listening && MaxRecording.TotalSeconds - Elapsed <= EndingSoonSeconds;
    /// <summary>The voice area's tone: an error, recording, busy, a warning note, a question, a fresh result or neutral.</summary>
    internal VoiceTone Tone => State switch
    {
        VoicePromptState.Starting or VoicePromptState.Listening => VoiceTone.Recording,
        VoicePromptState.Transcribing or VoicePromptState.Rewriting or VoicePromptState.Sending => VoiceTone.Busy,
        VoicePromptState.Sent => VoiceTone.Done,
        _ when HasError => VoiceTone.Error,
        _ when HasQuestion => VoiceTone.Question,
        _ when _notice.Length > 0 => VoiceTone.Warning,
        _ when _fresh => VoiceTone.Done,
        _ => VoiceTone.Neutral,
    };
    public bool IsDone => Tone == VoiceTone.Done;
    public bool IsErrorTone => Tone == VoiceTone.Error;
    public bool IsWarningTone => Tone is VoiceTone.Warning or VoiceTone.Error;
    /// <summary>What the microphone button does: stop while listening, otherwise record a prompt, a correction or an answer.</summary>
    internal VoiceMicAction MicAction => IsListening ? VoiceMicAction.Stop : !CanEdit ? VoiceMicAction.None
        : HasQuestion ? VoiceMicAction.Answer : WillCorrect ? VoiceMicAction.Correct : VoiceMicAction.Record;
    public bool CanUseMic => MicAction != VoiceMicAction.None;
    public bool ShowsStop => MicAction == VoiceMicAction.Stop;
    public bool ShowsSpinner => State is VoicePromptState.Transcribing or VoicePromptState.Rewriting or VoicePromptState.Sending;
    /// <summary>The check on the button, for a moment after a result lands (the timer turns it back into the microphone).</summary>
    public bool ShowsDoneMark => State == VoicePromptState.Sent || IsDone && State == VoicePromptState.Ready && _clock() - _doneAt < DoneMarkTime;
    /// <summary>An error adds a badge to the button; the microphone stays, since a click records again.</summary>
    public bool ShowsErrorMark => IsErrorTone && State == VoicePromptState.Ready;
    public bool ShowsMicrophone => !ShowsStop && !ShowsSpinner && !ShowsDoneMark;
    /// <summary>An empty box: the button is the window's main action (filled with the accent) until there is text to review.</summary>
    public bool IsMicProminent => MicAction == VoiceMicAction.Record && string.IsNullOrWhiteSpace(Text) && !HasError;
    /// <summary>The button's accessible name and tooltip, after what it does now.</summary>
    public string MicName => MicAction switch
    {
        VoiceMicAction.Stop => Loc.Get("voice.stop"),
        VoiceMicAction.Answer => Loc.Get("voice.question.voice"),
        VoiceMicAction.Correct => Loc.Get("voice.correction.again"),
        VoiceMicAction.Record => Loc.Get("voice.record"),
        _ => Status,
    };
    /// <summary>The voice area's heading (a live region); see the state table in #589.</summary>
    public string Status => State switch
    {
        VoicePromptState.Starting => Loc.Get("voice.starting"),
        VoicePromptState.Listening => Loc.Get(HasQuestion ? "voice.question.listening" : _correcting ? "voice.correction.listening" : "voice.listening"),
        VoicePromptState.Transcribing => Loc.Get("voice.transcribing"),
        VoicePromptState.Rewriting => Loc.Get(_correcting ? "voice.correction.rewriting" : "voice.rewriting"),
        VoicePromptState.Sending => Loc.Get("voice.sending"),
        VoicePromptState.Sent => Loc.Format("voice.sent.to", Recipient?.Name ?? ""),
        _ when HasError => Loc.Get("voice.error.title." + (_errorKind.Length > 0 ? _errorKind : "record")),
        _ when HasQuestion => Loc.Get("voice.question.voice"),
        _ when _notice.Length > 0 => Loc.Get("voice.correction.appended.title"),
        _ when _fresh => Loc.Get(IsRefined ? "voice.refined" : "voice.done"),
        _ => Loc.Get(WillCorrect ? "voice.correction.again" : "voice.ready"),
    };
    /// <summary>The line under the heading: the push-to-talk key, the error or note in full, or what happens now.</summary>
    public string StatusDetail => State switch
    {
        VoicePromptState.Starting or VoicePromptState.Listening => Loc.Format(IsEndingSoon ? "voice.listening.endingSoon" : "voice.listening.detail", PushToTalkKey, Clock((int)MaxRecording.TotalSeconds)),
        VoicePromptState.Transcribing => _correcting ? "" : Loc.Get("voice.transcribing.detail"),
        VoicePromptState.Rewriting => _correcting ? "" : Loc.Format("voice.rewriting.detail", Loc.Display("llm", _options.Agent)),
        VoicePromptState.Sending => Recipient?.DisplayName ?? "",
        VoicePromptState.Sent => "",
        // A correction that could not be applied because of the error says so too (#572): its words are at the end of the text.
        _ when HasError => _notice.Length > 0 ? Error + " " + _notice : Error,
        _ when HasQuestion => Loc.Format("voice.question.detail", PushToTalkKey),
        _ when _notice.Length > 0 => _notice,
        _ when _fresh => Loc.Format("voice.done.detail", PushToTalkKey),
        _ => Loc.Format(WillCorrect ? "voice.correction.detail" : "voice.ready.detail", PushToTalkKey),
    };
    public bool HasStatusDetail => StatusDetail.Length > 0;
    /// <summary>The spoken correction's words as a quote in the voice area while it is recorded or applied (#572, #590).</summary>
    public bool HasQuote => _correcting && State is VoicePromptState.Starting or VoicePromptState.Listening or VoicePromptState.Transcribing or VoicePromptState.Rewriting;
    public string Quote => Loc.Format("voice.quote", _correction.Length > 0 ? _correction : "…");
    public bool HasRecipientWarning => RecipientWarning.Length > 0;
    public string SendText => State == VoicePromptState.Sent ? Loc.Get("voice.sentButton") : _countdown > 0 ? Loc.Format("voice.sendCountdown", _countdown) : Loc.Get("voice.send");
    public bool IsSent => State == VoicePromptState.Sent;
    private int _countdownTotal;
    /// <summary>A sample still's fixed countdown progress (#624): a still does not tick, so it must not follow real time.</summary>
    private double? _sampleProgress;
    /// <summary>How much of the automatic-send wait has passed, 0 to 1 (#592): the Skicka button fills from the left.</summary>
    public double CountdownProgress => _deadline is { } deadline && _countdownTotal > 0
        ? _sampleProgress ?? Math.Clamp(1 - (deadline - _clock()).TotalSeconds / _countdownTotal, 0, 1) : 0;
    /// <summary>The footer's muted key hints (#592), after the state and the chosen push-to-talk key.</summary>
    public string KeyHints => State switch
    {
        _ when HasCountdown => Loc.Get("voice.hints.countdown"),
        VoicePromptState.Starting or VoicePromptState.Listening => Loc.Format("voice.hints.listening", PushToTalkKey),
        VoicePromptState.Transcribing or VoicePromptState.Rewriting => Loc.Get("voice.hints.busy"),
        VoicePromptState.Sending or VoicePromptState.Sent or VoicePromptState.Cancelled => "",
        _ when HasQuestion => Loc.Format("voice.hints.question", PushToTalkKey),
        _ when CanSend && AutoSubmitStopped => Loc.Format("voice.hints.reviewStopped", PushToTalkKey, Loc.Get("voice.autoStop." + _autoStop.ToString().ToLowerInvariant())),
        _ when CanSend => Loc.Format("voice.hints.review", PushToTalkKey),
        _ => Loc.Format("voice.hints.ready", PushToTalkKey),
    };
    public string SendAccessibleText => _countdown > 0 ? Loc.FormatCount("voice.sendCountdownAccessible", _countdown) : Loc.Get("voice.send");
    public bool HasCountdown => _countdown > 0;
    /// <summary>Automatic sending is on but was stopped for this text (#610): the footer says why instead of staying silent.</summary>
    internal bool AutoSubmitStopped => _options.AutoSubmit && _autoCancelled && _autoStop != VoiceAutoStop.None && !_sendAttempted;
    internal VoiceAutoStop AutoStop => _autoStop;
    internal int Countdown => _countdown;
    internal event Action? Sent;
    /// <summary>Raised with every state notification, so the window can set the voice area's tone class.</summary>
    internal event Action? ToneChanged;

    private int _reportedElapsed;
    private bool _reportedDoneMark;
    private void Notify()
    {
        _reportedElapsed = Elapsed;
        _reportedDoneMark = ShowsDoneMark;
        foreach (var name in new[] { nameof(State), nameof(CanSelectRecipient), nameof(IsListening), nameof(IsBusy), nameof(CanEdit), nameof(CanRewrite), nameof(CanRestore), nameof(CanSend), nameof(Level), nameof(Error), nameof(HasError), nameof(RecipientWarning), nameof(Status), nameof(SendText), nameof(SendAccessibleText), nameof(HasCountdown), nameof(IsSent), nameof(CountdownProgress), nameof(KeyHints), nameof(Text), nameof(Original), nameof(Question), nameof(HasQuestion), nameof(QuestionLabel), nameof(Answer), nameof(CanAnswer), nameof(CanSkipQuestion), nameof(HasCorrection), nameof(CanClear), nameof(IsRefined), nameof(TextHelp),
            nameof(StatusDetail), nameof(HasStatusDetail), nameof(CanUseBase), nameof(Elapsed), nameof(ElapsedText), nameof(IsEndingSoon), nameof(IsDone), nameof(IsErrorTone), nameof(IsWarningTone),
            nameof(CanUseMic), nameof(ShowsStop), nameof(ShowsSpinner), nameof(ShowsDoneMark), nameof(ShowsErrorMark), nameof(ShowsMicrophone), nameof(IsMicProminent), nameof(MicName),
            nameof(HasQuote), nameof(Quote), nameof(HasRecipientWarning), nameof(HasVersions), nameof(ShowsOriginal), nameof(ShowsOther), nameof(OtherLabel),
            nameof(Receipt), nameof(HasReceipt), nameof(CanShowOther), nameof(ShowsRewriteMenuOnly), nameof(AutoRewrite) }) Raise(name);
        ToneChanged?.Invoke();
    }
    private bool Current(Run run, int generation) => !_disposed && _run == run && _generation == generation && !run.Cancel.IsCancellationRequested;
    private void SetText(string text) { _text = text; Raise(nameof(Text)); }
    private void SetAnswer(string text) { _answer = text; Raise(nameof(Answer)); }
    public void UserInteracted() => UserInteracted(VoiceAutoStop.Other);
    internal void UserInteracted(VoiceAutoStop reason)
    { if (!_autoCancelled) _autoStop = reason; _autoCancelled = true; _deadline = null; _countdown = 0; Raise(nameof(SendText)); Raise(nameof(SendAccessibleText)); Raise(nameof(HasCountdown)); Raise(nameof(CountdownProgress)); Raise(nameof(KeyHints)); }
    private void ResetAutoStop() { _autoCancelled = false; _autoStop = VoiceAutoStop.None; }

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
            _sendAttempted = false; _deadline = null; _countdown = 0; _error = ""; _notice = ""; _level = 0; _fresh = false; _receipt = ""; ResetLevelBars();
            // An answer keeps a correction the question is about (#568, #572); anything else starts afresh.
            if (!answering) EndCorrection();
            if (answering) SetAnswer("");
            // A correction cancels a running countdown like any interaction, and arms a new one once it is applied.
            else if (correcting) { ResetAutoStop(); EndDialogue(); }
            else { ResetAutoStop(); ResetVersions(""); SetText(""); EndDialogue(); }
            var speechModel = VoiceSpeechModels.Find(_options.SpeechModel);
            if (_runtime?.IsModelPrepared(speechModel.Id) != true)
            {
                _run = new Run { Answer = answering };
                var message = _runtime is not null && CanUseInstalledBase(speechModel.Id)
                    ? Loc.Format("voice.error.prepareWithBase", speechModel.DisplayName)
                    : Loc.Format("voice.error.prepareNamed", speechModel.DisplayName);
                Fail("model", message); _state = VoicePromptState.Ready; Notify(); return;
            }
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
            run.Transcriber = _transcriber ??= _runtime!.CreateTranscriber(_options.Distro, _options.SpeechModel);
            run.Warm = WarmAsync(run);
            run.Capture = _runtime!.CreateCapture();
            await run.Capture.StartAsync(device.Id, run.Cancel.Token);
            if (!Current(run, generation)) return;
            run.Started = run.LastPreview = _clock(); _state = VoicePromptState.Listening; Notify();
        }
        catch (OperationCanceledException) when (run.Cancel.IsCancellationRequested) { }
        catch (Exception ex) { if (Current(run, generation)) { Fail("record", ex.Message); _state = VoicePromptState.Ready; if (run.Correction) EndCorrection(); Notify(); } await ReleaseResourcesAsync(run); }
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
        using var uiActivity = UiActivity.Enter("voice-tick");
        var now = _clock();
        if (_validityFor is not null && (now < _validityAt || now - _validityAt >= ValidityInterval))
        {
            var previous = _validity;
            ForgetValidity();
            if (RecipientValid() != previous)
            {
                Raise(nameof(RecipientWarning)); Raise(nameof(HasRecipientWarning));
                Raise(nameof(CanSend)); Raise(nameof(KeyHints));
            }
        }
        if (_run is { } run && State == VoicePromptState.Listening)
        {
            _level = Math.Clamp(run.Capture?.Level ?? 0, 0, 1); Raise(nameof(Level));
            PushLevel(_level);
            if (now - run.Started >= MaxRecording) { _ = StopAsync(); return; }
            var elapsed = Elapsed;
            if (elapsed != _reportedElapsed)
            {
                _reportedElapsed = elapsed;
                Raise(nameof(Elapsed)); Raise(nameof(ElapsedText));
                Raise(nameof(IsEndingSoon)); Raise(nameof(StatusDetail)); Raise(nameof(HasStatusDetail));
            }
            var previewInterval = VoiceSpeechModels.Find(_options.SpeechModel).PreviewInterval;
            if (run.Preview.IsCompleted && _clock() - run.LastPreview >= previewInterval)
            {
                run.LastPreview = _clock(); run.Preview = PreviewAsync(run, _generation);
            }
        }
        if (_receipt.Length > 0 && now >= _receiptUntil)
        {
            _receipt = "";
            Raise(nameof(Receipt)); Raise(nameof(HasReceipt));
        }
        var doneMark = ShowsDoneMark;
        if (_reportedDoneMark != doneMark)
        {
            _reportedDoneMark = doneMark;
            Raise(nameof(ShowsDoneMark)); Raise(nameof(ShowsMicrophone));
        }
        if (_deadline is { } deadline)
        {
            if (!CanSend || HasError) { UserInteracted(HasError ? VoiceAutoStop.Other : VoiceAutoStop.Recipient); return; }
            var seconds = Math.Max(0, (int)Math.Ceiling((deadline - now).TotalSeconds));
            if (seconds == 0) { _ = SendAsync(); return; }
            if (_countdown != seconds)
            {
                _countdown = seconds;
                Raise(nameof(SendText)); Raise(nameof(SendAccessibleText));
            }
            Raise(nameof(CountdownProgress));
        }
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
                else if (run.Correction) { _correction = text.Trim(); Raise(nameof(Quote)); }
                else SetText(text);
            }
        }
        catch (OperationCanceledException) when (run.PreviewCancel.IsCancellationRequested) { }
        catch { /* The final pass reports inference errors; transient preview failure must not stop recording. */ }
        finally { run.LastPreview = _clock(); }
    }

    /// <summary>Moves the level meter one bar to the left and adds the newest level at the right end.</summary>
    private void PushLevel(double level)
    {
        for (var i = 0; i < _bars.Length - 1; i++) _bars[i].Height = _bars[i + 1].Height;
        // The square root lifts quiet speech into view; the loudest level fills the bar.
        _bars[^1].Height = LevelBarMin + Math.Sqrt(Math.Clamp(level, 0, 1)) * (LevelBarMax - LevelBarMin);
    }
    private void ResetLevelBars() { foreach (var bar in _bars) bar.Height = LevelBarMin; }

    /// <summary>The microphone button (#590): stops a recording, or starts one (a prompt, a correction or an answer); nothing while busy.</summary>
    public Task ToggleRecordingAsync() => MicAction switch
    {
        VoiceMicAction.Stop => StopAsync(),
        VoiceMicAction.None => Task.CompletedTask,
        _ => StartAsync(),
    };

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
            // The preview's text is replaced by the final pass anyway: stop it at release instead of waiting for it (#613).
            // The worker stops at its next decoder step and keeps the warm model; a worker that does not answer is reaped.
            run.PreviewCancel.Cancel();
            await run.Preview;
            if (!Current(run, generation)) return;
            var text = await run.Transcriber!.TranscribeAsync(samples, run.Cancel.Token);
            if (!Current(run, generation)) return;
            if (run.Answer)
            {
                SetAnswer(text); _state = VoicePromptState.Ready;
                if (string.IsNullOrWhiteSpace(text)) Fail("empty", Loc.Get("voice.error.empty"));
                else if (HasQuestion) await ContinueDialogueAsync(run, generation, text.Trim());
                return;
            }
            if (run.Correction)
            {
                _state = VoicePromptState.Ready;
                var spoken = text.Trim();
                if (spoken.Length > VoicePromptRefiner.CorrectionLimit) spoken = spoken[..VoicePromptRefiner.CorrectionLimit];
                if (spoken.Length == 0) { EndCorrection(); Fail("empty", Loc.Get("voice.error.empty")); }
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
            ResetVersions(text); SetText(text); _state = VoicePromptState.Ready;
            if (string.IsNullOrWhiteSpace(text)) Fail("empty", Loc.Get("voice.error.empty"));
            else { _fresh = true; _doneAt = _clock(); Landed(); }
            if (!HasError && AutoRewrite) await RewriteCoreAsync(run, generation);
            if (Current(run, generation)) ArmCountdown();
        }
        catch (OperationCanceledException) when (run.Cancel.IsCancellationRequested) { }
        // A failed correction recording leaves the text as it was; there are no words to keep.
        catch (Exception ex) { if (Current(run, generation)) { Fail("record", ex.Message); _state = VoicePromptState.Ready; if (run.Correction && !HasQuestion) EndCorrection(); } }
        finally { await ReleaseResourcesAsync(run); if (Current(run, generation)) { _level = 0; Notify(); } }
    }

    public Task RewriteAsync()
    {
        if (!CanRewrite || _run is not { } run) return Task.CompletedTask;
        UserInteracted(); run.Rewrite = RewriteCoreAsync(run, _generation); return run.Rewrite;
    }
    private async Task RewriteCoreAsync(Run run, int generation)
    {
        if (!_options.AccountAvailable) { Fail("rewrite", Loc.Get("voice.rewrite.accountMissing")); EndDialogue(); AppendCorrection(); Notify(); return; }
        if (_refiner is null) { Fail("rewrite", Loc.Get("voice.error.rewrite")); EndDialogue(); AppendCorrection(); Notify(); return; }
        _state = VoicePromptState.Rewriting; _error = ""; _notice = ""; Notify();
        var text = Text;
        try
        {
            var questionsLeft = _options.AllowQuestions ? Math.Max(0, VoicePromptRefiner.MaxQuestions - _history.Count) : 0;
            var history = _history.ToArray();
            var context = await ContextForRewriteAsync(run.Cancel.Token);
            if (!Current(run, generation)) return;
            var result = await _refiner.RewriteAsync(new(text, _options.Agent, _options.Model, _options.AccountDirectory, _options.Distro, context ?? "",
                questionsLeft, history.Length > 0 ? history : null, _correcting ? _correction : "", _options.Effort), run.Cancel.Token);
            if (!Current(run, generation)) return;
            if (result.IsQuestion && questionsLeft > 0) { AskQuestion(result.Question); return; }
            // A prompt ends the dialogue. A question beyond the limit or a malformed dialogue reply leaves the text unchanged (#581).
            EndDialogue();
            if (result.IsQuestion || result.IsUnchanged) { _resumeCountdown = false; UserInteracted(); AppendCorrection(); return; }
            if (string.IsNullOrWhiteSpace(result.Text)) { Fail("rewrite", Loc.Get("voice.error.rewrite")); AppendCorrection(); }
            else
            {
                // An applied correction (#572): Original restores the text as it was before the correction.
                if (_correcting) { _original = text; EndCorrection(); }
                // The rewrite of the text on show; the original stays the transcript (or the text before the correction).
                else if (_original.Length == 0) _original = text;
                _other = result.Text; _otherIsAi = true; _showingOriginal = false;
                SetText(result.Text); _fresh = true; _doneAt = _clock(); Landed();
            }
        }
        catch (OperationCanceledException) when (run.Cancel.IsCancellationRequested) { }
        catch (VoiceRewriteException ex) { if (Current(run, generation)) { Fail("rewrite", Loc.Get(ex.MessageKey)); AppendCorrection(); } }
        catch { if (Current(run, generation)) { Fail("rewrite", Loc.Get("voice.error.rewrite")); AppendCorrection(); } }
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
        _original = Text; _other = Text.TrimEnd() + "\n" + correction; _otherIsAi = false; _showingOriginal = false;
        SetText(_other); _fresh = false; _notice = Loc.Get("voice.correction.appended"); Landed();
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
        _resumeCountdown = false; ResetAutoStop(); ArmCountdown();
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
    /// <summary>Shows the original (#591, the toggle's Original side); the other version stays for switching back.</summary>
    public void Restore()
    {
        if (!CanRestore) return;
        UserInteracted(); _showingOriginal = true; SetText(_original); _fresh = false; _resumeCountdown = false; _error = ""; _notice = "";
        ShowReceipt("voice.receipt.original"); Landed(); Notify();
    }
    /// <summary>Shows the other version again: the AI result as it came, or the user's change (#591).</summary>
    public void ShowOther()
    {
        if (!CanShowOther) return;
        UserInteracted(); _showingOriginal = false; SetText(_other); _fresh = false; _resumeCountdown = false; _error = ""; _notice = "";
        ShowReceipt(_otherIsAi ? "voice.receipt.ai" : "voice.receipt.changed"); Landed(); Notify();
    }
    /// <summary>Start over (#572): empties the box so the next recording is a new prompt instead of a correction.</summary>
    public void Clear()
    {
        if (!CanClear) return;
        UserInteracted(); _resumeCountdown = false; EndDialogue(); EndCorrection();
        ResetVersions(""); SetText(""); _fresh = false; _error = ""; _notice = ""; ShowReceipt("voice.receipt.cleared"); Notify();
    }
    private void ArmCountdown()
    {
        if (!_options.AutoSubmit || _autoCancelled || HasError || HasQuestion || _notice.Length > 0 || !CanSend) return;
        _sampleProgress = null; _countdown = _countdownTotal = VoiceAutoSubmitDelay.Normalize(_options.AutoSubmitSeconds); _deadline = _clock().AddSeconds(_countdown); Notify();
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
            Fail("send", Loc.Get("voice.error.send"));
        }
        catch { if (!Current(run, generation)) return false; Fail("send", Loc.Get("voice.error.send")); }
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

    internal void ShowSample(bool listening, bool question = false, bool correction = false) =>
        ShowSample(question ? "question" : correction ? "correction" : listening ? "listening" : "review");

    /// <summary>The sections of <c>--screenshot --window voice --section</c>; <c>review</c> is the default.</summary>
    internal static readonly string[] SampleSections = ["review", "original", "stopped", "countdown", "sent", "ready", "text", "done", "listening", "ending", "correction", "transcribing", "rewriting", "applying", "question", "error", "model", "model-base"];

    /// <summary>A neutral still of one voice-area state (#590) for screenshots and tests; no microphone, model or agent runs.</summary>
    internal void ShowSample(string section)
    {
        if (!SampleSections.Contains(section)) throw new ArgumentException($"Unknown voice sample '{section}'", nameof(section));
        var question = section == "question";
        ResetVersions(section == "ready" ? "" : Loc.Get(question ? "voice.sample.ambiguous" : "voice.sample.text")); SetText(_original);
        if (section is "review" or "original" or "stopped")
        {
            // The AI version differs from the transcript, so the Original | AI toggle has two texts to show.
            _other = Loc.Get("voice.sample.refined"); _otherIsAi = true; _showingOriginal = section == "original"; SetText(_showingOriginal ? _original : _other);
            if (_showingOriginal) ShowReceipt("voice.receipt.original");
        }
        _state = section switch
        {
            "listening" or "ending" or "correction" => VoicePromptState.Listening,
            "transcribing" => VoicePromptState.Transcribing,
            "rewriting" or "applying" => VoicePromptState.Rewriting,
            _ => VoicePromptState.Ready,
        };
        _fresh = section is "review" or "done" or "countdown";
        _doneAt = section == "done" ? _clock() : DateTimeOffset.MinValue;
        if (section is "correction" or "applying") { _correcting = true; _correction = Loc.Get("voice.sample.correction"); }
        if (question) { _run ??= new Run(); AskQuestion(Loc.Get("voice.sample.question")); SetAnswer(Loc.Get("voice.sample.answer")); }
        if (State == VoicePromptState.Listening)
        {
            (_run ??= new Run()).Started = _clock() - TimeSpan.FromSeconds(section == "ending" ? 108 : 12);
            // A speech-like still: syllables of varying strength with short pauses.
            for (var i = 0; i < LevelBarCount; i++) PushLevel(Math.Max(0, Math.Sin(i * 0.9) * 0.5 + Math.Sin(i * 0.37 + 1) * 0.35 + 0.15));
        }
        if (section == "error") Fail("rewrite", Loc.Get("voice.error.rewrite"));
        if (section is "model" or "model-base") Fail("model", Loc.Format(section == "model" ? "voice.error.prepareNamed" : "voice.error.prepareWithBase", VoiceSpeechModels.Small.DisplayName));
        _sampleBase = section == "model-base";
        _level = .58; if (section is "review" or "done" or "countdown") ArmCountdown();
        // A still's countdown is frozen (#624); the countdown still shows 40 % of the wait passed, the others none.
        if (_deadline is { } deadline)
        {
            _sampleProgress = section == "countdown" ? 0.4 : 0;
            _deadline = deadline.AddSeconds(-_sampleProgress.Value * _countdownTotal); _countdown = (int)Math.Ceiling(Math.Round((1 - _sampleProgress.Value) * _countdownTotal, 6));
        }
        if (section == "sent") { _run ??= new Run(); _state = VoicePromptState.Sent; _fresh = false; }
        // #610: automatic sending was stopped by a key while the AI refined; the footer says so.
        if (section == "stopped") { _run ??= new Run(); UserInteracted(VoiceAutoStop.Key); }
        Notify();
    }
}

/// <summary>Why automatic sending stopped for the current text (#610).</summary>
internal enum VoiceAutoStop { None, Key, Pointer, Focus, Edit, Recipient, Other }
