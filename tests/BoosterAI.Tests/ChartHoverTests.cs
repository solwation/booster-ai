using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#479: the hover every graph shares: position to data point, keys, the value box's place and the values with units.</summary>
[Collection(ConfigFileCollection.Name)]
public class ChartHoverTests
{
    [Fact]
    public void A_position_maps_to_its_bar_with_both_edges_inside_and_outside_null()
    {
        Assert.Equal(0, ChartHover.BucketAt(100, 100, 300, 30));
        Assert.Equal(0, ChartHover.BucketAt(109.9, 100, 300, 30));
        Assert.Equal(1, ChartHover.BucketAt(110, 100, 300, 30));
        Assert.Equal(29, ChartHover.BucketAt(400, 100, 300, 30)); // the right edge is the last bar's
        Assert.Null(ChartHover.BucketAt(99.9, 100, 300, 30));
        Assert.Null(ChartHover.BucketAt(400.1, 100, 300, 30));
        Assert.Equal(0, ChartHover.BucketAt(250, 100, 300, 1)); // a single bar fills the plot
        Assert.Null(ChartHover.BucketAt(250, 100, 300, 0));
        Assert.Null(ChartHover.BucketAt(250, 100, 0, 5));
        Assert.Null(ChartHover.BucketAt(double.NaN, 100, 300, 5));
    }

    [Fact]
    public void A_position_on_the_sparkline_maps_to_the_nearest_reading_and_nothing_left_of_the_oldest()
    {
        // Ten readings ending at x = 200, 10 px apart: the oldest at 110.
        Assert.Equal(9, ChartHover.NearestAt(200, 200, 10, 10));
        Assert.Equal(9, ChartHover.NearestAt(204.9, 200, 10, 10));
        Assert.Equal(9, ChartHover.NearestAt(260, 200, 10, 10)); // right of the newest is the newest
        Assert.Equal(8, ChartHover.NearestAt(195, 200, 10, 10)); // half way rounds to the older one
        Assert.Equal(0, ChartHover.NearestAt(106, 200, 10, 10));
        Assert.Null(ChartHover.NearestAt(104, 200, 10, 10)); // more than half a step left of the oldest
        Assert.Equal(0, ChartHover.NearestAt(197, 200, 10, 1)); // a single reading
        Assert.Null(ChartHover.NearestAt(150, 200, 10, 1));
        Assert.Null(ChartHover.NearestAt(200, 200, 10, 0));
    }

    [Fact]
    public void A_fraction_maps_to_a_point_clamped_to_the_ends()
    {
        Assert.Equal(0, ChartHover.IndexOfFraction(0, 30));
        Assert.Equal(29, ChartHover.IndexOfFraction(1, 30));
        Assert.Equal(29, ChartHover.IndexOfFraction(7, 30));
        Assert.Equal(0, ChartHover.IndexOfFraction(-1, 30));
        Assert.Equal(15, ChartHover.IndexOfFraction(0.5, 31));
        Assert.Equal(0, ChartHover.IndexOfFraction(0.5, 1));
        Assert.Null(ChartHover.IndexOfFraction(0.5, 0));
    }

    [Fact]
    public void The_keys_step_like_the_usage_chart()
    {
        int? Step(Key key, int? current, int count = 30, KeyModifiers mods = KeyModifiers.None) =>
            ChartHover.KeyStep(key, mods, current, count, out var next) ? next : -99;
        Assert.Equal(29, Step(Key.Left, null)); // the first arrow shows the newest point
        Assert.Equal(29, Step(Key.Right, null));
        Assert.Equal(9, Step(Key.Left, 10));
        Assert.Equal(0, Step(Key.Left, 0));
        Assert.Equal(29, Step(Key.Right, 29));
        Assert.Equal(7, Step(Key.Left, 10, mods: KeyModifiers.Shift)); // a tenth of 30
        Assert.Equal(0, Step(Key.Home, 12));
        Assert.Equal(29, Step(Key.End, 12));
        Assert.Null(Step(Key.Escape, 12));
        Assert.Equal(-99, Step(Key.Escape, null)); // nothing to hide: the key goes on (the view's Esc goes back)
        Assert.Equal(-99, Step(Key.A, 12));
        Assert.Equal(0, Step(Key.Left, null, count: 1));
        Assert.Equal(-99, Step(Key.Left, null, count: 0));
    }

    [Fact]
    public void The_box_stays_inside_the_graph_at_both_edges()
    {
        var area = new Rect(0, 10, 300, 100);
        var size = new Size(80, 40);
        Assert.Equal(new Rect(108, 10, 80, 40), ChartHover.PlaceBox(size, 100, area)); // right of the marker
        Assert.Equal(new Rect(202, 10, 80, 40), ChartHover.PlaceBox(size, 290, area)); // flipped to the left at the right edge
        Assert.Equal(new Rect(50, 10, 80, 40), ChartHover.PlaceBox(size, 40, new Rect(50, 10, 300, 100))); // clamped at the left edge
        var narrow = ChartHover.PlaceBox(size, 30, new Rect(0, 10, 60, 100));
        Assert.Equal(0, narrow.Left);
        Assert.Equal(60, narrow.Width); // never wider than the graph
        var flat = ChartHover.PlaceBox(size, 30, new Rect(0, 10, 300, 20));
        Assert.Equal(10, flat.Top);
    }

    [Fact]
    public void Values_carry_their_units_in_swedish_and_english()
    {
        var previous = Loc.Language;
        try
        {
            Loc.Use("sv");
            Assert.Equal("37 %", ChartHover.Percent(37));
            Assert.Equal("42,5 %", ChartHover.Percent(42.5));
            Assert.Equal("84 %", ChartHover.Measure(84.2, "%"));
            Assert.Equal("3,5 GiB", ChartHover.Measure(3.5, "GiB"));
            Assert.Equal("0,25 GiB", ChartHover.Measure(0.25, "GiB"));
            Assert.Equal("12 345 tokens", ChartHover.Tokens(12_345));
            Assert.Equal("Inget mätvärde", ChartHover.NoReading);
            Assert.Equal("tis 30 · 14:05 · 5 h 37 %", ChartHover.Readout("tis 30 · 14:05", [("5 h", "37 %")]));

            Loc.Use("en");
            Assert.Equal("37%", ChartHover.Percent(37));
            Assert.Equal("42.5%", ChartHover.Percent(42.5));
            Assert.Equal("3.5 GiB", ChartHover.Measure(3.5, "GiB"));
            Assert.Equal("12,345 tokens", ChartHover.Tokens(12_345));
            Assert.Equal("No reading", ChartHover.NoReading);
            Assert.Equal("Thu 10 Dec · 823,476 tokens", ChartHover.Readout("Thu 10 Dec", [("", ChartHover.Tokens(823_476))]));
        }
        finally { Loc.Use(previous); }
    }

    [Fact]
    public void A_resource_bar_reads_its_interval_and_peak_and_a_gap_reads_as_no_reading()
    {
        var previous = Loc.Language;
        try
        {
            Loc.Use("sv");
            var start = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
            var data = new ResourceHistogramData(start, start.AddMinutes(5), [null, 2.25, 0], "memory", "ResourceMemoryBrush", 4, "GiB");
            Assert.Equal("Inget mätvärde", ResourceHistogram.Value(data, 0));
            Assert.Equal("2,25 GiB", ResourceHistogram.Value(data, 1));
            Assert.Equal("0,0 GiB", ResourceHistogram.Value(data, 2)); // a measured zero is a value, not a gap
            var local = start.ToLocalTime();
            Assert.Equal($"{local.AddSeconds(100):HH:mm:ss}–{local.AddSeconds(200):HH:mm:ss}", ResourceHistogram.Interval(data, 1));
            Assert.Equal($"{local:HH:mm}–{local.AddMinutes(5):HH:mm}", ChartHover.Interval(start, start.AddMinutes(5)));
        }
        finally { Loc.Use(previous); }
    }

    [Fact]
    public void The_graphs_show_and_read_out_a_point_and_hide_it_again()
    {
        var previous = Loc.Language;
        try
        {
            var texts = UiSession.Run(() =>
            {
                Loc.Use("en");
                var at = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
                var spark = new Sparkline
                {
                    Values = [null, 0.25, 0.5],
                    Readings = [new(at, "Unknown"), new(at.AddSeconds(2), "25%"), new(at.AddSeconds(4), "2.0 GB")],
                };
                spark.SetHover(0);
                var gap = spark.HoverText;
                spark.SetHover(1);
                var last = spark.HoverText;
                var lastIndex = spark.HoverIndex;
                spark.SetHover(null);
                var hidden = (spark.HoverText, spark.HoverIndex);
                var single = new Sparkline { Values = [0.4] };
                single.SetHover(0.7);

                var bars = new ResourceHistogram { Data = new(at, at.AddMinutes(1), [1.5, null], "cpu", "ResourceCpuBrush", 50, "%") };
                bars.SetHover(1);
                var barGap = bars.HoverText;
                bars.Data = new(at, at.AddMinutes(1), [1.5], "cpu", "ResourceCpuBrush", 50, "%");
                var afterShrink = bars.HoverIndex; // the shown bar no longer exists

                var tokens = new TokenHistogram { Bars = [new("1 Dec", "Monday 1 Dec", null, null), new("2 Dec", "Tuesday 2 Dec", 12_345, 0)] };
                tokens.SetHover(0);
                var tokenGap = tokens.HoverText;
                tokens.SetHover(1);
                var tokenText = (tokens.HoverText, tokens.Selection);
                tokens.SetHover(null);
                return (gap, last, lastIndex, hidden, single.HoverText, barGap, afterShrink, tokenText, tokens.Selection, tokenGap);
            });
            var local = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc).ToLocalTime();
            Assert.Equal($"{local:HH:mm:ss} · No reading", texts.gap);
            Assert.Equal($"{local.AddSeconds(4):HH:mm:ss} · 2.0 GB", texts.last);
            Assert.Equal(2, texts.lastIndex);
            Assert.Equal(("", (int?)null), texts.hidden);
            Assert.Equal("40%", texts.Item5); // no readings: the line's own percentage
            Assert.EndsWith("Peak No reading", texts.barGap);
            Assert.Null(texts.afterShrink);
            var tokenReadout = "Tuesday 2 Dec · Input 12,345 tokens · Output 0 tokens · All tokens 12,345 tokens";
            Assert.Equal((tokenReadout, tokenReadout), texts.tokenText);
            Assert.Equal("Monday 1 Dec · No reading", texts.tokenGap);
            Assert.Equal(Loc.Table("en")["stats.chart.hint"], texts.Item9);
        }
        finally { Loc.Use(previous); }
    }

    [Fact]
    public void The_usage_chart_readout_names_each_curve_and_a_curve_without_a_value_yet()
    {
        var previous = Loc.Language;
        try
        {
            Loc.Use("en");
            var t0 = new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);
            var data = new UsageChartData(t0, t0.AddHours(10),
                [new(UsageKind.Session, "5 h", [new(t0, 10), new(t0.AddHours(2), 40)]), new(UsageKind.Week, "Week", [new(t0.AddHours(6), 55)])], [], null);
            Assert.Equal(UsageChart.Stamp(t0.AddHours(3)) + " · 5 h 40% · Week –", UsageChart.Readout(data, t0.AddHours(3)));
        }
        finally { Loc.Use(previous); }
    }

    [Fact]
    public void CompactQuotaChartReservesSpaceForTheLegendAndKeepsHiddenSeriesReachable() => UiSession.Run(() =>
    {
        var start = DateTimeOffset.UtcNow.AddDays(-1);
        var data = new UsageChartData(start, start.AddDays(1),
            [new(UsageKind.Session, "5 h · " + new string('A', 100), [new(start, 10)]),
             new(UsageKind.Week, "7 d · Work", [new(start, 50)])], [], null);
        var panel = new QuotaHistoryChart { Data = data, ChartHeight = 130, ShowChoices = false };
        var window = new Window { Width = 340, Height = 400, Content = panel };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var series = panel.FindControl<ItemsControl>("SeriesChoices")!;
            var chart = panel.FindControl<UsageChart>("FilteredChart")!;
            Assert.False(series.IsVisible);
            Assert.True(chart.ShowSeriesLegend);
            Assert.True(chart.Bounds.Height > 130);
            panel.ShowChoices = true;
            Dispatcher.UIThread.RunJobs();
            var choice = series.GetVisualDescendants().OfType<CheckBox>().First();
            choice.IsChecked = false;
            panel.ShowChoices = false;
            Assert.True(series.IsVisible);
            Assert.Equal(UsageKind.Week, Assert.Single(chart.Data!.Lines).Kind);
            choice.IsChecked = true;
            Assert.False(series.IsVisible);
            Assert.Equal(2, chart.Data.Lines.Count);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Quota_filters_apply_to_the_readout_and_survive_a_period_change() => UiSession.Run(() =>
    {
        var start = DateTimeOffset.UtcNow.AddDays(-1);
        var data = new UsageChartData(start, start.AddDays(1),
            [new(UsageKind.Session, "5 h", [new(start, 10)]), new(UsageKind.Week, "7 d", [new(start, 50)])], [], null);
        var panel = new QuotaHistoryChart { Data = data };
        var window = new Window { Content = panel };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var choices = panel.GetVisualDescendants().OfType<CheckBox>().ToArray();
            Assert.Equal(2, choices.Length);
            Assert.True(choices[0].Focus());
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            Dispatcher.UIThread.RunJobs();
            var chart = panel.FindControl<UsageChart>("FilteredChart")!;
            chart.SetHover(1);
            Assert.Contains("7 d", chart.HoverText);
            Assert.DoesNotContain("5 h", chart.HoverText);
            panel.Data = data with { From = start.AddHours(-2) };
            Assert.Equal(UsageKind.Week, Assert.Single(chart.Data!.Lines).Kind);
            Assert.False(choices[0].IsChecked);
            choices[1].IsChecked = false;
            Assert.True(panel.FindControl<TextBlock>("NoSeries")!.IsVisible);
            choices[0].IsChecked = true;
            Assert.Equal(UsageKind.Session, Assert.Single(chart.Data!.Lines).Kind);
        }
        finally { window.Close(); }
    });
}
