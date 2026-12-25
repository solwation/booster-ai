namespace BoosterAI;

/// <summary>Removing one downloaded embedded read-aloud voice (#719).</summary>
internal sealed partial class EmbeddedSpeech
{
    /// <summary>
    /// Deletes the voice's marker and its own folder under models/ (its model and its copy of espeak-ng-data), keeping the
    /// sherpa-onnx engine, the scripts and the other voices. Refuses while a preparation runs; holds the synthesis gate so no
    /// worker reads the files while they are deleted, and ends the loaded worker first.
    /// </summary>
    public async Task<long> RemoveAsync(string voiceId, CancellationToken cancellation)
    {
        var voice = EmbeddedSpeechVoices.Find(voiceId) ?? throw new ArgumentException(voiceId, nameof(voiceId));
        if (!await _preparation.WaitAsync(0, cancellation).ConfigureAwait(false)) throw Error("assistant.speech.embedded.remove.busy");
        try
        {
            await _gate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                _idle?.Dispose();
                _idle = null;
                await StopWorkerAsync().ConfigureAwait(false);
                _incomplete.TryRemove(voice.Id, out _);
                var others = EmbeddedSpeechVoices.All.Where(v => v != voice).Select(v => (v.Repo, v.Revision)).ToList();
                return await Task.Run(() => LocalModelRemoval.Remove(DirectoryPath, [voice.PreparedMarkerName], voice.Repo, voice.Revision, others),
                    CancellationToken.None).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new EmbeddedSpeechException(Loc.Get("assistant.speech.embedded.remove.failed")); }
        finally { _preparation.Release(); }
    }
}
