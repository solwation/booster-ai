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

    /// <summary>"auto" (the default, #704) speaks each message with the voice of the language it is written in; sv and en are fixed.</summary>
    public IReadOnlyList<LanguageChoice> SpeechLanguages { get; } = [new(AppConfig.AutoSpeechLanguage), new("sv"), new("en")];
    public LanguageChoice SpeechLanguage
    {
        get => SpeechLanguages.FirstOrDefault(c => c.Id == _cfg.AssistantSpeechLanguage) ?? SpeechLanguages[0];
        set
        {
            if (value is null || value.Id == _cfg.AssistantSpeechLanguage) return;
            _cfg.AssistantSpeechLanguage = value.Id;
            _cfg.AssistantSpeechLanguageChosen = true;
            SpeechSettingsChanged();
        }
    }

    /// <summary>The voice language for one message: the fixed choice, or in auto the language the text is written in (app language when unclear).</summary>
    internal static string VoiceLanguage(string setting, string text) =>
        setting == AppConfig.AutoSpeechLanguage ? AssistantSpeech.DetectLanguage(text, Loc.Language) : setting;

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

    /// <summary>Plays the sample in the chosen language; in auto, in the app's language.</summary>
    internal void PreviewSpeech()
    {
        var language = SpeechLanguage.Id == AppConfig.AutoSpeechLanguage ? Loc.Language : SpeechLanguage.Id;
        ReadMessages([Loc.Table(language)["assistant.speech.sample"]], language);
    }

    /// <summary>
    /// Speaks <paramref name="messages"/> in turn; a null message is a missing translation. Each message gets the voice of
    /// <paramref name="setting"/>, detected per message for auto, and an error names the language that was asked for.
    /// </summary>
    private void ReadMessages(List<string?> messages, string setting)
    {
        if (_disposed) return;
        StopSpeech();
        var cancel = _speechCancel = new CancellationTokenSource();
        SpeechRun = PlayAsync();

        async Task PlayAsync()
        {
            var language = setting == AppConfig.AutoSpeechLanguage ? Loc.Language : setting;
            try
            {
                foreach (var message in messages)
                {
                    if (cancel.IsCancellationRequested) return;
                    if (message is null) continue;
                    language = VoiceLanguage(setting, message);
                    var result = await Speak(message, language, cancel.Token);
                    if (result == SpeechResult.Spoken) continue;
                    Report(result == SpeechResult.MissingVoice ? "assistant.speech.missing" : "assistant.speech.failed", language);
                    return;
                }
                if (messages.Contains(null)) Report("assistant.speech.translation", setting);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception) { Report("assistant.speech.failed", language); }
            finally
            {
                if (ReferenceEquals(_speechCancel, cancel)) _speechCancel = null;
                cancel.Dispose();
            }
        }

        void Report(string key, string language)
        {
            if (cancel.IsCancellationRequested || _disposed) return;
            SpeechError = Loc.Format(key, new LanguageChoice(language).Label);
            Raise(nameof(SpeechError));
            if (!Error.IsVisible) ShowStatus(SpeechError);
        }
    }
}
