using System.Diagnostics;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// macOS (#653): hidden tabs and the agent check get the login shell's PATH, so an agent in a directory that only the zsh
/// files add (Homebrew, ~/.local/bin) is found when BoosterAI starts from Dock or Finder. The pure parts run everywhere; the
/// real chain runs on Linux and macOS with a stand-in login shell through <see cref="MacShellPath.Override"/>.
/// </summary>
[Collection(ConfigFileCollection.Name)] // real shells and a PTY host: never next to the parallel CPU-heavy classes
public sealed class MacShellPathTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-macpath").FullName;

    public void Dispose()
    {
        TestShell.StopLeftovers(_root);
        Directory.Delete(_root, recursive: true);
    }

    private static string Marked(string path) => MacShellPath.Begin + path + MacShellPath.End;

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("no markers here", null)]
    [InlineData("<<BOOSTERAI-PATH:/a:/b", null)]
    [InlineData("<<BOOSTERAI-PATH:/a:/b:BOOSTERAI-PATH>>", "/a:/b")]
    // An interactive zsh may greet, set the title or print plugin output around the marked PATH.
    [InlineData("Welcome!\n\u001b]0;title\u0007<<BOOSTERAI-PATH:/opt/homebrew/bin:/usr/bin:BOOSTERAI-PATH>>\nbye", "/opt/homebrew/bin:/usr/bin")]
    public void ParseTakesOnlyThePathBetweenTheMarkers(string? output, string? path) =>
        Assert.Equal(path, MacShellPath.Parse(output));

    [Fact]
    public void MergeKeepsTheLoginOrderThenTheAppsPathThenTheUsualDirectories()
    {
        Assert.Equal("/Users/me/.nvm/bin:/usr/bin:/bin:/usr/sbin:/opt/homebrew/bin:/usr/local/bin:/Users/me/.local/bin",
            MacShellPath.Merge("/Users/me/.nvm/bin:/usr/bin::/bin", "/usr/bin:/bin:/usr/sbin", "/Users/me/"));
        // The login shell may already have them: each directory once, in its first place.
        Assert.Equal("/Users/me/.local/bin:/opt/homebrew/bin:/usr/bin:/usr/local/bin",
            MacShellPath.Merge("/Users/me/.local/bin:/opt/homebrew/bin", "/usr/bin", "/Users/me"));
        // A shell that could not be read still leaves the app's PATH and the usual directories.
        Assert.Equal("/usr/bin:/bin:/opt/homebrew/bin:/usr/local/bin:/Users/me/.local/bin",
            MacShellPath.Merge(null, "/usr/bin:/bin", "/Users/me"));
        Assert.Equal("/opt/homebrew/bin:/usr/local/bin", MacShellPath.Merge(null, null, null));
    }

    [Theory]
    [InlineData("/bin/zsh", "/bin/zsh")]
    [InlineData("/opt/homebrew/bin/fish", "/opt/homebrew/bin/fish")]
    [InlineData(null, MacShellPath.DefaultShell)]
    [InlineData("", MacShellPath.DefaultShell)]
    [InlineData("/", MacShellPath.DefaultShell)]
    [InlineData("zsh", MacShellPath.DefaultShell)]
    public void TheLoginShellIsSHELLWhenItIsAnAbsolutePath(string? shell, string expected) =>
        Assert.Equal(expected, MacShellPath.LoginShell(shell));

    [Fact]
    public void TheProbeAsksAnInteractiveLoginShellAndBoundsIt()
    {
        ProcessStartInfo? seen = null;
        TimeSpan limit = default;
        var path = MacShellPath.Read("/bin/zsh", (psi, l) => { (seen, limit) = (psi, l); return (true, 1, "motd\n" + Marked("/x/bin:/usr/bin")); });
        // A non-zero status from the startup files does not matter once the marked PATH arrived.
        Assert.Equal("/x/bin:/usr/bin", path);
        Assert.Equal("/bin/zsh", seen!.FileName);
        Assert.Equal(["-l", "-i", "-c"], seen.ArgumentList.Take(3));
        Assert.True(seen.RedirectStandardInput && seen.RedirectStandardOutput && seen.RedirectStandardError && !seen.UseShellExecute);
        Assert.Equal(MacShellPath.Limit, limit);
        Assert.InRange(limit.TotalSeconds, 1, 10);
    }

    [Fact]
    public void AFailingOrSlowShellFallsBackToTheUsualDirectories()
    {
        Assert.Null(MacShellPath.Read("/bin/zsh", (_, _) => (false, -1, null)));
        Assert.Null(MacShellPath.Read("/bin/zsh", (_, _) => (true, -1, null)));
        Assert.Null(MacShellPath.Read("/bin/zsh", (_, _) => throw new InvalidOperationException()));
        Assert.Equal("/usr/bin:/bin:/opt/homebrew/bin:/usr/local/bin:/Users/me/.local/bin",
            MacShellPath.Resolve("/bin/zsh", "/usr/bin:/bin", "/Users/me", (_, _) => (true, -1, null)));
    }

    [Fact]
    public void LinuxAndWindowsChildrenKeepTheAppsPath()
    {
        if (OperatingSystem.IsMacOS()) return;
        Assert.Null(MacShellPath.ForChildren());
        var own = Environment.GetEnvironmentVariable("PATH");
        var call = Launcher.HeadlessCommands([new TabConfig { Name = "t", Directory = "/tmp" }], null, [null])[0];
        Assert.Equal(own, Launcher.HeadlessStartInfo(call).Environment["PATH"]);
        Assert.Equal(own, Prerequisites.Hidden("bash", ["-lic", "true"]).Environment["PATH"]);
    }

    [Fact]
    public void TheHiddenTabsHostAndTheAgentCheckGetTheLoginPath()
    {
        const string login = "/Users/me/.local/bin:/opt/homebrew/bin:/usr/bin:/bin";
        using (MacShellPath.Override(login))
        {
            var call = Launcher.HeadlessCommands([new TabConfig { Name = "t", Directory = "/tmp" }], null, [null])[0];
            var host = Launcher.HeadlessStartInfo(call);
            Assert.Equal(login, host.Environment["PATH"]);
            Assert.Equal(call.Args, host.ArgumentList);

            ProcessStartInfo? check = null;
            Prerequisites.Detect("Ubuntu", false, (psi, _) => { check = psi; return new(true, false, 0, "", TimeSpan.Zero); });
            Assert.Equal("bash", check!.FileName);
            Assert.Equal(["-lic", Prerequisites.DetectScript], check.ArgumentList);
            Assert.Equal(login, check.Environment["PATH"]);
            // Other programs started hidden (the pane's python3) are not shell checks and keep the app's PATH.
            Assert.NotEqual(login, Prerequisites.Hidden("/usr/bin/python3", ["-V"]).Environment["PATH"]);
        }
        Assert.NotEqual(login, Prerequisites.Hidden("bash", ["-lic", "true"]).Environment["PATH"]);
    }

    /// <summary>A stand-in login shell whose startup files add a directory that bash -l never sees, like ~/.zprofile.</summary>
    private string FakeLoginShell(string zshOnly)
    {
        var shell = Path.Combine(_root, "zsh");
        Executable(shell, "#!/bin/sh\n[ \"$1 $2 $3\" = '-l -i -c' ] || exit 64\nPATH=" + Launcher.Quote(zshOnly)
            + ":/usr/bin:/bin\nexport PATH\necho 'Last login: today'\nexec /bin/sh -c \"$4\"\n");
        return shell;
    }

    private string ZshOnlyDir(string tool, string body)
    {
        var dir = Path.Combine(_root, "zsh only bin");
        Directory.CreateDirectory(dir);
        Executable(Path.Combine(dir, tool), body);
        return dir;
    }

    private static void Executable(string path, string content)
    {
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, (UnixFileMode)0b111_101_101);
    }

    [UnixFact]
    public void ASlowLoginShellIsStoppedAtTheLimit()
    {
        if (OperatingSystem.IsWindows()) return;
        var shell = Path.Combine(_root, "slow");
        Executable(shell, "#!/bin/sh\nsleep 30\n");
        var clock = Stopwatch.StartNew();
        Assert.Null(MacShellPath.Read(shell, Prerequisites.Run, TimeSpan.FromSeconds(1)));
        Assert.InRange(clock.Elapsed.TotalSeconds, 0.5, 15);
    }

    /// <summary>The real chain: the login shell's PATH is read, and a hidden tab's shell (bash -lic in the PTY host) runs a command only that PATH has.</summary>
    [UnixFact]
    public void AHiddenTabReachesACommandOnlyTheZshPathHas()
    {
        if (OperatingSystem.IsWindows() || !Launcher.OnPath("python3")) return;
        var output = Path.Combine(_root, "reached");
        var dir = ZshOnlyDir("booster-zsh-only-tool", "#!/bin/sh\nprintf reached > " + Launcher.Quote(output + ".tmp") + " && mv "
            + Launcher.Quote(output + ".tmp") + " " + Launcher.Quote(output) + "\n");
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        var path = MacShellPath.Resolve(FakeLoginShell(dir), "/usr/bin:/bin", home, Prerequisites.Run);
        Assert.StartsWith(dir + ":", path);
        Assert.Contains("/opt/homebrew/bin", path);
        Assert.Contains(home + "/.local/bin", path);

        var tab = Launcher.HeadlessCommands([new TabConfig { Name = "t", Directory = "/tmp" }], null, [null])[0];
        // The tab script itself needs a session; the test's own command takes its place in the same bash -lic.
        var call = new Launcher.TermCall(tab.Exe, [.. tab.Args.Take(3), "bash", "-lic", "booster-zsh-only-tool"]);
        ProcessStartInfo psi;
        using (MacShellPath.Override(path)) psi = Launcher.HeadlessStartInfo(call);
        psi.Environment["HOME"] = home; // no personal ~/.bash_profile or ~/.bashrc
        using var host = Process.Start(psi)!;
        try
        {
            Assert.True(SpinWait.SpinUntil(() => File.Exists(output), 30_000), "the tab's shell did not reach the zsh-only command");
            Assert.Equal("reached", File.ReadAllText(output));
            Assert.True(host.WaitForExit(15_000), "the host ends when its shell ends");
        }
        finally
        {
            if (!host.HasExited) host.Kill(entireProcessTree: true);
            host.WaitForExit(5000);
        }
    }

    /// <summary>The agent check (bash -lic DetectScript) finds an agent that only the login shell's PATH has.</summary>
    [UnixFact]
    public void TheAgentCheckFindsAnAgentOnlyTheZshPathHas()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = ZshOnlyDir("claude", "#!/bin/sh\necho '9.9.9 (Claude Code)'\n");
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        var path = MacShellPath.Resolve(FakeLoginShell(dir), "/usr/bin:/bin", home, Prerequisites.Run);
        SetupStatus status;
        using (MacShellPath.Override(path))
            status = Prerequisites.Detect("Ubuntu", false, (psi, limit) =>
            {
                psi.Environment["HOME"] = home;
                return WslHealth.Run(psi, limit);
            });
        var claude = Assert.Single(status.Clis, c => c.Cli == "claude");
        Assert.Equal(Path.Combine(dir, "claude"), claude.Path);
    }
}
