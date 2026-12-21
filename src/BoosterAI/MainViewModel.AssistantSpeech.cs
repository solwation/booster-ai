namespace BoosterAI;

public sealed record SpeechGenderChoice(string Id)
{
    public string Label => Loc.Get("assistant.speech.gender." + Id);
}

/// <summary>Local, opt-in playback of AI monitoring messages and the Settings voice sample (#700).</summary>
public sealed partial class MainViewModel
{
    internal Func<string, string, CancellationToken, Task<SpeechResult>> Speak { get => _speak ??= SpeakWithSource; set => _speak = value; }
    internal Task SpeechRun { get; private set; } = Task.CompletedTask;
    private CancellationTokenSource? _speechCancel;

    // macOS say controls the voice itself and cannot boost it beyond its native volume.
    public double MaxSpeechVolume => OperatingSystem.IsMacOS() && SpeechSourceSystem ? 100 : AssistantSpeech.MaxVolume;

    public double SpeechVolume
    {
        get => Math.Clamp(_cfg.AssistantSpeechVolume, 0, MaxSpeechVolume);
        set
        {
            var volume = (int)Math.Clamp(Math.Round(value), 0, MaxSpeechVolume);
            if (volume == SpeechVolume) return;
            _cfg.AssistantSpeechVolume = volume;
            SpeechVolumeChanged();
        }
    }

    private void SpeechVolumeChanged()
    {
        StopSpeech();
        Raise(nameof(SpeechVolume));
    }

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

    public IReadOnlyList<SpeechGenderChoice> SpeechGenders { get; } = [new("default"), new("male"), new("female")];
    public SpeechGenderChoice SpeechGender
    {
        get => SpeechGenders.FirstOrDefault(c => c.Id == _cfg.AssistantSpeechGender) ?? SpeechGenders[0];
        set
        {
            if (value is null || value == SpeechGender || !SpeechGenders.Contains(value)) return;
            _cfg.AssistantSpeechGender = value.Id;
            SpeechGenderChanged();
        }
    }

    private string SelectedVoiceId(string language) => EmbeddedSpeechVoices.Select(language, SpeechGender.Id);

    private void SpeechGenderChanged()
    {
        StopSpeech();
        VoiceNotice.Hide();
        _embeddedSpeechVoices = null;
        if (!EmbeddedSpeechPreparing) { EmbeddedSpeechPreparation = ""; RaiseEmbeddedSpeechProgress(); }
        Raise(nameof(SpeechGender));
        Raise(nameof(EmbeddedSpeechVoiceOptions));
        RaiseSystemVoices();
    }

    public string? SpeechError { get; private set; }

    private void SpeechSettingsChanged()
    {
        StopSpeech();
        Raise(nameof(AssistantReadAloud));
        Raise(nameof(SpeechLanguage));
        SystemVoiceSettingsChanged();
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
    /// With <paramref name="notice"/> (monitoring, not the Settings sample) a missing voice also shows the main window's
    /// notice (#705); there is never a fallback to another language's voice.
    /// </summary>
    private void ReadMessages(List<string?> messages, string setting, bool notice = false)
    {
        if (_disposed) return;
        StopSpeech();
        if (SpeechVolume == 0) return;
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
                    Report(SpeechErrorKey(result), language);
                    MissingVoice(result, language);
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

        void MissingVoice(SpeechResult result, string language)
        {
            if (cancel.IsCancellationRequested || _disposed) return;
            var source = result switch
            {
                SpeechResult.NotPrepared => EmbeddedSpeechVoices.Embedded,
                SpeechResult.MissingVoice when EffectiveSpeechSource == EmbeddedSpeechVoices.System => EmbeddedSpeechVoices.System,
                _ => null,
            };
            if (source is null) return;
            if (source == EmbeddedSpeechVoices.System) SystemVoiceMissing(language);
            else RefreshEmbeddedSpeech();
            if (notice) ShowMissingVoiceNotice(source, language);
        }
    }
}
