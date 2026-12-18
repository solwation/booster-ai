namespace BoosterAI;

/// <summary>One pinned file inside a local KB-Whisper model revision.</summary>
internal sealed record VoiceSpeechModelFile(string RelativePath, long Bytes, string Sha256);

/// <summary>
/// Metadata, pinned files and per-model timing for a selectable local Swedish speech model (#605). PreviewInterval is the pause
/// between previews while recording; CancelGrace is how long a preview cancelled at key release may take to stop before its
/// worker is reaped and the model reloaded (#613): it must cover one uninterruptible encoder pass of this model (#646).
/// </summary>
internal sealed record VoiceSpeechModelInfo(
    string Id,
    string ShortName,
    string DisplayName,
    string Repo,
    string Revision,
    int ApproxDownloadMb,
    TimeSpan PreviewInterval,
    TimeSpan CancelGrace,
    IReadOnlyList<VoiceSpeechModelFile> Files)
{
    internal long TotalBytes { get; } = Files.Sum(f => f.Bytes);
    internal string PreparedMarkerName => "prepared-" + Id;
    internal string PreparedVersion => Revision + ":" + VoiceSpeechModels.RuntimeVersion;
}

/// <summary>Pinned catalog of local Swedish KB-Whisper models (Apache-2.0, q8 CPU ONNX).</summary>
internal static class VoiceSpeechModels
{
    internal const string RuntimeVersion = "transformers-4.3.2:1";
    internal const string BaseId = "base";
    internal const string SmallId = "small";
    internal const string MediumId = "medium";
    internal const string DefaultId = SmallId;

    private const string SharedPreprocessorSha256 = "a6a76d28c93edb273669eb9e0b0636a2bddbb1272c3261e47b7ca6dfdbac1b8d";
    private const string SharedTokenizerSha256 = "b2eda7f36f7ca45f3be94a568f1623453b4246083013dfe5db3fe43b9b35dd1b";
    private const string SharedTokenizerConfigSha256 = "053e40687c8ad71e74ebab784a129d88b3e768ac156880d8542610b9153af307";

    internal static readonly VoiceSpeechModelInfo Base = new(
        BaseId, "Base", "KB-Whisper Base", "KBLab/kb-whisper-base", "1499d2d2f0c7ed545bd6f2eec85287cf8d8c8b38",
        ApproxDownloadMb: 186,
        PreviewInterval: TimeSpan.FromSeconds(1),
        CancelGrace: VoiceTranscriber.CancelGrace,
        Files:
        [
            new("config.json", 3622, "a405d001093c14cfabce8eaf303321d7ab848c13f16ff52ab138ab9788220bf7"),
            new("generation_config.json", 3753, "92e8ce35806d0760959690be2ae4ec1d3b9db8a43f3b55d01035e8f720b394b8"),
            new("preprocessor_config.json", 339, SharedPreprocessorSha256),
            new("tokenizer.json", 3931232, SharedTokenizerSha256),
            new("tokenizer_config.json", 282604, SharedTokenizerConfigSha256),
            new("onnx/encoder_model_quantized.onnx", 23123019, "f533d80430991d585941328a55307af6a8420496056b6674c6a6470011f73d0f"),
            new("onnx/decoder_model_merged_quantized.onnx", 158947697, "bdc5a362ffbca77aad5afdc4ed8d98dc3b54b44fa648cb1895fdc3a0c2c9f79c"),
        ]);

    internal static readonly VoiceSpeechModelInfo Small = new(
        SmallId, "Small", "KB-Whisper Small", "KBLab/kb-whisper-small", "3564d61a42fc210ceaa55a22a96dd64478959c78",
        ApproxDownloadMb: 411,
        PreviewInterval: TimeSpan.FromSeconds(2.5),
        CancelGrace: VoiceTranscriber.CancelGrace,
        Files:
        [
            new("config.json", 3690, "140db3a6a718f234e0b6ddbd12841fde9180b97b8689840601d4f4acc8c1d4e1"),
            new("generation_config.json", 3911, "90d06484338974d48edd3c047c304e139e978d1b2b8fd6eef129f4261f52f12f"),
            new("preprocessor_config.json", 339, SharedPreprocessorSha256),
            new("tokenizer.json", 3931232, SharedTokenizerSha256),
            new("tokenizer_config.json", 282604, SharedTokenizerConfigSha256),
            new("onnx/encoder_model_quantized.onnx", 92169288, "61b11cc46d251167fbeb6e423b9d4da8672f14e175afbd974204e534c61652a7"),
            new("onnx/decoder_model_merged_quantized.onnx", 314495772, "d086c6efe30770ed137621c7999145cc757c171306a0e392cb7bb438ac4a08f0"),
        ]);

    internal static readonly VoiceSpeechModelInfo Medium = new(
        MediumId, "Medium", "KB-Whisper Medium", "KBLab/kb-whisper-medium", "0abe10b9d7f75d0902656e5c06c5c4d549604dc5",
        ApproxDownloadMb: 990,
        PreviewInterval: TimeSpan.FromSeconds(4.5),
        // A preview cancelled at key release first finishes its encoder pass: up to 15 s for Medium on a loaded 6-core laptop.
        // Reaping it after the 5 s default reloaded the model at release in 11 of 32 dictations (#646).
        CancelGrace: TimeSpan.FromSeconds(20),
        Files:
        [
            new("config.json", 3592, "11dcf5ae76605d0870db8e1cbb5edcb2d150d61adec08160800bdd17240572c4"),
            new("generation_config.json", 3700, "b6c99c4eb9645b4229d6d7ec6d662babdf16aafa6acee286897111077cd26bd8"),
            new("preprocessor_config.json", 339, SharedPreprocessorSha256),
            new("tokenizer.json", 3931232, SharedTokenizerSha256),
            new("tokenizer_config.json", 282604, SharedTokenizerConfigSha256),
            new("onnx/encoder_model_quantized.onnx", 313154563, "8cff0cb27e74115473b506b7c50efe05db74117c4e674980a7e15417f6340d9b"),
            new("onnx/decoder_model_merged_quantized.onnx", 672556230, "ca2315e8060b244493fc67a5134ba8584081dadbc06630585eff6a0ad8e4af5c"),
        ]);

    internal static readonly IReadOnlyList<VoiceSpeechModelInfo> All = [Base, Small, Medium];
    internal static VoiceSpeechModelInfo Default => Small;

    internal static string Normalize(string? id)
    {
        var value = (id ?? "").Trim().ToLowerInvariant();
        return value switch
        {
            BaseId => BaseId,
            SmallId => SmallId,
            MediumId => MediumId,
            _ => DefaultId,
        };
    }

    /// <summary>The stored explicit choice: a known id, or "" when the user has not chosen (#611).</summary>
    internal static string NormalizeChoice(string? id)
    {
        var value = (id ?? "").Trim().ToLowerInvariant();
        return value is BaseId or SmallId or MediumId ? value : "";
    }

    /// <summary>
    /// The model dictation uses. An explicit choice (the Chosen flag) always wins. Without one, an existing install that only has Base keeps
    /// using it (no download without approval); everything else, including new installs, gets the default (#605, #611).
    /// </summary>
    internal static string Resolve(string? choice, bool chosen, Func<string, bool> isPrepared)
    {
        var explicitId = chosen ? NormalizeChoice(choice) : "";
        if (explicitId.Length > 0) return explicitId;
        return !isPrepared(DefaultId) && isPrepared(BaseId) ? BaseId : DefaultId;
    }

    internal static VoiceSpeechModelInfo Find(string? id) => Normalize(id) switch
    {
        BaseId => Base,
        MediumId => Medium,
        _ => Small,
    };

    /// <summary>Formats a decimal megabyte estimate matching the HuggingFace/benchmark figures (186 / 411 / 990 MB).</summary>
    internal static string FormatApproxSize(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        if (bytes < 1_000_000) return "< 1 MB";
        var mb = (int)Math.Round(bytes / 1_000_000d, MidpointRounding.AwayFromZero);
        return $"~{Math.Max(1, mb)} MB";
    }
}
