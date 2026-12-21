using Avalonia;
using Avalonia.Controls;

namespace BoosterAI;

/// <summary>The confirmation before one downloaded model or voice is removed (#719); tests answer it through <see cref="Override"/>.</summary>
internal static class ModelRemovalPrompt
{
    internal static Func<ChoiceQuestion, Task<bool>>? Override { get; set; }

    /// <summary>The question names the model and its size on disk; Cancel is the default.</summary>
    internal static ChoiceQuestion Question(string name, long bytes) =>
        new(Loc.Get("model.remove.title"), Loc.Format("model.remove.heading", name),
            Loc.Format("model.remove.body", name, VoiceSpeechModels.FormatApproxSize(bytes)), Loc.Get("model.remove.confirm"), Loc.Get("cancel"));

    internal static async Task<bool> ConfirmAsync(Visual owner, ChoiceQuestion question)
    {
        if (Override is { } answer) return await answer(question);
        if (TopLevel.GetTopLevel(owner) is not Window window) return false;
        return await new ConfirmChoiceWindow(question).ShowDialog<ChoiceAnswer>(window) == ChoiceAnswer.Confirm;
    }
}

/// <summary>Removal state of one speech-recognition model card in Settings → Voice (#719).</summary>
public sealed partial class VoiceSpeechModelOption
{
    private bool _hasLocalFiles, _canRemove;

    /// <summary>Some of the model's files are on disk (prepared, or a partial download).</summary>
    public bool HasLocalFiles => _hasLocalFiles;
    public bool CanRemove => _canRemove;
    public string RemoveText => Loc.Get("model.remove.button");
    public string RemoveAccessibleName => Loc.Format("model.remove.accessible", Title);
    internal long LocalBytes { get; private set; }

    internal void UpdateRemoval(VoiceModelStatus status, bool idle)
    {
        LocalBytes = status.IsPrepared ? status.TotalModelBytes : Math.Max(0, status.TotalModelBytes - status.RemainingModelBytes);
        Set(ref _hasLocalFiles, status.IsPrepared || LocalBytes > 0, nameof(HasLocalFiles));
        Set(ref _canRemove, idle && _hasLocalFiles, nameof(CanRemove));
        Raise(nameof(RemoveText)); Raise(nameof(RemoveAccessibleName));
    }
}

/// <summary>Removal state of one embedded read-aloud voice in Settings → AI assistance (#719).</summary>
public sealed partial class EmbeddedSpeechVoiceOption
{
    private bool _hasLocalFiles, _canRemove;

    public bool HasLocalFiles => _hasLocalFiles;
    public bool CanRemove => _canRemove;
    public string RemoveText => Loc.Get("model.remove.button");
    public string RemoveAccessibleName => Loc.Format("model.remove.accessible", Title);
    internal long LocalBytes { get; private set; }

    internal void UpdateRemoval(EmbeddedSpeechStatus status, bool idle)
    {
        LocalBytes = status.IsPrepared ? status.TotalBytes : Math.Max(0, status.TotalBytes - status.RemainingBytes);
        Set(ref _hasLocalFiles, status.IsPrepared || LocalBytes > 0, nameof(HasLocalFiles));
        Set(ref _canRemove, idle && _hasLocalFiles, nameof(CanRemove));
        Raise(nameof(RemoveText)); Raise(nameof(RemoveAccessibleName));
    }
}

/// <summary>
/// Removing one downloaded speech-recognition model or embedded voice from Settings (#719). A removal never runs beside a
/// download of the same kind: the buttons are off while one runs, the view model refuses, and the runtimes refuse through their
/// preparation gate. Afterwards the status shows the model as not downloaded, so it can be downloaded again.
/// </summary>
public sealed partial class MainViewModel
{
    private bool _voiceModelRemoving, _embeddedSpeechRemoving;
    private Task _voiceModelRemovalTask = Task.CompletedTask, _embeddedSpeechRemovalTask = Task.CompletedTask;

    public bool VoiceModelRemoving
    {
        get => _voiceModelRemoving;
        private set
        {
            if (!Set(ref _voiceModelRemoving, value)) return;
            Raise(nameof(CanPrepareVoice));
            RefreshVoiceModelStatuses(updateStatusText: false);
        }
    }

    public bool EmbeddedSpeechRemoving
    {
        get => _embeddedSpeechRemoving;
        private set
        {
            if (!Set(ref _embeddedSpeechRemoving, value)) return;
            RefreshEmbeddedSpeech();
        }
    }

    /// <summary>No download, removal or shutdown of the speech-recognition models is under way.</summary>
    private bool VoiceModelRemovalIdle => !VoicePreparing && !_voiceModelRemoving && !_voicePreparationStopped && VoiceServices.Runtime is not null;

    private bool EmbeddedSpeechRemovalIdle => !EmbeddedSpeechPreparing && !_embeddedSpeechRemoving && !_embeddedSpeechStopped && EmbeddedSpeechSupported;

    internal Task VoiceModelRemovalTask => _voiceModelRemovalTask;
    internal Task EmbeddedSpeechRemovalTask => _embeddedSpeechRemovalTask;

    /// <summary>The confirmation for removing this model, or null when it has nothing on disk or something else runs.</summary>
    internal ChoiceQuestion? VoiceModelRemovalQuestion(string modelId)
    {
        var option = VoiceSpeechModelOptions.FirstOrDefault(o => o.Id == VoiceSpeechModels.Find(modelId).Id);
        return option is { CanRemove: true } ? ModelRemovalPrompt.Question(VoiceSpeechModels.Find(modelId).DisplayName, option.LocalBytes) : null;
    }

    internal ChoiceQuestion? EmbeddedSpeechRemovalQuestion(string voiceId)
    {
        var option = EmbeddedSpeechVoiceOptions.FirstOrDefault(o => o.Voice.Id == voiceId);
        return option is { CanRemove: true } ? ModelRemovalPrompt.Question(option.Title, option.LocalBytes) : null;
    }

    /// <summary>Removes one confirmed speech-recognition model; the outcome or the error shows in the model status line.</summary>
    public Task RemoveVoiceModelAsync(string modelId)
    {
        var spec = VoiceSpeechModels.Find(modelId);
        if (!VoiceModelRemovalIdle || VoiceServices.Runtime is not { } runtime) return _voiceModelRemovalTask;
        VoiceModelRemoving = true;
        VoicePreparation = Loc.Format("model.remove.removing", spec.DisplayName);
        return _voiceModelRemovalTask = RunAsync();

        async Task RunAsync()
        {
            try
            {
                var freed = await runtime.RemoveModelAsync(spec.Id, CancellationToken.None);
                VoicePreparation = Loc.Format("model.remove.done", spec.DisplayName, VoiceSpeechModels.FormatApproxSize(freed));
            }
            catch (Exception ex) { VoicePreparation = RemovalError(ex, spec.DisplayName); }
            finally
            {
                VoiceModelRemoving = false;
                Raise(nameof(VoiceSpeechModel));
            }
        }
    }

    /// <summary>Removes one confirmed embedded voice; the outcome or the error shows below the voices.</summary>
    public Task RemoveEmbeddedSpeechAsync(string voiceId)
    {
        if (!EmbeddedSpeechRemovalIdle || EmbeddedSpeechVoices.Find(voiceId) is null) return _embeddedSpeechRemovalTask;
        var name = EmbeddedSpeechVoiceOptions.First(o => o.Voice.Id == voiceId).Title;
        EmbeddedSpeechRemoving = true;
        _embeddedSpeechProgress = null;
        EmbeddedSpeechPreparation = Loc.Format("model.remove.removing", name);
        RaiseEmbeddedSpeechProgress();
        return _embeddedSpeechRemovalTask = RunAsync();

        async Task RunAsync()
        {
            try
            {
                var freed = await EmbeddedSpeechServices.Speech.RemoveAsync(voiceId, CancellationToken.None);
                EmbeddedSpeechPreparation = Loc.Format("model.remove.done", name, VoiceSpeechModels.FormatApproxSize(freed));
            }
            catch (Exception ex) { EmbeddedSpeechPreparation = RemovalError(ex, name); }
            finally
            {
                EmbeddedSpeechRemoving = false;
                RaiseEmbeddedSpeechProgress();
            }
        }
    }

    /// <summary>The runtimes' own messages are already UI text; anything else gets the generic failure naming the model.</summary>
    private static string RemovalError(Exception ex, string name) =>
        ex is InvalidOperationException and not ObjectDisposedException && ex.Message.Length > 0 ? ex.Message : Loc.Format("voice.remove.failed", name);
}
