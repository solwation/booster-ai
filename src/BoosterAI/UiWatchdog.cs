using System.Diagnostics;
using System.Globalization;

namespace BoosterAI;

/// <summary>
/// The name of the work the UI thread is doing now (#612), for <see cref="UiWatchdog"/>: a tick or a poll's application sets it with
/// <see cref="Enter"/> and the scope's end puts the previous name back. Set on the UI thread only; read by the watchdog's thread.
/// Names are fixed identifiers of code paths, never user data.
/// </summary>
internal static class UiActivity
{
    private static volatile string? _current;

    /// <summary>The activity now running on the UI thread; null when none is tracked.</summary>
    internal static string? Current => _current;

    internal static Scope Enter(string name)
    {
        var previous = _current;
        _current = name;
        return new Scope(previous);
    }

    internal readonly struct Scope(string? previous) : IDisposable
    {
        public void Dispose() => _current = previous;
    }
}

/// <summary>
/// A lightweight UI-thread watchdog (#612). A background thread posts a ping to the UI thread every <see cref="Interval"/>; when the
/// answer takes longer than <see cref="Threshold"/> it appends one line to <see cref="FileName"/> next to config.json: the UTC time, the
/// delay in milliseconds and the tracked <see cref="UiActivity"/> seen while the thread was blocked. A block still going on after
/// <see cref="OngoingAfter"/> is written at once (marked <c>ongoing</c>), so a hang that Windows ends by closing the app leaves its line.
/// The file holds no personal data (no paths, names or text) and is capped at <see cref="MaxBytes"/>, the older part kept as one
/// <c>.1</c> file.
/// </summary>
internal sealed class UiWatchdog : IDisposable
{
    internal const string FileName = "ui-responsiveness.log";
    internal static readonly TimeSpan DefaultThreshold = TimeSpan.FromMilliseconds(250);
    internal const long MaxBytes = 256 * 1024;

    private readonly Action<Action> _post;
    private readonly string _file;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<string?> _activity;
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;
    private readonly string _version;
    private bool _headerWritten;
    private readonly object _writeLock = new();

    internal TimeSpan Threshold { get; }
    internal TimeSpan Interval { get; }
    internal TimeSpan OngoingAfter { get; }

    /// <param name="post">Queues work on the UI thread (the app: Dispatcher.UIThread.Post at input priority).</param>
    internal UiWatchdog(Action<Action> post, string file, TimeSpan? threshold = null, TimeSpan? interval = null, TimeSpan? ongoingAfter = null,
        Func<DateTime>? utcNow = null, string? version = null, Func<string?>? activity = null)
    {
        _post = post;
        _file = file;
        Threshold = threshold ?? DefaultThreshold;
        Interval = interval ?? TimeSpan.FromMilliseconds(500);
        OngoingAfter = ongoingAfter ?? TimeSpan.FromSeconds(3);
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _activity = activity ?? (() => UiActivity.Current);
        _version = version ?? typeof(UiWatchdog).Assembly.GetName().Version?.ToString(3) ?? "?";
        _thread = new Thread(Run) { IsBackground = true, Name = "BoosterAI UI watchdog", Priority = ThreadPriority.AboveNormal };
    }

    /// <summary>Starts the watchdog for the app's UI thread; null in screenshots and when the file cannot be placed.</summary>
    internal static UiWatchdog? StartForApp()
    {
        if (Screenshot.Active) return null;
        try
        {
            var watchdog = new UiWatchdog(work => Avalonia.Threading.Dispatcher.UIThread.Post(work, Avalonia.Threading.DispatcherPriority.Input),
                ConfigStore.FileNextToConfig(FileName));
            watchdog.Start();
            return watchdog;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    internal void Start() => _thread.Start();

    /// <summary>Lines written so far (tests).</summary>
    internal int Written { get; private set; }

    private void Run()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            using var answered = new ManualResetEventSlim();
            var sent = Stopwatch.GetTimestamp();
            try { _post(answered.Set); }
            catch (Exception) { return; } // the dispatcher has shut down
            if (!Wait(answered, Threshold, token)) return;
            if (!answered.IsSet)
            {
                // Still blocked: what the UI thread is doing now is the best guess at the cause.
                var activity = _activity();
                var ongoingLogged = false;
                while (!answered.IsSet)
                {
                    if (!Wait(answered, TimeSpan.FromMilliseconds(100), token)) return;
                    activity ??= _activity();
                    if (!ongoingLogged && !answered.IsSet && Stopwatch.GetElapsedTime(sent) >= OngoingAfter)
                    {
                        ongoingLogged = true;
                        Append(Line(Stopwatch.GetElapsedTime(sent), activity, ongoing: true));
                    }
                }
                Append(Line(Stopwatch.GetElapsedTime(sent), activity, ongoing: false));
            }
            if (token.WaitHandle.WaitOne(Interval)) return;
        }
    }

    private static bool Wait(ManualResetEventSlim answered, TimeSpan time, CancellationToken token)
    {
        try { answered.Wait(time, token); return true; }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>One log line: UTC time, delay in ms, and the activity (<c>-</c> when none was tracked).</summary>
    internal string Line(TimeSpan delay, string? activity, bool ongoing) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{_utcNow():yyyy-MM-ddTHH:mm:ss.fffZ} ui-delay-ms={(long)delay.TotalMilliseconds}{(ongoing ? " ongoing" : "")} activity={activity ?? "-"}");

    /// <summary>Appends <paramref name="line"/>, first a header with the app's version once per run; rotates past <see cref="MaxBytes"/>.</summary>
    internal void Append(string line)
    {
        lock (_writeLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                if (File.Exists(_file) && new FileInfo(_file).Length >= MaxBytes) File.Move(_file, _file + ".1", overwrite: true);
                var text = "";
                if (!_headerWritten)
                {
                    _headerWritten = true;
                    text += string.Create(CultureInfo.InvariantCulture,
                        $"{_utcNow():yyyy-MM-ddTHH:mm:ss.fffZ} run version={_version} os={(OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "other")} threshold-ms={(long)Threshold.TotalMilliseconds}\n");
                }
                File.AppendAllText(_file, text + line + "\n");
                Written++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* diagnostics only */ }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (_thread.IsAlive) _thread.Join(TimeSpan.FromSeconds(1));
    }
}
