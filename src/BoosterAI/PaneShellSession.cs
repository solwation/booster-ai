using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using MiniPty;

namespace BoosterAI;

internal enum PaneShell { WSL, CMD, PowerShell, Bash }

/// <summary>
/// A pane owns its PTY and a single ordered input stream until switched or closed. Closing stops reading at once and
/// waits for (or kills) the process tree in the background (#506); app exit joins those closes with <see cref="CloseAll()"/>.
/// </summary>
internal sealed class PaneShellSession : IDisposable
{
    /// <summary>How long a closing relay gets to end its jobs after EOF before its tree is killed.</summary>
    internal static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(3);
    /// <summary>How long app exit waits for closing panes before it kills what is left.</summary>
    internal static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(1);

    // Every session from start until its close has finished, so app exit can leave no process behind.
    private static readonly HashSet<PaneShellSession> Open = [];

    internal static IReadOnlyList<PaneShell> Choices => OperatingSystem.IsWindows()
        ? [PaneShell.WSL, PaneShell.CMD, PaneShell.PowerShell] : [PaneShell.Bash];

    private readonly PtySession? _console;
    private readonly Process? _relay;
    private readonly Stream _input, _output;
    private readonly Channel<byte[]> _writes = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true, SingleWriter = true });
    private readonly byte[] _buffer = new byte[16384];
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _writer;
    private Task<int>? _read;
    private int _queued;
    private readonly object _gate = new();
    private readonly int _processId;
    private bool _disposed, _released;
    private Task _closed = Task.CompletedTask;
    internal bool Ended { get; private set; }
    /// <summary>Known once <see cref="Closed"/> has completed.</summary>
    internal int? ExitCode { get; private set; }
    internal int ProcessId => _processId;
    /// <summary>Completes when a disposed session's process has ended and its streams are released; never faults.</summary>
    internal Task Closed => _closed;

    private PaneShellSession(PtySession? console, Process? relay)
    {
        _console = console;
        _relay = relay;
        _input = console?.Input ?? relay!.StandardInput.BaseStream;
        _output = console?.Output ?? relay!.StandardOutput.BaseStream;
        _processId = console?.ProcessId ?? relay!.Id;
        _writer = WriteLoop();
        relay?.BeginErrorReadLine();
        lock (Open) Open.Add(this);
    }

    /// <summary>A session over an already started relay process (tests use one that ignores EOF).</summary>
    internal static PaneShellSession ForRelay(Process relay) => new(null, relay);

    internal static PaneShellSession Start(PaneShell shell, string distro)
    {
        if (!Choices.Contains(shell)) throw new PlatformNotSupportedException();
        if (shell is PaneShell.CMD or PaneShell.PowerShell)
        {
            var executable = shell == PaneShell.CMD ? "cmd.exe" : @"WindowsPowerShell\v1.0\powershell.exe";
            var native = Pty.Start(new PtyStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, executable),
                Arguments = shell == PaneShell.CMD ? ["/d"] : ["-NoLogo"],
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                KillProcessTree = true,
                Size = new PtySize(80, 24),
            });
            return new PaneShellSession(native, null);
        }

        using var resource = typeof(PaneShellSession).Assembly.GetManifestResourceStream("pane-shell.py")!;
        using var script = new StreamReader(resource);
        // Keep the WSL executable's argv free of multiline Windows quoting.
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(script.ReadToEnd()));
        string[] python = ["-I", "-c", $"exec(__import__('base64').b64decode('{encoded}'))",
            shell == PaneShell.WSL ? "wsl" : "bash"];
        var info = shell == PaneShell.WSL
            ? Prerequisites.Hidden(Path.Combine(Environment.SystemDirectory, "wsl.exe"), WslArguments(distro, python))
            : Prerequisites.Hidden("/usr/bin/python3", python);
        var relay = Process.Start(info) ?? throw new IOException("Cannot start shell PTY");
        return new PaneShellSession(null, relay);
    }

    internal static string[] WslArguments(string distro, string[] python) =>
        ["-d", distro, "--cd", "~", "--exec", "/usr/bin/python3", .. python];

    // One outstanding read provides bounded backpressure, even when the UI is hidden or output is continuous.
    // With a budget (#502) it plays read by read while the budget has time left, always one read; true: it stopped with a read waiting.
    internal bool Poll(TerminalEmulator emulator, PlayBudget? budget = null)
    {
        if (Ended || _disposed) return false;
        try
        {
            for (var bytes = 0; ;)
            {
                _read ??= _output.ReadAsync(_buffer.AsMemory(), _stop.Token).AsTask();
                if (!_read.IsCompleted) break;
                if (bytes > 0 && (bytes >= TerminalViewModel.MaxPerPoll || budget is { Left: false })) return true;
                var count = _read.GetAwaiter().GetResult();
                _read = null;
                if (count == 0) { Ended = true; break; }
                emulator.Feed(_buffer.AsSpan(0, count));
                bytes += count;
            }
        }
        catch (IOException) { Ended = true; }
        return false;
    }

    internal bool Send(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > TabMirror.MaxPending) return false;
        var data = Encoding.UTF8.GetBytes(text);
        return Enqueue(_relay is null ? data : Encoding.ASCII.GetBytes("input " + Convert.ToBase64String(data) + "\n"));
    }

    internal void Resize(int cols, int rows)
    {
        if (_disposed || Ended) return;
        if (_console is not null) _console.Resize(new PtySize(cols, rows));
        else Enqueue(Encoding.ASCII.GetBytes(FormattableString.Invariant($"size {cols} {rows}\n")));
    }

    private bool Enqueue(byte[] data)
    {
        if (_disposed || Ended || _writer.IsCompleted || Volatile.Read(ref _queued) + data.Length > 2 * TabMirror.MaxPending) return false;
        Interlocked.Add(ref _queued, data.Length);
        return _writes.Writer.TryWrite(data);
    }

    private async Task WriteLoop()
    {
        try
        {
            await foreach (var bytes in _writes.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                await _input.WriteAsync(bytes, _stop.Token).ConfigureAwait(false);
                Interlocked.Add(ref _queued, -bytes.Length);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
    }

    /// <summary>
    /// Stops reading and writing at once, so a closed pane never feeds an emulator again, and hands the wait for the
    /// process tree to the background: the UI thread never waits for a relay that is slow to end (#506).
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writes.Writer.TryComplete();
        _stop.Cancel();
        // Observed here: a failing close must not fault app exit's join.
        _closed = Task.Run(Teardown).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    private async Task Teardown()
    {
        try
        {
            if (_console is not null)
            {
                ExitCode = _console.ExitCode;
                await _console.DisposeAsync().ConfigureAwait(false);
            }
            if (_relay is not null)
            {
                // EOF lets the Linux subreaper terminate and reap every job, also behind wsl.exe.
                _input.Close();
                _output.Close();
                using (var wait = new CancellationTokenSource(CloseWait))
                    try { await _relay.WaitForExitAsync(wait.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { Kill(); }
                await _relay.WaitForExitAsync().ConfigureAwait(false);
                lock (_gate)
                {
                    ExitCode = _relay.ExitCode;
                    _released = true;
                    _relay.Dispose();
                }
            }
            await _writer.ConfigureAwait(false);
            if (_read is not null)
                try { await _read.ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
            _stop.Dispose();
        }
        finally { lock (Open) Open.Remove(this); }
    }

    /// <summary>Kills the session's whole process tree unless its close already released the process.</summary>
    private void Kill()
    {
        lock (_gate)
        {
            if (_released) return;
            try
            {
                if (_relay is not null)
                {
                    if (OperatingSystem.IsLinux() && !_relay.HasExited && File.Exists($"/proc/{_processId}/task/{_processId}/children"))
                        KillTreeOnLinux(_processId);
                    else _relay.Kill(entireProcessTree: true);
                }
                else
                {
                    using var process = Process.GetProcessById(_processId);
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception) { }
        }
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SendSignal(int pid, int signal);

    /// <summary>
    /// Kills a Linux process tree by following each process's own child list, a few /proc reads per process.
    /// <see cref="Process.Kill(bool)"/> lists every process on the machine several times per process in the tree; on a
    /// loaded machine that took seconds per pane, and app exit kills its panes one after the other (#680).
    /// </summary>
    private static void KillTreeOnLinux(int pid)
    {
        const int sigkill = 9, sigstop = 19;
        // Stopped first, like Process.Kill(true): it can neither start a child nor exit and orphan one before the kill.
        if (SendSignal(pid, sigstop) != 0) return;
        var children = new List<int>();
        try
        {
            foreach (var task in Directory.EnumerateDirectories($"/proc/{pid}/task"))
                foreach (var child in File.ReadAllText(Path.Combine(task, "children")).Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (int.TryParse(child, out var id)) children.Add(id);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        SendSignal(pid, sigkill);
        foreach (var child in children) KillTreeOnLinux(child);
    }

    /// <summary>
    /// App exit: closes every pane still open, waits up to <see cref="ExitWait"/> for every close still running and
    /// kills the trees that are left, so no shell outlives the app.
    /// </summary>
    internal static void CloseAll()
    {
        PaneShellSession[] open;
        lock (Open) open = [.. Open];
        CloseAll(open, ExitWait);
    }

    internal static void CloseAll(IReadOnlyCollection<PaneShellSession> sessions, TimeSpan wait)
    {
        foreach (var session in sessions) session.Dispose();
        var closes = sessions.Select(s => s.Closed).ToArray();
        if (Task.WaitAll(closes, wait)) return;
        foreach (var session in sessions)
            if (!session.Closed.IsCompleted) session.Kill();
        Task.WaitAll(closes, wait);
    }
}
