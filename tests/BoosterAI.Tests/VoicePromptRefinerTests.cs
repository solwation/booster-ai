using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public sealed class VoicePromptRefinerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-voice-refiner-").FullName;
    private string Probe => Path.Combine(_root, "probe.json");
    public void Dispose() => TestFolder.Delete(_root);

    private VoicePromptRefiner Refiner(string script, bool bootstrap = false, bool nvm = false)
    {
        var executable = Path.Combine(_root, "agent.py");
        File.WriteAllText(executable, "#!/usr/bin/python3\n" + script);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var home = Path.Combine(_root, "isolated home");
        var nvmDirectory = Path.Combine(_root, "node manager");
        var binaries = !bootstrap ? _root : nvm ? Path.Combine(nvmDirectory, "bin") : Path.Combine(home, ".local", "bin");
        Directory.CreateDirectory(binaries);
        foreach (var name in new[] { "claude", "codex" }) File.Copy(executable, Path.Combine(binaries, name));
        if (nvm)
        {
            File.WriteAllText(Path.Combine(nvmDirectory, "nvm.sh"), "export PATH=" + Launcher.Quote(binaries) + ":$PATH\n");
            File.Copy(executable, Path.Combine(binaries, "node"));
        }
        return new VoicePromptRefiner(new AssistantService(request =>
        {
            var start = bootstrap ? AssistantService.BuildStartInfo(request, false) : new ProcessStartInfo("python3")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            if (!bootstrap) { start.ArgumentList.Add("-c"); start.ArgumentList.Add(AssistantService.Supervisor); }
            start.Environment["PATH"] = bootstrap ? "/usr/bin:/bin" : _root + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            if (bootstrap)
            {
                start.Environment["HOME"] = home;
                start.Environment["NVM_DIR"] = nvmDirectory;
                start.Environment.Remove("BASH_ENV");
            }
            start.Environment["CODEX_HOME"] = Path.Combine(_root, "inherited account");
            start.Environment["CLAUDE_CONFIG_DIR"] = Path.Combine(_root, "inherited account");
            start.Environment["VOICE_TEST_PROBE"] = Probe;
            return start;
        }));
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
        Assert.Equal("En tydligare instruktion.", result.Text);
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

    [LinuxTheory]
    [InlineData("claude", false)]
    [InlineData("codex", true)]
    public async Task BootstrapFindsNativeAndNvmAgentsFromDesktopPath(string agent, bool nvm)
    {
        var refiner = Refiner("""
import json, os, sys
sys.stdin.read()
with open(os.environ['VOICE_TEST_PROBE'], 'w') as f:
    json.dump({'account': os.environ.get('CLAUDE_CONFIG_DIR' if 'claude' in sys.argv[0] else 'CODEX_HOME')}, f)
if '--output-last-message' in sys.argv:
    with open(sys.argv[sys.argv.index('--output-last-message') + 1], 'w') as f: f.write('Rewritten text')
else: print('Rewritten text')
""", bootstrap: true, nvm: nvm);
        Assert.Equal("Rewritten text", (await refiner.RewriteAsync(new("text", agent, "Standard", "", "Ubuntu"), CancellationToken.None)).Text);
        using var probe = JsonDocument.Parse(File.ReadAllText(Probe));
        Assert.Equal(JsonValueKind.Null, probe.RootElement.GetProperty("account").ValueKind);
    }

    [LinuxTheory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task RecipientContextGoesOnStdinAsBackgroundNeverInArguments(string agent)
    {
        var refiner = Refiner("""
import json, os, sys
text = sys.stdin.read()
with open(os.environ['VOICE_TEST_PROBE'], 'w') as f:
    json.dump({'args': sys.argv[1:], 'text': text}, f)
if '--output-last-message' in sys.argv:
    with open(sys.argv[sys.argv.index('--output-last-message') + 1], 'w') as f: f.write('Fixed')
else: print('Fixed')
""");
        const string context = "Tab: Atlas\nLast lines on the tab's screen:\nOrionPipeline ready";
        Assert.Equal("Fixed", (await refiner.RewriteAsync(new("run the orion pipe line", agent, "Standard", "", "Ubuntu", context), CancellationToken.None)).Text);
        using var probe = JsonDocument.Parse(File.ReadAllText(Probe));
        var args = string.Join("\n", probe.RootElement.GetProperty("args").EnumerateArray().Select(e => e.GetString()));
        var stdin = probe.RootElement.GetProperty("text").GetString()!;
        Assert.DoesNotContain("OrionPipeline", args);
        Assert.Contains("only to correct names, terms and references", agent == "claude" ? args : stdin);
        Assert.Contains("<background>\n" + context + "\n</background>", stdin);
        Assert.True(stdin.IndexOf("<background>") < stdin.IndexOf("Dictated text to edit:\nrun the orion pipe line"));
        await Assert.ThrowsAsync<VoiceRewriteException>(() => refiner.RewriteAsync(new("text", agent, "Standard", "", "Ubuntu", new string('x', VoiceContext.Budget + 1)), CancellationToken.None));
    }

    // Clarifying questions (#568): the agent's answer is a prompt or one question; anything else keeps the text.
    private static VoiceRewriteRequest Dialogue(int left = 3, params VoiceExchange[] history) =>
        new("ta den andra varianten", "claude", "Standard", "", "Ubuntu", "", left, history.Length > 0 ? history : null);

    [Theory]
    [InlineData("PROMPT: Använd variant B i ProjectList.axaml.", "Använd variant B i ProjectList.axaml.", "")]
    [InlineData("PROMPT: ta den andra varianten", "ta den andra varianten", "")]
    [InlineData("prompt:\nAnvänd variant B.\nOch behåll filtret.", "Använd variant B.\nOch behåll filtret.", "")]
    [InlineData("QUESTION: Vilken fil menar du?", "", "Vilken fil menar du?")]
    [InlineData("  Question:\tVilken variant? ", "", "Vilken variant?")]
    public void AStructuredAnswerIsAPromptOrAQuestion(string output, string prompt, string question)
    {
        var result = VoicePromptRefiner.Parse(output, Dialogue());
        Assert.False(result.IsUnchanged);
        Assert.Equal(question.Length > 0, result.IsQuestion);
        Assert.Equal(question, result.Question);
        Assert.Equal(prompt, result.Text);
    }

    [Theory]
    [InlineData("Använd variant B.")]                                  // no marker
    [InlineData("Här är prompten: PROMPT: Använd variant B.")]          // marker not first
    [InlineData("PROMPT: Använd variant B.\nQUESTION: Eller A?")]      // both
    [InlineData("QUESTION: Vilken fil?\nPROMPT: Ändra filen.")]        // both, question first
    [InlineData("PROMPT:   ")]                                          // empty prompt
    [InlineData("QUESTION:")]                                           // empty question
    [InlineData("{\"prompt\": \"Använd variant B.\"}")]               // other structure
    public void AnInvalidAnswerReturnsUnchangedWithTheRequestText(string output)
    {
        var result = VoicePromptRefiner.Parse(output, Dialogue());
        Assert.True(result.IsUnchanged); Assert.False(result.IsQuestion); Assert.Equal("ta den andra varianten", result.Text);
        // Same during a spoken correction (#581): malformed output stays marked unchanged so the caller preserves the correction.
        var correcting = VoicePromptRefiner.Parse(output, Dialogue() with { Correction = "nej, variant B" });
        Assert.Equal(VoiceRewriteResult.Unchanged("ta den andra varianten"), correcting);
    }

    [Fact]
    public void AQuestionWhenNoneMayBeAskedOrAnOverlongOneKeepsTheText()
    {
        var history = new[] { new VoiceExchange("A?", "a"), new VoiceExchange("B?", "b"), new VoiceExchange("C?", "c") };
        Assert.Equal(VoiceRewriteResult.Unchanged("ta den andra varianten"), VoicePromptRefiner.Parse("QUESTION: D?", Dialogue(0, history)));
        Assert.Equal(VoiceRewriteResult.Prompt("Klar."), VoicePromptRefiner.Parse("PROMPT: Klar.", Dialogue(0, history)));
        Assert.Equal(VoiceRewriteResult.Unchanged("ta den andra varianten"),
            VoicePromptRefiner.Parse("QUESTION: " + new string('x', VoicePromptRefiner.QuestionLimit + 1), Dialogue()));
    }

    [Fact]
    public void OutsideADialogueTheAnswerIsThePromptAsBefore()
    {
        var plain = new VoiceRewriteRequest("text", "claude", "Standard", "", "Ubuntu");
        Assert.Equal(VoiceRewriteResult.Prompt("QUESTION: not parsed"), VoicePromptRefiner.Parse("  QUESTION: not parsed ", plain));
    }

    [LinuxTheory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task TheDialogueHistoryGoesOnStdinAndAQuestionComesBack(string agent)
    {
        var refiner = Refiner("""
import json, os, sys
text = sys.stdin.read()
with open(os.environ['VOICE_TEST_PROBE'], 'w') as f:
    json.dump({'args': sys.argv[1:], 'text': text}, f)
answer = 'QUESTION: Menar du ProjectList.axaml?'
if '--output-last-message' in sys.argv:
    with open(sys.argv[sys.argv.index('--output-last-message') + 1], 'w') as f: f.write(answer)
else: print(answer)
""");
        var request = new VoiceRewriteRequest("ändra i filen", agent, "Standard", "", "Ubuntu", "", 2, [new("Vilken fil?", "Projektlistan")]);
        var result = await refiner.RewriteAsync(request, CancellationToken.None);
        Assert.True(result.IsQuestion); Assert.Equal("Menar du ProjectList.axaml?", result.Question);
        using var probe = JsonDocument.Parse(File.ReadAllText(Probe));
        var args = string.Join("\n", probe.RootElement.GetProperty("args").EnumerateArray().Select(e => e.GetString()));
        var stdin = probe.RootElement.GetProperty("text").GetString()!;
        Assert.DoesNotContain("Projektlistan", args);
        Assert.Contains("\"QUESTION:\"", agent == "claude" ? args : stdin);
        Assert.Contains("Question 1: Vilken fil?\nAnswer 1: Projektlistan", stdin);
        Assert.True(stdin.IndexOf("Dictated text to edit:\nändra i filen") < stdin.IndexOf("Question 1:"));

        // After the last question the agent is told not to ask, and a question then keeps the text unchanged (#581).
        result = await refiner.RewriteAsync(request with { QuestionsLeft = 0 }, CancellationToken.None);
        Assert.Equal(VoiceRewriteResult.Unchanged("ändra i filen"), result);
        using var last = JsonDocument.Parse(File.ReadAllText(Probe));
        var lastInstruction = agent == "claude" ? string.Join("\n", last.RootElement.GetProperty("args").EnumerateArray().Select(e => e.GetString()))
            : last.RootElement.GetProperty("text").GetString()!;
        Assert.Contains("Do not ask any more questions.", lastInstruction);
    }

    // Spoken correction (#572): the earlier prompt and the correction go on stdin with the instruction to apply it.
    [LinuxTheory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task ACorrectionGoesOnStdinWithTheEarlierPromptNeverInArguments(string agent)
    {
        var refiner = Refiner("""
import json, os, sys
text = sys.stdin.read()
with open(os.environ['VOICE_TEST_PROBE'], 'w') as f:
    json.dump({'args': sys.argv[1:], 'text': text}, f)
answer = 'Öppna Program.cs och kör testerna.'
if '--output-last-message' in sys.argv:
    with open(sys.argv[sys.argv.index('--output-last-message') + 1], 'w') as f: f.write(answer)
else: print(answer)
""");
        const string context = "Tab: Atlas\nLast lines on the tab's screen:\nProgram.cs";
        var request = new VoiceRewriteRequest("Öppna programmet och kör testerna.", agent, "Standard", "", "Ubuntu", context, Correction: "nej, jag menade filen Program.cs");
        Assert.Equal("Öppna Program.cs och kör testerna.", (await refiner.RewriteAsync(request, CancellationToken.None)).Text);
        using var probe = JsonDocument.Parse(File.ReadAllText(Probe));
        var args = string.Join("\n", probe.RootElement.GetProperty("args").EnumerateArray().Select(e => e.GetString()));
        var stdin = probe.RootElement.GetProperty("text").GetString()!;
        Assert.DoesNotContain("jag menade", args); Assert.DoesNotContain("programmet", args);
        var instruction = agent == "claude" ? args : stdin;
        Assert.Contains("Apply the correction to the earlier instruction: change only what the correction concerns", instruction);
        Assert.Contains("Return only the full corrected instruction.", instruction);
        Assert.Contains("only to correct names, terms and references", instruction);
        Assert.DoesNotContain("Dictated text to edit:", stdin);
        var earlier = stdin.IndexOf("Earlier instruction to correct:\nÖppna programmet och kör testerna.");
        var correction = stdin.IndexOf("Spoken correction to apply:\nnej, jag menade filen Program.cs");
        Assert.True(stdin.IndexOf("<background>") < earlier && earlier < correction, stdin);

        // Without a correction the request is the plain rewrite as before.
        await refiner.RewriteAsync(request with { Correction = "" }, CancellationToken.None);
        using var plain = JsonDocument.Parse(File.ReadAllText(Probe));
        Assert.DoesNotContain("Spoken correction", plain.RootElement.GetProperty("text").GetString());
        Assert.Contains("Dictated text to edit:", plain.RootElement.GetProperty("text").GetString());
    }
    [Fact]
    public async Task AnInvalidCorrectionIsRejectedBeforeAnythingStarts()
    {
        var refiner = new VoicePromptRefiner(new AssistantService(_ => throw new InvalidOperationException("must not start")));
        foreach (var correction in new[] { "   ", new string('x', VoicePromptRefiner.CorrectionLimit + 1) })
            Assert.Equal("voice.rewrite.invalid", (await Assert.ThrowsAsync<VoiceRewriteException>(() =>
                refiner.RewriteAsync(new("text", "claude", "Standard", "", "Ubuntu", Correction: correction), CancellationToken.None))).MessageKey);
    }

    [Fact]
    public async Task AnInvalidDialogueIsRejectedBeforeAnythingStarts()
    {
        var refiner = new VoicePromptRefiner(new AssistantService(_ => throw new InvalidOperationException("must not start")));
        var exchange = new VoiceExchange("Vilken fil?", "Projektlistan");
        foreach (var request in new[]
        {
            Dialogue(4), Dialogue(-1), Dialogue(0, exchange, exchange, exchange, exchange),
            Dialogue(2, new VoiceExchange("", "svar")), Dialogue(2, new VoiceExchange("Fråga?", " ")),
            Dialogue(2, new VoiceExchange("Fråga?", new string('x', VoicePromptRefiner.AnswerLimit + 1))),
        })
            Assert.Equal("voice.rewrite.invalid", (await Assert.ThrowsAsync<VoiceRewriteException>(() => refiner.RewriteAsync(request, CancellationToken.None))).MessageKey);
    }

    [Fact]
    public void WindowsBootstrapKeepsDistroAndUserTextOutsideShellCode()
    {
        var start = AssistantService.BuildStartInfo(new("codex", "gpt-test", "~/.codex-work", "Chosen distro", "Fixed instruction", "private dictated text"), true);
        Assert.Equal("wsl.exe", start.FileName);
        Assert.Equal(new[] { "--distribution", "Chosen distro", "--exec", "bash", "-c" }, start.ArgumentList.Take(5));
        Assert.DoesNotContain("private dictated text", string.Join(" ", start.ArgumentList));
        Assert.DoesNotContain("~/.codex-work", string.Join(" ", start.ArgumentList));
        Assert.True(start.CreateNoWindow);
        Assert.Equal(Encoding.UTF8, start.StandardOutputEncoding);
        Assert.Equal(Encoding.UTF8, start.StandardErrorEncoding);
        Assert.NotNull(start.StandardInputEncoding);
        Assert.Equal(Encoding.UTF8.CodePage, start.StandardInputEncoding!.CodePage);
        Assert.Empty(start.StandardInputEncoding.GetPreamble());
    }

    [LinuxTheory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task PreservesSwedishCharactersUnderMinimalWslLocale(string agent)
    {
        const string input = "Öppna nästa flik och åtgärda Å, Ä och Ö.";
        const string context = "Flik: Återställning — Ändringar";
        const string expected = "Öppna nästa flik och åtgärda Å, Ä samt Ö.";
        _ = Refiner($$"""
import json, os, sys
raw = sys.stdin.buffer.read().decode('utf-8')
with open(os.environ['VOICE_TEST_PROBE'], 'w', encoding='utf-8') as f:
    json.dump({'text': raw, 'lang': os.environ.get('LANG', '')}, f, ensure_ascii=False)
answer = {{JsonSerializer.Serialize(expected)}}
if '--output-last-message' in sys.argv:
    with open(sys.argv[sys.argv.index('--output-last-message') + 1], 'wb') as f: f.write(answer.encode('utf-8'))
else:
    sys.stdout.buffer.write((answer + '\n').encode('utf-8'))
""", bootstrap: true);
        var isolated = new VoicePromptRefiner(new AssistantService(request =>
        {
            var start = AssistantService.BuildStartInfo(request, false);
            var home = Path.Combine(_root, "isolated home");
            start.Environment["PATH"] = "/usr/bin:/bin";
            start.Environment["HOME"] = home;
            start.Environment["NVM_DIR"] = Path.Combine(_root, "node manager");
            start.Environment.Remove("BASH_ENV");
            start.Environment.Remove("LC_ALL");
            start.Environment.Remove("LANG");
            start.Environment["VOICE_TEST_PROBE"] = Probe;
            return start;
        }));
        var result = await isolated.RewriteAsync(new(input, agent, "Standard", "", "Ubuntu", context), CancellationToken.None);
        Assert.Equal(VoiceRewriteResult.Prompt(expected), result);
        using var probe = JsonDocument.Parse(await File.ReadAllTextAsync(Probe));
        Assert.Contains(input, probe.RootElement.GetProperty("text").GetString());
        Assert.Contains(context, probe.RootElement.GetProperty("text").GetString());
        Assert.Equal("C.UTF-8", probe.RootElement.GetProperty("lang").GetString());
    }

    [LinuxTheory]
    [InlineData("Error: unknown option --example", "voice.rewrite.cli")]
    [InlineData("Error: Not logged in. Use login.", "voice.rewrite.authentication")]
    [InlineData("You've hit your 5-hour limit · resets 3:20pm (Europe/Stockholm)", "voice.rewrite.quota")]
    [InlineData("Error: You have reached your usage limit.", "voice.rewrite.quota")]
    [InlineData("rate_limit_exceeded: Too many requests", "voice.rewrite.quota")]
    [InlineData("HTTP 429: quota exceeded", "voice.rewrite.quota")]
    [InlineData("You're out of extra usage", "voice.rewrite.quota")]
    [InlineData("The selected model does not exist", "voice.rewrite.model")]
    [InlineData("Exceeded line limit while parsing output", "voice.rewrite.failed")]
    [InlineData("Unexpected private diagnostic", "voice.rewrite.failed")]
    public async Task KnownFailuresUseSafeActionableCodes(string diagnostic, string key)
    {
        var refiner = Refiner("import sys\nsys.stdin.read()\nprint(" + JsonSerializer.Serialize(diagnostic) + ", file=sys.stderr)\nsys.exit(1)\n");
        var failure = await Assert.ThrowsAsync<VoiceRewriteException>(() => refiner.RewriteAsync(new("text", "codex", "Standard", "", "Ubuntu"), CancellationToken.None));
        Assert.Equal(key, failure.MessageKey);
        Assert.Equal(Loc.Get(key), failure.Message);
        Assert.DoesNotContain(diagnostic, failure.Message);
    }

    [LinuxFact]
    public async Task ClaudeQuotaErrorOnStdoutMapsToQuotaKeyWithoutLeakingDiagnostic()
    {
        const string diagnostic = "You've hit your 5-hour limit · resets 3:20pm (Europe/Stockholm)";
        var refiner = Refiner("import sys\nsys.stdin.read()\nprint(" + JsonSerializer.Serialize(diagnostic) + ")\nsys.exit(1)\n");
        var failure = await Assert.ThrowsAsync<VoiceRewriteException>(() => refiner.RewriteAsync(new("text", "claude", "Standard", "", "Ubuntu"), CancellationToken.None));
        Assert.Equal("voice.rewrite.quota", failure.MessageKey);
        Assert.Equal(Loc.Get("voice.rewrite.quota"), failure.Message);
        Assert.DoesNotContain("3:20pm", failure.Message);
        Assert.DoesNotContain("Europe/Stockholm", failure.Message);
    }

    [Fact]
    public void UnexpectedSupervisorCodeCannotBecomeUserVisibleDiagnostic()
    {
        Assert.Equal("voice.rewrite.quota", VoicePromptRefiner.ErrorKey("quota"));
        Assert.Equal("voice.rewrite.failed", VoicePromptRefiner.ErrorKey("private path and account details"));
    }

    [LinuxFact]
    public async Task FailedAgentDoesNotExposeItsDiagnosticsAsRewrittenText()
    {
        var refiner = Refiner("import sys\nsys.stdin.read()\nprint('private diagnostic', file=sys.stderr)\nsys.exit(7)\n");
        var error = await Assert.ThrowsAsync<VoiceRewriteException>(() => refiner.RewriteAsync(new("text", "claude", "Standard", "", "Ubuntu"), CancellationToken.None));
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
        var refiner = new VoicePromptRefiner(new AssistantService(_ => { starts++; throw new Exception("must not start"); }));
        await Assert.ThrowsAsync<VoiceRewriteException>(() => refiner.RewriteAsync(new("text", "unknown", "Standard", "", "Ubuntu"), CancellationToken.None));
        await Assert.ThrowsAsync<VoiceRewriteException>(() => refiner.RewriteAsync(new("text", "claude", "Standard", "relative/path", "Ubuntu"), CancellationToken.None));
        Assert.Equal(0, starts);
    }
}
