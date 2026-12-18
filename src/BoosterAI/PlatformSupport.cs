namespace BoosterAI;

/// <summary>
/// What the macOS preview (#618) supports, as pure decisions that tests check on any OS. macOS builds are unsigned
/// previews: tabs run hidden in the embedded terminal through the python3 pty host when it can run (#635), else in Terminal (<see cref="Launcher.MacCommands"/>), WSL settings are hidden as on Linux, the update
/// bar replaces the BoosterAI.app bundle (<see cref="UpdateLogic.MacAppBundle"/>, #634), and voice input records with
/// CoreAudio (<see cref="VoiceAudioMac"/>) on Apple Silicon only (#636).
/// </summary>
internal static class PlatformSupport
{
    /// <summary>
    /// Voice input: Windows, Linux and Apple Silicon Macs (#636). The local speech model runs on onnxruntime-node, whose
    /// npm package ships no darwin-x64 binary, so on an Intel Mac the button, push-to-talk key, settings page and warmup stay off.
    /// </summary>
    internal static bool VoiceSupported(bool macOS, System.Runtime.InteropServices.Architecture arch) =>
        !macOS || arch == System.Runtime.InteropServices.Architecture.Arm64;

    internal static bool Voice => VoiceSupported(OperatingSystem.IsMacOS(), System.Runtime.InteropServices.RuntimeInformation.OSArchitecture);
}
