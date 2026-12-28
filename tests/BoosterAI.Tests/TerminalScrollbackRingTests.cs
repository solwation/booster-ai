using System.Diagnostics;
using System.Text;
using BoosterAI;
using Xunit;
using Xunit.Abstractions;

namespace BoosterAI.Tests;

/// <summary>The scrollback is a ring (#686): a full one costs the same per pushed line however long it is, and its lines stay in order across wrap-around.</summary>
public sealed class TerminalScrollbackRingTests(ITestOutputHelper output)
{
    private static string Lines(int from, int to)
    {
        var sb = new StringBuilder();
        for (var i = from; i < to; i++) sb.Append("line ").Append(i).Append("\r\n");
        return sb.ToString();
    }

    private static double PerLineMicroseconds(int limit, int lines)
    {
        var t = new TerminalEmulator(40, 5, limit);
        t.Feed(Lines(0, limit + 100)); // full, and wrapped around
        var text = Encoding.UTF8.GetBytes(Lines(0, lines));
        var watch = Stopwatch.StartNew();
        t.Feed(text);
        return watch.Elapsed.TotalMilliseconds * 1000 / lines;
    }

    /// <summary>
    /// The long scrollback is far longer than any real one (#784): shifting it would then cost tens of times more per line than the ring
    /// does, while noise and a colder cache stay well below the limit. The fastest of several short runs counts.
    /// </summary>
    [Fact]
    public void AFullScrollbackCostsAboutTheSamePerLineAsASmallOne()
    {
        PerLineMicroseconds(50, 2000); // warm up
        var small = double.MaxValue;
        var large = double.MaxValue;
        for (var run = 0; run < 5; run++)
        {
            small = Math.Min(small, PerLineMicroseconds(50, 3000));
            large = Math.Min(large, PerLineMicroseconds(100_000, 3000));
        }
        output.WriteLine($"per line: limit 50 = {small:F2} us, limit 100000 = {large:F2} us");
        Assert.True(large < small * 10, $"limit 100000 {large:F2} us per line vs limit 50 {small:F2} us");
    }

    [Theory]
    [InlineData(5000)]
    [InlineData(50)]
    public void TheNewestAndTheOldestLinesAreRightAfterTwentyThousandLines(int limit)
    {
        var t = new TerminalEmulator(40, 5, limit);
        t.Feed(Lines(0, 20000));
        Assert.Equal(limit, t.ScrollbackCount);
        // 20000 lines + the empty cursor line: the screen holds 19996..19999 + empty line, so -1 is line 19995.
        Assert.Equal("line 19995", t.Line(-1).Text());
        Assert.Equal("line " + (19995 - limit + 1), t.Line(-limit).Text());
    }

    [Fact]
    public void LinesStayInOrderAcrossWrapAroundResizeEraseAndReset()
    {
        var t = new TerminalEmulator(40, 5, 10);
        t.Feed(Lines(0, 27)); // wrapped twice; screen shows 23..26 + empty, scrollback 13..22
        Assert.Equal(10, t.ScrollbackCount);
        for (var i = 1; i <= 10; i++) Assert.Equal("line " + (23 - i), t.Line(-i).Text());

        t.Resize(20, 5); // width change cuts rows in place
        Assert.Equal("line 13", t.Line(-10).Text());
        t.Resize(20, 3); // the top of the screen goes into the scrollback, the oldest drops
        Assert.Equal(10, t.ScrollbackCount);
        Assert.Equal("line 15", t.Line(-10).Text());
        Assert.Equal("line 24", t.Line(-1).Text());

        t.Feed("\u001b[3J");
        Assert.Equal(0, t.ScrollbackCount);
        t.Feed(Lines(100, 125));
        Assert.Equal(10, t.ScrollbackCount);
        Assert.Equal("line 122", t.Line(-1).Text());
        Assert.Equal("line 113", t.Line(-10).Text());

        t.Reset();
        Assert.Equal(0, t.ScrollbackCount);
        t.Feed(Lines(0, 8));
        Assert.Equal(6, t.ScrollbackCount); // Reset keeps the 20x3 size: lines 0..5 above the screen
        Assert.Equal("line 5", t.Line(-1).Text());
        Assert.Equal("line 0", t.Line(-6).Text());
    }
}
