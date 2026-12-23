using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

/// <summary>The shared AI assistant (#665): the service's run, cancellation, timeouts and errors.</summary>
public sealed class AssistantServiceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-assistant-").FullName;
    private string Probe => Path.Combine(_root, "probe.json");
    public void Dispose() => TestFolder.Delete(_root);

    /// <summary>A service whose agents (claude, codex) are <paramref name="script"/>, run through the real supervisor.</summary>
    private AssistantService Service(string script, TimeSpan? timeout = null, TimeProvider? time = null)
    {
        var executable = Path.Combine(_root, "agent.py");
        File.WriteAllText(executable, "#!/usr/bin/python3\n" + script);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (var name in new[] { "claude", "codex" }) File.Copy(executable, Path.Combine(_root, name), overwrite: true);
        return new AssistantService(_ =>
        {
            var start = new ProcessStartInfo("python3") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-c"); start.ArgumentList.Add(AssistantService.Supervisor);
            start.Environment["PATH"] = _root + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            start.Environment["ASSISTANT_TEST_PROBE"] = Probe;
            return start;
        }, timeout, time);
    }

    private static AssistantRequest Request(string agent = "claude", string instruction = "Summarize the input.", string input = "Fliken Atlas väntar på svar.") =>
        new(agent, "Standard", "", "Ubuntu", instruction, input);

    private const string Echo = """
import json, os, sys
text = sys.stdin.read()
with open(os.environ['ASSISTANT_TEST_PROBE'], 'w') as f:
    json.dump({'args': sys.argv[1:], 'text': text}, f)
answer = '  Allt går bra.  '
if '--output-last-message' in sys.argv:
    with open(sys.argv[sys.argv.index('--output-last-message') + 1], 'w') as f: f.write(answer)
else: print(answer)
""";

    /// <summary>Starts a grandchild and records both PIDs, then hangs.</summary>
    private const string Hang = """
import json, os, subprocess, sys, time
sys.stdin.read()
child = subprocess.Popen(['sleep', '30'])
with open(os.environ['ASSISTANT_TEST_PROBE'], 'w') as f: json.dump([os.getpid(), child.pid], f)
time.sleep(30)
""";

    [LinuxTheory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task TheInstructionIsTheSystemPromptAndTheInputGoesOnlyOnStdin(string agent)
    {
        var answer = await Service(Echo).AskAsync(Request(agent), CancellationToken.None);
        Assert.Equal("Allt går bra.", answer);
        using var probe = JsonDocument.Parse(File.ReadAllText(Probe));
        var args = probe.RootElement.GetProperty("args").EnumerateArray().Select(e => e.GetString()).ToArray();
        var stdin = probe.RootElement.GetProperty("text").GetString()!;
        Assert.DoesNotContain(args, a => a!.Contains("Atlas"));
        if (agent == "claude")
        {
            Assert.Equal("Summarize the input.", args[Array.IndexOf(args, "--system-prompt") + 1]);
            Assert.Equal("Fliken Atlas väntar på svar.", stdin);
        }
        else Assert.Equal("Summarize the input.\n\nFliken Atlas väntar på svar.", stdin);
    }

    /// <summary>#670: the saved effort reaches the agent; standard leaves Claude's default and keeps Codex at its low level.</summary>
    [LinuxTheory]
    [InlineData("claude", Catalog.StandardEffort, null)]
    [InlineData("claude", "high", "high")]
    [InlineData("codex", Catalog.StandardEffort, "low")]
    [InlineData("codex", "xhigh", "xhigh")]
    public async Task TheEffortReachesTheAgentAndCodexStaysLowOnStandard(string agent, string effort, string? expected)
    {
        await Service(Echo).AskAsync(Request(agent) with { Effort = effort }, CancellationToken.None);
        using var probe = JsonDocument.Parse(File.ReadAllText(Probe));
        var args = probe.RootElement.GetProperty("args").EnumerateArray().Select(e => e.GetString()!).ToList();
        if (agent == "claude")
            Assert.Equal(expected, args.IndexOf("--effort") is var at and >= 0 ? args[at + 1] : null);
        else
        {
            Assert.DoesNotContain("--effort", args);
            Assert.Single(args, a => a.StartsWith("model_reasoning_effort=", StringComparison.Ordinal));
            Assert.Contains($"model_reasoning_effort=\"{expected}\"", args);
        }
    }

    [Fact]
    public async Task InvalidRequestsNeverStartAProcess()
    {
        var starts = 0;
        var service = new AssistantService(_ => { starts++; throw new InvalidOperationException("must not start"); });
        foreach (var (request, code) in new[]
        {
            (Request("agy"), "unsupported"),
            (Request(instruction: " "), "invalid"),
            (Request(instruction: new string('x', AssistantService.InstructionLimit + 1)), "invalid"),
            (Request(input: ""), "invalid"),
            (Request(input: new string('x', AssistantService.InputLimit + 1)), "invalid"),
            (Request() with { AccountDirectory = "relative/path" }, "account"),
            (Request() with { Effort = "none" }, "invalid"),
            (Request() with { Effort = "high; rm -rf" }, "invalid"),
        })
            Assert.Equal(code, (await Assert.ThrowsAsync<AssistantException>(() => service.AskAsync(request, CancellationToken.None))).Code);
        Assert.Equal(0, starts);
    }

    [LinuxTheory]
    [InlineData("Error: Not logged in. Use login.", "authentication")]
    [InlineData("You've hit your 5-hour limit · resets 3:20pm (Europe/Stockholm)", "quota")]
    [InlineData("Unexpected private diagnostic", "failed")]
    public async Task AFailedAgentGivesAFixedCodeWithoutItsDiagnostic(string diagnostic, string code)
    {
        var service = Service("import sys\nsys.stdin.read()\nprint(" + JsonSerializer.Serialize(diagnostic) + ", file=sys.stderr)\nsys.exit(1)\n");
        var failure = await Assert.ThrowsAsync<AssistantException>(() => service.AskAsync(Request(), CancellationToken.None));
        Assert.Equal(code, failure.Code);
        Assert.DoesNotContain(diagnostic, failure.Message);
    }

    [Fact]
    public void OnlyKnownSupervisorCodesPassThrough()
    {
        Assert.Equal("quota", AssistantService.ErrorCode("quota"));
        Assert.Equal("failed", AssistantService.ErrorCode("private path and account details"));
        Assert.Equal("failed", AssistantService.ErrorCode(null));
        Assert.Equal(150, new AssistantService().AgentSeconds);
        Assert.Equal(TimeSpan.FromMinutes(3), new AssistantService().Timeout);
    }

    [LinuxFact]
    public async Task CancelStopsTheAgentAndItsProcessGroup()
    {
        using var cancellation = new CancellationTokenSource();
        var work = Service(Hang).AskAsync(Request(), cancellation.Token);
        var pids = await RunningPidsAsync(work);
        try
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(TimeSpan.FromSeconds(8)));
            AssertExited(pids);
        }
        finally { await CleanupAsync(work, pids); }
    }

    [LinuxFact]
    public async Task TheWholeRunTimesOutAndStopsTheAgent()
    {
        // BoosterAI's own deadline for the whole run fires once the agent runs, on a clock the test controls: with a real
        // 1 s deadline a loaded machine sometimes had not started the agent yet, leaving nothing to stop (#681). The
        // supervisor's limit for the agent's call is 30 s, longer than every wait below, so a "timeout" within them is
        // BoosterAI's deadline, and an agent it fails to stop is still running when the waits end.
        var time = new ManualDeadline();
        var service = Service(Hang, TimeSpan.FromSeconds(60), time);
        Assert.Equal(30, service.AgentSeconds);
        var work = service.AskAsync(Request(), CancellationToken.None);
        var pids = await RunningPidsAsync(work);
        try
        {
            Assert.False(work.IsCompleted, "The run ended before its deadline.");
            time.Expire();
            Assert.Equal("timeout", (await Assert.ThrowsAsync<AssistantException>(() => work.WaitAsync(TimeSpan.FromSeconds(10)))).Code);
            AssertExited(pids);
        }
        finally { await CleanupAsync(work, pids); }
    }

    [LinuxFact]
    public async Task TheSupervisorTimesOutTheAgentCallItself()
    {
        // 32 s for the run leaves the agent's call 2 s, so the supervisor reports the timeout and kills the agent first.
        var service = Service(Hang, TimeSpan.FromSeconds(32));
        Assert.Equal(2, service.AgentSeconds);
        var started = DateTime.UtcNow;
        var work = service.AskAsync(Request("codex"), CancellationToken.None);
        var pids = await RunningPidsAsync(work);
        try
        {
            Assert.Equal("timeout", (await Assert.ThrowsAsync<AssistantException>(() => work.WaitAsync(TimeSpan.FromSeconds(20)))).Code);
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20));
            AssertExited(pids);
        }
        finally { await CleanupAsync(work, pids); }
    }

    private async Task<int[]> RunningPidsAsync(Task work)
    {
        var end = DateTime.UtcNow.AddSeconds(10);
        while (!File.Exists(Probe) && DateTime.UtcNow < end && !work.IsCompleted) await Task.Delay(20);
        for (var i = 0; i < 50; i++)
        {
            try { using var probe = JsonDocument.Parse(File.ReadAllText(Probe)); return probe.RootElement.EnumerateArray().Select(e => e.GetInt32()).ToArray(); }
            catch (Exception e) when (e is JsonException or IOException) { await Task.Delay(20); }
        }
        Assert.Fail("The fake agent did not start.");
        return [];
    }

    private static void AssertExited(int[] pids)
    {
        foreach (var pid in pids)
        {
            try { using var process = Process.GetProcessById(pid); Assert.True(process.WaitForExit(3000), "An assistant child survived."); }
            catch (ArgumentException) { }
        }
    }

    private static async Task CleanupAsync(Task work, int[] pids)
    {
        try { await work.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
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

/// <summary>Voice improvement on top of the shared assistant (#665).</summary>
public sealed class VoiceAssistantTests
{
    private sealed class FakeAssistant(Func<AssistantRequest, string> reply) : IAssistant
    {
        internal readonly List<AssistantRequest> Requests = [];
        public Task<string> AskAsync(AssistantRequest request, CancellationToken cancellation) { Requests.Add(request); return Task.FromResult(reply(request)); }
    }

    [Theory]
    [InlineData("claude", "rätta texten")]
    [InlineData("codex", "Dictated text to edit:\nrätta texten")]
    public async Task ThePlainRewriteSendsTheSameInputAsBefore(string agent, string input)
    {
        var assistant = new FakeAssistant(_ => " Rätta texten. ");
        var result = await new VoicePromptRefiner(assistant).RewriteAsync(new("rätta texten", agent, "chosen-model", "/home/a/.work", "Debian"), CancellationToken.None);
        Assert.Equal(VoiceRewriteResult.Prompt("Rätta texten."), result);
        var request = Assert.Single(assistant.Requests);
        Assert.Equal((agent, "chosen-model", "/home/a/.work", "Debian", input), (request.Agent, request.Model, request.AccountDirectory, request.WslDistro, request.Input));
        Assert.StartsWith("Rewrite the supplied dictated text", request.Instruction);
        Assert.DoesNotContain("rätta", request.Instruction);
    }

    [Theory]
    [InlineData("timeout", "voice.rewrite.timeout")]
    [InlineData("quota", "voice.rewrite.quota")]
    [InlineData("missing", "voice.rewrite.missing")]
    [InlineData("failed", "voice.rewrite.failed")]
    public async Task AssistantErrorsBecomeTheVoiceMessages(string code, string key)
    {
        var refiner = new VoicePromptRefiner(new FakeAssistant(_ => throw new AssistantException(code)));
        var failure = await Assert.ThrowsAsync<VoiceRewriteException>(() => refiner.RewriteAsync(new("text", "claude", "Standard", "", "Ubuntu"), CancellationToken.None));
        Assert.Equal(key, failure.MessageKey);
    }

    [Fact]
    public async Task CancellingTheRewriteCancelsTheAssistant()
    {
        var assistant = new BlockingAssistant();
        using var cancellation = new CancellationTokenSource();
        var work = new VoicePromptRefiner(assistant).RewriteAsync(new("text", "claude", "Standard", "", "Ubuntu"), cancellation.Token);
        await assistant.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class BlockingAssistant : IAssistant
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<string> AskAsync(AssistantRequest request, CancellationToken cancellation)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellation);
            return "";
        }
    }

    [Fact]
    public void ThePopupOffersNoImprovementWithoutVoiceImprovement() => UiSession.Run(() =>
    {
        var recipient = new VoiceRecipient("Atlas", () => true, (_, _) => Task.FromResult(true));
        var off = new VoicePromptViewModel(null, null, new("mic", "Ubuntu", AutoRewrite: true, AutoSubmit: false, "claude", "standard", "", Rewrite: false), [recipient]);
        off.ShowSample("review");
        Assert.False(off.RewriteEnabled); Assert.False(off.AutoRewrite); Assert.False(off.CanRewrite); Assert.False(off.ShowsRewriteMenuOnly);
        off.AutoRewrite = true; Assert.False(off.AutoRewrite);
        var window = new VoicePromptWindow(off) { Sample = true }; window.Show(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        try
        {
            Assert.False(window.FindControl<SplitButton>("RewriteButton")!.IsVisible);
            Assert.False(window.FindControl<DropDownButton>("RewriteMenuButton")!.IsVisible);
        }
        finally { window.Close(); }

        var on = new VoicePromptViewModel(null, null, new("mic", "Ubuntu", AutoRewrite: true, AutoSubmit: false, "claude", "standard", ""), [recipient]);
        on.ShowSample("review");
        Assert.True(on.RewriteEnabled); Assert.True(on.AutoRewrite); Assert.True(on.CanRewrite);
    });
}

/// <summary>Settings → AI assistance and the migration of the voice rewrite's settings (#665).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class AssistantSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-assistant-settings-").FullName;
    private readonly string _language = Loc.Language;
    public AssistantSettingsTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    public void Dispose() { Loc.Use(_language); TestFolder.Delete(_root); }

    [Fact]
    public void BothFunctionsAreOffByDefault()
    {
        foreach (var cfg in new[] { new AppConfig(), ConfigStore.Parse("{}")! })
        {
            Assert.False(cfg.AssistantVoice); Assert.False(cfg.AssistantMonitor);
            Assert.Equal(("claude", Catalog.StandardModel, "", Catalog.StandardEffort), (cfg.AssistantAgent, cfg.AssistantModel, cfg.AssistantAccount, cfg.AssistantEffort));
        }
    }

    /// <summary>#670: a config from before AssistantEffort loads unchanged with standard; a saved effort survives; an unknown one falls back.</summary>
    [Fact]
    public void TheEffortIsSavedAndAnOldConfigGetsStandard()
    {
        var old = ConfigStore.Parse("""{ "AssistantVoice": true, "AssistantAgent": "codex", "AssistantModel": "gpt-example", "AssistantAccount": "work" }""")!;
        Assert.Equal(("codex", "gpt-example", "work", Catalog.StandardEffort), (old.AssistantAgent, old.AssistantModel, old.AssistantAccount, old.AssistantEffort));
        Assert.Equal(Catalog.StandardEffort, ConfigStore.Parse("""{ "AssistantVoice": true, "AssistantEffort": "none" }""")!.AssistantEffort);
        old.AssistantEffort = "high";
        ConfigStore.Save(old);
        Assert.Contains("\"AssistantEffort\": \"high\"", File.ReadAllText(ConfigStore.PathOnDisk));
        Assert.Equal("high", ConfigStore.Load().AssistantEffort);
    }

    [Fact]
    public void AnOldConfigWithImprovementOnMovesItsAgentModelAndAccount()
    {
        var cfg = ConfigStore.Parse("""
            { "VoiceAutoRewrite": true, "VoiceRewriteAgent": "codex", "VoiceRewriteModel": "gpt-example", "VoiceRewriteAccount": "work",
              "VoiceRewriteContext": true, "VoiceRewriteQuestions": true }
            """)!;
        Assert.True(cfg.AssistantVoice); Assert.False(cfg.AssistantMonitor);
        Assert.Equal(("codex", "gpt-example", "work"), (cfg.AssistantAgent, cfg.AssistantModel, cfg.AssistantAccount));
        Assert.True(cfg.VoiceAutoRewrite); Assert.True(cfg.VoiceRewriteQuestions); Assert.True(cfg.VoiceRewriteContext);

        // Round trip: the new keys are written, the old ones dropped, and a second read keeps the values without migrating again.
        ConfigStore.Save(cfg);
        var json = File.ReadAllText(ConfigStore.PathOnDisk);
        Assert.DoesNotContain("VoiceRewriteAgent", json); Assert.DoesNotContain("VoiceRewriteModel", json); Assert.DoesNotContain("VoiceRewriteAccount", json);
        Assert.Contains("\"AssistantVoice\": true", json);
        var again = ConfigStore.Load();
        Assert.True(again.AssistantVoice);
        Assert.Equal(("codex", "gpt-example", "work"), (again.AssistantAgent, again.AssistantModel, again.AssistantAccount));
    }

    [Theory]
    // An untouched voice rewrite (the old defaults written out, or no keys at all) stays off, like a new install.
    [InlineData("""{ "VoiceAutoRewrite": false, "VoiceRewriteAgent": "claude", "VoiceRewriteModel": "Standard", "VoiceRewriteAccount": "", "VoiceRewriteContext": true, "VoiceRewriteQuestions": false }""", false)]
    [InlineData("""{ "Tabs": [] }""", false)]
    // Whoever used or configured the improvement keeps it.
    [InlineData("""{ "VoiceAutoRewrite": true }""", true)]
    [InlineData("""{ "VoiceRewriteAgent": "codex" }""", true)]
    [InlineData("""{ "VoiceRewriteModel": "sonnet" }""", true)]
    [InlineData("""{ "VoiceRewriteAccount": "work" }""", true)]
    [InlineData("""{ "VoiceRewriteQuestions": true }""", true)]
    [InlineData("""{ "VoiceRewriteContext": false }""", true)]
    public void VoiceImprovementIsOnAfterwardsForWhoeverUsedIt(string json, bool on) =>
        Assert.Equal(on, ConfigStore.Parse(json)!.AssistantVoice);

    [Fact]
    public void ANewConfigIsNeverMigratedAgain()
    {
        var cfg = ConfigStore.Parse("""{ "AssistantVoice": false, "AssistantAgent": "claude", "VoiceAutoRewrite": true, "VoiceRewriteAgent": "codex" }""")!;
        Assert.False(cfg.AssistantVoice); Assert.Equal("claude", cfg.AssistantAgent);
        Assert.Equal("claude", ConfigStore.Parse("""{ "AssistantVoice": true, "AssistantAgent": "unknown", "AssistantModel": "" }""")!.AssistantAgent);
        Assert.Equal(Catalog.StandardModel, ConfigStore.Parse("""{ "AssistantVoice": true, "AssistantModel": "" }""")!.AssistantModel);
    }

    [Fact]
    public void AnotherInstancesAssistantSettingsAreTakenOver()
    {
        var baseline = new AppConfig(); var mine = new AppConfig();
        var disk = new AppConfig { AssistantAgent = "codex", AssistantModel = "gpt-example", AssistantAccount = "work", AssistantEffort = "high", AssistantVoice = true, AssistantMonitor = true };
        Assert.True(ConfigMerge.TakeOthers(mine, baseline, disk));
        Assert.Equal(("codex", "gpt-example", "work", "high", true, true), (mine.AssistantAgent, mine.AssistantModel, mine.AssistantAccount, mine.AssistantEffort, mine.AssistantVoice, mine.AssistantMonitor));
    }

    private static MainViewModel MainVm() => new(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/work/atlas" }], CheckForUpdates = false, CloseButton = CloseButtonPolicy.Exit });
    private static void Settle(Window window) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }

    [Theory]
    [InlineData("sv")][InlineData("en")]
    public void TheTabChoosesTheAgentOnceAndAllFunctionsStartOff(string language) => UiSession.Run(() =>
    {
        Loc.Use(language);
        using var vm = MainVm();
        var window = new SettingsWindow(vm) { SelectedTabIndex = SettingsWindow.AssistantTabIndex };
        window.Show(); Settle(window);
        try
        {
            Assert.Equal(Loc.Get("settings.tab.assistant"), window.FindControl<TabItem>("AssistantTab")!.Header);
            Assert.True(window.FindControl<TabItem>("AssistantTab")!.IsSelected);
            var voice = window.FindControl<CheckBox>("AssistantVoiceCheckBox")!; var monitor = window.FindControl<CheckBox>("AssistantMonitorCheckBox")!;
            Assert.False(voice.IsChecked); Assert.False(monitor.IsChecked);
            var speech = window.FindControl<CheckBox>("AssistantReadAloudCheckBox")!;
            var languages = window.FindControl<ComboBox>("SpeechLanguageBox")!;
            Assert.False(speech.IsChecked);
            Assert.Equal(Loc.Get("assistant.speech"), speech.Content);
            Assert.True(languages.IsEnabled);
            Assert.Equal("auto", Assert.IsType<LanguageChoice>(languages.SelectedItem).Id);
            languages.SelectedIndex = 2;
            speech.IsChecked = true;
            Settle(window);
            Assert.Equal("en", vm.SpeechLanguage.Id);
            Assert.True(vm.AssistantReadAloud);
            Assert.Equal(language, Loc.Language);
            // AI monitoring (#666) can be switched on; its options show only while it is on, and off says that nothing runs.
            Assert.True(monitor.IsEnabled); Assert.False(window.FindControl<StackPanel>("AssistantMonitorOptions")!.IsVisible);
            Assert.Equal(Loc.Get("monitor.status.off"), window.FindControl<TextBlock>("AssistantMonitorStatus")!.Text);
            Assert.False(vm.VoiceOptions.Rewrite);

            voice.IsChecked = true; Settle(window);
            Assert.True(vm.AssistantVoice); Assert.True(vm.VoiceOptions.Rewrite);
            // #670: no Agent, Model or Konto lists; one agent button shows the choice.
            Assert.Empty(window.FindControl<TabItem>("AssistantTab")!.GetVisualDescendants().OfType<ComboBox>().Where(c => c.Name is "AssistantAgentBox" or "AssistantModelBox" or "AssistantAccountBox"));
            Assert.True(window.FindControl<Button>("AssistantChoiceButton")!.IsEffectivelyVisible);
            vm.SetAssistantSelection(new("codex", "", Catalog.ModelsFor("codex").Last(), "high"));
            Assert.Equal(("codex", Catalog.ModelsFor("codex").Last(), "high"), (vm.VoiceOptions.Agent, vm.VoiceOptions.Model, vm.VoiceOptions.Effort));
            var request = vm.AssistantRequestFor("Instruction", "Input");
            Assert.Equal(("codex", "Ubuntu", "Instruction", "Input", "high"), (request.Agent, request.WslDistro, request.Instruction, request.Input, request.Effort));
            vm.Save();
            var saved = ConfigStore.Load();
            Assert.True(saved.AssistantVoice); Assert.False(saved.AssistantMonitor); Assert.Equal(("codex", "high"), (saved.AssistantAgent, saved.AssistantEffort));
        }
        finally { window.Close(); }
    });

    private static MainViewModel AccountsVm() => new(new AppConfig
    {
        Accounts = [new() { Id = "work", Agent = "codex", Name = "Work", Directory = "~/.codex-work" }],
        Tabs = [new() { Name = "Atlas", Directory = "/work/atlas", Llm = "claude", Model = "claude-opus-5-5" }], CheckForUpdates = false, CloseButton = CloseButtonPolicy.Exit,
    });

    private static AgentModelPickerWindow OpenPicker(SettingsWindow window)
    {
        var button = window.FindControl<Button>("AssistantChoiceButton")!;
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Dispatcher.UIThread.RunJobs();
        return Assert.Single(window.OwnedWindows.OfType<AgentModelPickerWindow>());
    }

    /// <summary>
    /// #670: the agent button opens the tabs' picker in its assistant mode: Claude and Codex with their accounts, the assistant's
    /// heading and no tab. Confirming saves agent, account, model and effort for the next question and leaves every tab alone.
    /// </summary>
    [Theory]
    [InlineData("sv")][InlineData("en")]
    public void TheButtonOpensTheTabsPickerAndConfirmingSavesTheAssistantsChoice(string language) => UiSession.Run(() =>
    {
        Loc.Use(language);
        using var vm = AccountsVm();
        var tab = vm.Tabs[0]; var tabChoice = (tab.Llm, tab.Account, tab.Model, tab.Effort);
        var window = new SettingsWindow(vm) { SelectedTabIndex = SettingsWindow.AssistantTabIndex, Width = 900, Height = 700 };
        window.Show(); Settle(window);
        try
        {
            var picker = OpenPicker(window);
            var model = picker.Model;
            Assert.True(model.ForAssistant); Assert.Throws<InvalidOperationException>(() => model.Tab);
            Assert.Equal(Loc.Get("agentPicker.assistant.heading"), model.Heading);
            Assert.All(model.Agents, a => Assert.Contains(a.Choice.Llm, MainViewModel.AssistantAgents));
            Assert.Equal(("claude", ""), (model.Agent!.Choice.Llm, model.Agent.Choice.AccountId)); Assert.True(model.Agent.IsCurrent);
            Assert.True(model.SupportsEffort); Assert.Equal(Catalog.StandardEffort, model.Effort);

            model.Agent = model.Agents.Single(a => a.Choice.Llm == "codex" && a.Choice.AccountId == "work");
            model.Model = "gpt-example"; model.Effort = "high";
            Assert.Equal(("claude", Catalog.StandardEffort), (vm.AssistantAgent, vm.AssistantEffort));
            Assert.True(model.CanApply);
            picker.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("primary")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.False(picker.IsVisible); Assert.Empty(window.OwnedWindows.OfType<Window>().Where(w => w.IsVisible));
            Assert.Equal(new AgentModelSelection("codex", "work", "gpt-example", "high"), vm.AssistantSelection);
            var request = vm.AssistantRequestFor("Instruction", "Input");
            Assert.Equal(("codex", "gpt-example", "high"), (request.Agent, request.Model, request.Effort));
            Assert.EndsWith(".codex-work", request.AccountDirectory);
            var saved = ConfigStore.Load();
            Assert.Equal(("codex", "work", "gpt-example", "high"), (saved.AssistantAgent, saved.AssistantAccount, saved.AssistantModel, saved.AssistantEffort));
            Assert.Equal(tabChoice, (tab.Llm, tab.Account, tab.Model, tab.Effort)); Assert.False(tab.PendingRestart); Assert.False(tab.IsChanged);
            // The button shows the new choice the way a tab's agent button does: account pill, then model and effort.
            Assert.Equal("Work", vm.AssistantAccountText); Assert.Equal("gpt-example · high", vm.AssistantModelText);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void CancellingThePickerDiscardsTheDraft() => UiSession.Run(() =>
    {
        using var vm = AccountsVm();
        vm.SetAssistantSelection(new("claude", "", Catalog.StandardModel, "medium"));
        var window = new SettingsWindow(vm) { SelectedTabIndex = SettingsWindow.AssistantTabIndex, Width = 900, Height = 700 };
        window.Show(); Settle(window);
        try
        {
            var picker = OpenPicker(window);
            Assert.Equal("medium", picker.Model.Effort);
            picker.Model.Agent = picker.Model.Agents.First(a => a.Choice.Llm == "codex"); picker.Model.Effort = "max";
            picker.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Dispatcher.UIThread.RunJobs();
            Assert.False(picker.IsVisible);
            Assert.Equal(new AgentModelSelection("claude", "", Catalog.StandardModel, "medium"), vm.AssistantSelection);
            Assert.Equal(("claude", "medium"), (ConfigStore.Load().AssistantAgent, ConfigStore.Load().AssistantEffort));
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("sv", 640, true)][InlineData("en", 640, true)][InlineData("en", 920, false)]
    public void TheSevenTabHeadersStayOnOneRow(string language, double width, bool compact) => UiSession.Run(() =>
    {
        Loc.Use(language);
        using var vm = MainVm();
        var window = new SettingsWindow(vm) { Width = width, Height = 400 };
        window.Show(); Settle(window);
        try
        {
            var tabs = window.FindControl<TabControl>("TabsControl")!;
            Assert.Equal(compact, tabs.Classes.Contains("compact"));
            var rows = tabs.Items.OfType<TabItem>().Where(t => t.IsVisible).Select(t => t.Bounds.Y).Distinct().ToList();
            Assert.Single(rows);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void TheVoiceTabKeepsItsOptionsAndPointsToAiAssistance() => UiSession.Run(() =>
    {
        using var vm = MainVm();
        var window = new SettingsWindow(vm) { SelectedTabIndex = 5 };
        window.Show(); Settle(window);
        try
        {
            var auto = window.FindControl<CheckBox>("VoiceAutoRewriteCheckBox")!;
            Assert.False(auto.IsEnabled); Assert.True(window.FindControl<TextBlock>("VoiceRewriteOffNotice")!.IsVisible);
            vm.AssistantVoice = true; Settle(window);
            Assert.True(auto.IsEnabled); Assert.False(window.FindControl<TextBlock>("VoiceRewriteOffNotice")!.IsVisible);
            auto.IsChecked = true; Settle(window);
            Assert.True(vm.VoiceOptions.AutoRewrite);
            vm.AssistantVoice = false; Settle(window);
            Assert.False(vm.VoiceOptions.AutoRewrite); Assert.True(vm.VoiceAutoRewrite);
            window.FindControl<Button>("OpenAssistantButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Settle(window);
            Assert.Equal(SettingsWindow.AssistantTabIndex, window.SelectedTabIndex);
        }
        finally { window.Close(); }
    });
}
