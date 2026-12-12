using System.Diagnostics;

namespace BoosterAI;

/// <summary>
/// The time one timer tick may spend playing terminal output into emulators on the UI thread, shared by every pane the tick polls
/// (#502): each pane in turn gets an equal share of what is left (<see cref="Next"/>), plays piece by piece
/// (<see cref="Piece"/>) and stops when its share is used (<see cref="Left"/>); what it did not get to stays in its mirror file or
/// pipe for the next tick, in order. A pane always plays one piece, so none starves and a key's echo shows at once however much the
/// other panes write. Before, each pane played up to 512 KiB per tick: 11 to 21 ms, and four streaming panes 120 to 160 ms.
/// </summary>
public sealed class PlayBudget
{
    /// <summary>What a tick of a visible view may spend, and one of a hidden window (#505: nobody waits for a key there, and its ticks are 250 ms apart).</summary>
    public static readonly TimeSpan PerTick = TimeSpan.FromMilliseconds(6), PerHiddenTick = TimeSpan.FromMilliseconds(25);

    /// <summary>The bytes played between two looks at the clock: about half a millisecond of work, and the most a pane goes past its share.</summary>
    public const int Piece = 16 * 1024;

    private readonly Func<long> _clock;
    private long _end, _shareEnd;

    /// <param name="clock">Ticks of <see cref="Stopwatch.Frequency"/> (tests replace it).</param>
    public PlayBudget(TimeSpan? time = null, Func<long>? clock = null)
    {
        _clock = clock ?? Stopwatch.GetTimestamp;
        Restart(time ?? PerTick);
    }

    /// <summary>A new tick: the whole time again, for one pane until <see cref="Next"/> shares it.</summary>
    public void Restart(TimeSpan time)
    {
        _end = _shareEnd = _clock() + (long)(time.TotalSeconds * Stopwatch.Frequency);
    }

    /// <summary>The next pane's turn, with <paramref name="panesLeft"/> still to play (itself included): it gets that part of the time left.</summary>
    public void Next(int panesLeft)
    {
        var now = _clock();
        _shareEnd = now + Math.Max(0, _end - now) / Math.Max(1, panesLeft);
    }

    /// <summary>Whether the pane whose turn it is may play another piece.</summary>
    public bool Left => _clock() < _shareEnd;
}
