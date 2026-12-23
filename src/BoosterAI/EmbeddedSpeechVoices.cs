namespace BoosterAI;

/// <summary>One pinned embedded voice (#706): a Piper voice converted for sherpa-onnx, plus the espeak-ng data it needs.</summary>
internal sealed record EmbeddedSpeechVoice(string Id, string DisplayName, string Repo, string Revision, string Model,
    IReadOnlyList<VoiceSpeechModelFile> Files)
{
    internal string Language => Id[..2];
    internal long TotalBytes { get; } = Files.Sum(f => f.Bytes);
    internal string PreparedMarkerName => "prepared-" + Id;
    internal string PreparedVersion => Revision + ":" + EmbeddedSpeechVoices.RuntimeVersion;
}

/// <summary>
/// Where read-aloud speech comes from (#706): the embedded voice (default, the same on every computer) or the operating
/// system's voices (the behaviour of #700). Licenses and distribution: see docs/DETAILS.md, "Embedded voice".
/// </summary>
internal static class EmbeddedSpeechVoices
{
    internal const string Embedded = "embedded";
    internal const string System = "system";
    /// <summary>The sherpa-onnx-node version in speech-package.json; a change re-runs preparation.</summary>
    internal const string RuntimeVersion = "sherpa-onnx-node-1.13.8:1";
    /// <summary>Approximate engine download (npm, one platform package), shown before the first voice is approved.</summary>
    internal const int EngineApproxMb = 36;

    internal static string NormalizeSource(string? value) => value?.Trim().ToLowerInvariant() == System ? System : Embedded;

    private static readonly VoiceSpeechModelFile[] EspeakFiles =
    [
        new("espeak-ng-data/phondata", 550424, "4e0288957874029a8c3c9f41a8f517ad4bf18127046decbdd4b9d1d6807ce3a3"),
        new("espeak-ng-data/phonindex", 39074, "3ca7b8fa3b42624e4b0f152707e7a39245fce569aa99ea47c055d9e622fcf0c4"),
        new("espeak-ng-data/phontab", 55796, "886f3fa402cb0ba73d483aa8ad000af47a6b7cc06293c75a97913fba68a530f6"),
        new("espeak-ng-data/intonations", 2040, "3f8af65fd3eda9759a10f021d61361c120871f463515229c925995c7f90918cc"),
        new("espeak-ng-data/sv_dict", 47836, "565f058b14f1c89c6bfa44fc3700793886a39c7818f1037ad1f4961fa7517509"),
        new("espeak-ng-data/en_dict", 166944, "71bd330ba8a2e3e8076e631508208ef49449d6147c17b7bd2b4b1e1468292e35"),
        new("espeak-ng-data/lang/gmq/sv", 25, "02727d3b25fc82409bd2cd1ebb444fdb2d5d3f3de7f76b95fc9ed9164c3e59c3"),
        new("espeak-ng-data/lang/gmw/en", 140, "4605d5330801de3641c6e366d15f129ea1f5ffbce8722642aba01ace07ab9c83"),
    ];

    /// <summary>sv_SE-nst-medium: trained by KBLab on the NST Swedish dataset (CC0).</summary>
    internal static readonly EmbeddedSpeechVoice Swedish = new("sv", "NST (Piper)", "csukuangfj/vits-piper-sv_SE-nst-medium",
        "04df2eea5794c14b235bb25f35f69bf4f7d5592d", "sv_SE-nst-medium.onnx",
        [
            new("sv_SE-nst-medium.onnx", 63104654, "61dd6f6a45801fb51117a74cff17957428d7156d747b163fa1fbb9c1df26278d"),
            new("tokens.txt", 763, "42d1a69ed2b91a51928a711aa228ed9f3dc021c6d359a3e9c4f37eb1d20f80bd"),
            .. EspeakFiles,
        ]);

    /// <summary>en_US-ljspeech-medium: trained on the public-domain LJ Speech dataset.</summary>
    internal static readonly EmbeddedSpeechVoice English = new("en", "LJ Speech (Piper)", "csukuangfj/vits-piper-en_US-ljspeech-medium",
        "34f390d13b9edbaa30c339127de0f9c4c5948c90", "en_US-ljspeech-medium.onnx",
        [
            new("en_US-ljspeech-medium.onnx", 63531507, "8ceba58a4b540d4e7e7e24ad079cf0d92762a4fd334e059f12940787c6c37b3d"),
            new("tokens.txt", 940, "ef3a7e4a8d1af0c9d4dc45aaae1a6242ebe24a7ed6f3d025a49eb29682784c6d"),
            .. EspeakFiles,
        ]);

    internal static readonly EmbeddedSpeechVoice Alma = new("sv-female", "Alma (Piper)", "csukuangfj2/vits-piper-sv_SE-alma-medium",
        "234f11acf206105e310f6067fef12773c4da4cfa", "sv_SE-alma-medium.onnx",
        [
            new("sv_SE-alma-medium.onnx", 63434768, "7308cc65b47570d31966eaa46c6477662d7457a3a10f5c603825e5a790e70912"),
            new("tokens.txt", 763, "42d1a69ed2b91a51928a711aa228ed9f3dc021c6d359a3e9c4f37eb1d20f80bd"),
            .. EspeakFiles,
        ]);

    internal static readonly EmbeddedSpeechVoice Joe = new("en-male", "Joe (Piper)", "csukuangfj/vits-piper-en_US-joe-medium",
        "cda0697165d154bb152754dcdf4ea4ad13650e37", "en_US-joe-medium.onnx",
        [
            new("en_US-joe-medium.onnx", 63201425, "c9dc0dd883bd662937e8986af97efb25636c557469bde904dc4fcc9344cd2918"),
            new("tokens.txt", 899, "da19d3f9a439574f66c072baafced1d1c79f42d8c5981619ea9274a7ab0dbba5"),
            new("espeak-ng-data/lang/gmw/en-US", 257, "41534c2a22df5dd4f1052ff9e1a33a3ea7bff5a26b5c02bdad5ba8ddb7524704"),
            .. EspeakFiles,
        ]);

    internal static readonly IReadOnlyList<EmbeddedSpeechVoice> All = [Swedish, English, Alma, Joe];

    internal static EmbeddedSpeechVoice? Find(string? id) => All.FirstOrDefault(v => v.Id == id);

    // Keep the original voice IDs and prepared markers for existing installations.
    internal static string Select(string language, string gender) => (language, gender) switch
    {
        ("sv", "female") => Alma.Id,
        ("en", "male") => Joe.Id,
        _ => language,
    };
}
