using System.IO.Pipes;
using Xunit;

namespace BoosterAI.Tests;

public sealed class SingleInstanceTests
{
    // Every wait here is for something that should happen; a loaded machine may schedule it late, so the bound
    // only limits a real hang (#701).
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    [Fact]
    public void SecondLaunchActivatesOwnerWithoutAnotherInstance()
    {
        using var owner = new Owner();
        var activated = new ManualResetEventSlim();
        owner.Instance.RegisterActivation(activated.Set);
        using var second = SingleInstance.Enter(true, owner.Key);
        Assert.Null(second);
        Assert.True(activated.Wait(Generous));
    }

    [Fact]
    public void EarlyLaunchIsQueuedUntilWindowReady()
    {
        using var owner = new Owner();
        using var second = SingleInstance.Enter(true, owner.Key);
        Assert.Null(second);
        var count = 0;
        owner.Instance.RegisterActivation(() => Interlocked.Increment(ref count));
        Assert.Equal(1, count);
    }

    [Fact]
    public void BackgroundLaunchDoesNotRestoreOwner()
    {
        using var owner = new Owner();
        using var second = SingleInstance.Enter(false, owner.Key);
        Assert.Null(second);
        var count = 0;
        owner.Instance.RegisterActivation(() => Interlocked.Increment(ref count));
        Assert.Equal(0, count);
    }

    [Fact]
    public void QuestionLaunchActivatesAndOpensTheQuestion()
    {
        using var owner = new Owner();
        var activated = new ManualResetEventSlim();
        var question = new ManualResetEventSlim();
        owner.Instance.RegisterActivation(activated.Set);
        owner.Instance.RegisterQuestion(question.Set);
        using var second = SingleInstance.Enter(true, owner.Key, question: true);
        Assert.Null(second);
        Assert.True(activated.Wait(Generous));
        Assert.True(question.Wait(Generous));

        // A plain launch only activates; an early question waits for the window.
        using var plainOwner = new Owner();
        var opened = 0;
        plainOwner.Instance.RegisterQuestion(() => Interlocked.Increment(ref opened));
        using (SingleInstance.Enter(true, plainOwner.Key)) { }
        Assert.Equal(0, opened);
        using var earlyOwner = new Owner();
        using (SingleInstance.Enter(true, earlyOwner.Key, question: true)) { }
        earlyOwner.Instance.RegisterQuestion(() => Interlocked.Increment(ref opened));
        Assert.Equal(1, opened);
    }

    [Fact]
    public void OwnerExitReleasesGuardAndStopsListener()
    {
        var key = Guid.NewGuid().ToString("N");
        using (var first = new Owner(key)) Assert.NotNull(first.Instance);
        using var next = new Owner(key);
        Assert.NotNull(next.Instance);
    }

    [Fact]
    public void AbandonedOwnerAllowsRecovery()
    {
        var key = Guid.NewGuid().ToString("N");
        Mutex? abandoned = null;
        var thread = new Thread(() =>
        {
            abandoned = new Mutex(false, SingleInstance.MutexName("BoosterAI.GUI." + key));
            Assert.True(abandoned.WaitOne(0));
            // Simulate a crash: the owning thread exits without releasing the mutex.
        });
        thread.Start();
        Assert.True(thread.Join(Generous));
        try
        {
            using var recovered = SingleInstance.Enter(false, key);
            Assert.NotNull(recovered);
        }
        finally { abandoned?.Dispose(); }
    }

    [Fact]
    public void SilentClientDoesNotBlockTheNextLaunch()
    {
        using var owner = new Owner();
        using var silent = new NamedPipeClientStream(".", SingleInstance.PipeName("BoosterAI.GUI." + owner.Key), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        silent.Connect(3000);
        var pid = new byte[4];
        silent.ReadExactly(pid);
        using var second = SingleInstance.Enter(true, owner.Key);
        Assert.Null(second);
        var activated = false;
        owner.Instance.RegisterActivation(() => activated = true);
        Assert.True(activated);
    }

    [Fact]
    public void SlowClientIsStillServedAndDoesNotBlockTheNextLaunch()
    {
        // A launch counts a request it managed to write as delivered (#332), so the GUI must not drop a client that is slow
        // to write, as a loaded machine can be; it once gave up after 2 s and the activation was lost (#710). Meanwhile
        // another launch must get through.
        using var owner = new Owner();
        var count = 0;
        owner.Instance.RegisterActivation(() => Interlocked.Increment(ref count));
        using var slow = new NamedPipeClientStream(".", SingleInstance.PipeName("BoosterAI.GUI." + owner.Key), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        slow.Connect((int)Generous.TotalMilliseconds);
        var pid = new byte[4];
        slow.ReadExactly(pid);
        using (var second = SingleInstance.Enter(true, owner.Key)) Assert.Null(second);
        Assert.Equal(1, Volatile.Read(ref count));
        Thread.Sleep(TimeSpan.FromSeconds(3));
        slow.Write([1]);
        var ack = new byte[1];
        slow.ReadExactly(ack);
        Assert.Equal(1, ack[0]);
        Assert.Equal(2, Volatile.Read(ref count));
    }

    [Fact]
    public void ConcurrentLaunchesAllNotifyTheSameOwner()
    {
        using var owner = new Owner();
        var count = 0;
        owner.Instance.RegisterActivation(() => Interlocked.Increment(ref count));
        // Each launch is its own thread, as each is its own process in real use (#332). Enter blocks while it notifies the
        // owner; eight of those on thread-pool threads (Task.Run) starved the pool that the owner's async listener and the
        // other tests of a parallel run need, so on Windows under load the launches timed out or delayed unrelated tests.
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var launches = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
        {
            try
            {
                using var other = SingleInstance.Enter(true, owner.Key);
                Assert.Null(other);
            }
            catch (Exception e) { errors.Enqueue(e); }
        }) { IsBackground = true }).ToList();
        launches.ForEach(t => t.Start());
        var deadline = DateTime.UtcNow + Generous;
        foreach (var t in launches) Assert.True(t.Join(Max(deadline - DateTime.UtcNow, TimeSpan.Zero)), "a launch did not finish within 30 s");
        Assert.Empty(errors);
        Assert.Equal(8, count);

        static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
    }

    [Fact]
    public void UnresponsiveLiveOwnerNeverPermitsAnotherGui()
    {
        var key = Guid.NewGuid().ToString("N");
        using var ready = new ManualResetEventSlim();
        using var stop = new ManualResetEventSlim();
        var owner = new Thread(() =>
        {
            using var mutex = new Mutex(false, SingleInstance.MutexName("BoosterAI.GUI." + key));
            mutex.WaitOne();
            try { ready.Set(); stop.Wait(); }
            finally { mutex.ReleaseMutex(); }
        });
        owner.Start();
        try
        {
            Assert.True(ready.Wait(Generous));
            Assert.Throws<IOException>(() => SingleInstance.Enter(true, key));
        }
        finally { stop.Set(); Assert.True(owner.Join(Generous)); }
    }

    [Fact]
    public void UserIdentityIsStableAndDoesNotExposeItsContents()
    {
        Assert.Equal(SingleInstance.UserKey, SingleInstance.UserKey);
        Assert.Equal(64, SingleInstance.UserKey.Length);
        Assert.All(SingleInstance.UserKey, c => Assert.True(char.IsAsciiHexDigit(c)));
    }

    private sealed class Owner : IDisposable
    {
        private readonly ManualResetEventSlim _exit = new();
        private readonly ManualResetEventSlim _ready = new();
        private Exception? _error;
        private readonly Thread _thread;
        public string Key { get; }
        public SingleInstance Instance { get; private set; } = null!;

        public Owner(string? key = null)
        {
            Key = key ?? Guid.NewGuid().ToString("N");

            _thread = new Thread(() =>
            {
                try
                {
                    using var instance = SingleInstance.Enter(false, Key);
                    Instance = instance ?? throw new InvalidOperationException("The test owner did not acquire the guard.");
                    _ready.Set();
                    _exit.Wait();
                }
                catch (Exception e) { _error = e; _ready.Set(); }
            });
            _thread.IsBackground = true;
            _thread.Start();
            Assert.True(_ready.Wait(Generous));
            if (_error is not null) throw _error;
        }

        public void Dispose()
        {
            _exit.Set();
            Assert.True(_thread.Join(Generous), "Instance listener did not stop.");
            _exit.Dispose();
            _ready.Dispose();
            if (_error is not null) throw _error;
        }
    }
}
