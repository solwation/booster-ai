namespace BoosterAI;

/// <summary>
/// Muting read-aloud from the AI summary in the status strip (#732). Muting is its own saved flag on top of Settings → AI assistance:
/// "Läs upp meddelanden", the voice and the volume stay as chosen, so unmuting speaks the next summary exactly as before. The control
/// only shows while read-aloud is on in Settings; with read-aloud off (or never turned on) there is nothing to mute, and the status strip
/// never switches the feature on by itself. Turning read-aloud on in Settings unmutes, so the choice made there is heard.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>Read-aloud is muted: playback stops at once and new summaries and alerts stay silent until unmuted.</summary>
    public bool AssistantSpeechMuted
    {
        get => _cfg.AssistantSpeechMuted;
        set
        {
            if (_cfg.AssistantSpeechMuted == value) return;
            _cfg.AssistantSpeechMuted = value;
            SpeechMuteChanged();
            // Saved at once: a restart (an update, a second instance) must not start talking again.
            Save();
        }
    }

    /// <summary>New monitoring messages are read aloud: read-aloud is on in Settings and not muted from the status strip.</summary>
    private bool ReadsAloud => AssistantReadAloud && !AssistantSpeechMuted;

    /// <summary>The mute button's label: what a click does now.</summary>
    public string SpeechMuteText => Loc.Get(AssistantSpeechMuted ? "monitor.toast.unmute" : "monitor.toast.mute");
    public string SpeechMuteTip => Loc.Get(AssistantSpeechMuted ? "monitor.toast.unmute.tip" : "monitor.toast.mute.tip");

    /// <summary>The status strip's speaker button: mute, or turn read-aloud back on.</summary>
    internal void ToggleSpeechMute() => AssistantSpeechMuted = !AssistantSpeechMuted;

    /// <summary>For --screenshot --fake-monitor-hover [muted|focus]: read-aloud on, muted or not; nothing is saved or spoken.</summary>
    internal void ShowSampleSpeechMute(bool muted)
    {
        _cfg.AssistantReadAloud = true;
        _cfg.AssistantSpeechMuted = muted;
        Raise(nameof(AssistantReadAloud));
        SpeechMuteChanged();
    }

    /// <summary>Muting (here or in another instance) stops what is being read; unmuting replays nothing, the next summary speaks.</summary>
    private void SpeechMuteChanged()
    {
        if (AssistantSpeechMuted) StopSpeech();
        Raise(nameof(AssistantSpeechMuted));
        Raise(nameof(SpeechMuteText));
        Raise(nameof(SpeechMuteTip));
    }
}
