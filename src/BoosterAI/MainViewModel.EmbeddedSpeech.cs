namespace BoosterAI;

/// <summary>One embedded voice in Settings → AI assistance → Read aloud (#706): its status and download button.</summary>
public sealed partial class EmbeddedSpeechVoiceOption : Observable
{
    private string _status = "";
    private bool _isPrepared, _isIncomplete, _canDownload;

    internal EmbeddedSpeechVoiceOption(EmbeddedSpeechVoice voice) => Voice = voice;
    internal EmbeddedSpeechVoice Voice { get; }

    public string Language => Voice.Language;
    public string Title => TitleOf(Voice);
    /// <summary>"Svenska – NST (Piper)": the row's title, also named by the download's status line (#721).</summary>
    internal static string TitleOf(EmbeddedSpeechVoice voice) =>
        Loc.Format("assistant.speech.embedded.voice", Loc.Get("language." + voice.Language), voice.DisplayName);
    public string Status => _status;
    public bool IsPrepared => _isPrepared;
    /// <summary>Prepared once, but a file has gone missing or is damaged (#774): a warning, and Download fetches what is missing.</summary>
    public bool IsIncomplete => _isIncomplete;
    public bool IsStatusMuted => !_isPrepared && !_isIncomplete;
    public bool CanDownload => _canDownload;
    public string DownloadText => Loc.Get(_isIncomplete ? "assistant.speech.embedded.downloadMissing" : "assistant.speech.embedded.download");

    internal void Update(EmbeddedSpeechStatus status, bool busy, bool supported)
    {
        var remaining = VoiceSpeechModels.FormatApproxSize(status.RemainingBytes + (status.EngineReady ? 0 : EmbeddedSpeechVoices.EngineApproxMb * 1_000_000L));
        _status = !supported ? Loc.Get("assistant.speech.embedded.unsupported")
            : status.IsPrepared ? Loc.Get("assistant.speech.embedded.ready")
            : status.IsIncomplete ? status.RemainingBytes > 0
                ? Loc.Format("assistant.speech.embedded.incomplete", VoiceSpeechModels.FormatApproxSize(status.RemainingBytes))
                : Loc.Get("assistant.speech.embedded.damaged")
            : status.RemainingBytes == 0 && status.EngineReady ? Loc.Get("assistant.speech.embedded.needsVerify")
            : Loc.Format("assistant.speech.embedded.needsDownload", remaining);
        _isPrepared = status.IsPrepared;
        _isIncomplete = supported && status.IsIncomplete;
        _canDownload = supported && !status.IsPrepared && !busy;
        Raise(nameof(Status)); Raise(nameof(IsPrepared)); Raise(nameof(IsIncomplete)); Raise(nameof(IsStatusMuted)); Raise(nameof(CanDownload)); Raise(nameof(Title)); Raise(nameof(DownloadText));
    }
}

/// <summary>Voice source and downloads of the embedded read-aloud voice (#706).</summary>
public sealed partial class MainViewModel
{
    private Func<string, string, CancellationToken, Task<SpeechResult>>? _speak;
    private IReadOnlyList<EmbeddedSpeechVoiceOption>? _embeddedSpeechVoices;
    private CancellationTokenSource? _embeddedSpeechCancel;
    private Task _embeddedSpeechTask = Task.CompletedTask;
    private VoicePreparationProgress? _embeddedSpeechProgress;
    private bool _embeddedSpeechPreparing, _embeddedSpeechStopped;
    private string _embeddedSpeechPreparation = "";

    /// <summary>The embedded voice runs where the local Node.js voice runtime does (<see cref="PlatformSupport.Voice"/>).</summary>
    public bool EmbeddedSpeechSupported => PlatformSupport.Voice;

    /// <summary>The source that reads aloud now: the system's voices where the embedded voice cannot run.</summary>
    internal string EffectiveSpeechSource => EmbeddedSpeechSupported ? EmbeddedSpeechVoices.NormalizeSource(_cfg.AssistantSpeechSource) : EmbeddedSpeechVoices.System;

    public bool SpeechSourceEmbedded
    {
        get => EffectiveSpeechSource == EmbeddedSpeechVoices.Embedded;
        set { if (value) SetSpeechSource(EmbeddedSpeechVoices.Embedded); }
    }

    public bool SpeechSourceSystem
    {
        get => EffectiveSpeechSource == EmbeddedSpeechVoices.System;
        set { if (value) SetSpeechSource(EmbeddedSpeechVoices.System); }
    }

    private void SetSpeechSource(string source)
    {
        if (_cfg.AssistantSpeechSource == source) return;
        _cfg.AssistantSpeechSource = source;
        SpeechSourceTakenOver();
    }

    /// <summary>A changed source stops what is being read, like any other read-aloud setting.</summary>
    private void SpeechSourceTakenOver()
    {
        StopSpeech();
        Raise(nameof(MaxSpeechVolume)); Raise(nameof(SpeechVolume));
        Raise(nameof(SpeechSourceEmbedded)); Raise(nameof(SpeechSourceSystem));
        RefreshEmbeddedSpeech();
        // A notice about the other source's missing voice no longer applies (#705).
        if (VoiceNotice.IsVisible && VoiceNotice.Source != EffectiveSpeechSource) VoiceNotice.Hide();
        SystemVoiceSettingsChanged();
    }

    public IReadOnlyList<EmbeddedSpeechVoiceOption> EmbeddedSpeechVoiceOptions
    {
        get
        {
            if (_embeddedSpeechVoices is null)
            {
                _embeddedSpeechVoices = BuildEmbeddedSpeechVoiceOptions();
                RefreshEmbeddedSpeech();
            }
            return _embeddedSpeechVoices;
        }
    }

    public bool EmbeddedSpeechPreparing
    {
        get => _embeddedSpeechPreparing;
        private set
        {
            Set(ref _embeddedSpeechPreparing, value);
            Raise(nameof(CanCancelEmbeddedSpeech)); Raise(nameof(EmbeddedSpeechIndeterminate));
            RefreshEmbeddedSpeech();
        }
    }
    public string EmbeddedSpeechPreparation { get => _embeddedSpeechPreparation; private set => Set(ref _embeddedSpeechPreparation, value); }
    public bool HasEmbeddedSpeechPreparation => EmbeddedSpeechPreparation.Length > 0;
    public double EmbeddedSpeechPercent => _embeddedSpeechProgress?.Percent ?? 0;
    public bool EmbeddedSpeechIndeterminate => EmbeddedSpeechPreparing && (_embeddedSpeechProgress?.IsIndeterminate ?? true);
    public bool CanCancelEmbeddedSpeech => EmbeddedSpeechPreparing && _embeddedSpeechCancel?.IsCancellationRequested == false;
    internal Task EmbeddedSpeechTask => _embeddedSpeechTask;

    internal void RefreshEmbeddedSpeech()
    {
        if (_embeddedSpeechVoices is null) return;
        foreach (var option in _embeddedSpeechVoices)
        {
            var status = EmbeddedSpeechServices.Speech.GetStatus(option.Voice.Id);
            option.Update(status, EmbeddedSpeechPreparing || _embeddedSpeechRemoving || _embeddedSpeechStopped || !SpeechSourceEmbedded, EmbeddedSpeechSupported);
            option.UpdateRemoval(status, EmbeddedSpeechRemovalIdle);
        }
    }

    /// <summary>Downloads one voice (and the engine the first time); only ever started by the user's click.</summary>
    public Task PrepareEmbeddedSpeechAsync(string language)
    {
        if (EmbeddedSpeechPreparing || _embeddedSpeechRemoving || _embeddedSpeechStopped || !EmbeddedSpeechSupported || EmbeddedSpeechVoices.Find(language) is not { } voice)
            return _embeddedSpeechTask;
        var cancel = _embeddedSpeechCancel = new CancellationTokenSource();
        EmbeddedSpeechPreparing = true;
        ApplyEmbeddedSpeechProgress(new(VoicePreparationStage.Checking), voice);
        return _embeddedSpeechTask = RunAsync();

        async Task RunAsync()
        {
            try
            {
                var progress = new Progress<VoicePreparationProgress>(value =>
                {
                    if (EmbeddedSpeechPreparing && !cancel.IsCancellationRequested) ApplyEmbeddedSpeechProgress(value, voice);
                });
                await EmbeddedSpeechServices.Speech.PrepareAsync(WslDistro, language, progress, cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                _embeddedSpeechProgress = null;
                EmbeddedSpeechPreparation = Loc.Format("assistant.speech.embedded.prepared", Loc.Get("language." + EmbeddedSpeechVoices.Find(language)!.Language));
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                _embeddedSpeechProgress = null; EmbeddedSpeechPreparation = Loc.Get("voice.prepare.cancelled");
            }
            catch (Exception ex) { _embeddedSpeechProgress = null; EmbeddedSpeechPreparation = ex.Message; }
            finally
            {
                _embeddedSpeechCancel = null;
                EmbeddedSpeechPreparing = false;
                RaiseEmbeddedSpeechProgress();
                RebuildEmbeddedSpeechVoiceOptions();
                cancel.Dispose();
            }
        }
    }

    private void ApplyEmbeddedSpeechProgress(VoicePreparationProgress value, EmbeddedSpeechVoice voice)
    {
        _embeddedSpeechProgress = value;
        // The voice's own texts: the shared stage texts speak of the dictation model KB-Whisper (#721).
        EmbeddedSpeechPreparation = value.SpeechStatusText(EmbeddedSpeechVoiceOption.TitleOf(voice));
        RaiseEmbeddedSpeechProgress();
    }

    private void RaiseEmbeddedSpeechProgress()
    {
        Raise(nameof(EmbeddedSpeechPercent)); Raise(nameof(EmbeddedSpeechIndeterminate)); Raise(nameof(HasEmbeddedSpeechPreparation));
        Raise(nameof(CanCancelEmbeddedSpeech));
    }

    public void CancelEmbeddedSpeech()
    {
        if (!CanCancelEmbeddedSpeech) return;
        EmbeddedSpeechPreparation = Loc.Get("voice.prepare.cancelling");
        _embeddedSpeechCancel!.Cancel();
        Raise(nameof(CanCancelEmbeddedSpeech));
    }

    /// <summary>At exit: cancels a download and ends the synthesis worker, so no process is left behind.</summary>
    internal async Task StopEmbeddedSpeechAsync()
    {
        _embeddedSpeechStopped = true;
        CancelEmbeddedSpeech();
        StopSpeech();
        await StopSystemVoicesAsync();
        await _embeddedSpeechTask;
        await _embeddedSpeechRemovalTask;
        await SpeechRun;
        await EmbeddedSpeechServices.Speech.StopAsync();
    }

    /// <summary>The chosen embedded voice for the language was prepared once but now misses or has a damaged file (#774).</summary>
    internal bool EmbeddedVoiceIncomplete(string language)
    {
        try { return EmbeddedSpeechServices.Speech.GetStatus(SelectedVoiceId(language)).IsIncomplete; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Reads one message with the chosen source; tests replace <see cref="Speak"/>.</summary>
    private Task<SpeechResult> SpeakWithSource(string text, string language, CancellationToken cancellation) =>
        EffectiveSpeechSource == EmbeddedSpeechVoices.Embedded
            ? EmbeddedSpeechServices.Speech.SpeakAsync(WslDistro, text, SelectedVoiceId(language), (int)SpeechVolume, cancellation)
            : AssistantSpeech.SpeakAsync(text, language, (int)SpeechVolume, cancellation, SpeechGender.Id);

    internal static string SpeechErrorKey(SpeechResult result, bool embedded = false, bool incomplete = false) => result switch
    {
        SpeechResult.MissingVoice => "assistant.speech.missing",
        SpeechResult.NotPrepared when incomplete => "assistant.speech.embedded.incompleteMissing",
        SpeechResult.NotPrepared => "assistant.speech.embedded.missing",
        _ when embedded => "assistant.speech.embedded.playFailed",
        _ => "assistant.speech.failed",
    };
}
