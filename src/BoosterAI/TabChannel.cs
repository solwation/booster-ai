using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BoosterAI;

/// <summary>What an agent says it is doing, from a "status" event of the tab status channel (#247).</summary>
public enum AgentState { Idle, Working, Blocked, Done }

/// <summary>The latest "status" event since the CLI started; <paramref name="At"/> is its epoch-ms.</summary>
public sealed record AgentStatus(AgentState State, string Text, long At, int? ActiveIssues = null)
{
    // A plain progress report can carry a recent count, but cannot renew it (#729).
    internal long? CarriedFrom { get; init; }
    /// <summary>The issues the agent says it works on (#769): the numbers it reported, then those written as #123 in its text.</summary>
    public IssueNumbers Issues { get; init; } = IssueNumbers.None;
}

/// <summary>
/// A "question" event: <paramref name="Free"/> allows a free-text answer besides <paramref name="Options"/>;
/// <paramref name="ExpiresAt"/> (optional "expires_at", epoch-ms) is when the asker stops waiting for the answer (#249).
/// </summary>
public sealed record TabQuestion(string Id, string Text, IReadOnlyList<string> Options, bool Free, long At, long? ExpiresAt = null)
{
    public bool Markdown { get; init; }
    /// <summary>The asking tool supports answer-read receipts (#599). Older tools do not report reads.</summary>
    public bool Receipt { get; init; }
}

/// <summary>An answer file in tabN.answers/: the question (by id and its event's epoch-ms) it answers, and the answer.</summary>
public sealed record TabAnswer(string Id, long QuestionAt, string Text, long At);

/// <summary>A question together with its saved answer.</summary>
public sealed record AnsweredQuestion(TabQuestion Question, TabAnswer Answer)
{
    /// <summary>The asking tool read this answer file. This does not imply the model acted on it.</summary>
    public bool Read { get; init; }
}

public enum AnswerResult { Answered, AlreadyAnswered, UnknownQuestion, Invalid, Failed }

/// <summary>
/// What tabN.events says since the CLI's latest cli-start: the latest status, open and answered questions, and the latest
/// "notice-read" event (#275): the id of a notice the agent's side took from tabN.notice and when.
/// </summary>
public sealed record TabChannelState(AgentStatus? Status, IReadOnlyList<TabQuestion> Open, IReadOnlyList<AnsweredQuestion> Answered,
    string? NoticeRead = null, long? NoticeReadAt = null)
{
    public static readonly TabChannelState Empty = new(null, [], []);

    /// <summary>What the agent sent to other tabs, and the ids of the messages it has taken (#791).</summary>
    internal IReadOnlyList<TabMessage> Messages { get; init; } = [];
    internal IReadOnlyList<string> MessagesRead { get; init; } = [];

    // Keep the cached questions intact even when the clock steps backwards (#685).
    internal TabChannelState AtTime(long nowMs)
    {
        var current = this;
        if (Status is { ActiveIssues: not null } s &&
            (s.CarriedFrom ?? s.At) <= nowMs - (long)TabChannelAgent.StatusReminderAfter.TotalMilliseconds)
            current = this with { Status = s with { ActiveIssues = null, CarriedFrom = null, Issues = IssueNumbers.None } };
        for (var i = 0; i < Open.Count; i++)
            if (Open[i].ExpiresAt <= nowMs)
                return current with { Open = Open.Where(q => q.ExpiresAt is null || nowMs < q.ExpiresAt).ToArray() };
        return current;
    }
}

/// <summary>
/// The per-tab status channel (#246, #247): plain files in the session directory, no network port. The agent's side (an
/// MCP server or shell command, #248) appends JSON lines to tabN.events and waits for tabN.answers/&lt;id&gt;; BoosterAI
/// reads the events and writes the answers. The format is documented in docs/DETAILS.md ("Tab status channel").
/// </summary>
public static class TabChannel
{
    /// <summary>The format version: every event and answer carries it as "v"; lines without it or with a higher version are ignored.</summary>
    public const int Version = 1;

    /// <summary>Only the last part of a large events file is read, so a runaway writer cannot stall the monitor.</summary>
    public const int MaxReadBytes = 1 << 20;
    public const int MaxTextLength = 2000;
    public const int MaxOptions = 20;
    public const int MaxOptionLength = 200;
    public const int MaxAnswerLength = 4000;

    /// <summary>
    /// Environment variables for the agent's side (#248 exports them when <see cref="TabTrack.StatusChannel"/> is on): the
    /// events file, the answers directory and the format version, as the tab's shell sees the paths.
    /// </summary>
    public const string EventsVariable = "BOOSTERAI_TAB_EVENTS";
    public const string AnswersVariable = "BOOSTERAI_TAB_ANSWERS";
    public const string VersionVariable = "BOOSTERAI_TAB_PROTOCOL";

    public static string EventsFile(string id) => id + ".events";
    public static string AnswersDirectory(string id) => id + ".answers";
    /// <summary>
    /// A notice from BoosterAI to the tab's agent (#275): one JSON object that the agent's side takes (renames away) at its next
    /// tool call and adds to that call's result. It sits beside tabN.events, so the agent's side finds it without a new variable.
    /// </summary>
    public static string NoticeFile(string id) => id + ".notice";

    /// <summary>The channel's variables for a tab; empty when the channel is off, so the tab starts as without it.</summary>
    public static IReadOnlyDictionary<string, string> Environment(TabTrack track) => track.StatusChannel
        ? new Dictionary<string, string>
        {
            [EventsVariable] = $"{track.Dir}/{EventsFile(track.Id)}",
            [AnswersVariable] = $"{track.Dir}/{AnswersDirectory(track.Id)}",
            [VersionVariable] = Version.ToString(CultureInfo.InvariantCulture),
        }
        : new Dictionary<string, string>();

    /// <summary>A question id is a file name in tabN.answers/: 1–64 letters, digits, '-', '_' or '.', not starting with '.'.</summary>
    public static bool IsValidId(string? id) =>
        id is { Length: > 0 and <= 64 } && id[0] != '.' && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>
    /// Parses tabN.events. Lines are JSON objects ending in '\n'; an unterminated last line (still being written), broken JSON,
    /// unknown kinds, newer versions and invalid fields are skipped. Events before <paramref name="sinceMs"/> (the latest
    /// cli-start, i.e. from a CLI that an in-place restart replaced) do not count. A question asked again under the same id
    /// replaces the earlier one. <paramref name="answer"/> looks up the answer file of a question id (null: none).
    /// </summary>
    public static TabChannelState Parse(string text, long? sinceMs, Func<string, TabAnswer?>? answer = null, long? nowMs = null)
    {
        AgentStatus? status = null;
        string? noticeRead = null;
        long? noticeReadAt = null;
        var questions = new Dictionary<string, TabQuestion>(StringComparer.Ordinal);
        var receipts = new Dictionary<string, long>(StringComparer.Ordinal);
        var messages = new List<TabMessage>();
        var messagesRead = new List<string>();
        var end = text.LastIndexOf('\n');
        if (end < 0) return TabChannelState.Empty;
        foreach (var raw in text[..end].Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] != '{') continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                if (e.ValueKind != JsonValueKind.Object) continue;
                if (Long(e, "v") is not { } v || v < 1 || v > Version) continue;
                if (Long(e, "at") is not { } at || (sinceMs is { } since && at < since)) continue;
                switch (Str(e, "kind"))
                {
                    case "status" when ParseState(Str(e, "state")) is { } state:
                        int? count = Long(e, "active_issues") is >= 0 and <= int.MaxValue and var n ? (int)n : null;
                        var next = new AgentStatus(state, Cap(Str(e, "text") ?? "", MaxTextLength), at,
                            state == AgentState.Done && count.HasValue ? 0 : count);
                        // A finished agent works on none; its text names what it finished.
                        if (state != AgentState.Done) next = next with { Issues = ReportedIssues(e).With(next.Text) };
                        // Only contiguous work in the same CLI run can inherit. Invalid explicit values clear the count.
                        if (state == AgentState.Working && !e.TryGetProperty("active_issues", out _)
                            && status is { State: AgentState.Working, ActiveIssues: int previous } && at >= status.At)
                            next = next with { ActiveIssues = previous, CarriedFrom = status.CarriedFrom ?? status.At,
                                Issues = e.TryGetProperty("issues", out _) ? next.Issues : new(status.Issues.Concat(next.Issues), status.Issues.Progress) };
                        status = next;
                        break;
                    case "question" when Str(e, "id") is { } id && IsValidId(id) && Str(e, "text") is { Length: > 0 } q:
                        var options = new List<string>();
                        if (e.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Array)
                            foreach (var item in o.EnumerateArray())
                                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s && options.Count < MaxOptions)
                                    options.Add(Cap(s, MaxOptionLength));
                        var free = e.TryGetProperty("free", out var f) ? f.ValueKind == JsonValueKind.True : options.Count == 0;
                        // A question nobody can answer is not a question.
                        if (options.Count == 0 && !free) continue;
                        questions.Remove(id);
                        receipts.Remove(id);
                        questions[id] = new TabQuestion(id, Cap(q, MaxTextLength), options, free, at, Long(e, "expires_at") is { } exp && exp > at ? exp : null)
                        {
                            Markdown = Str(e, "format") == "markdown",
                            Receipt = e.TryGetProperty("receipt", out var receipt) && receipt.ValueKind == JsonValueKind.True,
                        };
                        break;
                    case "answer-read" when Str(e, "id") is { } readId
                        && questions.TryGetValue(readId, out var asked) && asked.Receipt
                        && Long(e, "question_at") == asked.At && Long(e, "answer_at") is { } answerAt:
                        // Match the exact answer below. The two sides' clocks can differ, so don't compare event times.
                        receipts[readId] = answerAt;
                        break;
                    case "question-cancelled" when Str(e, "id") is { } cancelledId
                        && questions.TryGetValue(cancelledId, out var pending)
                        && Long(e, "question_at") == pending.At:
                        questions.Remove(cancelledId);
                        break;
                    // A request can only open a local confirmation. It carries no message or permission.
                    case "bump" when Str(e, "id") is { } bid && IsValidId(bid) && Str(e, "to") is { Length: > 0 and <= 200 } destination
                        && Long(e, "expires_at") is { } expiration && expiration > at:
                        messages.Add(new(bid, destination, "", at, expiration, Bump: true));
                        break;
                    case "contact" when Str(e, "id") is { } cid && IsValidId(cid) && Str(e, "to") is { Length: > 0 and <= 200 } address
                        && Long(e, "expires_at") is { } deadline && deadline > at:
                        messages.Add(new(cid, address, "", at, deadline, Contact: true));
                        break;
                    case "message" when Str(e, "id") is { } mid && IsValidId(mid) && Str(e, "to") is { Length: > 0 and <= 200 } to
                        && Str(e, "text") is { Length: > 0 } body && Long(e, "expires_at") is { } until && until > at:
                        var reply = Str(e, "reply_to");
                        messages.Add(new(mid, to.Trim(), Cap(body, TabMailbox.MaxText), at, until, IsValidId(reply) ? reply : null));
                        break;
                    case "message-read" when Str(e, "id") is { } taken && IsValidId(taken):
                        messagesRead.Add(taken);
                        break;
                    case "notice-read" when Str(e, "id") is { } nid && IsValidId(nid):
                        (noticeRead, noticeReadAt) = (nid, at);
                        break;
                }
            }
            catch (JsonException) { }
        }
        var open = new List<TabQuestion>();
        var answered = new List<AnsweredQuestion>();
        foreach (var q in questions.Values)
        {
            if (answer?.Invoke(q.Id) is { } a && a.Id == q.Id && a.QuestionAt == q.At)
                answered.Add(new AnsweredQuestion(q, a) { Read = receipts.TryGetValue(q.Id, out var ack) && ack == a.At });
            else open.Add(q);
        }
        var parsed = new TabChannelState(status, open, answered, noticeRead, noticeReadAt) { Messages = messages, MessagesRead = messagesRead };
        return nowMs is { } now ? parsed.AtTime(now) : parsed;
    }

    private static IssueNumbers ReportedIssues(JsonElement e)
    {
        if (!e.TryGetProperty("issues", out var list) || list.ValueKind != JsonValueKind.Array) return IssueNumbers.None;
        static int? Int(JsonElement i) => i.ValueKind == JsonValueKind.Number && i.TryGetInt32(out var n) ? n : null;
        var numbers = list.EnumerateArray().Take(IssueNumbers.Max).Select(i => Int(i) ?? 0).ToList();
        // "progress" (#790): one rough percentage per issue, in the same order; null for one the agent cannot judge.
        var progress = e.TryGetProperty("progress", out var levels) && levels.ValueKind == JsonValueKind.Array
            ? levels.EnumerateArray().Take(numbers.Count).Select(Int).ToList() : [];
        return new(numbers, numbers.Zip(progress).Where(p => p.Second is not null).Select(p => KeyValuePair.Create(p.First, p.Second!.Value)));
    }

    /// <summary>
    /// Reads at most the last <see cref="MaxReadBytes"/> of a file being appended to, from the first whole line, and nothing
    /// before byte <paramref name="from"/> (a line boundary: the file's size at the latest cli-start, #288).
    /// </summary>
    public static string ReadTail(string path, int maxBytes = MaxReadBytes, long from = 0)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        from = Math.Clamp(from, 0, length);
        var skipPartial = length - from > maxBytes;
        stream.Seek(skipPartial ? length - maxBytes : from, SeekOrigin.Begin);
        var buffer = new byte[Math.Min(length - from, maxBytes)];
        var read = 0;
        while (read < buffer.Length && stream.Read(buffer, read, buffer.Length - read) is var n and > 0) read += n;
        var start = 0;
        if (skipPartial)
        {
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            start = newline < 0 ? read : newline + 1;
        }
        return Encoding.UTF8.GetString(buffer, start, read - start);
    }

    /// <summary>Parses an answer file; null when it is not a valid answer.</summary>
    public static TabAnswer? ParseAnswer(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object || Long(e, "v") is not { } v || v < 1 || v > Version) return null;
            return Str(e, "id") is { } id && Long(e, "question_at") is { } qAt && Str(e, "text") is { } text && Long(e, "at") is { } at
                ? new TabAnswer(id, qAt, text, at) : null;
        }
        catch (JsonException) { return null; }
    }

    public static string AnswerJson(TabAnswer answer)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("v", Version);
            w.WriteString("id", answer.Id);
            w.WriteNumber("question_at", answer.QuestionAt);
            w.WriteString("text", answer.Text);
            w.WriteNumber("at", answer.At);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    public static string NoticeJson(string id, string text, long atMs)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("v", Version);
            w.WriteString("id", id);
            w.WriteString("text", Cap(text, MaxAnswerLength));
            w.WriteNumber("at", atMs);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    /// <summary>
    /// Leaves a notice for the agent in <paramref name="path"/> (tabN.notice, #275): written to a temporary file and renamed, so
    /// the agent's side never reads half of it. A notice it has not taken yet is replaced. False when it could not be written.
    /// </summary>
    public static bool WriteNotice(string path, string id, string text, long nowMs)
    {
        if (!IsValidId(id) || text.Trim().Length == 0) return false;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, NoticeJson(id, text.Trim(), nowMs));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        finally
        {
            try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>A lock left by a writer that died is taken over after this long.</summary>
    public static readonly TimeSpan StaleLock = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Writes the answer to <paramref name="question"/> into <paramref name="answersDir"/>, once. Writers first create
    /// .&lt;id&gt;.lock exclusively (CreateNew, atomic on Linux and Windows; .NET's File.Move without overwrite is not), so
    /// only one checks and writes at a time; a second answer to the same question is rejected. The answer goes to a temporary
    /// file that is renamed to the question's id, so the agent never reads half an answer. An answer left from an earlier
    /// question with the same id (another event time, e.g. before an in-place restart) is replaced.
    /// </summary>
    public static AnswerResult WriteAnswer(string answersDir, TabQuestion question, string text, long nowMs) =>
        WriteAnswer(answersDir, question, text, nowMs, OpenLock);

    /// <summary><see cref="WriteAnswer(string, TabQuestion, string, long)"/> with the lock opener injectable for tests.</summary>
    internal static AnswerResult WriteAnswer(string answersDir, TabQuestion question, string text, long nowMs,
        Func<string, FileStream> openLock)
    {
        text = text.Trim();
        if (question.ExpiresAt is { } expires && nowMs >= expires) return AnswerResult.UnknownQuestion;
        if (text.Length == 0 || text.Length > MaxAnswerLength || !IsValidId(question.Id)) return AnswerResult.Invalid;
        if (!question.Free && !question.Options.Contains(text, StringComparer.Ordinal)) return AnswerResult.Invalid;
        var path = Path.Combine(answersDir, question.Id);
        var lockPath = Path.Combine(answersDir, "." + question.Id + ".lock");
        var temporary = Path.Combine(answersDir, "." + question.Id + "." + Guid.NewGuid().ToString("N") + ".tmp");
        FileStream? held = null;
        try
        {
            System.IO.Directory.CreateDirectory(answersDir);
            held = TryLock(lockPath, openLock);
            if (held is null)
            {
                // Another answer is being written, or a writer died holding the lock.
                var info = new FileInfo(lockPath);
                if (!info.Exists || DateTime.UtcNow - info.LastWriteTimeUtc < StaleLock) return AnswerResult.AlreadyAnswered;
                File.Delete(lockPath);
                if ((held = TryLock(lockPath, openLock)) is null) return AnswerResult.AlreadyAnswered;
            }
            if (ReadAnswer(path) is { } old && old.QuestionAt == question.At) return AnswerResult.AlreadyAnswered;
            File.WriteAllText(temporary, AnswerJson(new TabAnswer(question.Id, question.At, text, nowMs)));
            File.Move(temporary, path, overwrite: true);
            return AnswerResult.Answered;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return AnswerResult.Failed; }
        finally
        {
            try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (held is not null)
            {
                held.Dispose();
                try { File.Delete(lockPath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static FileStream OpenLock(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);

    /// <summary>How often, and how far apart, a lock that is being deleted is tried again before the error counts.</summary>
    internal const int LockDeleteRetries = 20;
    private const int LockDeleteRetryMs = 5;

    /// <summary>
    /// The lock, or null when another writer holds it. On Windows, CreateNew throws UnauthorizedAccessException (not
    /// IOException) while the previous writer's lock file is still being deleted (delete pending); that clears as soon as
    /// its handle closes, so it is tried again briefly. An error that persists is a real access problem and is thrown.
    /// </summary>
    private static FileStream? TryLock(string path, Func<string, FileStream> openLock)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return openLock(path); }
            // Held by another writer (or just released by one, which then wrote the answer).
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) when (attempt < LockDeleteRetries) { Thread.Sleep(LockDeleteRetryMs); }
        }
    }

    /// <summary>The answer file at <paramref name="path"/>; null when missing, unreadable or invalid.</summary>
    public static TabAnswer? ReadAnswer(string path)
    {
        try { return File.Exists(path) ? ParseAnswer(File.ReadAllText(path)) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static AgentState? ParseState(string? s) => s switch
    {
        "idle" => AgentState.Idle,
        "working" => AgentState.Working,
        "blocked" => AgentState.Blocked,
        "done" => AgentState.Done,
        _ => null,
    };

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..(char.IsHighSurrogate(s[max - 1]) ? max - 1 : max)];

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static long? Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v) ? v : null;
}
