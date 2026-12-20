namespace BoosterAI;

/// <summary>Local, opt-in playback of AI monitoring messages and the Settings voice sample (#700).</summary>
public sealed partial class MainViewModel
{
    internal Func<string, string, CancellationToken, Task<SpeechResult>> Speak { get; set; } = AssistantSpeech.SpeakAsync;
    internal Task SpeechRun { get; private set; } = Task.CompletedTask;
    private CancellationTokenSource? _speechCancel;

    public bool AssistantReadAloud
    {
        get => _cfg.AssistantReadAloud;
        set
        {
            if (_cfg.AssistantReadAloud == value) return;
            _cfg.AssistantReadAloud = value;
            SpeechSettingsChanged();
        }
    }

    public IReadOnlyList<LanguageChoice> SpeechLanguages { get; } = [new("sv"), new("en")];
    public LanguageChoice SpeechLanguage
    {
        get => SpeechLanguages.FirstOrDefault(c => c.Id == _cfg.AssistantSpeechLanguage) ?? SpeechLanguages[0];
        set
        {
            if (value is null || value.Id == _cfg.AssistantSpeechLanguage) return;
            _cfg.AssistantSpeechLanguage = value.Id;
            SpeechSettingsChanged();
        }
    }

    public string? SpeechError { get; private set; }

    private void SpeechSettingsChanged()
    {
        StopSpeech();
        Raise(nameof(AssistantReadAloud));
        Raise(nameof(SpeechLanguage));
    }

    private void StopSpeech()
    {
        _speechCancel?.Cancel();
        _speechCancel = null;
        if (SpeechError is null) return;
        if (!_disposed && !Error.IsVisible && Status == SpeechError) ShowStatus("");
        SpeechError = null;
        Raise(nameof(SpeechError));
    }

    internal void PreviewSpeech()
    {
        ReadMessages([Loc.Table(SpeechLanguage.Id)["assistant.speech.sample"]]);
    }

    private void ReadMessages(List<string?> messages)
    {
        if (_disposed) return;
        StopSpeech();
        var cancel = _speechCancel = new CancellationTokenSource();
        var language = SpeechLanguage;
        SpeechRun = PlayAsync();

        async Task PlayAsync()
        {
            try
            {
                foreach (var message in messages)
                {
                    if (cancel.IsCancellationRequested) return;
                    if (message is null) continue;
                    var result = await Speak(message, language.Id, cancel.Token);
                    if (result == SpeechResult.Spoken) continue;
                    Report(result == SpeechResult.MissingVoice ? "assistant.speech.missing" : "assistant.speech.failed");
                    return;
                }
                if (messages.Contains(null)) Report("assistant.speech.translation");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception) { Report("assistant.speech.failed"); }
            finally
            {
                if (ReferenceEquals(_speechCancel, cancel)) _speechCancel = null;
                cancel.Dispose();
            }
        }

        void Report(string key)
        {
            if (cancel.IsCancellationRequested || _disposed) return;
            SpeechError = Loc.Format(key, language.Label);
            Raise(nameof(SpeechError));
            if (!Error.IsVisible) ShowStatus(SpeechError);
        }
    }
}
