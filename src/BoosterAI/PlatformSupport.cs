namespace BoosterAI;

/// <summary>
/// What the macOS preview (#618) supports, as pure decisions that tests check on any OS. macOS builds are unsigned
/// previews: tabs open in Terminal (<see cref="Launcher.MacCommands"/>), WSL settings are hidden as on Linux, the update
/// bar replaces the BoosterAI.app bundle (<see cref="UpdateLogic.MacAppBundle"/>, #634), and voice input stays hidden
/// until it has CoreAudio capture and the microphone permission.
/// </summary>
internal static class PlatformSupport
{
    /// <summary>Voice input: Windows and Linux only; on macOS the button, push-to-talk key, settings page and warmup are off.</summary>
    internal static bool VoiceSupported(bool macOS) => !macOS;

    internal static bool Voice => VoiceSupported(OperatingSystem.IsMacOS());
}
