using BoosterAI;
using Xunit;

/// <summary>
/// Tests that can only run on Linux. On Windows xunit reports them as skipped with the reason, rather than as a pass that
/// ran nothing. The Windows suite never starts these fixtures through WSL (a CI runner has no distro), so the Linux test
/// run (WSL or ubuntu-latest) covers them. The test body keeps its own guard: it also checks extra tools such as
/// script(1) or python3, and it keeps the platform analyzer satisfied.
/// </summary>
internal static class LinuxOnly
{
    public const string Shell = "it runs a real Linux shell fixture (bash, script(1), python3 or tab-lib.sh), which Windows has only inside WSL";
    public const string FileSystem = "it needs a Linux file system (/proc, Unix file modes or symbolic links)";
    public const string Behaviour = "it checks native Linux behaviour (paths, terminals, updates) that Windows replaces with its own";

    /// <summary>The skip reason on a platform without Linux, or null where the test runs.</summary>
    public static string? SkipReason(bool linux, string reason) =>
        linux ? null : "Linux only: " + reason + ". The Linux test run covers it.";
}

public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute(string reason = LinuxOnly.Shell) => Skip = LinuxOnly.SkipReason(OperatingSystem.IsLinux(), reason);
}

public sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute(string reason = LinuxOnly.Shell) => Skip = LinuxOnly.SkipReason(OperatingSystem.IsLinux(), reason);
}

/// <summary>
/// Voice input is off on Intel Macs (PlatformSupport.Voice, #636): onnxruntime-node has no darwin-x64 binary, so there is
/// no button, key, settings page or warmup. Tests of that UI and warmup are skipped there with this reason.
/// </summary>
internal static class VoicePlatform
{
    public const string Reason = "Not on an Intel Mac: voice input is off there because onnxruntime-node ships no darwin-x64 binary (#636). The other test runs cover it.";
    public static string? SkipReason(bool supported) => supported ? null : Reason;
}

public sealed class VoiceFactAttribute : FactAttribute
{
    public VoiceFactAttribute() => Skip = VoicePlatform.SkipReason(PlatformSupport.Voice);
}

public sealed class VoiceTheoryAttribute : TheoryAttribute
{
    public VoiceTheoryAttribute() => Skip = VoicePlatform.SkipReason(PlatformSupport.Voice);
}

/// <summary>
/// The embedded terminal sizes the CLI of hidden (headless) tabs, which macOS has since #635 when python3 can run the host.
/// Without it macOS tabs run in visible Terminal windows, which own the size: tests of the CLI size it sends are skipped then.
/// </summary>
public sealed class EmbeddedTerminalFactAttribute : FactAttribute
{
    public const string Reason = "Not on this macOS: without a usable python3 tabs run in Terminal windows that own the CLI size (#618, #635). The Windows and Linux test runs cover it.";
    public EmbeddedTerminalFactAttribute() => Skip = OperatingSystem.IsMacOS() && !BoosterAI.Launcher.CanRunHeadless() ? Reason : null;
}
