namespace BoosterAI;

public sealed partial class InstallWizardViewModel
{
    private bool _prepareVoiceInput, _isPreparingVoice, _isVoiceCancelling;
    private VoicePreparationProgress? _voiceProgress;
    private CancellationTokenSource? _voicePreparationCancel;

    public string InstallHeading => Loc.Get(IsWorking ? "setup.install.running" : "setup.install.heading");

    public bool PrepareVoiceInput
    {
        get => _prepareVoiceInput;
        set { if (!IsWorking) Set(ref _prepareVoiceInput, value); }
    }
    public bool IsPreparingVoice { get => _isPreparingVoice; private set => Set(ref _isPreparingVoice, value); }
    public bool IsVoiceCancelling { get => _isVoiceCancelling; private set => Set(ref _isVoiceCancelling, value); }
    public double VoicePercent => _voiceProgress?.Percent ?? 0;
    // #625: the bar shows only while IsWorking; a hidden indeterminate bar keeps animating and redrawing the window.
    public bool IsVoiceIndeterminate => IsWorking && (_voiceProgress?.IsIndeterminate ?? true);
    public string VoiceDetail => _voiceProgress?.DetailText ?? "";

    // The setup process owns this operation independently of the installed app's Settings window.
    internal Func<string, IProgress<VoicePreparationProgress>, CancellationToken, Task>? PrepareVoiceRuntime { get; set; }

    private Task RunVoicePreparationAsync(string distro, IProgress<VoicePreparationProgress> progress, CancellationToken token)
    {
        if (PrepareVoiceRuntime is { } custom) return custom(distro, progress, token);
        var runtime = VoiceServices.Runtime ?? throw new InvalidOperationException("Voice runtime unavailable");
        return runtime.PrepareDetailedAsync(distro, VoiceSpeechModels.Normalize(_existing?.VoiceSpeechModel), progress, token);
    }

    private async Task PrepareOptionalVoiceAsync()
    {
        using var cancel = new CancellationTokenSource();
        _voicePreparationCancel = cancel;
        IsPreparingVoice = true;
        IsVoiceCancelling = false;
        UpdateVoiceProgress(new(VoicePreparationStage.Checking));
        var progress = new Progress<VoicePreparationProgress>(value =>
        {
            // Progress<T> can post a final update after completion or cancellation.
            if (ReferenceEquals(_voicePreparationCancel, cancel) && !cancel.IsCancellationRequested)
                UpdateVoiceProgress(value);
        });
        string note;
        try
        {
            await RunVoicePreparationAsync(_existing?.WslDistro ?? new AppConfig().WslDistro, progress, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            note = Loc.Get("setup.voice.ready");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { note = Loc.Get("setup.voice.cancelled"); }
        catch (Exception) { note = Loc.Get("setup.voice.failed"); }
        finally
        {
            _voicePreparationCancel = null;
            IsPreparingVoice = false;
            IsVoiceCancelling = false;
        }
        DoneNote = string.Join("\n\n", new[] { DoneNote, note }.Where(s => s.Length > 0));
    }

    private void UpdateVoiceProgress(VoicePreparationProgress progress)
    {
        _voiceProgress = progress;
        Status = progress.StatusText;
        Raise(nameof(VoicePercent));
        Raise(nameof(IsVoiceIndeterminate));
        Raise(nameof(VoiceDetail));
    }

    public void CancelVoicePreparation()
    {
        if (_voicePreparationCancel is null || IsVoiceCancelling) return;
        IsVoiceCancelling = true;
        Status = Loc.Get("setup.voice.cancelling");
        _voicePreparationCancel.Cancel();
    }
}
