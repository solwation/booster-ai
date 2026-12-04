using Xunit;

public class LinuxOnlyTests
{
    [Fact]
    public void WindowsSkipsWithTheReasonAndLinuxRuns()
    {
        Assert.Null(LinuxOnly.SkipReason(linux: true, LinuxOnly.Shell));
        var reason = LinuxOnly.SkipReason(linux: false, LinuxOnly.Shell);
        Assert.StartsWith("Linux only: it runs a real Linux shell fixture", reason);
        Assert.EndsWith("The Linux test run covers it.", reason);
        // The attributes follow the platform this suite runs on.
        Assert.Equal(OperatingSystem.IsLinux(), new LinuxFactAttribute().Skip is null);
        Assert.Equal(OperatingSystem.IsLinux(), new LinuxTheoryAttribute(LinuxOnly.FileSystem).Skip is null);
    }
}
