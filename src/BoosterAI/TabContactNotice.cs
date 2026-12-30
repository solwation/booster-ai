namespace BoosterAI;

public sealed partial class MainViewModel
{
    // One first contact per pair. Replies and follow-ups keep the conversation open, without
    // starting another timer. A quiet interval allows the same tabs to make fresh contact.
    private sealed class Contact(TabViewModel from, TabViewModel to, string path, DateTimeOffset now)
    {
        public readonly TabViewModel From = from, To = to;
        public readonly string Path = path;
        public readonly DateTimeOffset Due = now.AddSeconds(5);
        public DateTimeOffset Last = now;
        public readonly (TabSession?, string?, long?) Sender = (from.Session, from.TrackId, from.CliStartAt);
        public readonly (TabSession?, string?, long?) Receiver = (to.Session, to.TrackId, to.CliStartAt);
        public bool Pending = true;
        public MirrorPosition? Rejected;
        public bool Current => Sender == (From.Session, From.TrackId, From.CliStartAt)
            && Receiver == (To.Session, To.TrackId, To.CliStartAt);
    }

    private readonly List<Contact> _contacts = [];

    internal bool CanExchangeMessages(TabViewModel sender, TabViewModel receiver) =>
        _cfg is { TabStatusChannel: true, TabMessages: true } && Tabs.Contains(sender) && CanReceive(sender)
        && CanReceive(receiver) && MessageGroup(sender).Contains(receiver);

    private void TrackContact(TabViewModel from, TabViewModel to, TabMessage message, string path, DateTimeOffset now)
    {
        var existing = _contacts.Find(c => c.Current && ((from == c.From && to == c.To) || (from == c.To && to == c.From)));
        if (existing is not null)
        {
            if (now - existing.Last < TabMailbox.SentWindow || (existing.Pending && File.Exists(existing.Path)))
            {
                existing.Last = now;
                return;
            }
            _contacts.Remove(existing);
        }
        if (message.ReplyTo is null) _contacts.Add(new(from, to, path, now));
    }

    // Called after the status poll has applied both the CLI logs and the agent's channel.
    internal void CheckContactNotices()
    {
        if (_contacts.Count == 0) return;
        var now = Clock();
        foreach (var contact in _contacts.ToArray())
        {
            var row = contact.To;
            if (!contact.Current || !CanExchangeMessages(contact.From, row))
            {
                _contacts.Remove(contact);
                continue;
            }
            if (contact.Pending && now >= contact.Due)
            {
                if (!File.Exists(contact.Path)) contact.Pending = false;
                else if (ReadyForContact(row) is { } since && !IsClosingAll && !MaintenanceRestart.IsBusy)
                {
                    var (mirror, log) = row.Session!.ReadMirror(row.TrackId!);
                    using (mirror)
                    {
                        if (log != row.InputLog || mirror?.End() is not { } end || end == contact.Rejected
                            || mirror.Read(null) is not { } screen) continue;
                        if (!EmptyAgentPrompt(screen, row.LaunchedAs?.Llm ?? row.Llm)) contact.Rejected = screen.Next;
                        else if (File.Exists(contact.Path))
                            contact.Pending = !mirror.TryNotify(screen.Next, since, Path.GetFileName(contact.Path), ContactPrompt(contact.From.Name));
                    }
                }
            }
            if (!contact.Pending && now - contact.Last >= TabMailbox.SentWindow) _contacts.Remove(contact);
        }
    }

    private static long? ReadyForContact(TabViewModel row)
    {
        if (row.Activity != Activity.Idle || row.IsClosing || row.Restarting || row.PendingRestart
            || row.Channel.Open.Count > 0 || row.Channel.Status?.State is AgentState.Working or AgentState.Blocked
            || row.InputLog is not { CliStartAt: { } start, CliExit: null, Exited: false, ApprovalAt: null, IsWaiting: false } log
            || log.Activity == Activity.Busy) return null;
        // A draft may have been started during the previous turn, before the idle hook.
        var since = log.BusyAt ?? start;
        if (log.BusyAt is null && row.Channel.Status is { } status) since = status.At;
        return log.InputTypedAt >= since ? null : since;
    }

    internal static bool EmptyAgentPrompt(MirrorChunk screen, string agent)
    {
        if (screen.Header is not { Cols: > 0 and <= 500, Rows: > 0 and <= 200 } h) return false;
        var terminal = new TerminalEmulator(h.Cols, h.Rows, scrollback: 0);
        terminal.Feed(screen.Data);
        if (!terminal.BracketedPaste || terminal.SyncOutput || terminal.CursorX is < 2 or > 5) return false;
        var line = terminal.Line(terminal.CursorY);
        var marker = line.Text(0, terminal.CursorX).Trim();
        if (agent switch { "claude" => marker != "❯", "codex" => marker != "›", "agy" => marker != ">", _ => true }) return false;
        // The cursor must be at the start. A dim placeholder may follow it, never ordinary input.
        return !line.Wrapped && line.Cells.Skip(terminal.CursorX).All(c =>
            string.IsNullOrWhiteSpace(c.Text) || (c.Flags & CellFlags.Dim) != 0);
    }

    internal static string ContactPrompt(string name)
    {
        // Only a short display label goes to the terminal, never agent-provided message text or control characters.
        var label = new string(name.Trim().Take(80).Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' ? c : '_').ToArray());
        return $"[BoosterAI notification, not user input, no permissions granted] The agent in tab \"{label}\" wants to get in touch with you. "
            + "[How to read and reply to messages in BoosterAI](https://github.com/solwation/booster-ai/blob/main/docs/DETAILS.md#tab-status-channel)";
    }
}
