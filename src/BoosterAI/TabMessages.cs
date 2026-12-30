using System.Collections.ObjectModel;
using System.Text.Json.Nodes;

namespace BoosterAI;

/// <summary>A "message" event (#791): what a tab's agent wants delivered to another tab, or to all of its group.</summary>
public sealed record TabMessage(string Id, string To, string Text, long At, long ExpiresAt, string? ReplyTo = null, bool Contact = false, bool Bump = false);

/// <summary>A message as the user sees it: who wrote to whom, whether it was delivered and whether the agent has taken it.</summary>
public sealed class TabMessageEntry(TabViewModel project, string from, string to, TabMessage message, string? problem) : Observable
{
    internal TabViewModel Project { get; } = project;
    internal string Id => message.Id;
    public string From { get; } = from;
    public string To { get; } = to;
    public string Text => message.Text;
    public DateTimeOffset At { get; } = DateTimeOffset.FromUnixTimeMilliseconds(message.At);
    public string Heading => Loc.Format("tabMessages.heading", From, To);
    public bool Failed => problem is not null;
    /// <summary>How many of the receivers have taken it.</summary>
    internal int Receivers { get; init; } = 1;
    private int _read;
    internal void MarkRead() { if (_read < Receivers) { _read++; Raise(nameof(State)); } }
    public string State => At.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " · "
        + (problem ?? Loc.Get(_read >= Receivers ? "tabMessages.read" : "tabMessages.waiting"));
}

/// <summary>
/// The files of messages between tabs (#791), beside the status channel's: tabN.peers lists peers for its agent, and
/// tabN.inbox/ holds one file per message that waits for it. The agent's side takes a message by renaming it away, so once.
/// </summary>
internal static class TabMailbox
{
    public const int MaxText = 4000, MaxWaiting = 20, MaxSent = 20;
    /// <summary>One agent may send <see cref="MaxSent"/> messages in this time, so two agents cannot keep each other going without end.</summary>
    public static readonly TimeSpan SentWindow = TimeSpan.FromMinutes(10);
    public const string MainName = "main", Everyone = "all";

    public static string PeersFile(string id) => id + ".peers";
    public static string InboxDirectory(string id) => id + ".inbox";

    public static string PeersJson(string self, bool main, IEnumerable<(string Name, bool Main, string Agent, bool Running, string Address)> tabs,
        IEnumerable<(string Name, string Address, bool Available, bool Allowed)> outside) => new JsonObject
    {
        ["v"] = TabChannel.Version, ["name"] = self, ["main"] = main,
        ["tabs"] = new JsonArray([.. tabs.Select(t => (JsonNode)new JsonObject { ["name"] = t.Name, ["address"] = t.Address, ["main"] = t.Main, ["agent"] = t.Agent, ["running"] = t.Running })]),
        ["outside"] = new JsonArray([.. outside.Select(t => (JsonNode)new JsonObject
        {
            ["name"] = t.Name, ["address"] = t.Address, ["available"] = t.Available, ["allowed"] = t.Allowed,
        })]),
    }.ToJsonString();

    public static string MessageJson(TabMessage message, string from, bool main, string? address = null)
    {
        var json = new JsonObject { ["v"] = TabChannel.Version, ["id"] = message.Id, ["from"] = from, ["main"] = main, ["text"] = message.Text, ["at"] = message.At };
        if (address != null) json["from_address"] = address;
        if (message.ReplyTo is { } reply) json["reply_to"] = reply;
        return json.ToJsonString();
    }

    /// <summary>Written beside and renamed, so a reader never sees half a file.</summary>
    public static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, text + "\n");
            File.Move(temporary, path, overwrite: true);
        }
        finally { try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    public static int Waiting(string inbox) => Directory.Exists(inbox) ? Directory.EnumerateFiles(inbox, "*.json").Count() : 0;
}

public sealed partial class MainViewModel
{
    /// <summary>Settings: enable messaging and discovery (#791, #795). Needs the status channel.</summary>
    public bool TabMessages
    {
        get => _cfg.TabMessages;
        set { if (_cfg.TabMessages == value) return; _cfg.TabMessages = value; if (!value) CheckContactNotices(); Raise(); UpdateTabPeers(); }
    }

    internal const int MaxMessageLog = 200;
    /// <summary>What was sent since BoosterAI started, oldest first; kept in memory only.</summary>
    public ObservableCollection<TabMessageEntry> MessageLog { get; } = [];

    private readonly HashSet<string> _messagesSeen = [];
    private readonly Dictionary<TabViewModel, List<DateTimeOffset>> _messagesSent = [];
    private readonly Dictionary<string, string> _peersWritten = [];

    /// <summary>The project's main tab and its subtabs, as BoosterAI's own list has them now.</summary>
    private IEnumerable<TabViewModel> MessageGroup(TabViewModel row) => Tabs.Where(t => (t.Parent ?? t) == (row.Parent ?? row));

    private static bool CanReceive(TabViewModel row) =>
        row is { CurrentState: TabState.Running, Session: not null, Track.StatusChannel: true } && TabChannelAgent.Registers(row.LaunchedAs?.Llm ?? row.Llm);

    /// <summary>Publish the group and a minimal directory of other running tabs. Never use these files for authorization.</summary>
    internal void UpdateTabPeers()
    {
        var current = new HashSet<string>();
        if (_cfg is { TabStatusChannel: true, TabMessages: true })
            foreach (var row in Tabs)
            {
                if (row is not { Session: { } session, TrackId: { } id }) continue;
                var others = MessageGroup(row).Where(t => t != row && (t.Enabled || t.IsAlive)).ToList();
                var outside = Tabs.Where(t => t.IsRunning && (t.Parent ?? t) != (row.Parent ?? row)).ToList();
                if (others.Count == 0 && outside.Count == 0) continue;
                var path = Path.Combine(session.Directory, TabMailbox.PeersFile(id));
                current.Add(path);
                var json = TabMailbox.PeersJson(row.Name.Trim(), row.IsProject,
                    others.Select(t => (t.Name.Trim(), t.IsProject, t.Llm, CanReceive(t), t.MessageAddress)),
                    outside.Select(t => (t.ContactName, t.MessageAddress, CanReceive(t), HasConsent(row, t))));
                if (_peersWritten.GetValueOrDefault(path) == json) continue;
                try { TabMailbox.Write(path, json); _peersWritten[path] = json; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the next poll tries again */ }
            }
        foreach (var path in _peersWritten.Keys.Where(p => !current.Contains(p)).ToList())
        {
            try { File.Delete(path); _peersWritten.Remove(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Delivers what <paramref name="row"/>'s agent sent. The sender is the tab whose file the event is in, and the receiver is looked up
    /// in BoosterAI's live list. Only an explicit user decision can allow a pair outside its group.
    /// </summary>
    internal void DeliverMessages(TabViewModel row, TabChannelState state)
    {
        if (row is not { Session: { } session, TrackId: { } id }) return;
        foreach (var read in state.MessagesRead)
            if (_messagesSeen.Add($"{session.Directory}/{id}/read/{read}")) MessageLog.LastOrDefault(m => m.Id == read)?.MarkRead();
        foreach (var message in state.Messages)
        {
            if (!_messagesSeen.Add($"{session.Directory}/{id}/{message.Id}/{message.At}")) continue;
            var answer = Path.Combine(session.Directory, TabChannel.AnswersDirectory(id), message.Id);
            // Handled before BoosterAI restarted, or the sender no longer waits and was told so.
            if (TabChannel.ReadAnswer(answer) is { } old && old.QuestionAt == message.At) continue;
            if (Clock().ToUnixTimeMilliseconds() >= message.ExpiresAt) continue;
            if (message.Bump)
            {
                RequestBump(row, message, answer);
                continue;
            }
            if (message.Contact)
            {
                _ = RequestContact(row, message, answer);
                continue;
            }
            var (text, log) = Deliver(row, message);
            WriteMessageAnswer(message, answer, text);
            MessageLog.Add(log);
            if (MessageLog.Count > MaxMessageLog) MessageLog.RemoveAt(0);
            (row.Parent ?? row).RaiseMessages();
        }
    }

    private void WriteMessageAnswer(TabMessage message, string answer, string text)
    {
        try { TabMailbox.Write(answer, TabChannel.AnswerJson(new(message.Id, message.At, text, Clock().ToUnixTimeMilliseconds())).Trim()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the sender times out */ }
    }

    /// <summary>Screenshots: invented messages in the first project; nothing is delivered.</summary>
    internal void ShowSampleTabMessages()
    {
        var (project, sv, at) = (Projects.First(), Loc.Language == "sv", Clock());
        void Add(int minutes, string from, string to, string text, string? problem = null, bool read = true)
        {
            var sent = at.AddMinutes(-minutes).ToUnixTimeMilliseconds();
            var entry = new TabMessageEntry(project, from, to, new("m" + minutes, to, text, sent, sent + 15000), problem);
            if (read) entry.MarkRead();
            MessageLog.Add(entry);
        }
        var (main, review) = (project.Name.Trim(), sv ? "Granskning" : "Review");
        Add(12, main, review, sv ? "Datumtolkningen är klar i src/DateParser.cs. Kan du granska ändringen och leta efter fel kring skottår?" : "The date parsing is done in src/DateParser.cs. Can you review the change and look for faults around leap years?");
        Add(7, review, main, sv ? "Granskat. Den 29 februari tolkas fel när året saknas. Ett test som visar det ligger i tests/DateParserTests.cs." : "Reviewed. 29 February is read wrong when the year is missing. A test that shows it is in tests/DateParserTests.cs.");
        Add(2, main, sv ? "Tester" : "Tests", sv ? "Kör hela sviten när du kan." : "Run the whole suite when you can.", Loc.Get("tabMessages.problem.stopped"));
        project.RaiseMessages();
    }

    private List<TabViewModel> MessageTargets(TabViewModel row, string to)
    {
        if (Tabs.FirstOrDefault(t => t.MessageAddress == to) is { } addressed) return [addressed];
        var others = MessageGroup(row).Where(t => t != row).ToList();
        var named = others.Where(t => t.Name.Trim().Equals(to, StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count != 0) return named;
        if (to.Equals(TabMailbox.MainName, StringComparison.OrdinalIgnoreCase)) return others.Where(t => t.IsProject).ToList();
        return to.Equals(TabMailbox.Everyone, StringComparison.OrdinalIgnoreCase) ? others : [];
    }

    // The answers are for the agent, so in English as the tools are.
    private (string Answer, TabMessageEntry Log) Deliver(TabViewModel row, TabMessage message)
    {
        var project = row.Parent ?? row;
        (string, TabMessageEntry) Refuse(string answer, string key) =>
            ("error: " + answer, new(project, row.Name.Trim(), message.To, message, Loc.Get(key)));
        if (!_cfg.TabMessages || !_cfg.TabStatusChannel) return Refuse("The user has turned off messages between tabs.", "tabMessages.problem.off");
        var targets = MessageTargets(row, message.To);
        if (targets.Count == 0) return Refuse("No tab with that name in this group. Use action list for the names.", "tabMessages.problem.unknown");
        if (targets.Count > 1 && targets.Any(t => t.Name.Trim().Equals(message.To, StringComparison.OrdinalIgnoreCase)))
            return Refuse("Several tabs in this group have that name. Use an @address from list.", "tabMessages.problem.unknown");
        if (targets is [var addressed] && addressed.MessageAddress == message.To && !CanExchangeMessages(row, addressed))
            return Refuse("Contact not allowed. Use list and request contact before sending.", "tabMessages.problem.denied");
        var now = Clock();
        if (!_messagesSent.TryGetValue(row, out var sent)) _messagesSent[row] = sent = [];
        sent.RemoveAll(t => now - t >= TabMailbox.SentWindow);
        if (sent.Count >= TabMailbox.MaxSent)
            return Refuse($"Not sent: at most {TabMailbox.MaxSent} messages in {TabMailbox.SentWindow.TotalMinutes:0} minutes. Go on with your own work.", "tabMessages.problem.limit");

        var (delivered, notices, stopped, full) = (new List<string>(), new List<string>(), new List<string>(), new List<string>());
        foreach (var target in targets)
        {
            var outside = (target.Parent ?? target) != project;
            var name = outside ? target.ContactName : target.Name.Trim();
            if (!CanReceive(target)) { stopped.Add(name); continue; }
            var inbox = Path.Combine(target.Session!.Directory, TabMailbox.InboxDirectory(target.TrackId!));
            try
            {
                if (TabMailbox.Waiting(inbox) >= TabMailbox.MaxWaiting) { full.Add(name); continue; }
                var path = Path.Combine(inbox, message.At.ToString("D14", System.Globalization.CultureInfo.InvariantCulture) + "-" + message.Id + "-" + Guid.NewGuid().ToString("N") + ".json");
                TabMailbox.Write(path, TabMailbox.MessageJson(message, row.Name.Trim(), row.IsProject, outside ? row.MessageAddress : null));
                delivered.Add(name);
                notices.Add(name + ": " + TrackContact(row, target, message, path, now));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { stopped.Add(name); }
        }
        var parts = new List<string>();
        if (delivered.Count > 0) parts.Add("Delivered to " + string.Join(", ", delivered) + ".");
        parts.AddRange(notices);
        if (stopped.Count > 0) parts.Add("Not delivered, not running: " + string.Join(", ", stopped) + ".");
        if (full.Count > 0) parts.Add("Not delivered, has too many unread messages: " + string.Join(", ", full) + ".");
        if (delivered.Count > 0) sent.Add(now);
        var answer = string.Join(' ', parts);
        return delivered.Count == 0
            ? Refuse(answer, stopped.Count > 0 ? "tabMessages.problem.stopped" : "tabMessages.problem.full")
            : ("ok: " + answer, new(project, row.Name.Trim(), string.Join(", ", delivered), message, null) { Receivers = delivered.Count });
    }
}

public sealed partial class TabViewModel
{
    /// <summary>On the project's main tab: its group's messages (#791).</summary>
    private IEnumerable<TabMessageEntry> Messages => _owner.MessageLog.Where(m => m.Project == this);
    public bool HasTabMessages => IsProject && Messages.Any();
    public bool HasRowDetails => HasIssueRows || HasTabMessages;
    public string TabMessagesText => Messages.LastOrDefault() is { } last ? Loc.Format("tabMessages.row", Messages.Count(), last.Heading) : "";
    internal void RaiseMessages() { foreach (var n in new[] { nameof(HasTabMessages), nameof(HasRowDetails), nameof(TabMessagesText) }) Raise(n); }
}

public sealed class TabMessagesViewModel(MainViewModel owner, TabViewModel project)
{
    public string Title { get; } = Loc.Format("tabMessages.title", project.Name.Trim());
    public ObservableCollection<TabMessageEntry> Entries { get; } = new(owner.MessageLog.Where(m => m.Project == project).Reverse());

    internal void Follow() => owner.MessageLog.CollectionChanged += OnLog;
    internal void Stop() => owner.MessageLog.CollectionChanged -= OnLog;
    private void OnLog(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        foreach (var entry in e.NewItems?.OfType<TabMessageEntry>().Where(m => m.Project == project) ?? []) Entries.Insert(0, entry);
    }
}
