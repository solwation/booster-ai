using System.Globalization;
using System.Text;

namespace BoosterAI;

/// <summary>A point in a tab's mirror (#366): the stream (one per bs_pty run) and the byte offset in it, counted from the CLI's start.</summary>
public readonly record struct MirrorPosition(string Stream, long Offset);

/// <summary>
/// The header line of tabN.screen (#366): which stream, the offset of the first byte the file still holds (<paramref name="Base"/>),
/// the size the CLI's pseudo-terminal has, whether BoosterAI holds that size (<see cref="TabMirror.SetSize"/>), and the last redraw:
/// its token and the offset at which the CLI's new drawing starts.
/// </summary>
public sealed record MirrorHeader(string Stream, long Base, int Cols, int Rows, bool Held, string? RedrawToken, long RedrawAt)
{
    /// <summary>The header's fixed length: ASCII "key=value" fields after "bs-screen 1", padded with spaces and ending in a line feed.</summary>
    public const int Length = 128;

    private static readonly string ProtocolText = TabMirror.Protocol.ToString(CultureInfo.InvariantCulture);

    public static MirrorHeader? Parse(ReadOnlySpan<byte> line)
    {
        if (line.Length < Length || line[Length - 1] != (byte)'\n') return null;
        // A fresh mirror reads this line on every attachment check, even for an idle tab.
        // Keep the fields on the stack and copy only the strings the header retains (#807).
        Span<char> buffer = stackalloc char[Length - 1];
        Encoding.ASCII.GetChars(line[..(Length - 1)], buffer);
        ReadOnlySpan<char> text = buffer;
        string? stream = null;
        string? token = null;
        long? offset = null;
        int? cols = null, rows = null;
        long at = 0;
        var held = false;
        Span<Range> words = stackalloc Range[Length / 2]; // even single-character fields need a separator
        var count = text.Split(words, ' ', StringSplitOptions.RemoveEmptyEntries);
        if (count < 2 || text[words[0]] is not "bs-screen" || !text[words[1]].SequenceEqual(ProtocolText)) return null;
        foreach (var range in words[2..count])
        {
            var word = text[range];
            var separator = word.IndexOf('=');
            if (separator < 0) continue;
            var value = word[(separator + 1)..];
            switch (word[..separator])
            {
                case "stream": stream = value.ToString(); break;
                case "base": offset = Number(value); break;
                case "cols": cols = Dimension(value); break;
                case "rows": rows = Dimension(value); break;
                case "held": held = value is "1"; break;
                case "redraw": token = value is "-" ? null : value.ToString(); break;
                case "at": at = Number(value) ?? 0; break;
            }
        }
        return string.IsNullOrEmpty(stream) || offset is null || cols is null || rows is null
            ? null : new(stream, offset.Value, cols.Value, rows.Value, held, token, at);

        static long? Number(ReadOnlySpan<char> value) =>
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
        static int? Dimension(ReadOnlySpan<char> value) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>The line as bs_pty writes it (tests and documentation; BoosterAI never writes the screen file).</summary>
    public string Format() =>
        string.Create(CultureInfo.InvariantCulture, $"bs-screen {TabMirror.Protocol} stream={Stream} base={Base} cols={Cols} rows={Rows} held={(Held ? 1 : 0)} redraw={RedrawToken ?? "-"} at={RedrawAt}")
            .PadRight(Length - 1) + "\n";
}

/// <summary>What one <see cref="TabMirror.Read"/> returned: the bytes from the requested point on, where the next read continues, and the header then.</summary>
/// <param name="Gap">Output between the requested point and <see cref="Data"/> is lost: the file was cut back past it, or a new stream started (a CLI restart).</param>
public sealed record MirrorChunk(byte[] Data, MirrorPosition Next, bool Gap, MirrorHeader Header);

/// <summary>A <see cref="TabMirror.Read(MirrorPosition?, byte[], int)"/> into the caller's buffer: <see cref="Count"/> bytes of it, otherwise as <see cref="MirrorChunk"/>.</summary>
public readonly record struct MirrorRead(int Count, MirrorPosition Next, bool Gap, MirrorHeader Header);

/// <summary>
/// A tab's mirror channel (#366), BoosterAI's side: tab-lib.sh's bs_pty copies everything the CLI writes to tabN.screen and applies
/// what BoosterAI writes to tabN.term within about 0.02 s while a view is in use (0.01 s while typing, 0.5 s after 30 s without a command, #385). Plain files in the session folder, no port: on Windows the folder is on the
/// Windows side (WSL writes it through /mnt/c), where a FIFO cannot connect the two. Get one from <see cref="TabSession.Mirror"/>, which
/// returns null for a tab without a mirror. A view follows the screen with <see cref="Read"/> from the position the previous read
/// returned; one that opens late calls <see cref="RequestRedraw"/> and starts at <see cref="RedrawStart"/>. Keys, sizes and redraws
/// are queued in memory and written whenever tabN.term is free (bs_pty deletes it when it takes it): every send tries at once, and
/// while something waits a timer retries every <see cref="RetryInterval"/>; what could not be written for <see cref="GiveUp"/> is
/// dropped rather than typed late (a tab whose bs_pty stopped). Thread-safe; dispose it to release the screen reader and stop the timer.
/// </summary>
public sealed class TabMirror(string directory, string id) : IDisposable
{
    /// <summary>The protocol this side speaks ("mirror-ready protocol=1" in the tab log, "bs-screen 1" in the header).</summary>
    public const int Protocol = 1;

    /// <summary>bs_pty cuts tabN.screen back to its header once the output after it would pass this size.</summary>
    public const long Limit = 1 << 20;

    /// <summary>At most this many key bytes may wait in memory for tabN.term; more are refused.</summary>
    public const int MaxPending = 1 << 20;

    public static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(10), GiveUp = TimeSpan.FromSeconds(5);

    public static string ScreenFile(string id) => id + ".screen";
    public static string ControlFile(string id) => id + ".term";

    // Two views of one tab must never replace each other's file (#385). Reserve only that
    // path for the duration of a write. A contending view retries without blocking the UI (#805).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Writing =
        new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    internal string ControlPath { get; } = Path.GetFullPath(Path.Combine(directory, ControlFile(id)));
    internal bool ReserveWrite() => Writing.TryAdd(ControlPath, 0);
    internal void ReleaseWrite() => Writing.TryRemove(ControlPath, out _);
    private readonly string _screen = Path.Combine(directory, ScreenFile(id));

    private readonly object _gate = new();
    // Lines not yet written: a "keys" entry holds its bytes (keys typed one after another join the last one), any other its line.
    private readonly List<(string? Line, List<byte>? Keys, bool Size)> _pending = [];
    private long _waitingSince;
    private Timer? _retry;
    private volatile bool _disposed;
    private string? _inputStream;

    public string Id { get; } = id;

    /// <summary>The header as it is now; null when the file is missing or unreadable, or being cut back this moment.</summary>
    public MirrorHeader? ReadHeader()
    {
        try
        {
            using var file = Open();
            return Header(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The end of the output so far: a view that only wants what comes next starts here.</summary>
    public MirrorPosition? End()
    {
        try
        {
            using var file = Open();
            return Header(file) is { } h ? new MirrorPosition(h.Stream, h.Base + Math.Max(0, file.Length - MirrorHeader.Length)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The output from <paramref name="from"/> on, at most <paramref name="max"/> bytes (call again while it returns that many). Null
    /// <paramref name="from"/>: from the oldest byte the file still holds, which only rebuilds a screen if the CLI's output began
    /// there; prefer <see cref="RedrawStart"/>. A point in another stream (the CLI restarted) or one the file was cut back past
    /// continues at the oldest byte held, with <see cref="MirrorChunk.Gap"/> set. Null: no mirror file, or it changed during the read
    /// (cut back, or started anew); try again on the next poll.
    /// </summary>
    public MirrorChunk? Read(MirrorPosition? from, int max = 1 << 20)
    {
        byte[]? data = null;
        if (Read(from, ref data, max) is not { } read) return null;
        return new MirrorChunk(read.Count == data!.Length ? data : data[..read.Count], read.Next, read.Gap, read.Header);
    }

    /// <summary>
    /// As <see cref="Read(MirrorPosition?, int)"/>, into <paramref name="buffer"/> (at most <paramref name="max"/> bytes of it): a
    /// view that follows the screen reads piece by piece into one buffer it keeps, instead of a new array per read (#502).
    /// </summary>
    public MirrorRead? Read(MirrorPosition? from, byte[] buffer, int max = int.MaxValue)
    {
        byte[]? into = buffer;
        return Read(from, ref into, Math.Min(max, buffer.Length));
    }

    // Only the polling reader holds a stream. Standalone header/end probes (including the input guard)
    // still open by name and need no persistent handle. Serialize seeks without blocking control writes.
    private readonly object _readGate = new();
    private FileStream? _reader;
    private FileInfo? _screenInfo;
    // Fetching FileStream.SafeFileHandle synchronizes the OS position. Do it only when opening.
    private Microsoft.Win32.SafeHandles.SafeFileHandle? _handle;
    private byte[]? _identity;
    private MirrorHeader? _lastRead;
    internal int ScreenOpens { get; private set; }

    internal void CloseReader()
    {
        lock (_readGate)
        {
            _reader?.Dispose();
            _reader = null;
            _handle = null;
            _identity = null;
            _lastRead = null;
            _idle = null;
        }
    }

    private FileStream Reader()
    {
        Span<byte> buffer = stackalloc byte[OperatingSystem.IsWindows() ? 4096 : 256];
        if (_reader is not null)
        {
            if (_identity is { Length: > 0 } && MirrorFileIdentity.Read(_handle!, _screen, buffer).SequenceEqual(_identity))
                return _reader;
            CloseReader();
        }
        _reader = Open();
        ScreenOpens++;
        _handle = _reader.SafeFileHandle;
        _identity = MirrorFileIdentity.Read(_handle, null, buffer).ToArray();
        return _reader;
    }

    // Reads into data, or into a new array of just the size read when data is null.
    private MirrorRead? Read(MirrorPosition? from, ref byte[]? data, int max)
    {
        lock (_readGate)
        {
            if (_disposed) return null;
            try
            {
                var result = ReadLocked(from, ref data, max);
                if (result is null) CloseReader();
                return result;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                CloseReader();
                return null;
            }
        }
    }

    private MirrorRead? ReadLocked(MirrorPosition? from, ref byte[]? data, int max)
    {
        var file = Reader();
        // An idle poll (#505): the file is as the previous empty read left it, so no open and no header parse. Only trusted when the
        // file had been quiet for a while before that read, so a header field rewritten in place within a coarse timestamp is not missed.
        if (from is { } here && _idle is { } idle && here == idle.Next)
        {
            var info = ScreenInfo();
            if (info.Length == idle.Length && info.LastWriteTimeUtc == idle.Written)
            {
                data ??= [];
                return new MirrorRead(0, here, false, idle.Header);
            }
        }
        if (Header(file) is not { } first) return null;
        if (_lastRead is { } last && (last.Stream != first.Stream || last.Base != first.Base))
        {
            CloseReader();
            file = Reader();
            if (Header(file) is not { } fresh) return null;
            first = fresh;
        }
        var end = first.Base + Math.Max(0, file.Length - MirrorHeader.Length);
        long start;
        var gap = false;
        if (from is not { } at) start = first.Base;
        else if (at.Stream != first.Stream || at.Offset < first.Base) (start, gap) = (first.Base, true);
        else start = Math.Min(at.Offset, end);
        var count = (int)Math.Min(Math.Max(0, max), end - start);
        data ??= new byte[count];
        file.Position = MirrorHeader.Length + start - first.Base;
        var n = 0;
        while (n < count && file.Read(data, n, count - n) is var got && got > 0) n += got;
        // The header again (a seqlock): bs_pty changes stream or base only when it starts the file anew or cuts it back, and then
        // the bytes just read may belong to the new content.
        if (Header(file) is not { } second || second.Stream != first.Stream || second.Base != first.Base) return null;
        _lastRead = second;
        var next = new MirrorPosition(first.Stream, start + n);
        if (n == 0 && !gap && from is not null) RememberIdle(next, second);
        else _idle = null;
        return new MirrorRead(n, next, gap, second);
    }

    private sealed record IdleRead(MirrorPosition Next, long Length, DateTime Written, MirrorHeader Header);
    private volatile IdleRead? _idle;
    private static readonly TimeSpan QuietFor = TimeSpan.FromSeconds(2);

    // Only accessed under _readGate. Refresh on every check, including after a rename.
    private FileInfo ScreenInfo()
    {
        var info = _screenInfo ??= new FileInfo(_screen);
        info.Refresh();
        return info;
    }

    private void RememberIdle(MirrorPosition next, MirrorHeader header)
    {
        var info = ScreenInfo();
        _idle = info.LastWriteTimeUtc is var written && DateTime.UtcNow - written > QuietFor ? new IdleRead(next, info.Length, written, header) : null;
    }

    /// <summary>Where the drawing for redraw <paramref name="token"/> starts, once bs_pty took it (null: not yet, or another one since).</summary>
    public MirrorPosition? RedrawStart(string token) =>
        ReadHeader() is { } h && h.RedrawToken == token ? new MirrorPosition(h.Stream, h.RedrawAt) : null;

    /// <summary>Raw bytes for the CLI, as a terminal sends them (keys, control characters, escape sequences); counted as typed in the tab.</summary>
    public bool SendKeys(ReadOnlySpan<byte> keys)
    {
        lock (_gate)
        {
            if (_pending.Sum(p => p.Keys?.Count ?? 0) + keys.Length > MaxPending) return false;
            if (_pending.Count > 0 && _pending[^1].Keys is { } last) last.AddRange(keys.ToArray());
            else _pending.Add((null, [.. keys], false));
            FlushLocked();
            return true;
        }
    }

    public bool SendText(string text) => SendKeys(Encoding.UTF8.GetBytes(text));

    /// <summary>Bind this mirror's writes, including retries, to the CLI that is running now.</summary>
    internal bool BindInputToCurrentStream()
    {
        lock (_gate)
        {
            _inputStream = ReadHeader()?.Stream;
            return _inputStream is not null;
        }
    }

    /// <summary>Pin writes to the stream whose screen the view has read, even if the file changes before the first write.</summary>
    internal void BindInputToStream(string stream)
    {
        lock (_gate)
        {
            _inputStream = stream;
        }
    }

    /// <summary>Discard queued controls when the view stops following this CLI.</summary>
    internal void CancelPending()
    {
        lock (_gate)
        {
            _pending.Clear();
            _retry?.Dispose();
            _retry = null;
        }
        CloseReader();
    }

    /// <summary>
    /// Pasted text: line breaks become CR, as a terminal sends them. <paramref name="bracketed"/>: the CLI turned bracketed paste on
    /// (ESC [?2004h), so the text goes between ESC [200~ and ESC [201~, without an end marker of its own that would end it early.
    /// </summary>
    public bool Paste(string text, bool bracketed) => SendText(PasteText(text, bracketed));

    internal static string PasteText(string text, bool bracketed)
    {
        text = text.Replace("\r\n", "\r").Replace('\n', '\r');
        return bracketed ? TerminalKeys.PasteStart + text.Replace(TerminalKeys.PasteEnd, "") + TerminalKeys.PasteEnd : text;
    }

    /// <summary>
    /// Holds the CLI's terminal at <paramref name="cols"/> x <paramref name="rows"/> (1–4000 x 1–1000), for while BoosterAI's view is
    /// the surface the user sees; the tab's own window size changes wait until <see cref="ReleaseSize"/>.
    /// </summary>
    public void SetSize(int cols, int rows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cols, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cols, 4000);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, 1000);
        Queue(string.Create(CultureInfo.InvariantCulture, $"size {cols} {rows}"), size: true);
    }

    /// <summary>Gives the CLI the tab terminal's own size again.</summary>
    public void ReleaseSize() => Queue("size release", size: true);

    /// <summary>
    /// Asks the CLI to draw its whole screen again (its width is bumped by one column for 0.2 s); the token returned comes back in the
    /// header once bs_pty took the request, with the offset the drawing starts at (<see cref="RedrawStart"/>).
    /// </summary>
    public string RequestRedraw()
    {
        var token = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4));
        Queue("redraw " + token, size: false);
        return token;
    }

    /// <summary>
    /// An "alive" line, which bs_pty ignores but which keeps it looking for tabN.term every 0.02 s instead of every 0.5 s (it slows
    /// down 30 s after it last found the file, #385): a view that is open writes it every 20 s, so the first key after a pause is quick too.
    /// </summary>
    public void KeepAlive() => Queue("alive", size: false);

    // One attempt on a dedicated, short-lived mirror. Never queue a retry behind human input.
    internal bool TryNotify(MirrorPosition at, long since, string file, string sender, string token, string prompt)
    {
        var data = Convert.ToBase64String(Encoding.UTF8.GetBytes(prompt));
        lock (_gate)
        {
            if (_pending.Count != 0 || _disposed) return false;
            _pending.Add((FormattableString.Invariant($"notify {at.Stream} {at.Offset} {since} {file} {sender} {token} {data}"), null, false));
            try { return TryWrite(); }
            finally { _pending.Clear(); }
        }
    }

    /// <summary>Whether something waits to be written to tabN.term.</summary>
    public bool Pending { get { lock (_gate) return _pending.Count > 0; } }

    /// <summary>Writes what is pending if tabN.term is free; true when nothing is left.</summary>
    public bool Flush() { lock (_gate) return FlushLocked(); }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _retry?.Dispose();
            _retry = null;
        }
        CloseReader();
    }

    private void Queue(string line, bool size)
    {
        lock (_gate)
        {
            // A newer size replaces one not written yet, as long as nothing came in between.
            if (size && _pending.Count > 0 && _pending[^1].Size) _pending.RemoveAt(_pending.Count - 1);
            _pending.Add((line, null, size));
            FlushLocked();
        }
    }

    private bool FlushLocked()
    {
        if (_pending.Count == 0) return true;
        if (TryWrite())
        {
            _pending.Clear();
            return true;
        }
        var now = Environment.TickCount64;
        if (_retry is null)
        {
            _waitingSince = now;
            if (!_disposed) _retry = new Timer(_ => Retry(), null, RetryInterval, Timeout.InfiniteTimeSpan);
        }
        return false;
    }

    private void Retry()
    {
        lock (_gate)
        {
            if (_pending.Count > 0 && !TryWrite() && Environment.TickCount64 - _waitingSince < GiveUp.TotalMilliseconds)
            {
                _retry?.Change(RetryInterval, Timeout.InfiniteTimeSpan);
                return;
            }
            _pending.Clear();
            _retry?.Dispose();
            _retry = null;
        }
    }

    private bool TryWrite()
    {
        if (!ReserveWrite()) return false;
        try { return TryWriteLocked(); }
        finally { ReleaseWrite(); }
    }

    private bool TryWriteLocked()
    {
        if (_inputStream is { } stream && ReadHeader()?.Stream != stream) return true;
        if (File.Exists(ControlPath)) return false;
        var temporary = ControlPath + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, string.Concat(_pending.Select(p => (p.Keys is { } k ? "keys " + Convert.ToBase64String(k.ToArray()) : p.Line) + "\n")));
            // bs_pty reads the file and then deletes it, so it is only created while absent: nothing written is ever lost.
            File.Move(temporary, ControlPath, overwrite: false);
            if (_retry is not null)
            {
                _retry.Dispose();
                _retry = null;
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        finally { try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    private FileStream Open() => new(_screen, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);

    // The header line last read and what it parsed to: bs_pty rewrites the line only for a new stream, size, redraw or cut, so a view
    // reading piece by piece (two header reads per piece, #502) parses it once. Replaced as a whole, so any thread sees a matching pair.
    private sealed record ParsedHeader(byte[] Line, MirrorHeader? Header);
    private volatile ParsedHeader? _header;

    private MirrorHeader? Header(FileStream file)
    {
        Span<byte> line = stackalloc byte[MirrorHeader.Length];
        file.Position = 0;
        var n = 0;
        while (n < line.Length && file.Read(line[n..]) is var got && got > 0) n += got;
        if (n != line.Length) return null;
        if (_header is { } known && line.SequenceEqual(known.Line)) return known.Header;
        var header = MirrorHeader.Parse(line);
        _header = new ParsedHeader(line.ToArray(), header);
        return header;
    }
}

/// <summary>The bytes common keys send in a terminal (xterm), for <see cref="TabMirror.SendText"/>.</summary>
public static class TerminalKeys
{
    public const string Enter = "\r", Tab = "\t", Backspace = "\u007f", Escape = "\u001b";
    public const string PasteStart = "\u001b[200~", PasteEnd = "\u001b[201~";

    /// <summary>An arrow key ('A' up, 'B' down, 'C' right, 'D' left); <paramref name="application"/>: the CLI turned on application cursor keys (ESC [?1h).</summary>
    public static string Arrow(char direction, bool application = false) =>
        direction is 'A' or 'B' or 'C' or 'D' ? (application ? "\u001bO" : "\u001b[") + direction : throw new ArgumentOutOfRangeException(nameof(direction));

    /// <summary>Ctrl plus a letter or one of @[\]^_ (Ctrl+C is "\u0003").</summary>
    public static string Ctrl(char c) =>
        char.ToUpperInvariant(c) is var u && u is >= '@' and <= '_' ? ((char)(u - '@')).ToString() : throw new ArgumentOutOfRangeException(nameof(c));
}
