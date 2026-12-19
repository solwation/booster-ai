namespace BoosterAI.Tests;

/// <summary>A clock whose timers fire only when the test says so.</summary>
internal sealed class ManualDeadline : TimeProvider
{
    private readonly List<(TimerCallback Callback, object? State)> _timers = [];
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    { lock (_timers) _timers.Add((callback, state)); return new Timer(); }
    public void Expire()
    {
        (TimerCallback Callback, object? State)[] due;
        lock (_timers) due = [.. _timers];
        foreach (var (callback, state) in due) callback(state);
    }
    private sealed class Timer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
