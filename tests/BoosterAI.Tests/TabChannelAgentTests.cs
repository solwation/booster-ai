using System.Diagnostics;
using System.Text.Json;
using BoosterAI;
using Xunit;

/// <summary>The status channel's agent side (#248): exports, registration per CLI, the MCP server and boosterai-tab.</summary>
public class TabChannelAgentTests
{
    private static readonly TabTrack Off = new("/s/tab-lib.sh", "/s", "tab1");
    private static readonly TabTrack On = Off with { StatusChannel = true };

    private static TabConfig Tab(string llm, bool orkester = true, bool once = false) =>
        new() { Name = "Example", Directory = "~/example", Llm = llm, Model = Catalog.StandardModel, Orkester = orkester, NonInteractive = once };

    /// <summary>Every script BoosterAI can run in a tracked tab for <paramref name="tab"/>.</summary>
    private static IEnumerable<string> Scripts(TabConfig tab, TabTrack track) =>
    [
        Launcher.TabScript(tab, null, track),
        Launcher.TabScript(tab, null, track, resume: true),
        Launcher.TabScript(tab, Launcher.InstallOrkesterPrompt, track),
        Launcher.RestartScript(tab, track, resume: false),
        Launcher.RestartScript(tab, track, resume: true),
    ];

    private static readonly string[] ChannelMarks =
        ["BOOSTERAI_TAB", "boosterai-tab", "mcp", "append-system-prompt", "developer_instructions", "allowedTools", "BS_AGY_CHANNEL", "/s/bin"];

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("agy")]
    [InlineData("aider")]
    [InlineData("openhands")]
    [InlineData("interpreter")]
    [InlineData(Catalog.ShellOnly)]
    public void OffLeavesEveryScriptWithoutTheChannel(string llm)
    {
        foreach (var once in new[] { false, true })
            foreach (var script in Scripts(Tab(llm, once: once), Off))
                foreach (var mark in ChannelMarks)
                    Assert.DoesNotContain(mark, script);
        Assert.Equal("", TabChannelAgent.ExportCommand(Off));
        Assert.Equal("", TabChannelAgent.Arguments(llm, Off));
        Assert.Equal("", TabChannelAgent.Arguments(llm, null));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("agy")]
    [InlineData("aider")]
    [InlineData("openhands")]
    [InlineData("interpreter")]
    [InlineData(Catalog.ShellOnly)]
    public void OnExportsTheVariablesAndTheCommandWithoutSemicolonsOrDoubleQuotes(string llm)
    {
        foreach (var once in new[] { false, true })
            foreach (var script in Scripts(Tab(llm, once: once), On))
            {
                Assert.DoesNotContain(';', script);
                Assert.DoesNotContain('"', script);
                Assert.Contains("BOOSTERAI_TAB_EVENTS='/s/tab1.events' BOOSTERAI_TAB_ANSWERS='/s/tab1.answers' BOOSTERAI_TAB_PROTOCOL='1' "
                    + "PATH='/s/bin':${PATH#'/s/bin':} && export BOOSTERAI_TAB_EVENTS BOOSTERAI_TAB_ANSWERS BOOSTERAI_TAB_PROTOCOL PATH && ", script);
            }
        // A shell without the lib (the plain branch) gets nothing: the channel needs the tracked tab.
        var plain = Launcher.TabScript(Tab(llm), null, On).Split("\nelse ")[1];
        foreach (var mark in ChannelMarks) Assert.DoesNotContain(mark, plain);
    }

    [Fact]
    public void ClaudeGetsTheSessionMcpConfigTheToolsAndTheInstruction()
    {
        var expected = " --mcp-config '/s/boosterai-mcp.json' --allowedTools mcp__boosterai --append-system-prompt " + Launcher.Quote(TabChannelAgent.Instruction);
        Assert.Equal(expected, TabChannelAgent.Arguments("claude", On));
        foreach (var script in Scripts(Tab("claude"), On))
        {
            // Inside bs_run's quoted command line; the user's own MCP servers stay (no --strict-mcp-config).
            Assert.Contains(expected.Replace("'", "'\\''"), script);
            Assert.DoesNotContain("strict-mcp-config", script);
        }
        // Last on the command line: --mcp-config and --allowedTools take several values and must not swallow the prompt.
        var start = Launcher.TabScript(Tab("claude"), null, On);
        Assert.True(start.IndexOf("'\\''/orkester'\\''", StringComparison.Ordinal) < start.IndexOf("--mcp-config", StringComparison.Ordinal));
        var config = JsonDocument.Parse(TabChannelAgent.McpConfigJson("/s")).RootElement.GetProperty("mcpServers").GetProperty("boosterai");
        Assert.Equal("stdio", config.GetProperty("type").GetString());
        Assert.Equal("python3", config.GetProperty("command").GetString());
        Assert.Equal(["-I", "/s/bin/boosterai-tab", "mcp"], config.GetProperty("args").EnumerateArray().Select(a => a.GetString()));
    }

    [Fact]
    public void CodexGetsTheServerAsConfigOverridesAndDeveloperInstructions()
    {
        var args = TabChannelAgent.Arguments("codex", On);
        Assert.Equal(" -c 'mcp_servers.boosterai.command=python3'"
            + " -c 'mcp_servers.boosterai.args=['\\''-I'\\'','\\''/s/bin/boosterai-tab'\\'','\\''mcp'\\'']'"
            + " -c 'mcp_servers.boosterai.env_vars=['\\''BOOSTERAI_TAB_EVENTS'\\'','\\''BOOSTERAI_TAB_ANSWERS'\\'','\\''BOOSTERAI_TAB_PROTOCOL'\\'']'"
            + $" -c 'mcp_servers.boosterai.tool_timeout_sec={TabChannelAgent.MaxAskTimeoutSeconds + 60}'"
            + " -c 'mcp_servers.boosterai.default_tools_approval_mode=approve'"
            + " -c " + Launcher.Quote("developer_instructions=" + TabChannelAgent.Instruction), args);
        foreach (var script in Scripts(Tab("codex"), On)) Assert.Contains(args.Replace("'", "'\\''"), script);
        // The resumed conversation's first prompt (#319) comes before the channel arguments, which are last so that no option takes it.
        Assert.Contains("codex resume --last -c tui.auto_recap=false $(test -d .agents/skills/orkester && echo '\\''$orkester'\\'' || echo /orkester) -c '\\''mcp_servers.boosterai.command=python3", Launcher.TabScript(Tab("codex"), null, On, resume: true));
        // A session path that is no TOML literal string gets no server (the command still works).
        Assert.Equal("", TabChannelAgent.Arguments("codex", new TabTrack("/it's/tab-lib.sh", "/it's", "tab1", StatusChannel: true)));
    }

    [Fact]
    public void AgyGetsTheAddDirChannelSettingsAndMcpConfig()
    {
        Assert.True(TabChannelAgent.Registers("agy"));
        var expected = " ${BS_AGY_CHANNEL:+--add-dir $BS_AGY_CHANNEL}";
        Assert.Equal(expected, TabChannelAgent.Arguments("agy", On));
        foreach (var script in Scripts(Tab("agy"), On))
        {
            Assert.Contains(expected, script);
            Assert.DoesNotContain(';', script);
            Assert.DoesNotContain('"', script);
        }
        // After --settings and the prompt so no option swallows the prompt.
        var start = Launcher.TabScript(Tab("agy"), null, On);
        Assert.True(start.IndexOf("--settings ", StringComparison.Ordinal) < start.IndexOf("BS_AGY_CHANNEL", StringComparison.Ordinal));
        // The tab's folder is the first --add-dir in every interactive start, so agy works there from the first turn (#569).
        foreach (var script in Scripts(Tab("agy"), On).Concat(Launcher.AgyLaunchPaths(Tab("agy"), On).Select(p => p.Script)))
        {
            var project = script.IndexOf("--add-dir ~/'\\''example'\\''", StringComparison.Ordinal);
            Assert.True(project >= 0, script);
            Assert.True(project < script.IndexOf("--add-dir $BS_AGY_CHANNEL", StringComparison.Ordinal), script);
        }
        // Until agy has loaded the server, the rule points to the same command on PATH (#569).
        Assert.Contains("boosterai-tab status working", TabChannelAgent.AgyRulesMarkdown);
        Assert.Contains("boosterai-tab ask", TabChannelAgent.AgyRulesMarkdown);

        var config = JsonDocument.Parse(TabChannelAgent.AgyMcpConfigJson("/s")).RootElement.GetProperty("mcpServers").GetProperty("boosterai");
        Assert.Equal("python3", config.GetProperty("command").GetString());
        Assert.Equal(["-I", "/s/bin/boosterai-tab", "mcp"], config.GetProperty("args").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(TabChannelAgent.AgyToolTimeoutSeconds, config.GetProperty("timeoutSeconds").GetInt32());
        Assert.True(config.GetProperty("tools").GetProperty("boosterai_status").GetProperty("eager").GetBoolean());
        Assert.True(config.GetProperty("tools").GetProperty("boosterai_ask").GetProperty("eager").GetBoolean());
        Assert.Contains("boosterai_status", TabChannelAgent.AgyRulesMarkdown);
        Assert.Contains("boosterai_ask", TabChannelAgent.AgyRulesMarkdown);
        Assert.DoesNotContain("ToolSearch", TabChannelAgent.AgyRulesMarkdown);

        // AGY per-tab settings carry the MCP allow-rule only when the status channel is on, never in the plain fallback.
        var onSettings = JsonDocument.Parse(TabSession.AgySettingsJson("status-line", stackWithDefault: true, allowChannelMcp: true)).RootElement;
        Assert.Equal([TabChannelAgent.AgyMcpAllowRule], onSettings.GetProperty("permissions").GetProperty("allow").EnumerateArray().Select(e => e.GetString()));
        var offSettings = JsonDocument.Parse(TabSession.AgySettingsJson("status-line", stackWithDefault: true, allowChannelMcp: false)).RootElement;
        Assert.False(offSettings.TryGetProperty("permissions", out _));
        var plainSettings = JsonDocument.Parse(TabSession.AgySettingsJson(allowChannelMcp: true)).RootElement;
        Assert.False(plainSettings.TryGetProperty("permissions", out _));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("agy")]
    public void RunOnceRegistersNothing(string llm)
    {
        var once = Launcher.TabScript(Tab(llm, once: true), null, On);
        Assert.DoesNotContain("mcp", once);
        Assert.DoesNotContain("append-system-prompt", once);
        Assert.DoesNotContain("developer_instructions", once);
        Assert.DoesNotContain("BS_AGY_CHANNEL", once);
        Assert.DoesNotContain("add-dir", once);
        // Its Save and close turn neither.
        var close = Launcher.SaveAndCloseScript(Tab(llm), "t");
        Assert.DoesNotContain("mcp", close);
        Assert.DoesNotContain("BS_AGY_CHANNEL", close);
    }

    [Theory]
    [InlineData("aider")]
    [InlineData("openhands")]
    [InlineData("interpreter")]
    [InlineData(Catalog.ShellOnly)]
    public void OtherCliesGetOnlyTheCommand(string llm)
    {
        Assert.Equal("", TabChannelAgent.Arguments(llm, On));
        foreach (var script in Scripts(Tab(llm), On))
        {
            Assert.DoesNotContain("mcp", script);
            Assert.DoesNotContain(TabChannelAgent.Instruction, script);
        }
    }

    [Fact]
    public void TheInstructionIsShortAndSafeEverywhere()
    {
        Assert.InRange(TabChannelAgent.Instruction.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length, 20, 66);
        Assert.DoesNotContain(';', TabChannelAgent.Instruction);
        Assert.DoesNotContain('"', TabChannelAgent.Instruction);
        Assert.DoesNotContain('\'', TabChannelAgent.Instruction);
        Assert.Contains("boosterai_status", TabChannelAgent.Instruction);
        Assert.Contains("boosterai_ask", TabChannelAgent.Instruction);
        foreach (var instruction in new[] { TabChannelAgent.Instruction, TabChannelAgent.AgyRulesMarkdown })
        {
            Assert.Contains("active_issues", instruction);
            Assert.Contains("format=markdown", instruction);
            Assert.Contains("acknowledge each answer", instruction);
        }
    }

    [Fact]
    public void TheScriptUsesTheSameLimitsAsTheReader()
    {
        var s = TabChannelAgent.Script;
        Assert.Contains($"VERSION = {TabChannel.Version}\n", s);
        Assert.Contains($"MAX_TEXT, MAX_OPTIONS, MAX_OPTION = {TabChannel.MaxTextLength}, {TabChannel.MaxOptions}, {TabChannel.MaxOptionLength}\n", s);
        Assert.Contains($"ASK_DEFAULT, ASK_MAX = {TabChannelAgent.AskTimeoutSeconds}, {TabChannelAgent.MaxAskTimeoutSeconds}\n", s);
        foreach (var name in new[] { TabChannel.EventsVariable, TabChannel.AnswersVariable, TabChannel.VersionVariable }) Assert.Contains(name, s);
        Assert.DoesNotContain('\r', s);
    }

    private static bool Available => OperatingSystem.IsLinux() && File.Exists("/usr/bin/python3");

    [Fact]
    public void TheSessionHoldsTheExecutableCommandAndTheMcpConfig()
    {
        var root = Directory.CreateTempSubdirectory("bs-agent").FullName;
        try
        {
            var session = TabSession.Open(Path.Combine(root, "s"));
            var command = Path.Combine(session.Directory, "bin", TabChannelAgent.CommandName);
            Assert.Equal(TabChannelAgent.Script + "\n", File.ReadAllText(command));
            // The configuration names the folder as the tab sees it: on Windows the tab runs in WSL (#259).
            var seen = OperatingSystem.IsWindows() ? PathMapping.ToWslPath(session.Directory) : session.Directory;
            Assert.Equal(TabChannelAgent.McpConfigJson(seen), File.ReadAllText(Path.Combine(session.Directory, TabChannelAgent.McpConfigFile)));
            Assert.Equal(TabChannelAgent.AgyMcpConfigJson(seen),
                File.ReadAllText(Path.Combine(session.Directory, TabChannelAgent.AgyChannelDirectory, ".agents", "mcp_config.json")));
            Assert.Equal(TabChannelAgent.AgyRulesMarkdown,
                File.ReadAllText(Path.Combine(session.Directory, TabChannelAgent.AgyChannelDirectory, "AGENTS.md")));
            var reminder = Path.Combine(session.Directory, "bin", TabChannelAgent.ReminderName);
            Assert.Equal(TabChannelAgent.ReminderScript + "\n", File.ReadAllText(reminder));
            Assert.Equal(2, Directory.GetFileSystemEntries(Path.Combine(session.Directory, "bin")).Length);
            if (OperatingSystem.IsLinux())
                foreach (var file in new[] { command, reminder }) Assert.True(File.GetUnixFileMode(file).HasFlag(UnixFileMode.UserExecute));
            // Nothing of a tab's channel exists before its agent writes.
            Assert.Empty(Directory.GetFileSystemEntries(session.Directory, "*.events"));
            Assert.Empty(Directory.GetFileSystemEntries(session.Directory, "*.answers"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>A client of the session's MCP server, as Claude Code or Codex starts it (python3 -I script mcp).</summary>
    private sealed class McpClient : IDisposable
    {
        private readonly Process _process;
        private int _id;

        public McpClient(TabSession session, TabTrack track, string root)
        {
            var psi = new ProcessStartInfo("python3") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-I", TabChannelAgent.CommandPath(session.Directory), "mcp" }) psi.ArgumentList.Add(a);
            TestShell.Configure(psi, root);
            foreach (var (k, v) in TabChannel.Environment(track)) psi.Environment[k] = v;
            _process = Process.Start(psi)!;
        }

        public void Notify(string method) => Send($$"""{"jsonrpc":"2.0","method":"{{method}}"}""");

        public void Send(string json) { _process.StandardInput.WriteLine(json); _process.StandardInput.Flush(); }

        public int Request(string method, string paramsJson = "{}")
        {
            var id = ++_id;
            Send($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{paramsJson}}""" + "}");
            return id;
        }

        public JsonElement Read(int timeoutMs = 20000)
        {
            var line = _process.StandardOutput.ReadLineAsync();
            Assert.True(line.Wait(timeoutMs), "no reply from the MCP server");
            Assert.NotNull(line.Result);
            return JsonDocument.Parse(line.Result!).RootElement.Clone();
        }

        public void EndInput() => _process.StandardInput.Close();

        public void Terminate()
        {
            using var signal = Process.Start(new ProcessStartInfo("kill") { ArgumentList = { "-TERM", _process.Id.ToString() } })!;
            try
            {
                Assert.True(signal.WaitForExit(5000));
                Assert.Equal(0, signal.ExitCode);
            }
            finally
            {
                if (!signal.HasExited)
                {
                    signal.Kill(entireProcessTree: true);
                    signal.WaitForExit();
                }
            }
        }

        public int WaitForExit()
        {
            Assert.True(_process.WaitForExit(5000), "the MCP server did not stop");
            return _process.ExitCode;
        }

        public void Dispose()
        {
            try
            {
                _process.StandardInput.Close();
                if (!_process.WaitForExit(5000)) _process.Kill(entireProcessTree: true);
                _process.WaitForExit();
            }
            finally { _process.Dispose(); }
        }
    }

    private static string ToolText(JsonElement reply)
    {
        var result = reply.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        return result.GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    [LinuxFact]
    public void McpHandshakeListsAndCallsTheTools()
    {
        if (!Available) return;
        var root = Directory.CreateTempSubdirectory("bs-agent-mcp").FullName;
        try
        {
            var session = TabSession.Open(Path.Combine(root, "s"));
            var track = session.NewTrack(statusChannel: true)!;
            using var client = new McpClient(session, track, root);
            var init = client.Request("initialize", """{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}""");
            var reply = client.Read();
            Assert.Equal(init, reply.GetProperty("id").GetInt32());
            Assert.Equal("2025-06-18", reply.GetProperty("result").GetProperty("protocolVersion").GetString());
            Assert.Equal("boosterai", reply.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
            Assert.True(reply.GetProperty("result").GetProperty("capabilities").TryGetProperty("tools", out _));
            client.Notify("notifications/initialized");
            client.Request("ping");
            Assert.Equal(JsonValueKind.Object, client.Read().GetProperty("result").ValueKind);

            client.Request("tools/list");
            var tools = client.Read().GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
            Assert.Equal(["boosterai_status", "boosterai_ask"], tools.Select(t => t.GetProperty("name").GetString()));
            Assert.Equal(["idle", "working", "blocked", "done"],
                tools[0].GetProperty("inputSchema").GetProperty("properties").GetProperty("state").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal(["question"], tools[1].GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(e => e.GetString()));

            var count = tools[0].GetProperty("inputSchema").GetProperty("properties").GetProperty("active_issues");
            Assert.Equal("integer", count.GetProperty("type").GetString());
            client.Request("tools/call", """{"name":"boosterai_status","arguments":{"state":"working","active_issues":3}}""");
            Assert.Contains("working", ToolText(client.Read()));
            foreach (var invalid in new[] { "true", "-1", "1.5", "2147483648", "\"3\"" })
            {
                client.Request("tools/call", $$$"""{"name":"boosterai_status","arguments":{"state":"working","active_issues":{{{invalid}}}}}""");
                Assert.True(client.Read().GetProperty("result").GetProperty("isError").GetBoolean());
                Assert.Equal(3, session.ReadChannel(track.Id).Status!.ActiveIssues);
            }
            // #769: the numbers alone also give the count.
            client.Request("tools/call", """{"name":"boosterai_status","arguments":{"state":"working","issues":[12,7]}}""");
            Assert.Contains("working", ToolText(client.Read()));
            Assert.Equal((2, "12,7"), (session.ReadChannel(track.Id).Status!.ActiveIssues, string.Join(",", session.ReadChannel(track.Id).Status!.Issues)));
            foreach (var invalid in new[] { "3", "[0]", "[true]", "[\"7\"]" })
            {
                client.Request("tools/call", $$$"""{"name":"boosterai_status","arguments":{"state":"working","issues":{{{invalid}}}}}""");
                Assert.True(client.Read().GetProperty("result").GetProperty("isError").GetBoolean());
            }
            // #790: a rough percentage per issue, null for one the agent cannot judge.
            client.Request("tools/call", """{"name":"boosterai_status","arguments":{"state":"working","issues":[12,7],"progress":[40,null]}}""");
            Assert.Contains("working", ToolText(client.Read()));
            var estimated = session.ReadChannel(track.Id).Status!.Issues;
            Assert.Equal((40, (int?)null), (estimated.ProgressOf(12)!.Value, estimated.ProgressOf(7)));
            foreach (var invalid in new[] { "40", "[101]", "[-1]", "[true]", "[1,2,3]" })
            {
                client.Request("tools/call", $$$"""{"name":"boosterai_status","arguments":{"state":"working","issues":[12,7],"progress":{{{invalid}}}}}""");
                Assert.True(client.Read().GetProperty("result").GetProperty("isError").GetBoolean());
            }
            client.Request("tools/call", """{"name":"boosterai_status","arguments":{"state":"blocked","text":"Waiting for the API key"}}""");
            Assert.Contains("blocked", ToolText(client.Read()));
            var status = session.ReadChannel(track.Id).Status!;
            Assert.Null(status.ActiveIssues);
            Assert.Equal(AgentState.Blocked, status.State);
            Assert.Equal("Waiting for the API key", status.Text);

            // An invalid state is a tool error, not a protocol error.
            client.Request("tools/call", """{"name":"boosterai_status","arguments":{"state":"sleeping"}}""");
            Assert.True(client.Read().GetProperty("result").GetProperty("isError").GetBoolean());

            // ask waits for BoosterAI's answer; meanwhile the server still answers other requests.
            var ask = client.Request("tools/call", """{"name":"boosterai_ask","arguments":{"question":"Which branch?","options":["main","dev"]}}""");
            TabQuestion? question = null;
            Assert.True(SpinWait.SpinUntil(() => (question = session.ReadChannel(track.Id).Open.FirstOrDefault()) is not null, 10000));
            Assert.Equal("Which branch?", question!.Text);
            Assert.Equal(["main", "dev"], question.Options);
            Assert.False(question.Free);
            Assert.Equal(question.At + TabChannelAgent.AskTimeoutSeconds * 1000L, question.ExpiresAt);
            var ping = client.Request("ping");
            Assert.Equal(ping, client.Read().GetProperty("id").GetInt32());
            Assert.Equal(AnswerResult.Answered, session.Answer(track.Id, question.Id, "dev"));
            reply = client.Read();
            Assert.Equal(ask, reply.GetProperty("id").GetInt32());
            Assert.Equal("The user answered: dev", ToolText(reply));
            Assert.True(question.Receipt);
            var received = session.ReadChannel(track.Id);
            Assert.Empty(received.Open);
            Assert.True(Assert.Single(received.Answered).Read);
            var receipt = File.ReadLines(Path.Combine(session.Directory, TabChannel.EventsFile(track.Id)))
                .Single(line => line.Contains("answer-read", StringComparison.Ordinal));
            Assert.DoesNotContain("dev", receipt);

            Assert.False(question.Markdown);
            var formats = tools[1].GetProperty("inputSchema").GetProperty("properties").GetProperty("format");
            Assert.Equal("plain", formats.GetProperty("default").GetString());
            client.Request("tools/call", """{"name":"boosterai_ask","arguments":{"question":"**Which?**\n\n- `main`","format":"markdown","options":["Main\nRun tests first","Later"]}}""");
            Assert.True(SpinWait.SpinUntil(() => (question = session.ReadChannel(track.Id).Open.FirstOrDefault()) is not null, 10000));
            Assert.True(question!.Markdown);
            Assert.True(question.Receipt);
            Assert.Equal("**Which?**\n\n- `main`", question.Text);
            Assert.Equal("Main\nRun tests first", question.Options[0]);
            Assert.Equal(AnswerResult.Answered, session.Answer(track.Id, question.Id, question.Options[0]));
            Assert.Equal("The user answered: Main\nRun tests first", ToolText(client.Read()));
            Assert.True(session.ReadChannel(track.Id).Answered.Single(a => a.Question.Id == question.Id).Read);
            client.Request("tools/call", """{"name":"boosterai_ask","arguments":{"question":"Which?","format":"html"}}""");
            Assert.True(client.Read().GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Empty(session.ReadChannel(track.Id).Open);

            // No answer within the time: a clear result, not an error, so the agent can go on.
            client.Request("tools/call", """{"name":"boosterai_ask","arguments":{"question":"Anyone there?","timeout_seconds":1}}""");
            Assert.StartsWith("No answer from the user within 1 s.", ToolText(client.Read()));
            Assert.Empty(session.ReadChannel(track.Id).Open);

            client.Request("tools/call", """{"name":"nope","arguments":{}}""");
            Assert.Equal(-32602, client.Read().GetProperty("error").GetProperty("code").GetInt32());
            client.Request("resources/list");
            Assert.Equal(-32601, client.Read().GetProperty("error").GetProperty("code").GetInt32());
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, recursive: true); }
    }

    [LinuxFact]
    public void TheToolStillReturnsTheAnswerWhenItCannotWriteTheReceipt()
    {
        if (!Available) return;
        var root = Directory.CreateTempSubdirectory("bs-receipt").FullName;
        try
        {
            var session = TabSession.Open(Path.Combine(root, "s"));
            var track = session.NewTrack(statusChannel: true)!;
            using var client = new McpClient(session, track, root);
            client.Request("tools/call", """{"name":"boosterai_ask","arguments":{"question":"Continue?"}}""");
            TabQuestion? question = null;
            Assert.True(SpinWait.SpinUntil(() => (question = session.ReadChannel(track.Id).Open.FirstOrDefault()) != null, 10000));
            var events = Path.Combine(session.Directory, TabChannel.EventsFile(track.Id));
            File.Delete(events);
            Directory.CreateDirectory(events); // Appending now fails even for a privileged test runner.
            Assert.Equal(AnswerResult.Answered, TabChannel.WriteAnswer(Path.Combine(session.Directory, TabChannel.AnswersDirectory(track.Id)),
                question!, "yes", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            Assert.Equal("The user answered: yes", ToolText(client.Read()));
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, recursive: true); }
    }

    /// <summary>#275: a notice BoosterAI leaves in tabN.notice comes with the next tool result once, and is recorded as read.</summary>
    [LinuxFact]
    public void ANoticeComesWithTheNextToolResultOnce()
    {
        if (!Available) return;
        var root = Directory.CreateTempSubdirectory("bs-agent-notice").FullName;
        try
        {
            var session = TabSession.Open(Path.Combine(root, "s"));
            var track = session.NewTrack(statusChannel: true)!;
            using var client = new McpClient(session, track, root);
            client.Request("initialize", """{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}""");
            client.Read();
            client.Request("tools/call", """{"name":"boosterai_status","arguments":{"state":"working","text":"Reading"}}""");
            Assert.Equal("BoosterAI shows the status working: Reading", ToolText(client.Read()));

            Assert.True(session.SendNotice(track.Id, "quota-session-1", "Please consider saving your state."));
            Assert.False(File.Exists(Path.Combine(session.Directory, TabChannel.NoticeFile(track.Id) + ".tmp")));
            client.Request("tools/call", """{"name":"boosterai_status","arguments":{"state":"working","text":"Building"}}""");
            var text = ToolText(client.Read());
            Assert.StartsWith("BoosterAI shows the status working: Building", text);
            Assert.EndsWith("Message from BoosterAI (the app that runs this tab, not the user): Please consider saving your state.", text);
            Assert.False(File.Exists(Path.Combine(session.Directory, TabChannel.NoticeFile(track.Id))));
            var state = session.ReadChannel(track.Id);
            Assert.Equal("quota-session-1", state.NoticeRead);
            Assert.NotNull(state.NoticeReadAt);
            Assert.Equal("Building", state.Status!.Text);

            // Taken once: the next call has no notice.
            client.Request("tools/call", """{"name":"boosterai_status","arguments":{"state":"done","text":"Saved"}}""");
            Assert.Equal("BoosterAI shows the status done: Saved", ToolText(client.Read()));
            Assert.Empty(Directory.GetFiles(session.Directory, "*.taken"));
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, recursive: true); }
    }

    [LinuxFact]
    public void ACancelledAskStopsWaiting()
    {
        if (!Available) return;
        var root = Directory.CreateTempSubdirectory("bs-agent-cancel").FullName;
        try
        {
            var session = TabSession.Open(Path.Combine(root, "s"));
            var track = session.NewTrack(statusChannel: true)!;
            using var client = new McpClient(session, track, root);
            client.Request("initialize", """{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"test","version":"1"}}""");
            client.Read();
            var ask = client.Request("tools/call", """{"name":"boosterai_ask","arguments":{"question":"Stop?"}}""");
            var other = client.Request("tools/call", """{"name":"boosterai_ask","arguments":{"question":"Keep waiting?"}}""");
            Assert.True(SpinWait.SpinUntil(() => session.ReadChannel(track.Id).Open.Count == 2, 10000));
            client.Send("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":" + ask + "}}");
            // The cancelled call gets no reply. The other ask stays open and can receive an answer.
            var ping = client.Request("ping");
            Assert.Equal(ping, client.Read().GetProperty("id").GetInt32());
            Assert.True(SpinWait.SpinUntil(() => session.ReadChannel(track.Id).Open.Count == 1, 10000));
            var opening = Assert.Single(session.ReadChannel(track.Id).Open);
            Assert.Equal("Keep waiting?", opening.Text);
            Assert.Contains("\"kind\":\"question-cancelled\"", File.ReadAllText(Path.Combine(session.Directory, TabChannel.EventsFile(track.Id))));
            Assert.Equal(AnswerResult.Answered, session.Answer(track.Id, opening.Id, "Yes"));
            Assert.Equal(other, client.Read().GetProperty("id").GetInt32());
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, recursive: true); }
    }

    [LinuxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndingMcpWithdrawsAllPendingQuestions(bool signal)
    {
        if (!Available) return;
        var root = Directory.CreateTempSubdirectory("bs-agent-end").FullName;
        try
        {
            var session = TabSession.Open(Path.Combine(root, "s"));
            var track = session.NewTrack(statusChannel: true)!;
            using var client = new McpClient(session, track, root);
            client.Request("tools/call", """{"name":"boosterai_ask","arguments":{"question":"First?"}}""");
            client.Request("tools/call", """{"name":"boosterai_ask","arguments":{"question":"Second?"}}""");
            Assert.True(SpinWait.SpinUntil(() => session.ReadChannel(track.Id).Open.Count == 2, 10000));

            if (signal) client.Terminate();
            else client.EndInput();

            Assert.Equal(signal ? 143 : 0, client.WaitForExit());
            Assert.Empty(session.ReadChannel(track.Id).Open);
            var events = File.ReadLines(Path.Combine(session.Directory, TabChannel.EventsFile(track.Id)));
            Assert.Equal(2, events.Count(line => line.Contains("\"kind\":\"question-cancelled\"", StringComparison.Ordinal)));
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, recursive: true); }
    }

    private static (int Code, string Out, string Err) RunCommand(TabSession session, TabTrack? track, string root, params string[] args)
    {
        var psi = new ProcessStartInfo(TabChannelAgent.CommandPath(session.Directory)) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        TestShell.Configure(psi, root);
        if (track is not null) foreach (var (k, v) in TabChannel.Environment(track)) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        try
        {
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            Assert.True(p.WaitForExit(20000));
            return (p.ExitCode, stdout.Result, stderr.Result);
        }
        finally { if (!p.HasExited) p.Kill(entireProcessTree: true); }
    }

    [LinuxFact]
    public void TheCommandReportsAsksAndExplainsMissingSetup()
    {
        if (!Available) return;
        var root = Directory.CreateTempSubdirectory("bs-agent-cmd").FullName;
        try
        {
            var session = TabSession.Open(Path.Combine(root, "s"));
            var track = session.NewTrack(statusChannel: true)!;
            var r = RunCommand(session, track, root, "status", "done", "All", "tests", "pass");
            Assert.Equal(0, r.Code);
            Assert.Equal((AgentState.Done, "All tests pass"), (session.ReadChannel(track.Id).Status!.State, session.ReadChannel(track.Id).Status!.Text));
            Assert.Equal(0, RunCommand(session, track, root, "status", "--active-issues", "1", "working", "Building").Code);
            Assert.Equal(1, session.ReadChannel(track.Id).Status!.ActiveIssues);
            Assert.Equal(0, RunCommand(session, track, root, "status", "--issue", "12", "--issue", "7", "working", "Building").Code);
            Assert.Equal([12, 7], session.ReadChannel(track.Id).Status!.Issues);
            Assert.Equal(0, RunCommand(session, track, root, "status", "--active-issues", "2", "done").Code);
            Assert.Equal(0, session.ReadChannel(track.Id).Status!.ActiveIssues);
            r = RunCommand(session, track, root, "ask", "--format", "markdown", "--option", "yes\nnow", "--option", new string('a', 199) + "\n🌳", "--timeout", "1", "Deploy now?");
            Assert.Equal(2, r.Code);
            Assert.StartsWith("No answer from the user within 1 s.", r.Err);
            Assert.Empty(session.ReadChannel(track.Id).Open);
            var events = File.ReadLines(Path.Combine(session.Directory, TabChannel.EventsFile(track.Id)));
            var posted = TabChannel.Parse(events.Single(line => line.Contains("\"kind\":\"question\"", StringComparison.Ordinal)) + "\n", null);
            Assert.True(Assert.Single(posted.Open).Markdown);
            Assert.Equal(["yes\nnow", new string('a', 199)], posted.Open[0].Options);
            r = RunCommand(session, null, root, "status", "done");
            Assert.Equal(1, r.Code);
            Assert.Contains("BOOSTERAI_TAB_EVENTS", r.Err);
            Assert.Equal(2, RunCommand(session, track, root, "status", "sleeping").Code); // argparse: invalid choice
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, recursive: true); }
    }

    /// <summary>
    /// The real tracked tab script on a pseudo-terminal, with the channel on and a stand-in claude: it finds boosterai-tab on
    /// PATH, starts the MCP server from its --mcp-config like Claude Code does, reports a status, asks, and records the
    /// answer that BoosterAI's side (TabSession.Answer) wrote.
    /// </summary>
    [LinuxFact]
    public void ATabWithTheChannelOnReportsAndAsksOnAPseudoTerminal()
    {
        if (!Available || !File.Exists("/usr/bin/script")) return;
        var root = Directory.CreateTempSubdirectory("bs-agent-pty").FullName;
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var bin = Directory.CreateDirectory(Path.Combine(root, "shell-bin")).FullName;
            var session = TabSession.Open(Path.Combine(root, "s"));
            var track = session.NewTrack(statusChannel: true, logo: false)!;
            var result = Path.Combine(root, "result.json");
            // The stand-in claude: an MCP client of the server named by --mcp-config, plus the command line fallback.
            File.WriteAllText(Path.Combine(bin, "claude"), """
#!/usr/bin/python3
import json, os, subprocess, sys
def trace(step):
    with open(os.environ["BS_RESULT"] + ".trace", "a") as f:
        f.write(step + "\n")
trace("started")
args = sys.argv[1:]
config = json.load(open(args[args.index("--mcp-config") + 1]))["mcpServers"]["boosterai"]
out = {"args": args, "which": subprocess.run(["sh", "-c", "command -v boosterai-tab"], capture_output=True, text=True).stdout.strip(),
       "env": {k: os.environ.get(k) for k in ("BOOSTERAI_TAB_EVENTS", "BOOSTERAI_TAB_ANSWERS", "BOOSTERAI_TAB_PROTOCOL")}}
trace("which done")
out["command"] = subprocess.run(["boosterai-tab", "status", "working", "Started"], capture_output=True, text=True).returncode
trace("command done")
server = subprocess.Popen([config["command"]] + config["args"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
def call(i, method, params):
    server.stdin.write(json.dumps({"jsonrpc": "2.0", "id": i, "method": method, "params": params}) + "\n")
    server.stdin.flush()
    return json.loads(server.stdout.readline())
trace("server started")
out["init"] = call(1, "initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "stub", "version": "1"}})["result"]["serverInfo"]["name"]
trace("initialized")
out["status"] = call(2, "tools/call", {"name": "boosterai_status", "arguments": {"state": "done", "text": "Finished the task"}})["result"]["content"][0]["text"]
trace("status done")
out["ask"] = call(3, "tools/call", {"name": "boosterai_ask", "arguments": {"question": "Ship it?", "options": ["Yes", "Not yet"], "allow_free_text": True}})["result"]["content"][0]["text"]
server.stdin.close()
server.wait()
json.dump(out, open(os.environ["BS_RESULT"], "w"))
""");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(bin, "claude"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var tab = new TabConfig { Name = "Example", Directory = project, Llm = "claude", Model = Catalog.StandardModel, Orkester = true };
            var script = Launcher.TabScript(tab, null, track);
            Assert.DoesNotContain(';', script);
            var psi = new ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-qefc");
            psi.ArgumentList.Add("bash --noprofile --norc -c " + Launcher.Quote(script));
            psi.ArgumentList.Add("/dev/null");
            TestShell.Configure(psi, root, bin, blockAgents: false);
            psi.Environment["BS_RESULT"] = result;
            using var process = Process.Start(psi)!;
            try
            {
                TabQuestion? question = null;
                if (!SpinWait.SpinUntil(() => (question = session.ReadChannel(track.Id).Open.FirstOrDefault()) is not null, 30000))
                {
                    // Which step the stand-in reached, and what its processes wait on, before they are stopped.
                    var ps = new ProcessStartInfo("ps", "-e -o pid,ppid,stat,wchan:20,etimes,args") { RedirectStandardOutput = true };
                    string tree;
                    using (var p = Process.Start(ps)!) { tree = p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
                    process.Kill(entireProcessTree: true);
                    var trace = result + ".trace";
                    Assert.Fail("no question: " + process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd() + "\nlog: "
                        + File.ReadAllText(Path.Combine(session.Directory, track.Id + ".log"))
                        + "\nstand-in: " + (File.Exists(trace) ? File.ReadAllText(trace) : "never started")
                        + "\nevents: " + (File.Exists(Path.Combine(session.Directory, TabChannel.EventsFile(track.Id))) ? File.ReadAllText(Path.Combine(session.Directory, TabChannel.EventsFile(track.Id))) : "none")
                        + "\nprocesses:\n" + string.Join('\n', tree.Split('\n').Where(l => l.Contains(root, StringComparison.Ordinal) || l.Contains("boosterai", StringComparison.Ordinal))));
                }
                Assert.Equal("Ship it?", question!.Text);
                Assert.True(question.Free);
                var status = session.ReadChannel(track.Id).Status!;
                Assert.Equal((AgentState.Done, "Finished the task"), (status.State, status.Text));
                Assert.Equal(AnswerResult.Answered, session.Answer(track.Id, question.Id, "Not yet, run the tests first"));
                Assert.True(SpinWait.SpinUntil(() => File.Exists(result), 30000), "the stand-in did not finish");
                // Typed only once the idle shell waits, so script(1) of the finished CLI does not take it.
                var log = Path.Combine(session.Directory, track.Id + ".log");
                Assert.True(SpinWait.SpinUntil(() => File.ReadAllText(log).Contains(" cli-exit rc=0"), 30000), "no cli-exit");
                // The first CLI of the tab: its events start at the file's beginning, whatever the wall clock stamped (#288).
                Assert.Equal(0, TabLog.LastCliStartEvents(File.ReadAllText(log)));
                Thread.Sleep(1000);
                process.StandardInput.WriteLine("exit 0");
                process.StandardInput.Flush();
                Assert.True(process.WaitForExit(30000));
            }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            var r = JsonDocument.Parse(File.ReadAllText(result)).RootElement;
            Assert.Equal("The user answered: Not yet, run the tests first", r.GetProperty("ask").GetString());
            Assert.Equal("boosterai", r.GetProperty("init").GetString());
            Assert.Equal(0, r.GetProperty("command").GetInt32());
            Assert.Equal(TabChannelAgent.CommandPath(track.Dir), r.GetProperty("which").GetString());
            Assert.Equal($"{track.Dir}/{track.Id}.events", r.GetProperty("env").GetProperty("BOOSTERAI_TAB_EVENTS").GetString());
            Assert.Equal("1", r.GetProperty("env").GetProperty("BOOSTERAI_TAB_PROTOCOL").GetString());
            var args = r.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToList();
            Assert.Equal(["--model", "default", "/orkester"], args.Take(3));
            Assert.Equal(TabChannelAgent.Instruction, args[args.IndexOf("--append-system-prompt") + 1]);
            Assert.Equal("mcp__boosterai", args[args.IndexOf("--allowedTools") + 1]);
            // The command and server report status, then the server asks and acknowledges the answer.
            var events = File.ReadLines(Path.Combine(session.Directory, TabChannel.EventsFile(track.Id)))
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            Assert.Equal(["status", "status", "question", "answer-read"], events.Select(e => e.GetProperty("kind").GetString()));
            Assert.All(events, e => Assert.Equal(1, e.GetProperty("v").GetInt32()));
            var channel = session.ReadChannel(track.Id);
            Assert.Empty(channel.Open);
            Assert.True(Assert.Single(channel.Answered).Read);
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, recursive: true); }
    }

    /// <summary>
    /// The real tracked tab script on a pseudo-terminal for AGY (#408): tab-lib.sh merges the user's own permissions and
    /// replacing statusLine from settings.json into tabN.agy.json, creates a private /var/tmp symlink for the --add-dir after the
    /// project folder's (#569), the stand-in agy loads .agents/mcp_config.json and AGENTS.md from it, reports status and asks
    /// through the real MCP server, and closing the tab removes the temporary symlink directory.
    /// </summary>
    [LinuxFact]
    public void AnAgyTabWithTheChannelOnMergesUserPermissionsAndReportsOnAPseudoTerminal()
    {
        if (!Available || !File.Exists("/usr/bin/script")) return;
        var root = Directory.CreateTempSubdirectory("bs-agent-agy").FullName;
        string? createdSymlinkParent = null;
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var bin = Directory.CreateDirectory(Path.Combine(root, "shell-bin")).FullName;
            var agyHome = Directory.CreateDirectory(Path.Combine(root, "agy-home")).FullName;
            File.WriteAllText(Path.Combine(agyHome, "settings.json"), """
                {
                  "statusLine": { "type": "command", "command": "echo user-status" },
                  "permissions": {
                    "allow": ["command(git status)"],
                    "ask": ["command(git push)"],
                    "deny": ["write_file(.env)"]
                  }
                }
                """);
            var session = TabSession.Open(Path.Combine(root, "session with space"));
            var track = session.NewTrack(statusChannel: true, logo: false)!;
            var result = Path.Combine(root, "result.json");
            File.WriteAllText(Path.Combine(bin, "agy"), """
#!/usr/bin/python3
import json, os, subprocess, sys
args = sys.argv[1:]
settings_path = args[args.index("--settings") + 1]
dirs = [args[i + 1] for i, a in enumerate(args) if a == "--add-dir"]
add_dir = dirs[-1]
settings = json.load(open(settings_path))
mcp = json.load(open(os.path.join(add_dir, ".agents", "mcp_config.json")))["mcpServers"]["boosterai"]
rules = open(os.path.join(add_dir, "AGENTS.md")).read()
server = subprocess.Popen([mcp["command"]] + mcp["args"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
def call(i, method, params):
    server.stdin.write(json.dumps({"jsonrpc": "2.0", "id": i, "method": method, "params": params}) + "\n")
    server.stdin.flush()
    return json.loads(server.stdout.readline())
init = call(1, "initialize", {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "agy-stub", "version": "1"}})
status_res = call(2, "tools/call", {"name": "boosterai_status", "arguments": {"state": "working", "text": "Running tests"}})["result"]["content"][0]["text"]
ask_res = call(3, "tools/call", {"name": "boosterai_ask", "arguments": {"question": "Proceed?", "options": ["Yes", "No"]}})["result"]["content"][0]["text"]
server.stdin.close()
server.wait()
json.dump({
    "args": args,
    "add_dir": add_dir,
    "dirs": dirs,
    "cwd": os.getcwd(),
    "settings": settings,
    "rules": rules,
    "init": init["result"]["serverInfo"]["name"],
    "status": status_res,
    "ask": ask_res,
}, open(os.environ["BS_RESULT"], "w"))
""");
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(Path.Combine(bin, "agy"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var tab = new TabConfig { Name = "Cirrus", Directory = project, Llm = "agy", Model = Catalog.StandardModel, Orkester = true };
            var script = Launcher.TabScript(tab, null, track);
            Assert.DoesNotContain(';', script);
            Assert.DoesNotContain('"', script);
            var psi = new ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-qefc");
            psi.ArgumentList.Add("bash --noprofile --norc -c " + Launcher.Quote(script));
            psi.ArgumentList.Add("/dev/null");
            TestShell.Configure(psi, root, bin, blockAgents: false);
            psi.Environment["BS_RESULT"] = result;
            psi.Environment["BOOSTERAI_AGY_HOME"] = agyHome;
            using var process = Process.Start(psi)!;
            try
            {
                TabQuestion? question = null;
                Assert.True(SpinWait.SpinUntil(() => (question = session.ReadChannel(track.Id).Open.FirstOrDefault()) is not null, 30000),
                    "no question from AGY stand-in");
                Assert.Equal("Proceed?", question!.Text);
                Assert.Equal((AgentState.Working, "Running tests"), (session.ReadChannel(track.Id).Status!.State, session.ReadChannel(track.Id).Status!.Text));
                Assert.Equal(AnswerResult.Answered, session.Answer(track.Id, question.Id, "Yes"));
                Assert.True(SpinWait.SpinUntil(() => File.Exists(result), 30000), "the AGY stand-in did not finish");
                var log = Path.Combine(session.Directory, track.Id + ".log");
                Assert.True(SpinWait.SpinUntil(() => File.ReadAllText(log).Contains(" cli-exit rc=0"), 30000), "no cli-exit");
                Thread.Sleep(500);
                process.StandardInput.WriteLine("exit 0");
                process.StandardInput.Flush();
                Assert.True(process.WaitForExit(30000));
            }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }

            var r = JsonDocument.Parse(File.ReadAllText(result)).RootElement;
            Assert.Equal("boosterai", r.GetProperty("init").GetString());
            Assert.Equal("The user answered: Yes", r.GetProperty("ask").GetString());
            Assert.Equal(TabChannelAgent.AgyRulesMarkdown, r.GetProperty("rules").GetString());
            var addDir = r.GetProperty("add_dir").GetString()!;
            createdSymlinkParent = Path.GetDirectoryName(addDir);
            Assert.DoesNotContain(' ', addDir);
            // The project folder comes first, the channel's symlink second: agy works in the first --add-dir (#569).
            Assert.Equal([project, addDir], r.GetProperty("dirs").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal(project, r.GetProperty("cwd").GetString());
            // The EXIT trap removed the temporary symlink directory.
            Assert.False(Directory.Exists(createdSymlinkParent));

            // User's own permissions (allow, ask, deny) and replacing statusLine choice were preserved alongside mcp(boosterai/*).
            var settings = r.GetProperty("settings");
            Assert.False(settings.GetProperty("statusLine").TryGetProperty("stack_with_default", out _));
            var perms = settings.GetProperty("permissions");
            Assert.Equal(["command(git status)", TabChannelAgent.AgyMcpAllowRule],
                perms.GetProperty("allow").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal(["command(git push)"], perms.GetProperty("ask").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal(["write_file(.env)"], perms.GetProperty("deny").EnumerateArray().Select(e => e.GetString()));
        }
        finally
        {
            if (createdSymlinkParent is not null && Directory.Exists(createdSymlinkParent))
                Directory.Delete(createdSymlinkParent, recursive: true);
            TestShell.StopLeftovers(root);
            Directory.Delete(root, recursive: true);
        }
    }

    [LinuxFact]
    public void AgySettingsMergeSkipsPermissionsWhenUserSettingsAreCorrupt()
    {
        if (!Available) return;
        var root = Directory.CreateTempSubdirectory("bs-agy-corrupt").FullName;
        try
        {
            var agyHome = Directory.CreateDirectory(Path.Combine(root, "agy-home")).FullName;
            File.WriteAllText(Path.Combine(agyHome, "settings.json"), "{ not valid json");
            var session = TabSession.Open(Path.Combine(root, "s"));
            var track = session.NewTrack(statusChannel: true)!;
            var psi = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($". {Launcher.Quote(track.Lib)} {Launcher.Quote(track.Dir)} {track.Id} Cirrus");
            TestShell.Configure(psi, root);
            psi.Environment["BOOSTERAI_AGY_HOME"] = agyHome;
            using var p = Process.Start(psi)!;
            try { Assert.True(p.WaitForExit(15000)); Assert.Equal(0, p.ExitCode); }
            finally { if (!p.HasExited) p.Kill(entireProcessTree: true); }
            var chosen = JsonDocument.Parse(File.ReadAllText(Path.Combine(session.Directory, track.Id + ".agy.json"))).RootElement;
            Assert.False(chosen.TryGetProperty("permissions", out _));
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, recursive: true); }
    }

    [LinuxFact]
    public void AgyInPlaceRestartTurningChannelOnMergesPermissionsIntoExistingAgySettings()
    {
        if (!Available) return;
        var root = Directory.CreateTempSubdirectory("bs-agy-toggle").FullName;
        string? createdSymlinkParent = null;
        try
        {
            var agyHome = Directory.CreateDirectory(Path.Combine(root, "agy-home")).FullName;
            File.WriteAllText(Path.Combine(agyHome, "settings.json"), """{"permissions":{"allow":["command(ls)"],"deny":["write_file(.env)"]}}""");
            var session = TabSession.Open(Path.Combine(root, "s"));
            // Started with statusChannel: false, so tabN.agy.json has no permissions key yet.
            var track = session.NewTrack(statusChannel: false)!;
            Assert.False(JsonDocument.Parse(File.ReadAllText(Path.Combine(session.Directory, track.Id + ".agy.json"))).RootElement.TryGetProperty("permissions", out _));
            var marker = Path.Combine(root, "channel.txt");
            var psi = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($". {Launcher.Quote(track.Lib)} {Launcher.Quote(track.Dir)} {track.Id} Cirrus && bs_agy_channel && printf '%s' \"$BS_AGY_CHANNEL\" > {Launcher.Quote(marker)}");
            TestShell.Configure(psi, root);
            psi.Environment["BOOSTERAI_AGY_HOME"] = agyHome;
            using var p = Process.Start(psi)!;
            try { Assert.True(p.WaitForExit(15000)); Assert.Equal(0, p.ExitCode); }
            finally { if (!p.HasExited) p.Kill(entireProcessTree: true); }

            var addDir = File.ReadAllText(marker);
            Assert.NotEmpty(addDir);
            createdSymlinkParent = Path.GetDirectoryName(addDir);
            Assert.False(Directory.Exists(createdSymlinkParent)); // EXIT trap cleaned it up
            var perms = JsonDocument.Parse(File.ReadAllText(Path.Combine(session.Directory, track.Id + ".agy.json"))).RootElement.GetProperty("permissions");
            Assert.Equal(["command(ls)", TabChannelAgent.AgyMcpAllowRule], perms.GetProperty("allow").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal(["write_file(.env)"], perms.GetProperty("deny").EnumerateArray().Select(e => e.GetString()));
        }
        finally
        {
            if (createdSymlinkParent is not null && Directory.Exists(createdSymlinkParent))
                Directory.Delete(createdSymlinkParent, recursive: true);
            TestShell.StopLeftovers(root);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TheReminderIsShortAndSafeInsideTheHookJson()
    {
        var r = TabChannelAgent.Reminder;
        Assert.InRange(r.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length, 10, 40);
        foreach (var c in new[] { ';', '"', '\'', '\\', '\n' }) Assert.DoesNotContain(c, r);
        Assert.Contains("boosterai_status", r);
        Assert.Contains("not from the user", r);
        Assert.DoesNotContain('\r', TabChannelAgent.ReminderScript);
        // One line of JSON: the hook output ends in the line break printf writes.
        Assert.Single(TabChannelAgent.ReminderScript.Split('\n'), l => l.StartsWith("printf '%s\\n' '{\"hookSpecificOutput\"", StringComparison.Ordinal) && l.EndsWith("}}'", StringComparison.Ordinal));
        Assert.Contains($"-mmin -{TabChannelAgent.StatusReminderMinutes} ", TabChannelAgent.ReminderScript);
    }

    [Fact]
    public void ClaudeGetsTheReminderHookOnlyWithTheChannelOn()
    {
        static JsonElement Hooks(string json) => JsonDocument.Parse(json).RootElement.GetProperty("hooks");
        // Without the channel PostToolUse only ends a permission prompt (#295): no reminder.
        static bool Reminds(JsonElement hooks) => hooks.GetProperty("PostToolUse").EnumerateArray()
            .SelectMany(g => g.GetProperty("hooks").EnumerateArray()).Any(h => h.GetProperty("command").GetString() == TabChannelAgent.ReminderHookCommand);
        Assert.False(Reminds(Hooks(TabSession.HooksJson("/s/tab1.log"))));
        var post = Hooks(TabSession.HooksJson("/s/tab1.log", "status-line", statusReminder: true)).GetProperty("PostToolUse");
        // No matcher: every tool call; the command is the script on the tab's PATH, silent and successful when it is missing.
        Assert.False(post[0].TryGetProperty("matcher", out _));
        Assert.Equal(TabChannelAgent.ReminderHookCommand, post[0].GetProperty("hooks")[0].GetProperty("command").GetString());
        Assert.Equal("boosterai-remind 2>/dev/null || exit 0", TabChannelAgent.ReminderHookCommand);

        var root = Directory.CreateTempSubdirectory("bs-remind-settings").FullName;
        try
        {
            var session = TabSession.Open(Path.Combine(root, "s"));
            var on = session.NewTrack(statusChannel: true)!;
            var off = session.NewTrack(statusChannel: false)!;
            foreach (var file in new[] { ".claude.json", ".claude-plain.json" })
            {
                Assert.True(Reminds(Hooks(File.ReadAllText(Path.Combine(session.Directory, on.Id + file)))));
                Assert.False(Reminds(Hooks(File.ReadAllText(Path.Combine(session.Directory, off.Id + file)))));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>
    /// Runs bin/boosterai-remind as Claude Code's hook does: sh -c with the hook command, the tab's PATH and variables, and the
    /// hook input on stdin. The input goes through a shell pipe, since the script does not read it and may exit first (EPIPE).
    /// </summary>
    private static string RunReminder(TabSession session, TabTrack? track, string root)
    {
        var psi = new ProcessStartInfo("sh") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root };
        TestShell.Configure(psi, root);
        psi.Environment["PATH"] = Path.Combine(session.Directory, TabChannelAgent.BinDirectory) + ":" + psi.Environment["PATH"];
        if (track is not null) foreach (var (k, v) in TabChannel.Environment(track)) psi.Environment[k] = v;
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("printf '%s' \"$1\" 2>/dev/null | sh -c \"$0\"");
        psi.ArgumentList.Add(TabChannelAgent.ReminderHookCommand);
        psi.ArgumentList.Add("{\"hook_event_name\":\"PostToolUse\",\"tool_name\":\"Bash\"}");
        using var p = Process.Start(psi)!;
        try
        {
            var error = p.StandardError.ReadToEndAsync();
            var output = p.StandardOutput.ReadToEnd();
            Assert.True(p.WaitForExit(10_000));
            Assert.Equal(0, p.ExitCode);
            Assert.Equal("", error.Result);
            return output;
        }
        finally { if (!p.HasExited) p.Kill(entireProcessTree: true); }
    }

    [LinuxFact]
    public void TheReminderHookRemindsOncePerThresholdAndOtherwiseStaysSilent()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("bs-remind").FullName;
        try
        {
            var session = TabSession.Open(Path.Combine(root, "s"));
            var track = session.NewTrack(statusChannel: true)!;
            var events = Path.Combine(session.Directory, TabChannel.EventsFile(track.Id));
            var marker = Path.Combine(session.Directory, track.Id + ".remind");
            var old = DateTime.UtcNow - TabChannelAgent.StatusReminderAfter - TimeSpan.FromSeconds(30);

            // Without the channel's variables (channel off) nothing happens.
            Assert.Equal("", RunReminder(session, null, root));
            Assert.False(File.Exists(marker));
            // The first tool call of a CLI that never reported starts the clock.
            Assert.Equal("", RunReminder(session, track, root));
            Assert.True(File.Exists(marker));
            Assert.Equal("", RunReminder(session, track, root));
            // Silent past the threshold: remind once, with the hook's JSON.
            File.SetLastWriteTimeUtc(marker, old);
            var output = RunReminder(session, track, root);
            using (var doc = JsonDocument.Parse(output))
            {
                var specific = doc.RootElement.GetProperty("hookSpecificOutput");
                Assert.Equal("PostToolUse", specific.GetProperty("hookEventName").GetString());
                Assert.Equal(TabChannelAgent.Reminder, specific.GetProperty("additionalContext").GetString());
            }
            Assert.True(File.GetLastWriteTimeUtc(marker) > old.AddMinutes(1));
            // At most once per threshold: the next calls are silent.
            Assert.Equal("", RunReminder(session, track, root));
            Assert.Equal("", RunReminder(session, track, root));

            // A fresh status keeps it silent even when the last reminder is old.
            File.WriteAllText(events, "{\"v\":1,\"at\":1,\"kind\":\"status\",\"state\":\"working\",\"text\":\"x\"}\n");
            File.SetLastWriteTimeUtc(marker, old);
            Assert.Equal("", RunReminder(session, track, root));
            // An old status and an old reminder remind again; a missing marker with an old status too.
            File.SetLastWriteTimeUtc(events, old);
            Assert.Contains("additionalContext", RunReminder(session, track, root));
            File.Delete(marker);
            Assert.Contains("additionalContext", RunReminder(session, track, root));
            Assert.Equal("", RunReminder(session, track, root));
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, recursive: true); }
    }
}
