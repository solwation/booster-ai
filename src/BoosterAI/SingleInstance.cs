using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace BoosterAI;

/// <summary>Owns the GUI lifetime; helper command-line modes do not enter this guard.</summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _listener;
    private readonly object _gate = new();
    private Action? _activate;
    private Action? _openQuestion;
    private bool _pending, _pendingQuestion;

    // A stable user identity lets portable and installed copies share one GUI instance.
    internal static string UserKey { get; } = CreateUserKey();

    private static string CreateUserKey()
    {
        string identity;
        if (OperatingSystem.IsWindows())
        {
            using var user = WindowsIdentity.GetCurrent();
            identity = user.User!.Value;
        }
        else identity = Environment.UserName + "\n" + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    internal static string MutexName(string name) => OperatingSystem.IsWindows() ? @"Global\" + name : name;

    /// <summary>macOS allows a Unix socket path of at most 104 bytes (sun_path), including the terminating NUL.</summary>
    internal const int MacSocketPathLimit = 103;

    /// <summary>
    /// The pipe for <paramref name="name"/>. .NET puts a Unix pipe at $TMPDIR/CoreFxPipe_&lt;name&gt;; macOS' $TMPDIR
    /// (/var/folders/…/T/, about 49 characters) and the 64-character user key exceed the macOS socket path limit (#618),
    /// so there the name becomes a short hash of it, and a rooted path under /tmp when even that is too long. Linux and
    /// Windows keep the name, so a running older version still hears a new launch.
    /// </summary>
    internal static string PipeName(string name, bool macOS, string tempPath)
    {
        if (!macOS) return name;
        var hash = "BoosterAI." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..24];
        return Encoding.UTF8.GetByteCount(Path.Combine(tempPath, "CoreFxPipe_" + hash)) <= MacSocketPathLimit ? hash : "/tmp/" + hash;
    }

    internal static string PipeName(string name) => PipeName(name, OperatingSystem.IsMacOS(), Path.GetTempPath());

    private SingleInstance(Mutex mutex, string name)
    {
        _mutex = mutex;
        _pipeName = PipeName(name);
        // Start listening before constructing Avalonia so a simultaneous launch can already contact us.
        _listener = Task.Run(Listen);
    }

    /// <summary>Null means another GUI received the request. Only the owning thread may dispose the result.</summary>
    /// <param name="question">A status channel notification's click (#249): the running GUI also opens the open question.</param>
    internal static SingleInstance? Enter(bool activate, string? testKey = null, bool question = false)
    {
        var name = "BoosterAI.GUI." + (testKey ?? UserKey);
        var mutex = new Mutex(false, MutexName(name));
        try
        {
            if (TryOwn(mutex)) return new SingleInstance(mutex, name);
            try { Notify(name, activate, question).GetAwaiter().GetResult(); }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or TimeoutException)
            {
                // If startup crashed, the abandoned mutex permits a fresh owner. Never open a second GUI
                // just because a live owner is slow or its IPC is temporarily unavailable.
                if (TryOwn(mutex)) return new SingleInstance(mutex, name);
                throw new IOException(Loc.Get("err.instanceUnavailable"), e);
            }
            mutex.Dispose();
            return null;
        }
        catch { mutex.Dispose(); throw; }
    }

    private static bool TryOwn(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    internal void RegisterActivation(Action activate)
    {
        bool pending;
        lock (_gate)
        {
            _activate = activate;
            pending = _pending;
            _pending = false;
        }
        if (pending) activate();
    }

    /// <summary>What a notification click asks for after activation (#249): open the agent's question.</summary>
    internal void RegisterQuestion(Action openQuestion)
    {
        bool pending;
        lock (_gate)
        {
            _openQuestion = openQuestion;
            pending = _pendingQuestion;
            _pendingQuestion = false;
        }
        if (pending) openQuestion();
    }

    /// <summary>Shows the main window now, or once it has opened.</summary>
    internal void RequestActivation(bool question = false)
    {
        Action? activate, open = null;
        lock (_gate)
        {
            activate = _activate;
            if (activate is null) _pending = true;
            if (question)
            {
                open = _openQuestion;
                if (open is null) _pendingQuestion = true;
            }
        }
        activate?.Invoke();
        open?.Invoke();
    }

    /// <summary>
    /// How long the GUI waits for one client's request. A client counts a request it managed to write as delivered even
    /// when the acknowledgement is lost (#332), so the GUI must never give up on a client that may still write: this
    /// exceeds the client's whole <see cref="NotifyTimeout"/>. Clients are served concurrently, so a silent or slow client
    /// does not hold up the next launch for this long (#710).
    /// </summary>
    internal static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(30);

    /// <summary>A launch's whole deadline for reaching the GUI, from connecting to the acknowledgement.</summary>
    internal static readonly TimeSpan NotifyTimeout = TimeSpan.FromSeconds(15);

    private async Task Listen()
    {
        var exchanges = new List<Task>();
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_stop.Token);
                exchanges.RemoveAll(t => t.IsCompleted);
                exchanges.Add(Serve(pipe));
                pipe = null;
            }
            catch (OperationCanceledException) { }
            // Creating or accepting can fail transiently (all instances busy, a client that left at once). Anything escaping
            // here would end the listener for good, so a later launch could no longer reach this GUI; keep listening.
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                try { await Task.Delay(50, _stop.Token); } catch (OperationCanceledException) { }
            }
            finally { pipe?.Dispose(); }
        }
        await Task.WhenAll(exchanges);
    }

    /// <summary>One client's exchange; it owns and disposes <paramref name="pipe"/>, and a failing client ends only it.</summary>
    private async Task Serve(NamedPipeServerStream pipe)
    {
        await Task.Yield();
        using (pipe)
        {
            try
            {
                using var clientTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                clientTimeout.CancelAfter(ClientTimeout);
                var pid = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(pid, Environment.ProcessId);
                await pipe.WriteAsync(pid, clientTimeout.Token);
                var request = new byte[1];
                await pipe.ReadExactlyAsync(request, clientTimeout.Token);
                // 1 activates, 2 also opens the agent's open question (#249).
                if (request[0] is 1 or 2) RequestActivation(question: request[0] == 2);
                // Acknowledge accepted requests; an unknown request gets no acknowledgement.
                if (request[0] <= 2) await pipe.WriteAsync(new byte[] { 1 }, clientTimeout.Token);
            }
            catch (OperationCanceledException) { }
            // A client that vanishes mid-exchange surfaces as IOException, but on Unix a failed pipe Send can arrive as a
            // SocketException or ObjectDisposedException; it ends only this exchange, never the listener.
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    private static async Task Notify(string name, bool activate, bool question = false)
    {
        using var timeout = new CancellationTokenSource(NotifyTimeout);
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var sent = false;
            try
            {
                using var pipe = new NamedPipeClientStream(".", PipeName(name), PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(timeout.Token);
                var pid = new byte[4];
                await pipe.ReadExactlyAsync(pid, timeout.Token);
                // The launched process (Start menu, or the shell's protocol launch for a toast click, #269) may set the
                // foreground window under Windows' foreground lock; it passes that right to the GUI, whose Restore then
                // shows and activates the window even when it is minimized or hidden in the tray. Without it Windows only
                // flashes the taskbar button.
                if (activate && OperatingSystem.IsWindows())
                    AllowSetForegroundWindow(BinaryPrimitives.ReadInt32LittleEndian(pid));
                await pipe.WriteAsync(new byte[] { activate ? question ? (byte)2 : (byte)1 : (byte)0 }, timeout.Token);
                sent = true;
                var ack = new byte[1];
                await pipe.ReadExactlyAsync(ack, timeout.Token);
                if (ack[0] != 1) throw new IOException("Invalid BoosterAI activation response.");
                return;
            }
            // #332: the request byte reached the GUI, which acts on it before it acknowledges; only the ack was lost (on
            // Windows a concurrent launch can see the pipe end or break right after writing). Retrying would deliver the
            // request a second time and activate the window twice, so it counts as delivered.
            catch (Exception e) when (sent && e is IOException or SocketException) { return; }
            catch (Exception e) when (e is IOException or SocketException)
            {
                // Simultaneous clients may connect while the previous one is being disposed (Unix pipes).
                // Retry within the shared deadline rather than opening another GUI or losing the request.
                await Task.Delay(50, timeout.Token);
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.GetAwaiter().GetResult(); }
        finally
        {
            _stop.Dispose();
            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
