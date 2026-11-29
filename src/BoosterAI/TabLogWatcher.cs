namespace BoosterAI;

/// <summary>
/// Watches a session directory for appends to its <c>tabN.log</c> files (#320), so the active-tab mark follows a focus change
/// within about <see cref="Debounce"/> instead of waiting for the next 2-second poll. It is no polling loop: the file system
/// reports changes, one one-shot timer per changed tab fires <paramref name="onChanged"/> with that tab's id once the debounce
/// has passed (the first change opens the window and later ones inside it join it, so a busy log never starves the reaction),
/// and the callback reads only that tab's log tail. Disposing it stops the watcher and every pending timer.
/// </summary>
internal sealed class TabLogWatcher : IDisposable
{
    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(100);

    private readonly FileSystemWatcher _watcher;
    private readonly Action<string> _onChanged;
    private readonly TimeSpan _debounce;
    private readonly Dictionary<string, Timer> _pending = new(StringComparer.Ordinal);
    private bool _disposed;

    private TabLogWatcher(string directory, TimeSpan debounce, Action<string> onChanged)
    {
        _debounce = debounce;
        _onChanged = onChanged;
        _watcher = new FileSystemWatcher(directory, "tab*.log")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            IncludeSubdirectories = false,
        };
        _watcher.Changed += (_, e) => Notify(e.Name);
        _watcher.Created += (_, e) => Notify(e.Name);
        _watcher.Renamed += (_, e) => Notify(e.Name);
        _watcher.Error += (_, _) => { /* the 2-second poll stays the fallback */ };
        _watcher.EnableRaisingEvents = true;
    }

    /// <summary>A started watcher, or null when the directory cannot be watched (the poll alone then keeps the mark).</summary>
    public static TabLogWatcher? TryStart(string directory, TimeSpan debounce, Action<string> onChanged)
    {
        try { return new TabLogWatcher(directory, debounce, onChanged); }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException or InvalidOperationException)
        { return null; }
    }

    /// <summary>A change to file <paramref name="fileName"/>: schedules that tab's reaction unless one is already waiting.</summary>
    internal void Notify(string? fileName)
    {
        if (fileName is null || !fileName.EndsWith(".log", StringComparison.Ordinal)) return;
        var id = Path.GetFileNameWithoutExtension(fileName);
        lock (_pending)
        {
            if (_disposed || _pending.ContainsKey(id)) return;
            _pending[id] = new Timer(_ => Fire(id), null, _debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void Fire(string id)
    {
        lock (_pending)
        {
            if (_disposed) return;
            if (_pending.Remove(id, out var timer)) timer.Dispose();
        }
        try { _onChanged(id); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException) { /* the next change or poll retries */ }
    }

    public void Dispose()
    {
        lock (_pending)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var timer in _pending.Values) timer.Dispose();
            _pending.Clear();
        }
        _watcher.Dispose();
    }
}
