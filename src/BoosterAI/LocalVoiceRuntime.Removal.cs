namespace BoosterAI;

/// <summary>Removing one downloaded speech-recognition model (#719).</summary>
internal sealed partial class LocalVoiceRuntime
{
    /// <summary>The prepared markers of a model: its own, and for Base the pre-#605 single marker.</summary>
    internal static IReadOnlyList<string> MarkerNames(VoiceSpeechModelInfo spec) =>
        spec.Id == VoiceSpeechModels.BaseId ? [spec.PreparedMarkerName, "prepared"] : [spec.PreparedMarkerName];

    /// <summary>
    /// Deletes the model's markers and its own folder under models/, keeping the shared Node.js dependencies, the scripts and the
    /// other models. Refuses (with a message for the UI) while any preparation runs; a preparation started during the removal
    /// waits for it, through the same gate. A loaded or warming model is ended first so no worker holds its files open.
    /// </summary>
    public async Task<long> RemoveModelAsync(string modelId, CancellationToken cancellation)
    {
        var spec = VoiceSpeechModels.Find(modelId);
        if (!await preparation.WaitAsync(0, cancellation).ConfigureAwait(false)) throw Error("voice.remove.busy");
        try
        {
            await _models.SuspendAsync().ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            var others = VoiceSpeechModels.All.Where(o => o.Id != spec.Id).Select(o => (o.Repo, o.Revision)).ToList();
            return await Task.Run(() => LocalModelRemoval.Remove(DirectoryPath, MarkerNames(spec), spec.Repo, spec.Revision, others),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new InvalidOperationException(Loc.Format("voice.remove.failed", spec.DisplayName), ex); }
        finally { _models.Resume(); preparation.Release(); }
    }
}
