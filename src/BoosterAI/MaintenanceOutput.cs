using System.Text;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>Bounded terminal-like text per stream. ANSI sequences may span reads; CR replaces the current line.</summary>
internal sealed class MaintenanceOutput
{
    internal const int StreamLimit = 24 * 1024;
    internal const string Truncated = "[… earlier output omitted …]";
    private readonly object _gate = new();
    private readonly StreamText _stdout = new(), _stderr = new();
    private string _aptError = "";
    internal void Append(string text, bool error)
    {
        lock (_gate)
        {
            var stream = error ? _stderr : _stdout;
            stream.Append(text);
            // Retain a diagnostic even if a huge stream later rolls it out of the visible tail.
            if (Priority(stream.Diagnostic) >= Priority(_aptError)) _aptError = stream.Diagnostic;
        }
    }
    private static int Priority(string value) => value.StartsWith("E:") || value.StartsWith("Err:") ? 2 : value.Length > 0 ? 1 : 0;
    internal string Snapshot()
    {
        lock (_gate)
        {
            var output = _stdout.Text;
            if (_stderr.Text.Length > 0) output += (output.Length > 0 ? "\n" : "") + "[stderr]\n" + _stderr.Text;
            if (_aptError.Length > 0 && !output.Contains(_aptError)) output = _aptError + "\n" + output;
            return output;
        }
    }
    private sealed class StreamText
    {
        private readonly StringBuilder _text = new();
        private int _escape, _lineStart;
        private bool _cr, _truncated;
        internal string Diagnostic { get; private set; } = "";
        internal string Text => (_truncated ? Truncated + "\n" : "") + _text;
        internal void Append(string chunk)
        {
            foreach (var c in chunk)
            {
                if (_escape != 0)
                {
                    if (_escape == 1) _escape = c == '[' ? 2 : c == ']' ? 3 : 0;
                    else if (_escape == 2 && c is >= '@' and <= '~') _escape = 0;
                    else if (_escape == 3 && c == '\a' || _escape == 4 && c == '\\') _escape = 0;
                    else if (_escape == 3 && c == '\x1b') _escape = 4;
                    else if (_escape == 4) _escape = 3;
                    continue;
                }
                if (c == '\x1b') { _escape = 1; continue; }
                if (c is '\0' or '\uFEFF') continue;
                if (c == '\r') { _cr = true; continue; }
                if (_cr)
                {
                    if (c != '\n') _text.Length = _lineStart;
                    _cr = false;
                }
                if (c == '\b') { if (_text.Length > _lineStart) _text.Length--; continue; }
                if (char.IsControl(c) && c is not '\n' and not '\t') continue;
                _text.Append(c);
                if (c == '\n' || _text.Length - _lineStart == 1000)
                {
                    var line = _text.ToString(_lineStart, Math.Min(1000, _text.Length - _lineStart)).TrimEnd('\n');
                    if ((line.StartsWith("E:") || line.StartsWith("W:") || line.StartsWith("Err:")) && Priority(line) >= Priority(Diagnostic)) Diagnostic = line;
                }
                if (c == '\n') _lineStart = _text.Length;
                if (_text.Length > StreamLimit)
                {
                    var remove = Math.Min(4096, _text.Length);
                    _text.Remove(0, remove); _lineStart = Math.Max(0, _lineStart - remove); _truncated = true;
                }
            }
        }
    }
}

/// <summary>Stream callbacks only update bounded memory; one UI timer publishes at most five times a second.</summary>
public sealed class MaintenanceProgress : Observable, IDisposable
{
    private MaintenanceOutput _buffer = new(), _phaseBuffer = new();
    private bool _aptPackages;
    private DispatcherTimer? _timer;
    private string _output = "", _phase = "";
    private bool _busy, _open, _disposed;
    public string Output { get => _output; private set => Set(ref _output, value); }
    public string Phase { get => _phase; private set => Set(ref _phase, value); }
    public bool IsBusy { get => _busy; private set => Set(ref _busy, value); }
    // Pinning belongs to the operation, so a reset or another DataContext cannot retain a view's stale pin.
    internal bool IsPinned { get; set; }
    public bool IsOpen
    {
        get => _open;
        set { if (!value) IsPinned = false; Set(ref _open, value); }
    }
    public bool HasOutput => Output.Length > 0;
    public bool IsVisible => IsBusy || HasOutput;
    internal void Reset()
    {
        _timer?.Stop(); _buffer = new(); _phaseBuffer = new(); _aptPackages = false;
        Output = ""; Phase = ""; IsOpen = false; IsBusy = false; Raise(nameof(HasOutput)); Raise(nameof(IsVisible));
    }
    /// <summary>Set while one confirmed run services several parts: each part's start then keeps the earlier parts' output.</summary>
    internal bool Chained { get; set; }
    internal void Start(string phase)
    {
        if (Chained && _buffer.Snapshot().Length > 0) _buffer.Append("\n", false);
        else { _buffer = new(); Output = ""; IsOpen = false; }
        IsBusy = true; SetPhase(phase); Raise(nameof(IsVisible));
        _timer?.Stop();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => Flush());
        _timer.Start();
    }
    internal void SetPhase(string phase, bool aptPackages = false)
    { if (_disposed) return; Phase = phase; _phaseBuffer = new(); _aptPackages = aptPackages; }
    internal void Append(string text, bool error)
    { if (!_disposed) { _buffer.Append(text, error); if (_aptPackages && !error) _phaseBuffer.Append(text, false); } }
    internal void Flush()
    {
        if (_disposed) return;
        Output = _buffer.Snapshot().Replace(MaintenanceOutput.Truncated, Loc.Get("maintenance.truncated"));
        if (_aptPackages)
        {
            var latest = _phaseBuffer.Snapshot().Split('\n').Reverse().FirstOrDefault(l =>
                l.StartsWith("Get:") || l.StartsWith("Unpacking ") || l.StartsWith("Setting up "));
            if (latest is not null) Phase = Loc.Get(latest.StartsWith("Get:") ? "maintenance.downloading"
                : latest.StartsWith("Unpacking ") ? "maintenance.unpacking" : "maintenance.configuring");
        }
        Raise(nameof(HasOutput)); Raise(nameof(IsVisible));
    }
    internal void Complete()
    {
        _timer?.Stop(); Flush(); IsBusy = false; Raise(nameof(IsVisible));
    }
    internal void Fake(string phase, string text, bool aptPackages = false)
    { Start(phase); SetPhase(phase, aptPackages); Append(text, false); Flush(); IsOpen = true; }
    public void Dispose() { _disposed = true; _timer?.Stop(); }
}
