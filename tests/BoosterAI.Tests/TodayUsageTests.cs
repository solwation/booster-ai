using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// #562: today's use per quota window (percentage points since local midnight, rises only) and today's tokens, counted in a time zone
/// passed in, so the midnight boundary does not depend on the machine running the tests.
/// </summary>
public sealed class TodayUsageTests
{
    // UTC+1 without daylight saving: local midnight of 15 Dec 2026 is 23:00 UTC on the 14th.
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Test+1", TimeSpan.FromHours(1), "Test+1", "Test+1");
    private static readonly DateTimeOffset Midnight = new(2026, 12, 15, 0, 0, 0, TimeSpan.FromHours(1));
    private static readonly DateTimeOffset Now = Midnight.AddHours(14);
    private static readonly long WeekReset = Midnight.AddDays(3).ToUnixTimeSeconds();

    private static long At(double hours) => Midnight.AddHours(hours).ToUnixTimeSeconds();

    [Fact]
    public void MidnightIsTheZonesNotTheMachines()
    {
        Assert.Equal(Midnight, TodayUsage.Midnight(Now, Zone));
        // 23:30 UTC on the 14th is already 00:30 on the 15th in UTC+1.
        Assert.Equal(Midnight, TodayUsage.Midnight(new DateTimeOffset(2026, 12, 14, 23, 30, 0, TimeSpan.Zero), Zone));
        // 22:30 UTC is still the 14th there.
        Assert.Equal(Midnight.AddDays(-1), TodayUsage.Midnight(new DateTimeOffset(2026, 12, 14, 22, 30, 0, TimeSpan.Zero), Zone));
    }

    [Fact]
    public void CountsTheRiseSinceTheReadingBeforeMidnight()
    {
        UsageSample[] samples =
        [
            new(At(-30), W: 10, Wr: WeekReset), // too old to be the level at midnight, and not needed
            new(At(-2), W: 40, Wr: WeekReset),  // the level at midnight
            new(At(1), W: 45, Wr: WeekReset),
            new(At(9), W: 52, Wr: WeekReset),
            new(At(13), W: 58.4, Wr: WeekReset),
            new(At(15), W: 70, Wr: WeekReset), // after now: not counted
        ];
        var today = TodayUsage.Window(samples, UsageKind.Week, Now, Zone)!;
        Assert.Equal(18.4, today.Points);
        Assert.True(today.FromMidnight);
        Assert.Equal(Midnight, today.Since);
    }

    [Fact]
    public void AResetDuringTheDayCountsOnlyRises()
    {
        long first = At(2), second = At(7);
        UsageSample[] samples =
        [
            new(At(-1), S: 30, Sr: first),
            new(At(1), S: 50, Sr: first),  // +20
            new(At(3), S: 5, Sr: second),  // reset at 02:00: the new window's 5 counts, the drop does not
            new(At(6), S: 60, Sr: second), // +55
            new(At(8), S: 10, Sr: At(12)), // reset again: +10
            new(At(10), S: 9.8, Sr: At(12)), // a fall within the rounding (not a reset) is neither use nor minus
        ];
        var today = TodayUsage.Window(samples, UsageKind.Session, Now, Zone)!;
        Assert.Equal(90, today.Points);
        Assert.True(today.FromMidnight);
    }

    [Fact]
    public void WithoutAReadingBeforeMidnightItCountsFromTheDaysFirstReading()
    {
        UsageSample[] samples = [new(At(-40), W: 5, Wr: WeekReset), new(At(8.25), W: 20, Wr: WeekReset), new(At(12), W: 26, Wr: WeekReset)];
        var today = TodayUsage.Window(samples, UsageKind.Week, Now, Zone)!;
        Assert.Equal(6, today.Points);
        Assert.False(today.FromMidnight);
        Assert.Equal(Midnight.AddHours(8.25), today.Since);
    }

    [Fact]
    public void NoReadingsTodayIsNothingKnownNotZero()
    {
        Assert.Null(TodayUsage.Window(null, UsageKind.Week, Now, Zone));
        Assert.Null(TodayUsage.Window([], UsageKind.Week, Now, Zone));
        // Only readings from yesterday: nothing says what happened today.
        Assert.Null(TodayUsage.Window([new(At(-3), W: 40, Wr: WeekReset), new(At(-1), W: 42, Wr: WeekReset)], UsageKind.Week, Now, Zone));
        // A single reading today with nothing before it: no interval to measure.
        Assert.Null(TodayUsage.Window([new(At(9), W: 40, Wr: WeekReset)], UsageKind.Week, Now, Zone));
        // Readings of another window only.
        Assert.Null(TodayUsage.Window([new(At(-1), S: 1, Sr: At(3)), new(At(2), S: 9, Sr: At(3))], UsageKind.Week, Now, Zone));
        // An unchanged level from before midnight to now is a measured 0.
        Assert.Equal(0, TodayUsage.Window([new(At(-1), W: 40, Wr: WeekReset), new(At(10), W: 40, Wr: WeekReset)], UsageKind.Week, Now, Zone)!.Points);
    }

    [Fact]
    public void WindowsKeepsTheOrderAndLeavesOutWindowsWithoutToday()
    {
        UsageSample[] samples = [new(At(-1), S: 10, Sr: At(3), W: 40, Wr: WeekReset), new(At(2), S: 25, Sr: At(3), W: 44, Wr: WeekReset)];
        var today = TodayUsage.Windows(samples, TodayUsage.AllKinds, Now, Zone);
        Assert.Equal(new[] { UsageKind.Session, UsageKind.Week }, today.Select(w => w.Kind));
        Assert.Equal(new[] { 15.0, 4.0 }, today.Select(w => w.Points));
    }

    [Fact]
    public void TokensAddUpSinceMidnightWithTheBusiestDay()
    {
        TokenReading[] readings =
        [
            new(Midnight.AddMinutes(-1), "m", null, 900, 100),     // yesterday, 1 000
            new(Midnight.AddDays(-1).AddHours(5), "m", null, 4_000, 1_000), // yesterday, 5 000 more: 6 000 that day
            new(Midnight.AddMinutes(1), "m", null, 300, 50),       // today
            new(Midnight.AddHours(13), "m", null, 1_200, 250),     // today
            new(Now.AddMinutes(5), "m", null, 9_000, 9_000),       // after now
        ];
        var today = TodayUsage.Tokens(readings, Now, Zone)!;
        Assert.Equal(1_500, today.Input);
        Assert.Equal(300, today.Output);
        Assert.Equal(1_800, today.Total);
        Assert.Equal(2, today.Responses);
        Assert.Equal(6_000, today.Peak);
        Assert.Equal(Midnight, today.Since);
    }

    [Fact]
    public void TokensWithoutAnyReadingAreUnknownButAQuietDayIsZero()
    {
        Assert.Null(TodayUsage.Tokens(null, Now, Zone));
        Assert.Null(TodayUsage.Tokens([], Now, Zone));
        var quiet = TodayUsage.Tokens([new TokenReading(Midnight.AddHours(-3), "m", null, 10, 5)], Now, Zone)!;
        Assert.Equal(0, quiet.Total);
        Assert.Equal(15, quiet.Peak);
    }
}
