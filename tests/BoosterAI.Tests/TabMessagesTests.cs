using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#791: the agents in a main tab and its subtabs write to each other through BoosterAI, and need explicit pairwise consent for other projects (#795).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TabMessagesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-tab-messages").FullName;
    private readonly TabSession _session;
    private readonly MainViewModel _vm;
    private int _id;

    public TabMessagesTests()
    {
        Loc.Use("en");
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        _session = TabSession.Open(Path.Combine(_root, "s"));
        _vm = new MainViewModel(new AppConfig
        {
            Tabs =
            [
                new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", SubTabs = [new TabConfig { Name = "Review", Llm = "codex" }, new TabConfig { Name = "Tests", Llm = "agy" }] },
                new TabConfig { Name = "Boreal", Directory = "/srv/boreal", Llm = "claude", SubTabs = [new TabConfig { Name = "Review", Llm = "claude" }] },
                new TabConfig { Name = "Alone", Directory = "/srv/alone", Llm = "claude" },
            ]
        });
        foreach (var tab in _vm.Tabs)
        {
            tab.Track = _session.NewTrack(statusChannel: true);
            tab.Session = _session;
            tab.SetState(TabState.Running, null, activity: Activity.Working);
        }
        _vm.UpdateTabPeers();
    }

    public void Dispose()
    {
        _vm.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private TabViewModel Tab(string project, string? sub = null) => _vm.Tabs.Single(t => sub is null ? t.IsProject && t.Name == project : t.Parent?.Name == project && t.Name == sub);
    private string File_(TabViewModel tab, string suffix) => Path.Combine(_session.Directory, tab.TrackId + suffix);
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Writes the event as the tab's script does, lets BoosterAI poll, and returns its answer.</summary>
    private string Send(TabViewModel from, string to, string text = "Hello", string? id = null, long? expires = null, string extra = "")
    {
        id ??= "m" + ++_id;
        var at = Now;
        File.AppendAllText(File_(from, ".events"), $$"""{"v":1,"at":{{at}},"kind":"message","id":"{{id}}","to":{{JsonSerializer.Serialize(to)}},"text":{{JsonSerializer.Serialize(text)}},"expires_at":{{expires ?? at + 15000}}{{extra}}}""" + "\n");
        Poll(from);
        return TabChannel.ReadAnswer(Path.Combine(File_(from, ".answers"), id)) is { } answer && answer.QuestionAt == at ? answer.Text : "";
    }

    private void Poll(TabViewModel tab) => _vm.UpdateChannel(tab, _session.ReadChannel(tab.TrackId!));
    private List<JsonElement> Inbox(TabViewModel tab) => !Directory.Exists(File_(tab, ".inbox")) ? []
        : Directory.GetFiles(File_(tab, ".inbox"), "*.json").Order(StringComparer.Ordinal).Select(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.Clone()).ToList();

    private string Bump(TabViewModel from, string to, out string answer)
    {
        var id = "b" + ++_id;
        var at = _vm.Clock().ToUnixTimeMilliseconds();
        answer = Path.Combine(File_(from, ".answers"), id);
        _vm.DeliverMessages(from, TabChannelState.Empty with { Messages = [new(id, to, "", at, at + 15000, Bump: true)] });
        return TabChannel.ReadAnswer(answer)?.Text ?? "";
    }

    [Fact]
    public void BumpRequiresAnUnreadDeliveryFromThisSenderAndConfirmsOnlyTheMatchingReceipt()
    {
        var (main, other, to) = (Tab("Atlas"), Tab("Atlas", "Tests"), Tab("Atlas", "Review"));
        var now = DateTimeOffset.UtcNow;
        _vm.Clock = () => now;
        var log = File_(to, ".log");
        File.WriteAllText(log, "1 cli-start\n2 mirror-ready protocol=1 notify=1\n");
        void Refresh() => to.RefreshInputState(_session.ReadLog(to.TrackId!), null);
        Refresh();
        var header = new MirrorHeader("abc", 0, 80, 24, false, null, 0);
        var screen = File_(to, ".screen");
        File.WriteAllText(screen, header.Format() + "\x1b[?2004h› ");
        var control = File_(to, ".term");
        to.SetState(TabState.Running, null, activity: Activity.Idle);
        var at = now.ToUnixTimeMilliseconds();
        var eventState = TabChannelState.Empty with { Messages = [new("same", "Review", "Private", at, at + 15000, ReplyTo: "prior")] };
        _vm.DeliverMessages(main, eventState);
        var firstFile = Assert.Single(Directory.GetFiles(File_(to, ".inbox")));
        _vm.DeliverMessages(other, eventState);
        Assert.Equal(2, Inbox(to).Count);
        File.Delete(firstFile);
        Assert.Contains("No unread", Bump(main, to.MessageAddress, out _));
        Assert.StartsWith("error:", Bump(Tab("Boreal"), to.MessageAddress, out _));
        Assert.StartsWith("error:", Bump(other, "all", out _));
        Assert.False(File.Exists(control));

        Assert.Empty(Bump(other, "Review", out var answer));
        Assert.Contains("pending", Bump(other, to.MessageAddress, out _));
        var packet = File.ReadAllText(control).Trim().Split(' ');
        var prompt = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(packet[^1]));
        Assert.Contains("boosterai-tab receive", prompt);
        Assert.Contains("Tests", prompt);
        Assert.DoesNotContain("Private", prompt);
        File.Delete(control);
        void Receipt(string token, string result)
        {
            File.AppendAllText(log, $"4 notify-result token={token} result={result}\n");
            Refresh();
            _vm.CheckContactNotices();
        }
        Receipt("stale", "submitted");
        Assert.False(File.Exists(answer));
        Receipt(packet[6], "unsafe");
        Assert.StartsWith("error:", TabChannel.ReadAnswer(answer)!.Text);
        Assert.Empty(Bump(other, "Review", out answer));
        var retry = File.ReadAllText(control).Trim().Split(' ');
        Assert.NotEqual(packet[6], retry[6]);
        File.Delete(control);
        Receipt(retry[6], "submitted");
        Assert.Contains("submitted", TabChannel.ReadAnswer(answer)!.Text);
        Assert.Contains("already submitted", Bump(other, "Review", out _));
        Assert.False(File.Exists(control));
        _vm.TabMessages = false;
        Assert.StartsWith("error:", Bump(other, "Review", out _));
    }

    [LinuxFact]
    public async Task InteractiveFollowUpCanBeBumpedAndAFirstContactReturnsAfterQuietTime()
    {
        if (!Available || !File.Exists("/usr/bin/script")) return;
        var (from, to) = (Tab("Atlas", "Review"), Tab("Atlas"));
        var dir = _session.Directory;
        var received = Path.Combine(dir, "received");
        File.WriteAllText(Path.Combine(dir, "agent.py"), """
import os, tty
tty.setraw(0)
os.write(1, "\x1b[?2004h❯ ".encode())
with open("received", "ab", buffering=0) as f:
    while data := os.read(0, 4096):
        f.write(data)
        if b"!" in data:
            break
""");
        var body = $"cd {Launcher.Quote(dir)} && stty rows 24 cols 80 && . ./tab-lib.sh {Launcher.Quote(dir)} {to.TrackId}\n"
            + "bs_ev cli-start\nbs_ev ready\nBS_REQUESTS=0 bs_pty python3 agent.py";
        var psi = new ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-qefc");
        psi.ArgumentList.Add("bash --noprofile --norc -c " + Launcher.Quote(body));
        psi.ArgumentList.Add("/dev/null");
        TestShell.Configure(psi, _root);
        using var process = Process.Start(psi)!;
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => File.Exists(received), 15000));
            await Task.Delay(1200);
            void Refresh()
            {
                to.RefreshInputState(_session.ReadLog(to.TrackId!), null);
                _vm.CheckContactNotices();
            }
            Refresh();
            to.SetState(TabState.Running, null, activity: Activity.Idle);
            Assert.Contains("Notification pending", Send(from, "main", "First"));
            Assert.Contains("First", (await Run(to, "receive")).Output);
            Refresh();
            Assert.Contains("No automatic", Send(from, to.MessageAddress, "Follow-up"));
            var run = Run(from, "bump", "--to", "main");
            while (!run.IsCompleted) { Poll(from); Refresh(); await Task.Delay(50); }
            Assert.Contains("submitted", (await run).Output);
            Assert.Contains("already submitted", Bump(from, to.MessageAddress, out _));
            Assert.Contains("Follow-up", (await Run(to, "receive")).Output);
            var now = DateTimeOffset.UtcNow.AddMinutes(10);
            _vm.Clock = () => now;
            Assert.Contains("Notification pending", Send(from, "main", "Third", expires: now.AddMinutes(1).ToUnixTimeMilliseconds()));
            now = now.AddSeconds(6);
            Refresh();
            Assert.True(SpinWait.SpinUntil(() => File.ReadAllText(received).Contains("wants to get in touch"), 5000));
            Refresh();
            Assert.Contains("already submitted", Bump(from, "main", out _));
            Assert.Contains("Third", (await Run(to, "receive")).Output);
            now = now.AddMinutes(11);
            Assert.Contains("Notification pending", Send(from, "main", "Fourth", expires: now.AddMinutes(1).ToUnixTimeMilliseconds()));
            Assert.Contains("Fourth", (await Run(to, "receive")).Output);
            now = now.AddSeconds(6);
            Refresh();
            Assert.False(File.Exists(File_(to, ".term")));
            var bytes = File.ReadAllText(received);
            Assert.Equal(2, bytes.Split("[BoosterAI notification").Length - 1);
            Assert.Contains("boosterai-tab receive", bytes);
            Assert.DoesNotContain("Follow-up", bytes);
            await process.StandardInput.WriteAsync("!");
            await process.StandardInput.FlushAsync();
            Assert.True(process.WaitForExit(5000));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit();
            TestShell.StopLeftovers(_root);
        }
    }

    [Theory]
    [InlineData("approved")]
    [InlineData("unread")]
    [InlineData("read")]
    [InlineData("off")]
    [InlineData("removed")]
    [InlineData("reply")]
    [InlineData("draft")]
    [InlineData("approval")]
    [InlineData("restarted")]
    [InlineData("busy")]
    public void OnlyAnUnreadFirstContactGetsOneDelayedNotice(string mode)
    {
        var (from, to) = (Tab(mode == "approved" ? "Boreal" : "Atlas"), Tab("Atlas", "Review"));
        var destination = "Review";
        if (mode == "approved")
        {
            destination = to.MessageAddress;
            Assert.StartsWith("error:", Send(from, destination));
            Assert.Empty(Inbox(to));
            _vm.ConfirmContact = (_, _) => Task.FromResult(true);
            Assert.StartsWith("ok:", Contact(from, to));
        }
        var now = DateTimeOffset.UtcNow;
        _vm.Clock = () => now;
        var log = "1 cli-start\n2 mirror-ready protocol=1 notify=1\n" + (mode == "approval" ? "3 approval\n" : "");
        File.WriteAllText(File_(to, ".log"), log);
        to.RefreshInputState(_session.ReadLog(to.TrackId!), null);
        var header = new MirrorHeader("abc", 0, 80, 24, false, null, 0);
        File.WriteAllText(File_(to, ".screen"), header.Format() + "\x1b[?2004h› " + (mode == "draft" ? "draft\r\x1b[2C" : ""));
        var control = File_(to, ".term");
        to.SetState(TabState.Running, null, activity: mode == "busy" ? Activity.Working : Activity.Idle);
        Assert.StartsWith("ok:", Send(from, destination, "Not in the prompt!", extra: mode == "reply" ? ",\"reply_to\":\"other\"" : ""));
        if (mode == "unread") Assert.StartsWith("ok:", Send(from, destination, "Again"));
        now = now.AddSeconds(4);
        _vm.CheckContactNotices();
        Assert.False(File.Exists(control));
        if (mode == "read") File.Delete(Directory.GetFiles(File_(to, ".inbox")).Single());
        if (mode == "off") _vm.TabMessages = false;
        if (mode == "removed") _vm.Tabs.Remove(from);
        if (mode == "restarted") to.RefreshInputState(TabLog.Parse("5 cli-start\n6 mirror-ready protocol=1\n"), null);
        now = now.AddSeconds(2);
        _vm.CheckContactNotices();
        if (mode is not ("unread" or "approved")) { Assert.False(File.Exists(control)); return; }
        var packet = File.ReadAllText(control).Trim().Split(' ');
        Assert.Equal("notify", packet[0]);
        Assert.Equal("abc", packet[1]);
        var prompt = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(packet[^1]));
        Assert.Contains("BoosterAI notification", prompt);
        Assert.Contains(from.Name, prompt);
        Assert.Contains("docs/DETAILS.md#tab-status-channel", prompt);
        Assert.DoesNotContain("Not in the prompt", prompt);
        File.Delete(control);
        Assert.StartsWith("ok:", Send(from, destination, "More"));
        now = now.AddMinutes(1);
        _vm.CheckContactNotices();
        Assert.False(File.Exists(control));
        Assert.DoesNotContain('\r', MainViewModel.ContactPrompt("x\r\n\x1b[200~"));
    }

    [Fact]
    public void EveryPairInAProjectReachesEachOtherAndNobodyElse()
    {
        Assert.StartsWith("ok: Delivered to Review", Send(Tab("Atlas"), "Review", "To sub"));
        Assert.StartsWith("ok: Delivered to Atlas", Send(Tab("Atlas", "Review"), "main", "To main"));
        Assert.StartsWith("ok: Delivered to Tests", Send(Tab("Atlas", "Review"), " tests ", "To sibling", extra: ",\"reply_to\":\"m1\""));
        Assert.StartsWith("ok: Delivered to Review, Tests", Send(Tab("Atlas"), "all", "To all"));
        Assert.Equal(["To sub", "To all"], Inbox(Tab("Atlas", "Review")).Select(m => m.GetProperty("text").GetString()));
        var sibling = Inbox(Tab("Atlas", "Tests"))[0];
        Assert.Equal(("Review", "m1", false), (sibling.GetProperty("from").GetString(), sibling.GetProperty("reply_to").GetString(), sibling.GetProperty("main").GetBoolean()));
        // The other project has a tab with the same name: it got nothing.
        foreach (var other in new[] { Tab("Boreal"), Tab("Boreal", "Review"), Tab("Alone") }) Assert.Empty(Inbox(other));

        var before = _vm.MessageLog.Count;
        foreach (var outside in new[] { "Boreal", "Alone", "../tab4", Tab("Boreal").TrackId!, "Boreal/Review", "*" })
            Assert.StartsWith("error: No tab with that name", Send(Tab("Atlas"), outside));
        // What the event claims about its sender does not count: the file it is in does.
        Assert.StartsWith("error:", Send(Tab("Alone"), "Review", extra: ",\"from\":\"Atlas\",\"project\":\"Atlas\""));
        foreach (var other in new[] { Tab("Boreal"), Tab("Boreal", "Review"), Tab("Alone") }) Assert.Empty(Inbox(other));
        Assert.Equal(2, Inbox(Tab("Atlas", "Review")).Count);
        Assert.All(_vm.MessageLog.Skip(before), m => Assert.True(m.Failed));
    }

    [Fact]
    public void TheGroupIsTheOneBoosterAiHasNow()
    {
        var review = Tab("Atlas", "Review");
        var peers = JsonDocument.Parse(File.ReadAllText(File_(Tab("Atlas"), ".peers"))).RootElement;
        Assert.Equal(["Review", "Tests"], peers.GetProperty("tabs").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        Assert.DoesNotContain("/srv/", peers.GetRawText());
        Assert.Equal(["Boreal", "Boreal / Review", "Alone"], peers.GetProperty("outside").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        Assert.True(File.Exists(File_(Tab("Alone"), ".peers")));
        // Removed from the project: neither listed nor reached, and it reaches nobody.
        _vm.Tabs.Remove(review);
        _vm.UpdateTabPeers();
        Assert.False(File.Exists(File_(review, ".peers")));
        Assert.DoesNotContain(review.MessageAddress, File.ReadAllText(File_(Tab("Atlas"), ".peers")));
        Assert.StartsWith("error: No tab", Send(Tab("Atlas"), "Review"));
        // Turned off: the tool goes away and a late message is refused.
        _vm.TabMessages = false;
        Assert.False(File.Exists(File_(Tab("Atlas"), ".peers")));
        Assert.StartsWith("error: The user has turned off", Send(Tab("Atlas"), "Tests"));
        Assert.Empty(Inbox(Tab("Atlas", "Tests")));
    }

    [Fact]
    public void TheSenderLearnsWhatHappenedAndTheAmountIsLimited()
    {
        var (main, review, tests) = (Tab("Atlas"), Tab("Atlas", "Review"), Tab("Atlas", "Tests"));
        tests.SetState(TabState.Closed, null);
        review.SetState(TabState.Running, null, activity: Activity.Idle);
        Assert.Contains("Inbox only. No reminder available", Send(main, "Review"));
        Assert.StartsWith("error: Not delivered, not running: Tests", Send(main, "Tests"));
        Assert.Contains("not running: Tests", Send(main, "all"));
        // The sender gave up before BoosterAI saw it: not delivered later.
        var inbox = Inbox(review).Count;
        var at = Now - 20000;
        File.AppendAllText(File_(main, ".events"), $$"""{"v":1,"at":{{at}},"kind":"message","id":"late","to":"Review","text":"x","expires_at":{{at + 15000}}}""" + "\n");
        Poll(main);
        Assert.Equal(inbox, Inbox(review).Count);
        var waiting = Inbox(review).Count;
        for (var i = waiting; i < TabMailbox.MaxWaiting; i++) TabMailbox.Write(Path.Combine(File_(review, ".inbox"), $"9-{i}.json"), "{}");
        Assert.Contains("too many unread", Send(main, "Review"));
        Directory.Delete(File_(review, ".inbox"), true);
        string answer;
        var sent = 0;
        while ((answer = Send(main, "Review")).StartsWith("ok:")) { sent++; Directory.Delete(File_(review, ".inbox"), true); Assert.InRange(sent, 0, TabMailbox.MaxSent); }
        Assert.Contains("at most 20 messages", answer);
        // The other tabs have their own allowance.
        Assert.StartsWith("ok:", Send(review, "main"));
    }

    [Fact]
    public void AMessageIsDeliveredOnceAlsoAfterBoosterAiRestarts()
    {
        var (main, review) = (Tab("Atlas"), Tab("Atlas", "Review"));
        Send(main, "Review");
        Poll(main); Poll(main);
        Assert.Single(Inbox(review));
        using var restarted = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Llm = "claude", SubTabs = [new TabConfig { Name = "Review", Llm = "codex" }] }] });
        foreach (var (row, old) in restarted.Tabs.Zip([main, review]))
        {
            (row.Track, row.Session) = (old.Track, _session);
            row.SetState(TabState.Running, null, activity: Activity.Working);
        }
        restarted.UpdateChannel(restarted.Tabs[0], _session.ReadChannel(main.TrackId!));
        Assert.Single(Inbox(review));
        // Expired while BoosterAI was away.
        var at = Now - 60000;
        File.AppendAllText(File_(main, ".events"), $$"""{"v":1,"at":{{at}},"kind":"message","id":"old","to":"Review","text":"x","expires_at":{{at + 15000}}}""" + "\n");
        restarted.UpdateChannel(restarted.Tabs[0], _session.ReadChannel(main.TrackId!));
        Assert.Single(Inbox(review));
    }

    private string Contact(TabViewModel from, TabViewModel to)
    {
        var id = "c" + ++_id;
        File.AppendAllText(File_(from, ".events"), $$"""{"v":1,"at":{{Now}},"kind":"contact","id":"{{id}}","to":"{{to.MessageAddress}}","approved":true,"expires_at":{{Now + 15000}}}""" + "\n");
        Poll(from);
        return TabChannel.ReadAnswer(Path.Combine(File_(from, ".answers"), id))?.Text ?? "";
    }

    [Fact]
    public void OnlyTheApprovedPairCanExchangeMessages()
    {
        var (a, b) = (Tab("Atlas", "Review"), Tab("Boreal", "Review"));
        Assert.NotEqual(a.MessageAddress, b.MessageAddress);
        Assert.StartsWith("error:", Send(a, b.MessageAddress, extra: ",\"approved\":true"));
        Assert.Empty(Inbox(b));
        var questions = 0;
        _vm.ConfirmContact = (q, _) =>
        {
            questions++;
            Assert.Contains("Atlas / Review", q.Heading);
            Assert.Contains("Boreal / Review", q.Heading);
            Assert.True(q.CancelIsDefault);
            return Task.FromResult(questions == 2);
        };
        Assert.StartsWith("error: Contact denied", Contact(a, b));
        Assert.StartsWith("error:", Send(a, b.MessageAddress));
        Assert.StartsWith("ok:", Contact(a, b));
        Assert.Empty(Inbox(b));
        Assert.StartsWith("ok:", Contact(b, a));
        Assert.Equal(2, questions);
        Assert.StartsWith("ok:", Send(a, b.MessageAddress));
        Assert.Equal(a.MessageAddress, Assert.Single(Inbox(b)).GetProperty("from_address").GetString());
        Assert.StartsWith("ok:", Send(b, a.MessageAddress));
        Assert.StartsWith("error:", Send(Tab("Atlas"), b.MessageAddress));
        Assert.StartsWith("error:", Send(a, Tab("Boreal").MessageAddress));
        Assert.StartsWith("ok:", Send(a, "all"));
        Assert.Single(Inbox(b));
        _vm.TabMessages = false;
        Assert.False(_vm.CanExchangeMessages(a, b));
        Assert.StartsWith("error:", Send(b, a.MessageAddress));
        _vm.TabMessages = true;
        var replacement = new TabViewModel(new TabConfig { Name = b.Name, Llm = b.Llm }, _vm, 0)
            { Parent = b.Parent, Track = b.Track, Session = _session };
        replacement.SetState(TabState.Running, null);
        _vm.Tabs.Remove(b);
        _vm.Tabs.Add(replacement);
        Assert.False(_vm.CanExchangeMessages(a, replacement));
        Assert.StartsWith("error:", Send(a, replacement.MessageAddress));
        Assert.StartsWith("error:", Send(a, b.MessageAddress));
    }

    [Theory]
    [InlineData(true)] // App restart with the same live terminal tracks.
    [InlineData(false)] // Machine restart with restored tabs and new terminal tracks.
    public void RestartRequiresFreshConsent(bool reuseTracks)
    {
        var (a, b) = (Tab("Atlas"), Tab("Boreal"));
        _vm.ConfirmContact = (_, _) => Task.FromResult(true);
        Assert.StartsWith("ok:", Contact(a, b));
        Assert.True(_vm.CanExchangeMessages(a, b));
        using var restarted = new MainViewModel(new AppConfig { Tabs = [a.ToConfig(false), b.ToConfig(false)] });
        var session = reuseTracks ? _session : TabSession.Open(Path.Combine(_root, "boot"));
        var (from, to) = (restarted.Projects.First(), restarted.Projects.Last());
        foreach (var (row, old) in new[] { (from, a), (to, b) })
        {
            row.Session = session;
            row.Track = reuseTracks ? old.Track : session.NewTrack(statusChannel: true);
            row.SetState(TabState.Running, null);
            Assert.NotEqual(old.MessageAddress, row.MessageAddress);
        }
        restarted.UpdateTabPeers();
        Assert.False(restarted.CanExchangeMessages(from, to));
        var at = Now;
        var request = new TabMessage("fresh", to.MessageAddress, "", at, at + 15000, Contact: true);
        var asked = false;
        restarted.ConfirmContact = (_, _) => Task.FromResult(asked = true);
        restarted.DeliverMessages(from, TabChannelState.Empty with { Messages = [request] });
        Assert.True(asked);
        Assert.True(restarted.CanExchangeMessages(to, from));
    }

    [Fact]
    public void ClosingTheContactDialogLeavesThePairBlocked() => UiSession.Run(() =>
    {
        var window = new MainWindow(_vm);
        window.Show();
        try
        {
            var (a, b) = (Tab("Atlas"), Tab("Boreal"));
            Assert.Empty(Contact(a, b));
            Assert.StartsWith("error:", Send(a, b.MessageAddress));
            Assert.Empty(Inbox(b));
            var dialog = Assert.Single(window.OwnedWindows.OfType<ConfirmChoiceWindow>());
            dialog.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(_vm.CanExchangeMessages(a, b));
            Assert.StartsWith("error:", Send(a, b.MessageAddress));
        }
        finally { window.Close(); }
    });

    [LinuxFact]
    public async Task TheRealCommandAsksForContactAndPrintsTheReturnAddress()
    {
        if (!Available) return;
        var (a, b) = (Tab("Alone"), Tab("Atlas", "Review"));
        _vm.ConfirmContact = (_, _) => Task.FromResult(true);
        Assert.Contains(b.MessageAddress, (await Run(a, "tabs")).Output);
        Assert.Contains("Contact allowed", (await Polled(Run(a, "contact", "--to", b.MessageAddress))).Output);
        Assert.Equal(0, (await Polled(Run(a, "send", "--to", b.MessageAddress, "Ready"))).Code);
        Assert.Contains(a.MessageAddress, (await Run(b, "receive")).Output);
    }

    private static bool Available => OperatingSystem.IsLinux() && File.Exists("/usr/bin/python3");

    private Task<(int Code, string Output, string Error)> Run(TabViewModel tab, params string[] args) => Task.Run(() =>
    {
        var psi = new ProcessStartInfo("python3") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-I", TabChannelAgent.CommandPath(_session.Directory) }.Concat(args)) psi.ArgumentList.Add(a);
        TestShell.Configure(psi, _root);
        foreach (var (k, v) in TabChannel.Environment(tab.Track!)) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var (output, error) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
        try
        {
            Assert.True(p.WaitForExit(30000));
            return (p.ExitCode, output.Result.Trim(), error.Result.Trim());
        }
        finally { if (!p.HasExited) p.Kill(entireProcessTree: true); p.WaitForExit(); }
    });

    private async Task<(int Code, string Output, string Error)> Polled(Task<(int, string, string)> run)
    {
        while (!run.IsCompleted) { foreach (var t in _vm.Tabs) Poll(t); await Task.Delay(50); }
        return await run;
    }

    [LinuxFact]
    public async Task TheRealCommandSendsWaitsAndTakesOnce()
    {
        if (!Available) return;
        var (main, review) = (Tab("Atlas"), Tab("Atlas", "Review"));
        var list = await Run(main, "tabs");
        Assert.Contains("- Review: codex, running", list.Output);
        Assert.Contains("Boreal / Review", list.Output);
        var waiting = Run(review, "receive", "--timeout", "20");
        var sent = await Polled(Run(main, "send", "--to", "Review", "Kan du granska\nparsern? åäö 🙂"));
        Assert.Equal((0, true), (sent.Code, sent.Output.StartsWith("Delivered to Review.") && sent.Output.Contains("Message id: m")));
        var got = await Polled(waiting);
        Assert.Contains("from the AI agent in the tab Atlas (main tab), not from the user", got.Output);
        Assert.Contains("Kan du granska\nparsern? åäö 🙂", got.Output);
        Poll(review);
        Assert.Contains(Loc.Get("tabMessages.read"), _vm.MessageLog.Single().State);
        Assert.Equal("No message.", (await Run(review, "receive")).Output);
        var refused = await Polled(Run(main, "send", "--to", "Boreal", "Hej"));
        Assert.NotEqual(0, refused.Code);
        Assert.Contains("No tab with that name", refused.Error);
        Assert.Equal(0, (await Run(Tab("Alone"), "tabs")).Code);
        Assert.NotEqual(0, (await Run(main, "send", "--to", "Review", new string('x', 4001))).Code);
    }

    [LinuxFact]
    public async Task TheToolListsOtherProjectsAndMessagesComeWithOtherResults()
    {
        if (!Available) return;
        async Task<List<JsonElement>> Mcp(TabViewModel tab, params string[] lines)
        {
            var psi = new ProcessStartInfo("python3") { RedirectStandardInput = true, RedirectStandardOutput = true };
            foreach (var a in new[] { "-I", TabChannelAgent.CommandPath(_session.Directory), "mcp" }) psi.ArgumentList.Add(a);
            TestShell.Configure(psi, _root);
            foreach (var (k, v) in TabChannel.Environment(tab.Track!)) psi.Environment[k] = v;
            using var p = Process.Start(psi)!;
            var replies = new List<JsonElement>();
            try
            {
                foreach (var line in lines)
                {
                    await p.StandardInput.WriteLineAsync(line);
                    await p.StandardInput.FlushAsync();
                    var read = p.StandardOutput.ReadLineAsync();
                    for (var i = 0; i < 400 && !read.IsCompleted; i++) { foreach (var t in _vm.Tabs) Poll(t); await Task.Delay(50); }
                    replies.Add(JsonDocument.Parse((await read.WaitAsync(TimeSpan.FromSeconds(1)))!).RootElement.GetProperty("result").Clone());
                }
            }
            finally { p.StandardInput.Close(); if (!p.WaitForExit(5000)) p.Kill(true); p.WaitForExit(); }
            return replies;
        }
        const string list = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";
        static string Call(string name, string args) => $$$"""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"{{{name}}}","arguments":{{{args}}}}}""";
        static string Text(JsonElement r) => r.GetProperty("content")[0].GetProperty("text").GetString()!;
        var others = _vm.Tabs.Where(t => t != Tab("Alone")).ToArray();
        foreach (var t in others) t.SetState(TabState.Closed, null);
        _vm.UpdateTabPeers();
        Assert.Equal(2, (await Mcp(Tab("Alone"), list))[0].GetProperty("tools").GetArrayLength());
        foreach (var t in others) t.SetState(TabState.Running, null, activity: Activity.Working);
        _vm.UpdateTabPeers();
        var alone = await Mcp(Tab("Alone"), list, Call("boosterai_tabs", """{"action":"list"}"""),
            Call("boosterai_tabs", $$"""{"action":"contact","to":"{{Tab("Atlas").MessageAddress}}"}"""));
        Assert.Equal(3, alone[0].GetProperty("tools").GetArrayLength());
        Assert.Contains(Tab("Atlas").MessageAddress, Text(alone[1]));
        Assert.True(alone[2].GetProperty("isError").GetBoolean());
        var main = await Mcp(Tab("Atlas"), list, Call("boosterai_tabs", """{"action":"send","to":"Tests","text":"Klart"}"""), Call("boosterai_tabs", """{"action":"send","to":"Boreal","text":"Hej"}"""));
        Assert.Equal("boosterai_tabs", main[0].GetProperty("tools")[2].GetProperty("name").GetString());
        Assert.StartsWith("Delivered to Tests.", Text(main[1]));
        Assert.True(main[2].GetProperty("isError").GetBoolean());
        var bumps = await Mcp(Tab("Atlas"), Call("boosterai_tabs", """{"action":"bump","to":"Tests"}"""),
            Call("boosterai_tabs", """{"action":"bump","to":"Tests","text":"unsafe"}"""));
        Assert.Contains("Restart", Text(bumps[0]));
        Assert.True(bumps[1].GetProperty("isError").GetBoolean());
        var tests = await Mcp(Tab("Atlas", "Tests"), Call("boosterai_status", """{"state":"working","text":"Step"}"""), Call("boosterai_status", """{"state":"working","text":"Next"}"""));
        Assert.Contains("Klart", Text(tests[0]));
        Assert.DoesNotContain("Klart", Text(tests[1]));
    }

    [Fact]
    public void TheUserSeesTheMessagesUnderTheMainTab() => UiSession.Run(() =>
    {
        var window = new MainWindow(_vm) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            Send(Tab("Atlas"), "Review", "Please look at **this**");
            Dispatcher.UIThread.RunJobs();
            var shown = window.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "TabMessagesButton" && b.IsEffectivelyVisible).ToList();
            Assert.Equal(Tab("Atlas"), Assert.Single(shown).DataContext);
            shown[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var list = Assert.Single(window.OwnedWindows.OfType<TabMessagesWindow>());
            Assert.Contains(list.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == "Please look at **this**");
            Send(Tab("Atlas", "Review"), "main", "Looked");
            Send(Tab("Boreal"), "Review", "Other project");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["Looked", "Please look at **this**"], ((TabMessagesViewModel)list.DataContext!).Entries.Select(e => e.Text));
            list.Close();
        }
        finally { window.Close(); }
    });
}
