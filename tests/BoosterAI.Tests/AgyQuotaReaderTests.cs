using System.Diagnostics;
using BoosterAI;
using Xunit;

public class AgyQuotaReaderTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-15T10:00:00Z");
    private static string Report(string buckets) => """
        {"num_turns":0,"usage":{"total_tokens":0},"command":{"name":"usage","data":{"groups":[{"buckets":[
        """ + buckets + "]}]}}}";

    [Fact]
    public void ReadsMostConstrainedGroupWithoutInventingMissingReset()
    {
        var report = AgyQuotaReader.Parse("shell banner\n" + Report("""
            {"window":"5h","remaining_fraction":1},
            {"window":"5h","remaining_fraction":0.45,"reset_time":"2026-12-15T13:00:00Z"},
            {"window":"weekly","remaining_fraction":0.8}
            """), Now);
        Assert.Equal(QuotaReadStatus.Current, report.RefreshStatus);
        Assert.Equal(Now, report.At);
        Assert.Equal(55, report.Session!.UsedPercent);
        Assert.Equal(300, report.Session.Minutes);
        Assert.Equal(Now.AddHours(3), report.Session.ResetsAt);
        Assert.Equal(20, report.Week!.UsedPercent);
        Assert.Null(report.Week.ResetsAt);
        Assert.Equal(10080, report.Week.Minutes);
    }

    [Fact]
    public void SkipsDisabledInvalidAndUnknownWindowsAndChoosesEarliestEqualReset()
    {
        var result = AgyQuotaReader.Parse(Report("""
            {"window":"5h","remaining_fraction":0,"disabled":true},
            {"window":"5h","remaining_fraction":-0.1},
            {"window":"5h","remaining_fraction":"0"},
            {"window":"monthly","remaining_fraction":0},
            {"window":"weekly","remaining_fraction":2},
            {"window":"5h","remaining_fraction":0.7},
            {"window":"5h","remaining_fraction":0.7,"reset_time":"2026-12-15T13:00:00Z"},
            {"window":"5h","remaining_fraction":0.7,"reset_time":"2026-12-15T12:00:00Z"}
            """), Now);
        Assert.Equal(30, result.Session!.UsedPercent);
        Assert.Equal(Now.AddHours(2), result.Session.ResetsAt);
        Assert.Null(result.Week);
        Assert.False(result.WeekAbsent);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"command\":{\"name\":\"usage\"}}")]
    public void InvalidResponsesDoNotBecomeFreshReadings(string response)
    {
        var result = AgyQuotaReader.Parse(response, Now);
        Assert.Equal(QuotaReadStatus.Failed, result.RefreshStatus);
        Assert.Null(result.At);
    }

    [Fact]
    public void RequiresAZeroTurnZeroTokenUsageCommand()
    {
        var valid = Report("""{"window":"5h","remaining_fraction":0.5}""");
        foreach (var invalid in new[] { valid.Replace("\"num_turns\":0", "\"num_turns\":1"),
            valid.Replace("\"total_tokens\":0", "\"total_tokens\":1"), valid.Replace("\"name\":\"usage\"", "\"name\":\"chat\"") })
            Assert.Equal(QuotaReadStatus.Failed, AgyQuotaReader.Parse(invalid, Now).RefreshStatus);
        Assert.Equal(QuotaReadStatus.Unavailable, AgyQuotaReader.Parse(Report(""), Now).RefreshStatus);
    }

    [LinuxTheory]
    [InlineData("1.5.30", false)]
    [InlineData("unknown", false)]
    [InlineData("2.0.0", false)]
    [InlineData("1.5.31", true)]
    [InlineData("1.6.0", true)]
    public void UnsupportedVersionsNeverReceiveAUsageArgument(string version, bool supported)
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Path.Combine(Path.GetTempPath(), "booster-agy-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Process? process = null;
        try
        {
            var stub = Path.Combine(dir, "agy");
            File.WriteAllText(stub, "#!/bin/bash\nif [[ $1 == --version ]]; then printf '%s\\n' \"$TEST_AGY_VERSION\"; else printf '%s\\n' \"$*\" > \"$TEST_AGY_CALL\"; fi\n");
            File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var psi = new ProcessStartInfo("bash") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(AgyQuotaReader.Script);
            psi.Environment["PATH"] = dir + ":/usr/bin:/bin";
            psi.Environment["TEST_AGY_VERSION"] = version;
            psi.Environment["TEST_AGY_CALL"] = Path.Combine(dir, "called");
            process = Process.Start(psi)!;
            Assert.True(process.WaitForExit(8000));
            Assert.Equal(0, process.ExitCode);
            Assert.Equal(supported, File.Exists(Path.Combine(dir, "called")));
            if (supported) Assert.Equal("usage --json", File.ReadAllText(Path.Combine(dir, "called")).Trim());
            else Assert.Contains("BOOSTER_AGY_USAGE_UNAVAILABLE", process.StandardOutput.ReadToEnd());
        }
        finally
        {
            if (process is { HasExited: false }) { process.Kill(entireProcessTree: true); process.WaitForExit(); }
            process?.Dispose();
            Directory.Delete(dir, true);
        }
    }
}
