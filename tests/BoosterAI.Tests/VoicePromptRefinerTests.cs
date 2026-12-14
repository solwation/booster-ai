using System.Diagnostics;
using System.Text.Json;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public sealed class VoicePromptRefinerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-voice-refiner-").FullName;
    private string Probe => Path.Combine(_root, "probe.json");
    public void Dispose() => TestFolder.Delete(_root);

    private VoicePromptRefiner Refiner(string script)
    {
        var executable = Path.Combine(_root, "agent.py");
        File.WriteAllText(executable, "#!/usr/bin/python3\n" + script);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (var name in new[] { "claude", "codex" }) File.Copy(executable, Path.Combine(_root, name));
        return new VoicePromptRefiner(_ =>
        {
            var start = new ProcessStartInfo("python3")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            start.ArgumentList.Add("-c"); start.ArgumentList.Add(VoicePromptRefiner.Supervisor);
            start.Environment["PATH"] = _root + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            start.Environment["VOICE_TEST_PROBE"] = Probe;
            return start;
        });
    }

    [LinuxTheory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task RewritesSeparatelyWithTextOnStdinAndSelectedAccount(string agent)
    {
        var refiner = Refiner("""
import json, os, sys
text = sys.stdin.read()
with open(os.environ['VOICE_TEST_PROBE'], 'w') as f:
    json.dump({'args': sys.argv[1:], 'text': text, 'cwd': os.getcwd(),
        'account': os.environ.get('CLAUDE_CONFIG_DIR' if 'claude' in sys.argv[0] else 'CODEX_HOME')}, f)
answer = 'En tydligare instruktion.'
if '--output-last-message' in sys.argv:
    with open(sys.argv[sys.argv.index('--output-last-message') + 1], 'w') as f: f.write(answer)
else: print(answer)
""");
        const string text = "Rätta svenska åäö; $(echo never-run) och 'citat'\nmed två rader.";
        var account = Path.Combine(_root, "account with spaces");
        var result = await refiner.RewriteAsync(new(text, agent, "chosen-model", account, "Ubuntu"), CancellationToken.None);
        Assert.Equal("En tydligare instruktion.", result);
        using var probe = JsonDocument.Parse(File.ReadAllText(Probe));
        var args = probe.RootElement.GetProperty("args").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.DoesNotContain(text, args);
        Assert.Contains(text, probe.RootElement.GetProperty("text").GetString());
        Assert.Contains("chosen-model", args);
        Assert.Equal(account, probe.RootElement.GetProperty("account").GetString());
        Assert.False(Directory.Exists(probe.RootElement.GetProperty("cwd").GetString()));
        Assert.DoesNotContain("--continue", args);
        Assert.DoesNotContain("resume", args);
        if (agent == "claude")
        {
            Assert.Equal("", args[Array.IndexOf(args, "--tools") + 1]);
            Assert.Contains("--strict-mcp-config", args);
            Assert.Contains("--no-session-persistence", args);
        }
        else
        {
            Assert.Contains("--ignore-user-config", args);
            Assert.Contains("--ephemeral", args);
            Assert.Equal("read-only", args[Array.IndexOf(args, "--sandbox") + 1]);
        }
    }

    [LinuxFact]
    public async Task FailedAgentDoesNotExposeItsDiagnosticsAsRewrittenText()
    {
        var refiner = Refiner("import sys\nsys.stdin.read()\nprint('private diagnostic', file=sys.stderr)\nsys.exit(7)\n");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => refiner.RewriteAsync(new("text", "claude", "Standard", "", "Ubuntu"), CancellationToken.None));
        Assert.Equal(Loc.Get("voice.rewrite.failed"), error.Message);
        Assert.DoesNotContain("private diagnostic", error.Message);
    }

    [LinuxFact]
    public async Task CancelClosesTheSupervisorAndItsAgentProcessGroup()
    {
        var refiner = Refiner("""
import json, os, subprocess, sys, time
sys.stdin.read()
child = subprocess.Popen(['sleep', '30'])
with open(os.environ['VOICE_TEST_PROBE'], 'w') as f: json.dump([os.getpid(), child.pid], f)
time.sleep(30)
""");
        using var cancellation = new CancellationTokenSource();
        var work = refiner.RewriteAsync(new("text", "claude", "Standard", "", "Ubuntu"), cancellation.Token);
        var pids = Array.Empty<int>();
        try
        {
            var end = DateTime.UtcNow.AddSeconds(10);
            while (!File.Exists(Probe) && DateTime.UtcNow < end) await Task.Delay(20);
            Assert.True(File.Exists(Probe), "Fake agent did not start.");
            using var probe = JsonDocument.Parse(File.ReadAllText(Probe));
            pids = probe.RootElement.EnumerateArray().Select(e => e.GetInt32()).ToArray();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(TimeSpan.FromSeconds(8)));
            foreach (var pid in pids)
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    Assert.True(process.WaitForExit(3000), "A rewrite child survived cancellation.");
                }
                catch (ArgumentException) { }
            }
        }
        finally
        {
            cancellation.Cancel();
            try { await work; } catch (OperationCanceledException) { }
            foreach (var pid in pids)
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
        }
    }

    [Fact]
    public async Task UnsupportedAgentAndInvalidAccountNeverStartAProcess()
    {
        var starts = 0;
        var refiner = new VoicePromptRefiner(_ => { starts++; throw new Exception("must not start"); });
        await Assert.ThrowsAsync<InvalidOperationException>(() => refiner.RewriteAsync(new("text", "unknown", "Standard", "", "Ubuntu"), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => refiner.RewriteAsync(new("text", "claude", "Standard", "relative/path", "Ubuntu"), CancellationToken.None));
        Assert.Equal(0, starts);
    }
}
