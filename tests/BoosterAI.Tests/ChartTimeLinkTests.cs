using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public sealed class ChartTimeLinkTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PointerTimeLinksDifferentRangesWithoutChangingFocusOrTheOtherReadouts() => UiSession.Run(() =>
    {
        var quota = Quota();
        var tokens = new TokenHistogram
        {
            Height = 145,
            Bars = [
                new("A", "A", 10, 5, Start.AddHours(3), Start.AddHours(4)),
                new("B", "B", null, 0, Start.AddHours(4), Start.AddHours(5)),
                new("C", "C", null, null, Start.AddHours(5), Start.AddHours(6)),
                new("D", "D", 10, null, Start.AddHours(6), Start.AddHours(7)),
            ],
        };
        var focus = new Button { Content = "Focus" };
        var otherQuota = Quota();
        var separate = Scoped(otherQuota);
        var sourceHost = new Border { Child = quota };
        var linked = Scoped(focus, sourceHost, tokens);
        var window = new Window { Width = 480, Height = 520, Content = new StackPanel { Children = { linked, separate } } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Assert.True(focus.Focus());
            otherQuota.SetHover(.7);
            Point InWindow(Control chart, Point point) => chart.TranslatePoint(point, window)!.Value;
            void MoveQuota(double fraction) =>
                window.MouseMove(InWindow(quota, new Point(42 + (quota.Bounds.Width - 46) * fraction, 50)));

            MoveQuota(.5);
            Assert.Equal(Start.AddHours(4), quota.HoverAt);
            Assert.NotEmpty(quota.HoverText);
            Assert.Equal(1, tokens.LinkedBucket); // 50% of the token plot would be in a different bucket.
            Assert.Null(tokens.HoverIndex);
            Assert.Empty(tokens.HoverText);
            Assert.Equal(Loc.Get("stats.chart.hint"), tokens.Selection);
            Assert.True(focus.IsFocused);
            Assert.NotEmpty(otherQuota.HoverText); // A source in another view is independent.
            Assert.Null(otherQuota.LinkedHoverAt);

            MoveQuota(.625);
            Assert.Null(tokens.LinkedBucket); // The token bucket is a gap.
            MoveQuota(.125);
            Assert.Null(tokens.LinkedBucket); // The token chart starts later.
            MoveQuota(.5);
            Assert.NotNull(tokens.LinkedBucket);

            window.MouseMove(InWindow(focus, new Point(5, 5)));
            Assert.Null(quota.HoverAt);
            Assert.Null(tokens.LinkedBucket);

            void MoveWithinTokenBucket(double fraction) =>
                window.MouseMove(InWindow(tokens, new Point(64 + (tokens.Bounds.Width - 72) * (1 + fraction) / tokens.Bars.Count, 50)));
            MoveWithinTokenBucket(.25);
            Assert.Equal(1, tokens.HoverIndex);
            Assert.Equal(Start.AddHours(4.25), quota.LinkedHoverAt);
            Assert.Null(quota.HoverAt);
            Assert.Empty(quota.HoverText);
            MoveWithinTokenBucket(.75);
            Assert.Equal(1, tokens.HoverIndex);
            Assert.Equal(Start.AddHours(4.75), quota.LinkedHoverAt); // The time changes inside the same source bucket.
            Assert.True(focus.IsFocused);

            quota.SetHover(.5);
            Assert.Null(tokens.HoverIndex);
            Assert.Equal(1, tokens.LinkedBucket);
            sourceHost.IsVisible = false;
            Assert.Null(quota.HoverAt);
            Assert.Null(tokens.LinkedBucket);
            sourceHost.IsVisible = true;

            quota.SetHover(.5);
            window.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.Null(quota.HoverAt);
            Assert.Null(tokens.LinkedBucket);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void ResourceMarkersUseEachChartsMeasurementsAndLeaveGapsEmpty() => UiSession.Run(() =>
    {
        var quota = Quota();
        var from = Start.AddHours(2).UtcDateTime;
        var to = Start.AddHours(6).UtcDateTime;
        var cpu = new ResourceHistogram { Height = 78, Data = new(from, to, [15, 20, 0, 31], "cpu", "ResourceCpuBrush", 50, "%") };
        var gpu = new ResourceHistogram { Height = 78, Data = new(from, to, [10, 30, null, 41], "gpu", "ResourceGpuBrush", 100, "%") };
        var spark = new Sparkline
        {
            Values = [0.2, null, 0],
            Readings = [
                new(Start.AddHours(3).UtcDateTime, ""), new(Start.AddHours(4).UtcDateTime, ""),
                new(Start.AddHours(5).UtcDateTime, ""),
            ],
        };
        var window = new Window { Content = Scoped(quota, cpu, gpu, spark) };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            quota.SetHover(5.0 / 8);
            Assert.Equal(2, cpu.LinkedBucket); // Right-closed bucket and a measured zero.
            Assert.Null(gpu.LinkedBucket);
            Assert.Equal(2, spark.LinkedReading);
            Assert.Empty(cpu.HoverText);
            Assert.Empty(spark.HoverText);

            quota.SetHover(.5);
            Assert.Equal(1, gpu.LinkedBucket);
            Assert.Null(spark.LinkedReading);
            quota.SetHover(1);
            Assert.Null(cpu.LinkedBucket);
            Assert.Null(spark.LinkedReading);

            cpu.SetHover(0);
            Assert.Equal(Start.AddHours(2.5), quota.LinkedHoverAt);
            Assert.Null(spark.LinkedReading);
            Assert.Equal(0, gpu.LinkedBucket);
            Assert.Empty(quota.HoverText);
            cpu.SetHover(null);
            Assert.Null(quota.LinkedHoverAt);
            Assert.Null(gpu.LinkedBucket);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void AQuotaCurveContributesOnlyInsideItsOwnReadings()
    {
        var line = new UsageLine(UsageKind.Session, "Session", [new(Start.AddMinutes(10), 50), new(Start.AddMinutes(20), 0)]);
        Assert.Null(UsageChart.LinkedValueAt(line, Start));
        Assert.Equal(50d, UsageChart.LinkedValueAt(line, Start.AddMinutes(15)));
        Assert.Equal(0d, UsageChart.LinkedValueAt(line, Start.AddMinutes(20)));
        Assert.Null(UsageChart.LinkedValueAt(line, Start.AddMinutes(30)));
    }

    [Theory]
    [InlineData(3, 29, 23)]
    [InlineData(10, 25, 25)]
    public void DailyTokenBucketsFollowLocalMidnightAcrossClockChanges(int month, int day, int hours)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "W. Europe Standard Time" : "Europe/Stockholm");
        var now = new DateTimeOffset(2026, month, day, 12, 0, 0, TimeSpan.Zero);
        var period = new AccountStatisticsViewModel.TokenPeriod(now, 2, zone);
        var previous = period.Bar(0, null, null);
        var today = period.Bar(1, 0, 0);

        Assert.Equal(previous.End, today.Start);
        Assert.Equal(TimeSpan.FromHours(hours), today.End!.Value - today.Start!.Value);
        Assert.Equal(0, period.Index(today.Start.Value.AddTicks(-1)));
        Assert.Equal(1, period.Index(today.Start.Value));

        var chart = new TokenHistogram { Bars = [previous, today] };
        Assert.Null(chart.BucketAt(today.Start.Value.AddTicks(-1)));
        Assert.Equal(1, chart.BucketAt(today.Start.Value));
        Assert.Equal(1, chart.BucketAt(today.End.Value));
        Assert.Null(chart.BucketAt(today.End.Value.AddTicks(1)));

        var rolling = new AccountStatisticsViewModel.TokenPeriod(now, 1, zone);
        var lastHour = rolling.Bar(23, 1, 2);
        Assert.Equal(now.AddHours(-24), rolling.Bar(0, 1, 2).Start);
        Assert.Equal(now, lastHour.End);
        Assert.Equal(TimeSpan.FromHours(1), lastHour.End - lastHour.Start);
        Assert.Equal(23, rolling.Index(now));
    }

    private static UsageChart Quota() => new()
    {
        Height = 144, ShowHover = true,
        Data = new(Start, Start.AddHours(8),
            [new(UsageKind.Session, "Session", [new(Start, 7), new(Start.AddHours(8), 90)])], [], null),
    };

    private static StackPanel Scoped(params Control[] charts)
    {
        var host = new StackPanel();
        ChartTimeLink.Enable(host);
        foreach (var chart in charts) host.Children.Add(chart);
        return host;
    }
}
