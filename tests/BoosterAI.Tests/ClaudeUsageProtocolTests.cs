using System.Diagnostics;
using BoosterAI;
using Xunit;

public class ClaudeUsageProtocolTests
{
    [LinuxTheory]
    [InlineData("2.1.345 (Claude Code)", false)]
    [InlineData("3.0.0 (Claude Code)", false)]
    [InlineData("unknown", false)]
    [InlineData("2.1.346 (Claude Code)", true)]
    public async Task OnlyVerifiedCliVersionsReceiveTheLocalUsageCommand(string version, bool supported)
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("booster-usage-protocol-").FullName;
        using var process = new Process { StartInfo = new ProcessStartInfo("bash")
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } };
        try
        {
            var bin = Path.Combine(root, "bin");
            Directory.CreateDirectory(bin);
            var fake = Path.Combine(bin, "claude");
            File.WriteAllText(fake, """
#!/usr/bin/env python3
import json, os, sys
root = os.environ['FAKE_ROOT']
with open(os.path.join(root, 'calls'), 'a') as log: log.write(json.dumps(sys.argv[1:]) + '\n')
assert not any(k.startswith('ANTHROPIC_') for k in os.environ)
assert 'CLAUDE_CONFIG_DIR' not in os.environ
assert 'CLAUDE_CODE_OAUTH_TOKEN' not in os.environ
if sys.argv[1:] == ['--version']:
    print(os.environ['FAKE_VERSION'])
else:
    assert sys.argv[1:] == ['--safe-mode', '--no-session-persistence', '--tools', '', '-p', '--output-format', 'stream-json', '--verbose', '/usage']
    print('{"type":"result","subtype":"success","num_turns":0,"is_error":false}')
""");
            File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            TestShell.Configure(process.StartInfo, root, bin);
            process.StartInfo.Environment["FAKE_ROOT"] = root;
            process.StartInfo.Environment["FAKE_VERSION"] = version;
            process.StartInfo.Environment["CLAUDE_CONFIG_DIR"] = "/wrong/account";
            process.StartInfo.Environment["CLAUDE_CODE_OAUTH_TOKEN"] = "synthetic-token";
            process.StartInfo.Environment["ANTHROPIC_API_KEY"] = "synthetic-key";
            process.StartInfo.ArgumentList.Add("-c");
            process.StartInfo.ArgumentList.Add(ClaudeFableUsage.Script(null));
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(timeout.Token);
            Assert.Empty(await errors);
            Assert.Equal(0, process.ExitCode);
            var calls = File.ReadAllLines(Path.Combine(root, "calls"));
            Assert.Equal(supported ? 2 : 1, calls.Length);
            if (!supported) Assert.Contains("BOOSTER_USAGE_UNAVAILABLE", await output);
            else Assert.NotNull(ClaudeFableUsage.ParseReport(await output));
        }
        finally
        {
            try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(); } }
            catch (InvalidOperationException) { }
            TestShell.StopLeftovers(root);
            Directory.Delete(root, true);
        }
    }
}
