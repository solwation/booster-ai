using BoosterAI;
using Xunit;

/// <summary>Usage history and limit levels are written off the caller's thread, later, and always on dispose or flush (#496).</summary>
public class DebouncedWriteTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Directory.CreateTempSubdirectory("booster-debounce-").FullName;
    private string File_(string name) => Path.Combine(_dir, name);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static AccountLimits Reading(double five, DateTimeOffset at) =>
        new(new LimitWindow(five, at.AddHours(5)), new LimitWindow(40, at.AddDays(3)), null, at);

    private static async Task WrittenWithin(Action<Action> subscribe, Action trigger)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        subscribe(() => done.TrySetResult());
        trigger();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void RecordAndObserveWriteNothingOnTheCallersThread()
    {
        var historyFile = File_("history.json");
        var levelsFile = File_("levels.json");
        using var history = new UsageHistory(historyFile, TimeSpan.FromHours(1));
        using var levels = new LimitAnimations(levelsFile, TimeSpan.FromHours(1));
        Assert.True(history.Record("claude", "", Reading(10, T0), T0));
        history.MarkStart("claude", "", T0);
        levels.Observe("k", 50, T0);
        Assert.False(File.Exists(historyFile));
        Assert.False(File.Exists(levelsFile));
    }

    [Fact]
    public async Task TheFileIsWrittenAfterTheDelayWithoutAFlush()
    {
        var file = File_("history.json");
        using var history = new UsageHistory(file, TimeSpan.FromMilliseconds(30));
        await WrittenWithin(a => history.Written += a, () => history.Record("claude", "", Reading(10, T0), T0));
        Assert.Single(new UsageHistory(file).Series("claude", "")!.Samples);

        var levelsFile = File_("levels.json");
        using var levels = new LimitAnimations(levelsFile, TimeSpan.FromMilliseconds(30));
        await WrittenWithin(a => levels.Written += a, () => levels.Observe("k", 50, T0));
        Assert.Contains("\"k\"", File.ReadAllText(levelsFile));
    }

    [Fact]
    public void ManyChangesGiveOneFileWithTheLatestStateAndDisposeWritesIt()
    {
        var file = File_("history.json");
        var writes = 0;
        var history = new UsageHistory(file, TimeSpan.FromHours(1));
        history.Written += () => writes++;
        for (var i = 0; i < 5; i++) history.Record("claude", "", Reading(i, T0.AddMinutes(2 * i)), T0.AddMinutes(2 * i));
        Assert.False(File.Exists(file));
        history.Dispose();
        Assert.Equal(1, writes);
        Assert.Equal(5, new UsageHistory(file).Series("claude", "")!.Samples.Count);
        Assert.False(File.Exists(file + ".tmp"));
    }

    [Fact]
    public void FlushWritesOnlyWhatChangedAndLevelsAreWrittenOnDispose()
    {
        var file = File_("levels.json");
        var levels = new LimitAnimations(file, TimeSpan.FromHours(1));
        levels.Observe("k", 50, T0);
        levels.Flush();
        var first = File.GetLastWriteTimeUtc(file);
        levels.Flush(); // nothing changed: no second write
        Assert.Equal(first, File.GetLastWriteTimeUtc(file));
        levels.Observe("k", 60, T0.AddSeconds(1));
        levels.Dispose();
        Assert.Equal(60, System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("k").GetDouble());
    }

    [Fact]
    public async Task ConcurrentChangesAndFlushesNeverLoseTheNewestSample()
    {
        var file = File_("history.json");
        var history = new UsageHistory(file, TimeSpan.FromMilliseconds(1));
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 200; i++) history.Record("claude", "", Reading(i % 100, T0.AddMinutes(2 * i)), T0.AddMinutes(2 * i));
        });
        var flusher = Task.Run(() => { for (var i = 0; i < 50; i++) history.Flush(); });
        await Task.WhenAll(writer, flusher);
        history.Dispose();
        var reloaded = new UsageHistory(file).Series("claude", "")!.Samples;
        Assert.Equal(history.Series("claude", "")!.Samples.Count, reloaded.Count);
    }
}
