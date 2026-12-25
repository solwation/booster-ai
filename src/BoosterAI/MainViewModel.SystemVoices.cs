namespace BoosterAI;

/// <summary>One language's system voice in Settings → AI assistance → Read aloud (#705): installed, missing or not known yet.</summary>
public sealed record SystemVoiceRow(string Language, string Title, string Status, bool IsAvailable, bool IsMissing)
{
    /// <summary>Still checking, or the check could not tell.</summary>
    public bool IsPending => !IsAvailable && !IsMissing;
}

/// <summary>
/// The main window's notice when read-aloud stayed silent for lack of a voice (#705): it stays until closed, and the view model
/// shows it at most once per voice source and language in a session.
/// </summary>
public sealed class SpeechVoiceNotice : Observable
{
    private bool _visible;
    private string _text = "";
    private string _source = EmbeddedSpeechVoices.System;
    private IReadOnlyList<string> _languages = [];

    public bool IsVisible { get => _visible; private set => Set(ref _visible, value); }
    public string Text { get => _text; private set => Set(ref _text, value); }
    /// <summary>The voice source that lacked the voice: <see cref="EmbeddedSpeechVoices.Embedded"/> or <see cref="EmbeddedSpeechVoices.System"/>.</summary>
    public string Source => _source;
    public IReadOnlyList<string> Languages => _languages;
    public bool IsEmbedded => _source == EmbeddedSpeechVoices.Embedded;
    public bool IsSystem => !IsEmbedded;
    /// <summary>Windows has a settings page to open; macOS and Linux get the instruction only.</summary>
    public bool CanOpenWindowsSettings => IsSystem && SystemVoices.ShowWindows;

    internal void Show(string source, IReadOnlyList<string> languages, string text)
    {
        _source = source;
        _languages = languages;
        Text = text;
        IsVisible = true;
        Raise(nameof(Source)); Raise(nameof(Languages)); Raise(nameof(IsEmbedded)); Raise(nameof(IsSystem)); Raise(nameof(CanOpenWindowsSettings));
    }

    /// <summary>The close button or an action that leads to the fix; never a timer or a later status.</summary>
    public void Hide() => IsVisible = false;
}

/// <summary>Status and install path of the operating system's voices, and the notice for a missing voice (#705).</summary>
public sealed partial class MainViewModel
{
    private IReadOnlySet<string>? _systemVoices;
    private bool _systemVoicesFailed, _systemVoicesChecking, _systemVoicesWatched;
    private CancellationTokenSource? _systemVoicesCancel;
    private readonly HashSet<string> _voiceNoticeShown = new(StringComparer.Ordinal);

    /// <summary>The inventory check; tests and screenshots replace it with a fixed list so no real check runs.</summary>
    internal Func<CancellationToken, Task<IReadOnlySet<string>?>> ListSystemVoices { get; set; } = SystemVoices.ListLanguagesAsync;
    internal Task SystemVoicesRun { get; private set; } = Task.CompletedTask;

    public SpeechVoiceNotice VoiceNotice { get; } = new();
    public string SpeechNoticeSettingsLabel => Loc.Format("error.openSettings", Loc.Get("settings.tab.assistant"));

    /// <summary>The languages read-aloud may need: both in Automatic (#704), otherwise the chosen one.</summary>
    internal IReadOnlyList<string> SpeechVoiceLanguages =>
        SpeechLanguage.Id == AppConfig.AutoSpeechLanguage ? ["sv", "en"] : [SpeechLanguage.Id];

    public IReadOnlyList<SystemVoiceRow> SystemVoiceRows => SpeechVoiceLanguages.Select(SystemVoiceRowFor).ToList();

    private string SystemVoiceKey(string language) => SpeechGender.Id == "default" ? language : language + ":" + SpeechGender.Id;

    private SystemVoiceRow SystemVoiceRowFor(string language)
    {
        var title = Loc.Get("language." + language);
        if (_systemVoices is { } found)
        {
            var available = found.Contains(SystemVoiceKey(language));
            return new(language, title, Loc.Get(available ? "assistant.speech.system.available" : "assistant.speech.system.missing"), available, !available);
        }
        return new(language, title, Loc.Get(_systemVoicesFailed && !_systemVoicesChecking ? "assistant.speech.system.unknown" : "assistant.speech.system.checking"),
            false, false);
    }

    /// <summary>The install instruction shows when a needed voice is missing or the check could not tell.</summary>
    public bool SystemVoiceNeedsHelp => SystemVoiceRows.Any(r => r.IsMissing) || (_systemVoicesFailed && !_systemVoicesChecking);
    public string SystemVoiceHelp => Loc.Get(SystemVoices.HelpKey());
    public bool CanOpenSystemSpeechSettings => SystemVoices.ShowWindows && SystemVoiceNeedsHelp;
    public bool SystemVoicesChecking => _systemVoicesChecking;
    public bool CanCheckSystemVoices => !_systemVoicesChecking;

    private void RaiseSystemVoices()
    {
        foreach (var name in new[] { nameof(SystemVoiceRows), nameof(SystemVoiceNeedsHelp), nameof(CanOpenSystemSpeechSettings), nameof(SystemVoicesChecking), nameof(CanCheckSystemVoices) })
            Raise(name);
    }

    /// <summary>
    /// Checks the system voices again (Settings opened, the source or language changed, or "Kontrollera igen"). Only with the System
    /// voices source; a check already running is reused. The list covers every language, so a language switch only re-reads it.
    /// </summary>
    internal Task RefreshSystemVoicesAsync()
    {
        _systemVoicesWatched = true;
        RaiseSystemVoices();
        if (_disposed || !SpeechSourceSystem || _systemVoicesChecking) return SystemVoicesRun;
        _systemVoicesChecking = true;
        RaiseSystemVoices();
        var cancel = _systemVoicesCancel = new CancellationTokenSource();
        return SystemVoicesRun = RunAsync();

        async Task RunAsync()
        {
            IReadOnlySet<string>? found = null;
            var cancelled = false;
            try { found = await ListSystemVoices(cancel.Token); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { cancelled = true; }
            catch (Exception) { found = null; }
            finally
            {
                if (ReferenceEquals(_systemVoicesCancel, cancel)) _systemVoicesCancel = null;
                cancel.Dispose();
            }
            _systemVoicesChecking = false;
            if (!cancelled)
            {
                _systemVoices = found;
                _systemVoicesFailed = found is null;
            }
            if (!_disposed) RaiseSystemVoices();
        }
    }

    /// <summary>After a source or language change: refreshed only once Settings has shown the status.</summary>
    private void SystemVoiceSettingsChanged()
    {
        if (_systemVoicesWatched) _ = RefreshSystemVoicesAsync();
    }

    /// <summary>A read that found no voice corrects the shown status at once, without waiting for the next check.</summary>
    private void SystemVoiceMissing(string language)
    {
        if (_systemVoices is not { } found || !found.Contains(SystemVoiceKey(language))) return;
        _systemVoices = found.Where(l => l != SystemVoiceKey(language)).ToHashSet(StringComparer.Ordinal);
        RaiseSystemVoices();
    }

    /// <summary>"Öppna Windows talinställningar": Settings → Time &amp; language → Speech, where Add voices installs one.</summary>
    internal void OpenSystemSpeechSettings()
    {
        if (!OpenLink(SystemVoices.WindowsSpeechSettings))
            ShowError(ErrorKind.Link, Loc.Format("status.linkOpenFailed", SystemVoices.WindowsSpeechSettings), OpenSystemSpeechSettings);
    }

    /// <summary>
    /// A monitoring message stayed silent because <paramref name="source"/> has no voice for <paramref name="language"/>: the notice
    /// shows once per source and language in a session, also after it was closed. Another language of the same source joins an open notice.
    /// </summary>
    internal void ShowMissingVoiceNotice(string source, string language)
    {
        if (_disposed || !_voiceNoticeShown.Add(source + ":" + SystemVoiceKey(language))) return;
        List<string> languages = VoiceNotice.IsVisible && VoiceNotice.Source == source ? [.. VoiceNotice.Languages, language] : [language];
        var labels = string.Join(", ", languages.Select(l => new LanguageChoice(l).Label));
        // #774: a voice that was downloaded but lost a file is incomplete, not "not downloaded".
        var text = source == EmbeddedSpeechVoices.Embedded
            ? Loc.Format(languages.All(EmbeddedVoiceIncomplete) ? "assistant.speech.notice.embeddedIncomplete" : "assistant.speech.notice.embedded", labels)
            : Loc.Format("assistant.speech.notice.system", labels, Loc.Get(SystemVoices.HelpKey()));
        VoiceNotice.Show(source, languages, text);
    }

    /// <summary>
    /// "Ladda ner rösten" in the notice: the user's click approves the download of the first missing embedded voice (#706), which
    /// Settings → AI assistance then shows with its progress. The notice closes, since its action has been taken.
    /// </summary>
    internal Task DownloadNoticeVoiceAsync()
    {
        var language = VoiceNotice.Languages.Select(SelectedVoiceId).FirstOrDefault(l => !EmbeddedSpeechServices.Speech.GetStatus(l).IsPrepared);
        VoiceNotice.Hide();
        return language is null ? Task.CompletedTask : PrepareEmbeddedSpeechAsync(language);
    }

    private async Task StopSystemVoicesAsync()
    {
        _systemVoicesCancel?.Cancel();
        await SystemVoicesRun;
    }
}
