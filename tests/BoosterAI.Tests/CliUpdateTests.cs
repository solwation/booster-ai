using System.Diagnostics;
using BoosterAI;
using Xunit;

/// <summary>Updating claude, codex and agy before a tab starts them (#60): the tab chain and tab-lib.sh's bs_update.</summary>
public class CliUpdateTests
{
    private static readonly TabTrack Track = new("/s/tab-lib.sh", "/s", "tab1", UpdateClis: true);

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("agy")]
    public void UpdateRunsBeforeTheCliAndCannotFailTheChain(string llm)
    {
        var tab = new TabConfig { Llm = llm, Directory = "~/proj" };
        foreach (var script in new[] { Launcher.TabScript(tab, null, Track), Launcher.RestartScript(tab, Track, resume: false) })
        {
            // An in-place restart also takes back an earlier run's account variable just before the CLI starts (#186).
            Assert.Contains($"~/'proj' && (bs_reset 2>/dev/null || true) && (bs_logo 2>/dev/null || true) && (bs_update {llm} 2>/dev/null || true) && (bs_cli 2>/dev/null || true) && ",
                script.Replace(@"'\''", "'").Replace(Accounts.ResetCommand + " && ", "")
                    .Replace("{ type bs_logo >/dev/null 2>&1 || . '" + Track.Dir + "/" + TabLogo.ScriptFile + "' 2>/dev/null || true\n} && ", "")); // #243
            Assert.DoesNotContain(';', script);
        }
    }

    [Fact]
    public void NoUpdateWhenOffForShellsOrWithoutLibrary()
    {
        var codex = new TabConfig { Llm = "codex" };
        Assert.DoesNotContain("bs_update", Launcher.TabScript(codex, null, Track with { UpdateClis = false }));
        Assert.DoesNotContain("bs_update", Launcher.RestartScript(codex, Track with { UpdateClis = false }, resume: true));
        Assert.DoesNotContain("bs_update", Launcher.TabScript(new TabConfig { Llm = Catalog.ShellOnly }, null, Track));
        Assert.DoesNotContain("bs_update", Launcher.RestartScript(new TabConfig { Llm = Catalog.ShellOnly }, Track, resume: false));
        // The fallback for a missing library (and an untracked start) has no bs_update to call.
        Assert.DoesNotContain("bs_update", Launcher.TabScript(codex));
        Assert.DoesNotContain("bs_update", Launcher.TabScript(codex, null, Track).Split("\nelse ")[1]);
    }

    [Fact]
    public void SettingIsOnByDefaultAndSaved()
    {
        Assert.True(new AppConfig().AutoUpdateClis);
        var json = System.Text.Json.JsonSerializer.Serialize(new AppConfig { AutoUpdateClis = false }, ConfigJsonContext.Default.AppConfig);
        Assert.Contains("\"AutoUpdateClis\": false", json);
        Assert.False(System.Text.Json.JsonSerializer.Deserialize(json, ConfigJsonContext.Default.AppConfig)!.AutoUpdateClis);
        Assert.True(System.Text.Json.JsonSerializer.Deserialize("{}", ConfigJsonContext.Default.AppConfig)!.AutoUpdateClis);
    }

    [Fact]
    public void NewTrackCarriesTheSetting()
    {
        var root = Directory.CreateTempSubdirectory("booster-update-track").FullName;
        try
        {
            var session = new TabSession(root, DateTime.Now);
            Assert.True(session.NewTrack(updateClis: true)!.UpdateClis);
            Assert.False(session.NewTrack()!.UpdateClis);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void DryRunListsTheCommandPerCli() =>
        Assert.Equal(["claude", "codex", "agy", "aider"], Launcher.CliUpdateCommands.Select(c => c.Llm));

    /// <summary>Fake codex (installed under a fake npm root), npm, claude and agy, a HOME for the stamps, and the lib.</summary>
    private sealed class Fakes : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("booster-cli-update").FullName;
        public string Bin => Path.Combine(Root, "bin");
        public string Home => Path.Combine(Root, "home");
        public string Calls => Path.Combine(Root, "calls");
        public string StateDir => Path.Combine(Home, ".local/share/BoosterAI/cli-update");

        public Fakes()
        {
            Directory.CreateDirectory(Bin);
            Directory.CreateDirectory(Home);
            var codexDir = Path.Combine(Root, "npmroot/@openai/codex/bin");
            Directory.CreateDirectory(codexDir);
            Set("codex", "0.165.0");
            Set("codex-latest", "0.165.0");
            Set("claude", "2.1.312");
            Set("agy", "1.4.10");
            Set("aider", "0.72.0");
            Write(Path.Combine(codexDir, "codex.js"), $"""
                [ "$1" = --version ] && {'{'} echo "codex-cli $(cat {Root}/codex)"; exit 0; {'}'}
                echo "codex $*" >> {Calls}
                """);
            File.CreateSymbolicLink(Path.Combine(Bin, "codex"), Path.Combine(codexDir, "codex.js"));
            Write(Path.Combine(Bin, "npm"), $$"""
                echo "npm $*" >> {{Calls}}
                case "$1 $2" in
                  "root -g") echo {{Root}}/npmroot ;;
                  "view @openai/codex") [ -f {{Root}}/offline ] && { echo "npm error network request failed" >&2; exit 1; }; cat {{Root}}/codex-latest ;;
                  "install -g") sleep "${FAKE_INSTALL_SECONDS:-0}"; echo "${3##*@}" > {{Root}}/codex ;;
                esac
                """);
            foreach (var cli in new[] { "claude", "agy", "aider" })
                Write(Path.Combine(Bin, cli), $$"""
                    [ "$1" = --version ] && { echo "$(cat {{Root}}/{{cli}}) ({{cli}})"; exit 0; }
                    echo "{{cli}} $*" >> {{Calls}}
                    [ -f {{Root}}/{{cli}}-sleep ] && sleep 5
                    [ -f {{Root}}/{{cli}}-hang ] && { trap '' TERM; sleep 30; }
                    [ -f {{Root}}/{{cli}}-fail ] && { echo "Error: permission denied" >&2; exit 1; }
                    [ ! -f {{Root}}/{{cli}}-latest ] || cp {{Root}}/{{cli}}-latest {{Root}}/{{cli}}
                    """);
            File.WriteAllText(Path.Combine(Root, "tab-lib.sh"), TabSession.Lib.Replace("\r\n", "\n"));
        }

        public void Set(string name, string value) => File.WriteAllText(Path.Combine(Root, name), value + "\n");

        private static void Write(string path, string body)
        {
            File.WriteAllText(path, "#!/bin/bash\n" + body.Replace("\r\n", "\n") + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public string[] ReadCalls() => File.Exists(Calls) ? File.ReadAllLines(Calls) : [];

        /// <summary>Sources the lib like a tab, runs <paramref name="body"/>; stdout and the exit code.</summary>
        public (string Output, int Code) Run(string body, string? path = null, int seconds = 20)
        {
            var psi = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Root };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($". '{Root}/tab-lib.sh' '{Root}' tab1 && {body}");
            // Custom PATHs contain only fixture stubs and explicitly linked tools (including missing-CLI cases).
            TestShell.Configure(psi, Root, bin: Bin, home: Home, blockAgents: path is null);
            psi.Environment["PATH"] = path ?? Bin + ":/usr/bin:/bin";
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEndAsync();
            Assert.True(p.WaitForExit(seconds * 1000), "bash did not finish");
            return (output.Result, p.ExitCode);
        }

        public void Dispose() { TestShell.StopLeftovers(Root); Directory.Delete(Root, true); }
    }

    private static bool CanRunBash => OperatingSystem.IsLinux() && File.Exists("/usr/bin/flock") && File.Exists("/usr/bin/timeout");

    [Theory]
    [InlineData("0.166.0", "npm root -g|npm view @openai/codex version|npm install -g @openai/codex@0.166.0", "updated to 0.166.0")]
    [InlineData("0.165.0", "npm root -g|npm view @openai/codex version", "up to date")]
    [InlineData("0.164.9", "npm root -g|npm view @openai/codex version", "up to date")]
    public void CodexFromNpmInstallsOnlyANewerVersion(string latest, string calls, string result)
    {
        if (!CanRunBash) return;
        using var f = new Fakes();
        f.Set("codex-latest", latest);
        var (output, code) = f.Run("bs_update codex && echo started");
        Assert.Equal(0, code);
        Assert.Equal(calls.Split('|'), f.ReadCalls());
        Assert.Equal($"BoosterAI: checking for a newer codex 0.165.0... {result}\nstarted\n", output);
    }

    [Fact]
    public void CodexOutsideNpmUsesItsOwnUpdater()
    {
        if (!CanRunBash) return;
        using var f = new Fakes();
        File.Delete(Path.Combine(f.Bin, "npm"));
        Assert.Equal(0, f.Run("bs_update codex").Code);
        Assert.Equal(["codex update"], f.ReadCalls());
    }

    [Theory]
    [InlineData("claude", "2.1.313")]
    [InlineData("agy", "1.4.11")]
    public void ClaudeAndAgyUseTheirOwnUpdater(string cli, string newer)
    {
        if (!CanRunBash) return;
        using var f = new Fakes();
        f.Set(cli + "-latest", newer);
        var (output, _) = f.Run($"bs_update {cli}");
        Assert.Equal([cli + " update"], f.ReadCalls());
        Assert.EndsWith($"updated to {newer}\n", output);
    }

    [Fact]
    public void AiderUsesItsOwnUpgrade()
    {
        if (!CanRunBash) return;
        using var f = new Fakes();
        f.Set("aider-latest", "0.73.0");
        var (output, _) = f.Run("bs_update aider");
        Assert.Equal(["aider --upgrade"], f.ReadCalls());
        Assert.EndsWith("updated to 0.73.0\n", output);
    }

    [Theory]
    // A minute, not zero: a stamp the wall clock has since been stepped back past counts as due (clock reset), and this
    // WSL steps its clock back by seconds now and then (#190).
    [InlineData(60, false)]
    [InlineData(5 * 3600, false)]
    [InlineData(7 * 3600, true)]
    // A stamp slightly ahead of the clock (WSL stepped it back, #229) is fresh; one far ahead means a clock reset.
    [InlineData(-30, false)]
    [InlineData(-2 * 3600, true)]
    public void ChecksAtMostOncePerInterval(int ageSeconds, bool checks)
    {
        if (!CanRunBash) return;
        using var f = new Fakes();
        Directory.CreateDirectory(f.StateDir);
        var stamp = Path.Combine(f.StateDir, "claude.checked");
        File.WriteAllText(stamp, "");
        File.SetLastWriteTimeUtc(stamp, DateTime.UtcNow.AddSeconds(-ageSeconds));
        var (output, _) = f.Run("bs_update claude && echo started");
        Assert.Equal(checks, f.ReadCalls().Contains("claude update"));
        Assert.Equal(checks, output.Contains("checking"));
        if (checks) Assert.True(File.GetLastWriteTimeUtc(stamp) > DateTime.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public void ASecondStartWithinTheIntervalChecksNothing()
    {
        if (!CanRunBash) return;
        using var f = new Fakes();
        f.Run("bs_update codex");
        File.Delete(f.Calls);
        var stamp = Path.Combine(f.StateDir, "codex.checked");
        var output = f.Run("bs_update codex && echo started").Output;
        // On a failure, say what ran and how the stamp relates to the clock (#229).
        var why = $"calls: {string.Join(" | ", f.ReadCalls())}; stamp {File.GetLastWriteTimeUtc(stamp):O}, now {DateTime.UtcNow:O}";
        Assert.True(output == "started\n", $"output: {output}; {why}");
        Assert.True(f.ReadCalls().Length == 0, why);
    }

    [Theory]
    [InlineData("offline", "codex", "skipped: npm view @openai/codex failed (npm error network request failed)")]
    [InlineData("claude-fail", "claude", "skipped: claude update failed (Error: permission denied)")]
    [InlineData("agy-sleep", "agy", "skipped: agy update failed (timed out)")]
    public void FailuresPrintOneLineAndNeverStopTheStart(string failure, string cli, string reason)
    {
        if (!CanRunBash) return;
        using var f = new Fakes();
        f.Set(failure, "");
        var (output, code) = f.Run($"bs_up_limit=1 && bs_update {cli} && echo started");
        Assert.Equal(0, code);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("BoosterAI: checking for a newer " + cli, lines[0]);
        Assert.EndsWith(reason, lines[0]);
        Assert.Equal("started", lines[1]);
        // A failure is not retried on every start either.
        Assert.True(File.Exists(Path.Combine(f.StateDir, cli + ".checked")));
    }

    [Fact]
    public void AnUpdateThatIgnoresTermIsKilledAndTheInstalledVersionStarts()
    {
        // #586: timeout's TERM alone left an updater that ignores it running, and the tab on "Updating agent", for good.
        if (!CanRunBash) return;
        using var f = new Fakes();
        f.Set("claude-hang", "");
        var watch = Stopwatch.StartNew();
        var (output, code) = f.Run("bs_up_limit=1 && bs_up_kill=1 && bs_update claude && echo started");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"took {watch.Elapsed}");
        Assert.Equal(0, code);
        Assert.Equal("BoosterAI: checking for a newer claude 2.1.312... skipped: claude update failed (timed out)\nstarted\n", output);
        // The update's end is logged, so BoosterAI stops showing the tab as updating.
        Assert.Equal(["update-start cli=claude", "update-end"], Events(f));
    }

    /// <summary>The events the lib logged in tab1.log, without their times.</summary>
    private static string[] Events(Fakes f)
    {
        var log = Path.Combine(f.Root, "tab1.log");
        return File.Exists(log) ? File.ReadAllLines(log).Select(l => l.Split(' ', 2)[1]).Where(e => !e.StartsWith("start ") && e != "close-ready" && e != "exit").ToArray() : [];
    }

    [Fact]
    public void ADueCheckIsLoggedFromStartToEnd()
    {
        // #364: BoosterAI's restart verdict waits while the update (or the wait for another tab's) runs.
        if (!CanRunBash) return;
        using var f = new Fakes();
        f.Set("claude-latest", "2.1.313");
        f.Run("bs_update claude");
        Assert.Equal(["update-start cli=claude", "update-end"], Events(f));
        // Within the interval nothing is checked, and nothing logged.
        File.Delete(Path.Combine(f.Root, "tab1.log"));
        f.Run("bs_update claude");
        Assert.Empty(Events(f));
    }

    [Fact]
    public void AnUpdateStoppedByTermStillLogsItsEnd()
    {
        if (!CanRunBash) return;
        using var f = new Fakes();
        f.Set("claude-sleep", "");
        // As StopForeground does it: TERM to the tab's foreground group, here the chain's hook around bs_update (job control
        // gives it a group of its own). The hook ends with 143, which the chain then logs as the CLI's exit (the #364 incident).
        var (output, _) = f.Run("set -m && { (bs_update claude 2>/dev/null || true) & p=$! ; } && sleep 1 && kill -TERM -- -$p ; wait $p ; echo rc=$? ; sleep 0.5");
        Assert.Contains("claude update stopped", output);
        Assert.Contains("rc=143", output);
        Assert.Equal(["update-start cli=claude", "update-end"], Events(f));
        // Stopped, it is not stamped: the next start checks again.
        Assert.False(File.Exists(Path.Combine(f.StateDir, "claude.checked")));
    }

    [Fact]
    public void TheShellLogsTakingAQueuedRestart()
    {
        if (!CanRunBash) return;
        using var f = new Fakes();
        File.WriteAllText(Path.Combine(f.Root, "tab1.next"), "echo ran");
        var (output, _) = f.Run("bs_next");
        Assert.Equal("ran\n", output);
        Assert.Equal(["next-start"], Events(f));
        Assert.False(File.Exists(Path.Combine(f.Root, "tab1.next")));
    }

    [Fact]
    public void MissingToolsOrStateFolderOnlySkip()
    {
        if (!CanRunBash) return;
        using var f = new Fakes();
        // A PATH with the fakes and coreutils but without flock.
        var tools = Path.Combine(f.Root, "tools");
        Directory.CreateDirectory(tools);
        foreach (var t in new[] { "bash", "cat", "cut", "date", "stat", "grep", "head", "mkdir", "touch", "printf", "rm", "timeout", "tr", "tail", "sort", "readlink" })
            if (File.Exists("/usr/bin/" + t)) File.CreateSymbolicLink(Path.Combine(tools, t), "/usr/bin/" + t);
        Assert.Equal("BoosterAI: claude update skipped: flock or timeout is missing\nstarted\n",
            f.Run("bs_update claude && echo started", f.Bin + ":" + tools).Output);
        // A state folder that cannot be created.
        File.WriteAllText(Path.Combine(f.Home, ".local"), "a file, not a folder");
        var (output, code) = f.Run("bs_update claude && echo started");
        Assert.Equal(0, code);
        Assert.StartsWith("BoosterAI: claude update skipped: cannot write ", output);
        Assert.EndsWith("started\n", output);
        Assert.Empty(f.ReadCalls());
    }

    [Fact]
    public void MissingCliOrFunctionIsLeftToTheStart()
    {
        if (!CanRunBash) return;
        using var f = new Fakes();
        File.Delete(Path.Combine(f.Bin, "agy"));
        var tools = Directory.CreateDirectory(Path.Combine(f.Root, "missing-cli-tools")).FullName;
        foreach (var tool in new[] { "date", "cut", "rm" })
            File.CreateSymbolicLink(Path.Combine(tools, tool), "/usr/bin/" + tool);
        Assert.Equal("started\n", f.Run("agy() { :; } && bs_update agy && echo started", f.Bin + ":" + tools).Output);
        Assert.Equal("started\n", f.Run("bs_update skal && echo started").Output);
        Assert.False(Directory.Exists(f.StateDir));
    }

    [Fact]
    public async Task ConcurrentStartsInstallOnce()
    {
        if (!CanRunBash) return;
        using var f = new Fakes();
        f.Set("codex-latest", "0.166.0");
        // Dedicated threads start all three tabs at once: blocking runs on the thread pool can start the third only
        // after the install finished (slow thread injection on small CI runners), so it never waits (#185).
        var runs = Enumerable.Range(0, 3)
            .Select(_ => Task.Factory.StartNew(() => f.Run("FAKE_INSTALL_SECONDS=4 && export FAKE_INSTALL_SECONDS && bs_update codex && codex --version"),
                TaskCreationOptions.LongRunning))
            .ToArray();
        var results = await Task.WhenAll(runs);
        Assert.Single(f.ReadCalls(), c => c.StartsWith("npm install"));
        // The tabs that waited start the updated CLI, not one being replaced.
        Assert.All(results, r => Assert.EndsWith("codex-cli 0.166.0\n", r.Output));
        Assert.Equal(2, results.Count(r => r.Output.Contains("waiting for another tab's codex update")));
    }
}
