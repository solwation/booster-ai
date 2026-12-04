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
