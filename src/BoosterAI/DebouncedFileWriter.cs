namespace BoosterAI;

/// <summary>
/// Writes a small state file off the caller's thread (#496): <see cref="Schedule"/> only marks it dirty and arms a one-shot timer, the
/// timer writes the latest snapshot after <c>delay</c> on a pool thread, and <see cref="Flush"/> (also on dispose, and at app exit)
/// writes any pending change at once. Writes are serialised by one lock and each serialises the state when it runs, so a newer snapshot
/// is never overwritten by an older one; the file is written beside and moved over, so a crash never leaves half a file.
/// </summary>
internal sealed class DebouncedFileWriter : IDisposable
{
    public static readonly TimeSpan DefaultDelay = TimeSpan.FromSeconds(8);

    private readonly string _file;
    private readonly Func<string> _snapshot;
    private readonly TimeSpan _delay;
    private readonly object _gate = new();
    private readonly object _writeLock = new();
    private Timer? _timer;
    private bool _dirty, _disposed;

    /// <summary>Raised after every attempted write (tests wait for it instead of sleeping).</summary>
    public event Action? Written;

    /// <param name="snapshot">Serialises the current state; it must take the owner's own lock.</param>
    public DebouncedFileWriter(string file, Func<string> snapshot, TimeSpan? delay = null)
    {
        (_file, _snapshot, _delay) = (file, snapshot, delay ?? DefaultDelay);
    }

    /// <summary>Marks the state changed; returns at once without file access.</summary>
    public void Schedule()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _dirty = true;
            _timer ??= new Timer(_ => Flush(), null, _delay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Writes now when something changed since the last write; waits for a write already running.</summary>
    public void Flush()
    {
        lock (_writeLock)
        {
            lock (_gate)
            {
                _timer?.Dispose();
                _timer = null;
                if (!_dirty) return;
                _dirty = false;
            }
            try
            {
                var json = _snapshot();
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                var temp = _file + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, _file, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Written?.Invoke();
        }
    }

    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; }
        Flush();
        lock (_gate) _disposed = true;
    }
}
