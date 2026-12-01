using Xunit;

namespace BoosterAI.Tests;

/// <summary>#354: the values the chart's hover box shows come from the drawn curve as steps, never interpolated.</summary>
public class UsageChartHoverTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 9, 0, 0, TimeSpan.Zero);

    private static UsagePoint P(int minutes, double used) => new(T0.AddMinutes(minutes), used);

    [Fact]
    public void ValueIsTheLastReadingAtOrBeforeTheTime()
    {
        var points = new List<UsagePoint> { P(0, 10), P(30, 40), P(60, 55) };
        Assert.Equal(10, UsageChartModel.ValueAt(points, T0.AddMinutes(15))); // no 25 between the readings
        Assert.Equal(40, UsageChartModel.ValueAt(points, T0.AddMinutes(30)));
        Assert.Equal(40, UsageChartModel.ValueAt(points, T0.AddMinutes(59)));
    }

    [Fact]
    public void BeforeTheFirstPointThereIsNoValueAndAfterTheLastTheLastStays()
    {
        var points = new List<UsagePoint> { P(10, 10), P(30, 40) };
        Assert.Null(UsageChartModel.ValueAt(points, T0.AddMinutes(9)));
        Assert.Equal(10, UsageChartModel.ValueAt(points, T0.AddMinutes(10)));
        Assert.Equal(40, UsageChartModel.ValueAt(points, T0.AddMinutes(500)));
        Assert.Null(UsageChartModel.ValueAt([], T0));
    }

    [Fact]
    public void AResetIsZeroFromItsMomentAndTheOldLevelUntilThen()
    {
        var samples = new List<UsageSample>
        {
            new(T0.ToUnixTimeSeconds(), S: 80, Sr: T0.AddMinutes(60).ToUnixTimeSeconds()),
            new(T0.AddMinutes(30).ToUnixTimeSeconds(), S: 90, Sr: T0.AddMinutes(60).ToUnixTimeSeconds()),
            new(T0.AddMinutes(90).ToUnixTimeSeconds(), S: 5, Sr: T0.AddMinutes(360).ToUnixTimeSeconds()),
        };
        var curve = UsageChartModel.Curve(samples, UsageKind.Session, T0.AddMinutes(120));
        Assert.Equal(90, UsageChartModel.ValueAt(curve, T0.AddMinutes(59)));
        Assert.Equal(0, UsageChartModel.ValueAt(curve, T0.AddMinutes(60)));
        Assert.Equal(0, UsageChartModel.ValueAt(curve, T0.AddMinutes(75)));
        Assert.Equal(5, UsageChartModel.ValueAt(curve, T0.AddMinutes(100)));
        Assert.Equal([T0.AddMinutes(60)], UsageChartModel.ResetTimes(curve));
    }

    [Fact]
    public void NearestFindsTheClosestTimeWithinTheTolerance()
    {
        DateTimeOffset[] times = [T0, T0.AddMinutes(10), T0.AddMinutes(40)];
        Assert.Equal(T0.AddMinutes(10), UsageChartModel.Nearest(times, T0.AddMinutes(8), TimeSpan.FromMinutes(5)));
        Assert.Null(UsageChartModel.Nearest(times, T0.AddMinutes(25), TimeSpan.FromMinutes(5)));
        Assert.Null(UsageChartModel.Nearest([], T0, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void SetHoverNeedsTheOptInAndFollowsTheFraction()
    {
        var data = new UsageChartData(T0, T0.AddHours(10), [new(UsageKind.Session, "5 h", [P(0, 1), P(600, 2)])], [], null);
        var chart = new UsageChart { Data = data };
        chart.SetHover(0.5);
        Assert.Null(chart.HoverAt); // the popup's chart has no hover
        chart.ShowHover = true;
        chart.SetHover(0.5);
        Assert.Equal(T0.AddHours(5), chart.HoverAt);
        chart.SetHover(2);
        Assert.Equal(T0.AddHours(10), chart.HoverAt);
        chart.SetHover(null);
        Assert.Null(chart.HoverAt);
    }
}
