using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using MiniPty;

namespace BoosterAI;

internal enum PaneShell { WSL, CMD, PowerShell, Bash }

/// <summary>A pane owns its PTY and a single ordered input stream until switched or closed.</summary>
internal sealed class PaneShellSession : IDisposable
{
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
    private bool _disposed;
    internal bool Ended { get; private set; }
    internal int? ExitCode { get; private set; }
    internal int ProcessId => _console?.ProcessId ?? _relay!.Id;

    private PaneShellSession(PtySession? console, Process? relay)
    {
        _console = console;
        _relay = relay;
        _input = console?.Input ?? relay!.StandardInput.BaseStream;
        _output = console?.Output ?? relay!.StandardOutput.BaseStream;
        _writer = WriteLoop();
        relay?.BeginErrorReadLine();
    }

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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writes.Writer.TryComplete();
        _stop.Cancel();
        if (_console is not null)
        {
            ExitCode = _console.ExitCode;
            _console.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        if (_relay is not null)
        {
            // EOF lets the Linux subreaper terminate and reap every job, also behind wsl.exe.
            _input.Close();
            _output.Close();
            if (!_relay.WaitForExit(3000))
            {
                _relay.Kill(entireProcessTree: true);
                _relay.WaitForExit();
            }
            ExitCode = _relay.ExitCode;
            _relay.Dispose();
        }
        _writer.GetAwaiter().GetResult();
        if (_read is not null)
            try { _read.GetAwaiter().GetResult(); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        _stop.Dispose();
    }
}
