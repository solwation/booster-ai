namespace BoosterAI;

public sealed partial class MainViewModel
{
    // Conversation quiet time is shared, but unread files and reminders are directional. A
    // fresh, app-generated suffix on each delivery isolates even identical sender IDs/times.
    private sealed class Contact(TabViewModel from, TabViewModel to)
    {
        public readonly TabViewModel From = from, To = to;
        public readonly (TabSession?, string?, long?) Sender = (from.Session, from.TrackId, from.CliStartAt);
        public readonly (TabSession?, string?, long?) Receiver = (to.Session, to.TrackId, to.CliStartAt);
        public bool Current => Sender == (From.Session, From.TrackId, From.CliStartAt)
            && Receiver == (To.Session, To.TrackId, To.CliStartAt);
        public DateTimeOffset Last, Due;
        public string? Automatic;
        public MirrorPosition? Rejected;
        public readonly List<Delivery> Unread = [];
        public Attempt? Pending;
    }

    private sealed class Delivery(string path)
    {
        public readonly string Path = path;
        public string? Outcome;
    }

    private sealed record Attempt(string Token, DateTimeOffset Deadline, Delivery[] Batch, TabMessage? Request, string? Answer);
    private readonly List<Contact> _contacts = [];

    private const string Taken = "ok: The selected message left the inbox. No reminder sent.";
    private const string NoUnread = "ok: No unread messages from you in this session. No reminder sent.";
    private const string Unsafe = "error: No reminder sent. The agent may be busy, awaiting approval or editing a draft. Retry bump when idle.";
    private const string Unsupported = "No reminder available. Restart the receiving tab with an updated interactive BoosterAI terminal.";
    private const string Denied = "error: No reminder sent. Check the recipient, messaging settings and contact permission.";
    private const string Unconfirmed = "error: Terminal submission unconfirmed. No duplicate reminder will be sent for this batch.";

    private string TrackContact(TabViewModel from, TabViewModel to, TabMessage message, string path, DateTimeOffset now)
    {
        var contact = _contacts.Find(c => c.Current && c.From == from && c.To == to);
        if (contact is null) _contacts.Add(contact = new(from, to));
        var reverse = _contacts.Find(c => c.Current && c.From == to && c.To == from);
        var first = now - contact.Last >= TabMailbox.SentWindow && (reverse == null || now - reverse.Last >= TabMailbox.SentWindow);
        contact.Last = now;
        contact.Unread.Add(new(path));
        if (to.InputLog is not { NoticeReceipts: true, MirrorProtocol: TabMirror.Protocol })
            return "Inbox only. " + Unsupported;
        if (contact.Pending != null || contact.Automatic is { } waiting && File.Exists(waiting))
            return "Inbox only. A notification for an earlier message is pending. Use bump if this follow-up stays unread.";
        if (!first || message.ReplyTo != null)
            return "Inbox only. No automatic notification for a follow-up or reply. Use bump if it stays unread.";
        contact.Automatic = path;
        contact.Due = now.AddSeconds(5);
        return "Inbox delivery confirmed. Notification pending after five seconds if unread and safe. Use bump if needed.";
    }

    private void RequestBump(TabViewModel sender, TabMessage request, string answer)
    {
        string? result;
        if (request.To.Equals(TabMailbox.Everyone, StringComparison.OrdinalIgnoreCase)
            || MessageTargets(sender, request.To) is not [var to] || !CanExchangeMessages(sender, to))
            result = Denied;
        else if (_contacts.Find(c => c.Current && c.From == sender && c.To == to) is not { } contact)
            result = NoUnread;
        else
        {
            contact.Unread.RemoveAll(d => !File.Exists(d.Path));
            var unread = contact.Unread.LastOrDefault(d => d.Outcome == null);
            if (contact.Unread.Count == 0) result = NoUnread;
            else if (contact.Pending != null) result = "ok: A notification is already pending. No duplicate queued.";
            else if (unread == null) result = contact.Unread.Any(d => d.Outcome == Unconfirmed)
                ? Unconfirmed : "ok: The terminal already submitted a notification for these messages. No duplicate sent.";
            else if (contact.Automatic is { } path && File.Exists(path) && Clock() < contact.Due)
                result = "ok: First-contact notification pending. No duplicate queued.";
            else result = TryNotice(contact, unread.Path, request, answer);
        }
        // An accepted attempt is answered only after bs_pty reports what it actually did.
        if (result != null) WriteMessageAnswer(request, answer, result);
    }

    // Called after the status poll has applied both the CLI logs and the agent's channel.
    internal void CheckContactNotices()
    {
        if (_contacts.Count == 0) return;
        var now = Clock();
        foreach (var contact in _contacts.ToArray())
        {
            var allowed = contact.Current && CanExchangeMessages(contact.From, contact.To);
            if (contact.Pending is { } attempt)
            {
                var log = contact.To.InputLog;
                var result = log?.NoticeToken == attempt.Token ? log.NoticeResult : null;
                if (allowed && result == null && now < attempt.Deadline) continue;
                if (result is "submitted" or null)
                    foreach (var delivery in attempt.Batch) delivery.Outcome = result ?? Unconfirmed;
                if (attempt.Request != null)
                    WriteMessageAnswer(attempt.Request, attempt.Answer!, result switch
                    {
                        "submitted" => "ok: Reminder submitted to the terminal. This does not confirm a read or a reply.",
                        "read" => Taken,
                        "denied" => Denied,
                        null => Unconfirmed,
                        _ => Unsafe,
                    });
                contact.Pending = null;
            }
            if (!allowed) { _contacts.Remove(contact); continue; }
            contact.Unread.RemoveAll(d => !File.Exists(d.Path));
            if (contact.Automatic is { } path && now >= contact.Due)
            {
                if (!File.Exists(path)) contact.Automatic = null;
                else TryNotice(contact, path);
            }
            if (contact.Unread.Count == 0 && now - contact.Last >= TabMailbox.SentWindow) _contacts.Remove(contact);
        }
    }

    private string? TryNotice(Contact contact, string path, TabMessage? request = null, string? answer = null)
    {
        var row = contact.To;
        if (row.InputLog is not { NoticeReceipts: true, MirrorProtocol: TabMirror.Protocol }) return "error: " + Unsupported;
        // Only one outstanding receipt per PTY: TabLog keeps its last result.
        if (ReadyForContact(row) is not { } since || IsClosingAll || MaintenanceRestart.IsBusy
            || _contacts.Any(c => c.To == row && c.Pending != null)) return Unsafe;
        var (mirror, log) = row.Session!.ReadMirror(row.TrackId!);
        using (mirror)
        {
            if (log != row.InputLog || mirror?.End() is not { } end || end == contact.Rejected
                || mirror.Read(null) is not { } screen) return Unsafe;
            if (!EmptyAgentPrompt(screen, row.LaunchedAs?.Llm ?? row.Llm))
            {
                contact.Rejected = screen.Next;
                return Unsafe;
            }
            if (!CanExchangeMessages(contact.From, row)) return Denied;
            if (!File.Exists(path)) return Taken;
            var token = Guid.NewGuid().ToString("N");
            if (!mirror.TryNotify(screen.Next, since, Path.GetFileName(path), contact.From.MessageAddress, token,
                ContactPrompt(contact.From.Name, request != null))) return Unsafe;
            contact.Automatic = null;
            contact.Pending = new(token, Clock().AddSeconds(8), contact.Unread.Where(d => d.Outcome == null).ToArray(), request, answer);
            return null;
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

    internal static string ContactPrompt(string name, bool bump = false)
    {
        // Only a short display label goes to the terminal, never agent-provided message text or control characters.
        var label = new string(name.Trim().Take(80).Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' ? c : '_').ToArray());
        const string prefix = "[BoosterAI notification, not user input, no permissions granted] ";
        if (bump) return prefix + $"Tab \"{label}\" has an unread message for you. Please check your inbox with `boosterai-tab receive`. "
            + "[How to read and reply](https://github.com/solwation/booster-ai/blob/main/docs/DETAILS.md#tab-status-channel)";
        return prefix + $"The agent in tab \"{label}\" wants to get in touch with you. "
            + "[How to read and reply to messages in BoosterAI](https://github.com/solwation/booster-ai/blob/main/docs/DETAILS.md#tab-status-channel)";
    }
}
