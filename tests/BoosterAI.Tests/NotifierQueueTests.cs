using BoosterAI;
using Xunit;

/// <summary>#499: notifications are posted from one background queue; these tests swap the global post seam, so they run alone.</summary>
[CollectionDefinition(NotifierQueueTests.Name, DisableParallelization = true)]
public class NotifierQueueCollection { }

[Collection(NotifierQueueTests.Name)]
public class NotifierQueueTests : IDisposable
{
    public const string Name = "Notifier queue";
    private readonly Action<string, string, bool> _post = Notifier.Post;
    private readonly Func<bool> _register = Notifier.RegisterWrite;

    // The test runner waits for earlier tests, but their queued notifications can still be running.
    public NotifierQueueTests() => Assert.True(Notifier.WaitIdle());

    public void Dispose()
    {
        Assert.True(Notifier.WaitIdle());
        Notifier.Post = _post;
        Notifier.RegisterWrite = _register;
    }

    [Fact]
    public void ShowReturnsBeforeASlowPlatformCallCompletes()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var done = 0;
        Notifier.Post = (_, _, _) => { started.Set(); release.Wait(); Interlocked.Increment(ref done); };

        Notifier.Show("T", "B");

        Assert.Equal(0, Volatile.Read(ref done));
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, Volatile.Read(ref done));
        release.Set();
        Assert.True(Notifier.WaitIdle());
        Assert.Equal(1, done);
    }

    [Fact]
    public void NotificationsArriveInOrderWithTheirContent()
    {
        var seen = new List<(string, string, bool)>();
        Notifier.Post = (t, b, q) => { Thread.Sleep(t == "1" ? 50 : 0); lock (seen) seen.Add((t, b, q)); };

        Notifier.Show("1", "a", openQuestion: true);
        Notifier.Show("2", "b");
        Notifier.Show("3", "c", openQuestion: true);

        Assert.True(Notifier.WaitIdle());
        Assert.Equal([("1", "a", true), ("2", "b", false), ("3", "c", true)], seen);
    }

    [Fact]
    public void AFailingPostDoesNotStopLaterNotifications()
    {
        var seen = new List<string>();
        Notifier.Post = (t, _, _) => { if (t == "bad") throw new InvalidOperationException(); lock (seen) seen.Add(t); };

        Notifier.Show("bad", "x");
        Notifier.Show("good", "y");

        Assert.True(Notifier.WaitIdle());
        Assert.Equal(["good"], seen);
    }

    [Fact]
    public void RegisterRunsOnceForSeveralNotifications()
    {
        // EnsureRegistered is what the Windows toast path calls per notification; the cached outcome is per process.
        var calls = 0;
        Notifier.RegisterWrite = () => { Interlocked.Increment(ref calls); return true; };
        typeof(Notifier).GetField("_registered", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, null);
        Notifier.Post = (_, _, _) => Notifier.EnsureRegistered();

        for (var i = 0; i < 5; i++) Notifier.Show("T", i.ToString());

        Assert.True(Notifier.WaitIdle());
        Assert.Equal(1, calls);
    }
}
