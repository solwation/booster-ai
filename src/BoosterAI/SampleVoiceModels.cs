namespace BoosterAI;

/// <summary>
/// --fake-voice-models (#719, screenshots only): invented download states so Settings shows the Remove buttons. KB-Whisper Base and
/// Small and the Swedish embedded voices NST and Alma count as downloaded (Alma, not chosen with the default gender, is listed for
/// removal only), Medium and the English voices as not; nothing is read, run or deleted.
/// </summary>
internal static class SampleVoiceModels
{
    internal static void Install()
    {
        VoiceServices.Runtime = new Runtime();
        EmbeddedSpeechServices.Speech = new Speech();
    }

    /// <summary>
    /// --fake-speech-incomplete (#774, screenshots only): the Swedish voices downloaded as with --fake-voice-models, and the English
    /// voices prepared once but missing their model file, as Settings → AI assistance shows a voice whose file has gone.
    /// </summary>
    internal static void InstallIncompleteSpeech() => EmbeddedSpeechServices.Speech = new Speech(incompleteEnglish: true);

    /// <summary>
    /// --fake-speech-download (#721, screenshots only): the Swedish embedded voice NST mid-download (40% of its model file), so Settings →
    /// AI assistance shows the download's status line and progress bar; nothing is fetched and the download never finishes.
    /// </summary>
    internal static Task StartSpeechDownload(MainViewModel vm)
    {
        EmbeddedSpeechServices.Speech = new DownloadingSpeech();
        return vm.PrepareEmbeddedSpeechAsync(EmbeddedSpeechVoices.Swedish.Id);
    }

    private sealed class DownloadingSpeech : IEmbeddedSpeech
    {
        public bool IsPrepared(string voiceId) => false;
        public EmbeddedSpeechStatus GetStatus(string voiceId)
        {
            var voice = EmbeddedSpeechVoices.Find(voiceId) ?? EmbeddedSpeechVoices.Swedish;
            return new(voice.Id, false, true, voice.TotalBytes, voice.TotalBytes);
        }
        public async Task PrepareAsync(string wslDistro, string language, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation)
        {
            var model = (EmbeddedSpeechVoices.Find(language) ?? EmbeddedSpeechVoices.Swedish).Files[0];
            progress?.Report(new(VoicePreparationStage.Model, model.RelativePath, model.Bytes * 2 / 5, model.Bytes));
            await Task.Delay(Timeout.Infinite, cancellation).ConfigureAwait(false);
        }
        public Task<SpeechResult> SpeakAsync(string wslDistro, string text, string language, int volume, CancellationToken cancellation) =>
            Task.FromResult(SpeechResult.Failed);
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class Runtime : IVoiceRuntime
    {
        private readonly HashSet<string> _prepared = [VoiceSpeechModels.BaseId, VoiceSpeechModels.SmallId];
        public string ModelName => VoiceSpeechModels.Default.DisplayName;
        public bool IsPrepared => IsModelPrepared(VoiceSpeechModels.DefaultId);
        public bool IsModelPrepared(string modelId) => _prepared.Contains(VoiceSpeechModels.Find(modelId).Id);
        public VoiceModelStatus GetModelStatus(string modelId)
        {
            var spec = VoiceSpeechModels.Find(modelId);
            var prepared = IsModelPrepared(spec.Id);
            return new(spec.Id, prepared, true, prepared ? 0 : spec.TotalBytes, spec.TotalBytes);
        }
        public IReadOnlyList<VoiceInputDevice> GetInputDevices() => [new("sample-mic", "Example Microphone")];
        public IVoiceCapture CreateCapture() => throw new NotSupportedException();
        public IVoiceTranscriber CreateTranscriber(string wslDistro) => throw new NotSupportedException();
        public Task PrepareAsync(string wslDistro, IProgress<string>? progress, CancellationToken cancellation) => Task.CompletedTask;
        public Task<long> RemoveModelAsync(string modelId, CancellationToken cancellation) => Task.FromResult(0L);
    }

    private sealed class Speech(bool incompleteEnglish = false) : IEmbeddedSpeech
    {
        public bool IsPrepared(string voiceId) => voiceId is "sv" or "sv-female";
        public EmbeddedSpeechStatus GetStatus(string voiceId)
        {
            var voice = EmbeddedSpeechVoices.Find(voiceId) ?? EmbeddedSpeechVoices.Swedish;
            if (incompleteEnglish && voice.Language == "en")
                return new(voice.Id, false, true, voice.Files[0].Bytes, voice.TotalBytes, IsIncomplete: true);
            return new(voice.Id, IsPrepared(voice.Id), true, IsPrepared(voice.Id) ? 0 : voice.TotalBytes, voice.TotalBytes);
        }
        public Task PrepareAsync(string wslDistro, string language, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation) => Task.CompletedTask;
        public Task<SpeechResult> SpeakAsync(string wslDistro, string text, string language, int volume, CancellationToken cancellation) =>
            Task.FromResult(SpeechResult.Failed);
        public Task StopAsync() => Task.CompletedTask;
        public Task<long> RemoveAsync(string voiceId, CancellationToken cancellation) => Task.FromResult(0L);
    }
}
