using System.Collections.Specialized;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// One shared, slow pace for BoosterAI's decorative animations (#623): the working dot's turning arc, the boost's sparks, bolt and
/// pulsing icon, and the shimmer of hints and receipts. Avalonia's own animations step every frame of its render loop (60 per
/// second), and every step makes the whole window present a new frame: on Linux about a quarter of a core for one turning 16 px arc,
/// plus the display server's work. Here all of them step together on one timer, <see cref="FramesPerSecond"/> times a second, so
/// any number of turning arcs costs as many frames as one. Nothing steps while it cannot be seen: an animation on a hidden page, in a
/// collapsed row or in a minimized or hidden window keeps its timing but changes nothing, so it causes no frames; with none visible
/// the timer slows to <see cref="IdleInterval"/>, and it stops when no animation runs.
/// </summary>
internal static class AnimationPace
{
    public const int FramesPerSecond = 20;
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(1.0 / FramesPerSecond);
    /// <summary>The timer's pace while every running animation is out of sight: it only notices when one shows again.</summary>
    internal static readonly TimeSpan IdleInterval = TimeSpan.FromMilliseconds(250);

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static TimeSpan _origin;
    /// <summary>The animations' shared time; tests and --anim-time set their own.</summary>
    internal static Func<TimeSpan> Now { get; set; } = RealNow;

    private static TimeSpan RealNow() => Clock.Elapsed - _origin;

    /// <summary>Back to the real clock after a test set its own <see cref="Now"/>.</summary>
    internal static void UseRealClock() => Now = RealNow;

    private static readonly List<Client> Running = [];
    private static DispatcherTimer? _timer;

    /// <summary>Number of animations that run now, visible or not (tests).</summary>
    internal static int RunningCount => Running.Count;
    /// <summary>Whether the timer runs, and its current interval (tests).</summary>
    internal static TimeSpan? TimerInterval => _timer is { IsEnabled: true } t ? t.Interval : null;
    /// <summary>How many times an animation stepped (tests count frames-worth of changes with it).</summary>
    internal static long Steps { get; private set; }

    /// <summary>--anim-time: the loops' time starts at zero now, as a style animation's did when it began.</summary>
    internal static void Restart() => _origin = Clock.Elapsed;

    /// <summary>
    /// Runs <paramref name="step"/> with the shared time in seconds while <paramref name="target"/> is in a visual tree and has the
    /// class <paramref name="className"/>; when the class goes or the control leaves the tree, <paramref name="rest"/> puts it back
    /// at rest. Replaces an infinite style animation keyed on that class.
    /// </summary>
    internal static void Loop(Control target, string className, Action<double> step, Action rest)
    {
        var client = new Client(target, now => step(now.TotalSeconds));
        void Update()
        {
            var on = target.Classes.Contains(className) && target.IsAttachedToVisualTree();
            if (on) Add(client);
            else if (Remove(client)) rest();
        }
        target.Classes.CollectionChanged += (_, e) => { if (Touches(e, className)) Update(); };
        target.AttachedToVisualTree += (_, _) => Update();
        target.DetachedFromVisualTree += (_, _) => Update();
        Update();
    }

    private static bool Touches(NotifyCollectionChangedEventArgs e, string className) =>
        e.Action == NotifyCollectionChangedAction.Reset || (e.NewItems?.Contains(className) ?? false) || (e.OldItems?.Contains(className) ?? false);

    /// <summary>
    /// Runs <paramref name="step"/> with the progress from 0 to 1 over <paramref name="duration"/>, then <paramref name="done"/>.
    /// Disposing the result stops it early without calling <paramref name="done"/>.
    /// </summary>
    internal static IDisposable Once(Control target, TimeSpan duration, Action<double> step, Action done)
    {
        var start = Now();
        var client = new Client(target, now => step(Math.Clamp((now - start) / duration, 0, 1)), now => now - start >= duration, done);
        Add(client);
        return client;
    }

    /// <summary>Whether <paramref name="control"/> can be seen: shown in a shown, not minimized window.</summary>
    internal static bool Visible(Control control) =>
        control.IsEffectivelyVisible && TopLevel.GetTopLevel(control) is { IsVisible: true } top
        && top is not Window { WindowState: WindowState.Minimized };

    private static void Add(Client client)
    {
        if (Running.Contains(client)) return;
        Running.Add(client);
        // A new animation shows its first step at once, not a tick later.
        if (Visible(client.Target)) { client.Step(Now()); Steps++; }
        _timer ??= new DispatcherTimer(Interval, DispatcherPriority.Render, (_, _) => Tick());
        if (!_timer.IsEnabled) { _timer.Interval = Interval; _timer.Start(); }
    }

    private static bool Remove(Client client)
    {
        if (!Running.Remove(client)) return false;
        if (Running.Count == 0) _timer?.Stop();
        return true;
    }

    /// <summary>One step of every visible animation, all at the same moment so they share one frame (the timer's tick; tests).</summary>
    internal static void Tick()
    {
        using var uiActivity = UiActivity.Enter("animation-pace");
        var now = Now();
        var anyVisible = false;
        foreach (var client in Running.ToArray())
        {
            if (!Running.Contains(client)) continue;
            // A one-off animation that has had its time ends, seen or not.
            if (client.Finished?.Invoke(now) == true) { Remove(client); client.Done?.Invoke(); continue; }
            if (!Visible(client.Target)) continue;
            anyVisible = true;
            Steps++;
            client.Step(now);
        }
        if (_timer is null) return;
        if (NextInterval(Running.Count, anyVisible) is not { } interval) { _timer.Stop(); return; }
        if (_timer.Interval != interval) _timer.Interval = interval;
    }

    /// <summary>The timer's next interval with <paramref name="running"/> animations, any of them visible or not; null stops it.</summary>
    internal static TimeSpan? NextInterval(int running, bool anyVisible) => running == 0 ? null : anyVisible ? Interval : IdleInterval;

    /// <summary>Whether an animation of <paramref name="target"/> runs now (tests).</summary>
    internal static bool IsRunning(Control target) => Running.Any(c => ReferenceEquals(c.Target, target));

    private sealed class Client(Control target, Action<TimeSpan> step, Func<TimeSpan, bool>? finished = null, Action? done = null) : IDisposable
    {
        public Control Target { get; } = target;
        public Func<TimeSpan, bool>? Finished { get; } = finished;
        public Action? Done { get; } = done;
        public void Step(TimeSpan now) => step(now);
        public void Dispose() => Remove(this);
    }
}
