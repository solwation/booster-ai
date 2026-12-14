using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public sealed class TerminalLinkTests
{
    [Theory]
    [InlineData("(https://example.com/a_(b)).", "https://example.com/a_(b)")]
    [InlineData("[https://example.com/path?q=one&two=2#part],", "https://example.com/path?q=one&two=2#part")]
    [InlineData("<HTTP://localhost:3000/test>;", "HTTP://localhost:3000/test")]
    [InlineData("\"https://example.com/a%20b\"", "https://example.com/a%20b")]
    [InlineData("https://[::1]:8080/path!", "https://[::1]:8080/path")]
    public void WholeUrlIsFoundAcrossSoftWrapsWithoutSurroundingPunctuation(string printed, string expected)
    {
        var t = new TerminalEmulator(12, 12);
        t.Feed(printed);
        var start = printed.IndexOf(expected, StringComparison.Ordinal);
        for (var i = 0; i < printed.Length; i++)
            Assert.Equal(i >= start && i < start + expected.Length ? expected : null, TerminalLink.At(t, i / 12, i % 12));
    }

    [Fact]
    public void LongPunctuationSuffixIsExcluded()
    {
        var t = new TerminalEmulator(80, 260);
        t.Feed("https://example.com/" + new string(')', 20000));
        Assert.Equal("https://example.com/", TerminalLink.At(t, 0, 0));
        Assert.Null(TerminalLink.At(t, 250, 0));
    }

    [Fact]
    public void HardNewlinesAndAdjacentLinksAreSeparate()
    {
        var t = new TerminalEmulator(80, 5);
        t.Feed("https://example.com/\r\nnext https://two.example/a https://three.example/b");
        Assert.Equal("https://example.com/", TerminalLink.At(t, 0, 5));
        Assert.Null(TerminalLink.At(t, 1, 2));
        Assert.Equal("https://two.example/a", TerminalLink.At(t, 1, 8));
        Assert.Equal("https://three.example/b", TerminalLink.At(t, 1, 30));
    }

    [Fact]
    public void UnicodeCellWidthsAndHiddenTextDoNotShiftHits()
    {
        var t = new TerminalEmulator(80, 5);
        t.Feed("界e\u0301 https://example.com/界\u001b[8mhttps://hidden.example\u001b[0m");
        Assert.Null(TerminalLink.At(t, 0, 3));
        Assert.Equal("https://example.com/界", TerminalLink.At(t, 0, 4));
        Assert.Equal("https://example.com/界", TerminalLink.At(t, 0, 24));
        Assert.Null(TerminalLink.At(t, 0, 28));
    }

    [Fact]
    public void WideCharacterWrapPaddingIsSkippedButActualWhitespaceIsPreserved()
    {
        var t = new TerminalEmulator(12, 4);
        t.Feed("https://ab/界/path");
        Assert.True(t.Line(0).Wrapped);
        Assert.Equal("https://ab/界/path", TerminalLink.At(t, 0, 0));
        Assert.Null(TerminalLink.At(t, 0, 11));
        Assert.Equal("https://ab/界/path", TerminalLink.At(t, 1, 0));
        Assert.Equal("https://ab/界/path", TerminalLink.At(t, 1, 1));
        t.Reset();
        t.Feed("https://ab/ 界/path");
        Assert.Equal("https://ab/", TerminalLink.At(t, 0, 0));
        Assert.Null(TerminalLink.At(t, 1, 0));
    }

    [Theory]
    [InlineData("x", "https://ab/x界/path")]
    [InlineData(" ", "https://ab/")]
    [InlineData("\u001b[X", "https://ab/")]
    [InlineData("\u001b[@", "https://ab/")]
    [InlineData("\u001b[P", "https://ab/")]
    public void EditingTheFinalCellInvalidatesWideWrapPadding(string edit, string expected)
    {
        var t = new TerminalEmulator(12, 4);
        t.Feed("https://ab/界/path");
        Assert.True(t.Line(0).WideWrapPadding);
        t.Feed("\u001b[1;12H" + edit);
        Assert.False(t.Line(0).WideWrapPadding);
        Assert.Equal(expected, TerminalLink.At(t, 0, 0));
    }

    [Fact]
    public void ScrollbackAndAlternateScreenUseTheirOwnRows()
    {
        var t = new TerminalEmulator(12, 2);
        t.Feed("https://example.com/long/path\r\nend");
        Assert.True(t.ScrollbackCount > 0);
        Assert.Equal("https://example.com/long/path", TerminalLink.At(t, -t.ScrollbackCount, 2));
        t.Feed("\u001b[?1049hhttp://alt.test/");
        Assert.Equal("http://alt.test/", TerminalLink.At(t, 1, 0));
        t.Feed("\u001b[?1049l");
        Assert.Equal("https://example.com/long/path", TerminalLink.At(t, -t.ScrollbackCount, 2));
        Assert.Null(TerminalLink.At(t, 2, 0));
        Assert.Null(TerminalLink.At(t, 0, 12));
    }

    // Codex 0.177.1 at 60 columns, from a capture (#472): alternate screen, mouse reports, every URL an OSC 8 hyperlink, a long URL
    // broken over two rows by Codex itself (cursor moves, no autowrap), once with the link reopened per row and once repainted with a
    // cursor move inside the open link, and a markdown link whose text is not its URL.
    private const string CodexUrl = "https://example.com/booster/issue-472/a-rather-long-path/that-wraps-past-sixty-columns?x=1&y=2";
    private const string CodexDocs = "https://example.com/booster/docs/link-target";
    private const string Blue = "\u001b[4m\u001b[38;2;137;180;250;49m";
    private const string CodexFrame =
        "\u001b[?1049h\u001b[?1000h\u001b[?1002h\u001b[?1003h\u001b[?1006h"
        + "\u001b[2;1H\u001b[2m• \u001b[22mPlain:\u001b[3;3H" + Blue + "\u001b]8;;" + CodexUrl + "\u0007https://example.com/booster/issue-472/a-rather-long-path/t"
        + "\u001b]8;;\u0007\u001b[4;1H\u001b[24m\u001b[39;49m  " + Blue + "\u001b]8;;" + CodexUrl + "\u0007hat-wraps-past-sixty-columns?x=1&y=2\u001b]8;;\u0007"
        + "\u001b[5;3H\u001b[24m\u001b[39;49mMarkdown: " + Blue + "\u001b]8;;" + CodexDocs + "\u0007docs\u001b]8;;\u0007"
        + "\u001b[7;3H" + Blue + "\u001b]8;;" + CodexUrl + "\u0007https://example.com/booster/issue-472/a-rather-long-path/\u001b[8;3H"
        + "that-wraps-past-sixty-columns?x=1&y=2\u001b]8;;\u0007\u001b[24m\u001b[39;49m";

    [Fact]
    public void CodexHyperlinksOpenTheirTargetOnEveryRowAndNothingAroundThem()
    {
        var t = new TerminalEmulator(60, 10);
        t.Feed(CodexFrame);
        Assert.True(t.AltScreen);
        Assert.Equal(1003, t.MouseMode);
        Assert.False(t.Line(2).Wrapped);
        foreach (var (row, from, to) in new[] { (2, 2, 60), (3, 2, 38), (6, 2, 59), (7, 2, 39) })
        {
            for (var x = 0; x < 60; x++) Assert.Equal(x >= from && x < to ? CodexUrl : null, TerminalLink.At(t, row, x));
        }
        for (var x = 0; x < 60; x++) Assert.Equal(x is >= 12 and < 16 ? CodexDocs : null, TerminalLink.At(t, 4, x));
        Assert.Null(TerminalLink.At(t, 1, 3));
    }

    [Fact]
    public void HyperlinksSurviveSgrResetButNotEndingErasingOrResetting()
    {
        var t = new TerminalEmulator(40, 4);
        t.Feed("\u001b]8;id=a;https://one.example/x\u001b\\a\u001b[0mb\u001b]8;;\u001b\\c https://plain.example/p");
        Assert.Equal("https://one.example/x", TerminalLink.At(t, 0, 0));
        Assert.Equal("https://one.example/x", TerminalLink.At(t, 0, 1));
        Assert.Null(TerminalLink.At(t, 0, 2));
        Assert.Equal("https://plain.example/p", TerminalLink.At(t, 0, 10));
        t.Feed("\u001b[2;1H\u001b]8;;https://two.example/\u0007界zz\u001b[2;3H\u001b[K");
        Assert.Equal("https://two.example/", TerminalLink.At(t, 1, 1));
        Assert.Null(TerminalLink.At(t, 1, 2));
        t.Feed("\u001bc\u001b[3;1Hafter");
        Assert.Null(TerminalLink.At(t, 2, 0));
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    [InlineData("cmd.exe /c start chrome")]
    [InlineData("https://")]
    public void NonWebHyperlinkTargetsNeverOpenEvenUnderAUrlLookingText(string target)
    {
        var t = new TerminalEmulator(60, 3);
        t.Feed("\u001b]8;;" + target + "\u0007https://visible.example/\u001b]8;;\u0007");
        for (var x = 0; x < 30; x++) Assert.Null(TerminalLink.At(t, 0, x));
    }

    [Fact]
    public void HiddenAndOverlongHyperlinksDoNotOpenTheirTarget()
    {
        var t = new TerminalEmulator(60, 3);
        t.Feed("\u001b[8m\u001b]8;;https://hidden.example/\u0007secret\u001b]8;;\u0007\u001b[0m");
        Assert.Null(TerminalLink.At(t, 0, 1));
        t.Feed("\r\n\u001b]8;;https://long.example/" + new string('a', 5000) + "\u0007text https://shown.example/\u001b]8;;\u0007");
        Assert.Null(TerminalLink.At(t, 1, 0));
        Assert.Equal("https://shown.example/", TerminalLink.At(t, 1, 6));
    }

    [Theory]
    [InlineData("file:///tmp/test")]
    [InlineData("javascript:alert(1)")]
    [InlineData("cmd.exe /c start chrome")]
    [InlineData("https://")]
    [InlineData("https://example.com/\ncommand")]
    public void TerminalOpenerRejectsNonWebCommandsAndControls(string text) => Assert.False(ExternalLink.IsHttp(text));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealPointerClicksOpenOnlyWithCtrlAndDraggingStillSelects(bool mouseReporting)
    {
        await UiSession.RunAsync(async () =>
        {
            using var model = new TerminalViewModel(null, () => null);
            model.Emulator.Feed((mouseReporting ? "\u001b[?1003h\u001b[?1006h" : "") + "https://example.com/path");
            var opened = new List<string>();
            var canvas = new TerminalCanvas { Model = model, OpenLink = url => { opened.Add(url); return true; } };
            var window = new Window { Width = 900, Height = 500, Content = canvas };
            window.Show();
            try
            {
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var (w, h) = TerminalCanvas.BaseCellMetrics();
                var at = new Point(w * 2.5, h / 2);
                void Click(RawInputModifiers mods)
                {
                    window.MouseDown(at, MouseButton.Left, mods);
                    window.MouseUp(at, MouseButton.Left, mods);
                }
                Click(RawInputModifiers.None);
                Assert.Empty(opened);
                Click(RawInputModifiers.Control);
                Assert.Equal(new[] { "https://example.com/path" }, opened);
                Assert.Null(canvas.SelectedText());
                // With mouse reporting a plain drag goes to the CLI (#484, TerminalMouseTests); a Ctrl+drag from a link still selects.
                foreach (var mods in mouseReporting ? new[] { RawInputModifiers.Control } : new[] { RawInputModifiers.None, RawInputModifiers.Control })
                {
                    window.MouseDown(at, MouseButton.Left, mods);
                    window.MouseMove(at + new Vector(w * 5, 0), mods);
                    window.MouseUp(at + new Vector(w * 5, 0), MouseButton.Left, mods);
                    Assert.Equal("tps://", canvas.SelectedText());
                    Assert.Single(opened);
                }
                Assert.Equal(mouseReporting ? 1003 : 0, model.Emulator.MouseMode);
                // Shift+Ctrl is selection, and a click in blank canvas space cannot clamp onto the last URL cell.
                Click(RawInputModifiers.Control | RawInputModifiers.Shift);
                window.MouseDown(new Point(899, h / 2), MouseButton.Left, RawInputModifiers.Control);
                window.MouseUp(new Point(899, h / 2), MouseButton.Left, RawInputModifiers.Control);
                Assert.Single(opened);
                canvas.Select((0, 0), (0, 22));
                window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control | RawInputModifiers.Shift);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("https://example.com/pat", canvas.SelectedText());
                Assert.Equal(canvas.SelectedText(), await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(window.Clipboard!));
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task CtrlClickOnACodexLinkContinuationOpensTheWholeTargetAndDragStillSelects()
    {
        await UiSession.RunAsync(async () =>
        {
            using var model = new TerminalViewModel(null, () => null);
            model.Emulator.Feed(CodexFrame);
            var opened = new List<string>();
            var canvas = new TerminalCanvas { Model = model, OpenLink = url => { opened.Add(url); return true; } };
            var window = new Window { Width = 900, Height = 500, Content = canvas };
            window.Show();
            try
            {
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var (w, h) = TerminalCanvas.BaseCellMetrics();
                var cols = model.Emulator.Cols;
                Assert.True(cols >= 60, $"{cols} columns");
                // The canvas may be wider than the capture; the rows Codex drew stay where they are.
                var at = new Point(w * 6.5, h * 3.5);
                window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
                window.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
                Assert.Empty(opened);
                window.MouseDown(at, MouseButton.Left, RawInputModifiers.Control);
                window.MouseUp(at, MouseButton.Left, RawInputModifiers.Control);
                Assert.Equal(new[] { CodexUrl }, opened);
                var docs = new Point(w * 13.5, h * 4.5);
                window.MouseDown(docs, MouseButton.Left, RawInputModifiers.Control);
                window.MouseUp(docs, MouseButton.Left, RawInputModifiers.Control);
                Assert.Equal(new[] { CodexUrl, CodexDocs }, opened);
                window.MouseDown(at, MouseButton.Left, RawInputModifiers.Control);
                window.MouseMove(at + new Vector(w * 4, 0), RawInputModifiers.Control);
                window.MouseUp(at + new Vector(w * 4, 0), MouseButton.Left, RawInputModifiers.Control);
                Assert.Equal("wraps", canvas.SelectedText());
                Assert.Equal(2, opened.Count);
            }
            finally { window.Close(); }
        });
    }

    // ---- Ctrl marks every link (#475) ----

    private static void AssertVisibleMatchesAt(TerminalEmulator t, int top, int count)
    {
        var spans = TerminalLink.Visible(t, top, count);
        foreach (var span in spans)
        {
            Assert.InRange(span.Line, Math.Max(top, -t.ScrollbackCount), Math.Min(top + count, t.Rows) - 1);
            Assert.True(span.From < span.To);
        }
        for (var line = Math.Max(top, -t.ScrollbackCount); line < Math.Min(top + count, t.Rows); line++)
            for (var col = 0; col < t.Cols; col++)
                Assert.True(TerminalLink.At(t, line, col) == TerminalLink.In(spans, line, col), $"line {line}, col {col}");
    }

    public static TheoryData<string, int, int> Screens => new()
    {
        { CodexFrame, 60, 10 },
        { TerminalSample.LinkScreen(), TerminalSample.Cols, TerminalSample.Rows },
        { "(https://example.com/a_(b)). [https://example.com/path?q=one&two=2#part], https://[::1]:8080/path!", 12, 12 },
        { "界e\u0301 https://example.com/界\u001b[8mhttps://hidden.example\u001b[0m", 80, 5 },
        { "https://ab/界/path\r\nhttps://ab/ 界/path", 12, 4 },
        { "https://example.com/\r\nnext https://two.example/a https://three.example/b", 80, 5 },
        { "\u001b]8;;file:///etc/passwd\u0007https://visible.example/\u001b]8;;\u0007 \u001b[8m\u001b]8;;https://hidden.example/\u0007secret\u001b]8;;\u0007\u001b[0m", 60, 3 },
        { "\u001b]8;;https://long.example/" + new string('a', 5000) + "\u0007text https://shown.example/\u001b]8;;\u0007", 60, 3 },
    };

    [Theory]
    [MemberData(nameof(Screens))]
    public void VisibleLinksAreExactlyTheCellsCtrlClickOpens(string printed, int cols, int rows)
    {
        var t = new TerminalEmulator(cols, rows);
        t.Feed(printed);
        AssertVisibleMatchesAt(t, -t.ScrollbackCount, t.ScrollbackCount + t.Rows);
        // Any window of lines, also one that starts or ends inside a wrapped URL.
        for (var top = -t.ScrollbackCount; top < t.Rows; top++) AssertVisibleMatchesAt(t, top, 2);
    }

    [Fact]
    public void ScrolledBackLinesAndAnOverlongWrappedRunAgreeWithCtrlClick()
    {
        var t = new TerminalEmulator(12, 2);
        t.Feed("https://example.com/long/path\r\nend");
        Assert.True(t.ScrollbackCount > 0);
        AssertVisibleMatchesAt(t, -t.ScrollbackCount, 2);
        AssertVisibleMatchesAt(t, -1, 2);
        var stream = new TerminalEmulator(80, 260);
        stream.Feed("https://example.com/" + new string('a', 20000) + " \u001b]8;;https://osc.example/\u0007x\u001b]8;;\u0007");
        AssertVisibleMatchesAt(stream, stream.Rows - 10, 10);
        Assert.Contains(TerminalLink.Visible(stream, 0, stream.Rows), s => s.Url == "https://osc.example/");
    }

    [Fact]
    public void LinkSampleMarksHyperlinksWrappedUrlsAndMarkdownLinksOnly()
    {
        var t = new TerminalEmulator(TerminalSample.Cols, TerminalSample.Rows);
        t.Feed(TerminalSample.LinkScreen());
        var spans = TerminalLink.Visible(t, 0, t.Rows);
        const string build = "https://ci.example.com/atlas/builds/8812/logs?step=integration-tests&attempt=2&view=full&filter=failed-only";
        Assert.Equal(
            new[]
            {
                new LinkSpan(3, 16, 49, "https://example.com/atlas/pull/42"),
                // The plain URL autowraps: both its lines.
                new LinkSpan(4, 13, 100, build),
                new LinkSpan(5, 0, 20, build),
                // An OSC 8 link whose text is not its URL, as Codex prints a markdown link, and a markdown link's URL in plain text.
                new LinkSpan(6, 9, 27, "https://example.com/atlas/releases/v2.4"),
                new LinkSpan(6, 51, 94, "https://example.com/atlas/docs/contributing"),
            },
            spans);
        Assert.Equal(build, TerminalLink.In(spans, TerminalSample.LinkHover.Line, TerminalSample.LinkHover.Col));
    }

    [Theory]
    [InlineData(KeyModifiers.Control, "https://example.com/", StandardCursorType.Hand)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Meta, "https://example.com/", StandardCursorType.Hand)]
    [InlineData(KeyModifiers.None, "https://example.com/", StandardCursorType.Ibeam)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Shift, "https://example.com/", StandardCursorType.Ibeam)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt, "https://example.com/", StandardCursorType.Ibeam)]
    [InlineData(KeyModifiers.Control, null, StandardCursorType.Ibeam)]
    public void PointerIsAHandOnlyWithCtrlOverALink(KeyModifiers mods, string? link, StandardCursorType expected) =>
        Assert.Equal(expected, TerminalCanvas.CursorFor(mods, link));

    [Theory]
    [InlineData(Key.LeftCtrl, KeyModifiers.None, true, KeyModifiers.Control)]
    [InlineData(Key.RightCtrl, KeyModifiers.Control, true, KeyModifiers.Control)]
    [InlineData(Key.LeftCtrl, KeyModifiers.Control, false, KeyModifiers.None)]
    [InlineData(Key.RightCtrl, KeyModifiers.Control | KeyModifiers.Shift, false, KeyModifiers.Shift)]
    [InlineData(Key.C, KeyModifiers.Control, true, KeyModifiers.Control)]
    [InlineData(Key.LeftShift, KeyModifiers.Control | KeyModifiers.Shift, true, KeyModifiers.Control | KeyModifiers.Shift)]
    public void CtrlCountsAsHeldFromItsOwnPressToItsOwnRelease(Key key, KeyModifiers mods, bool down, KeyModifiers expected) =>
        Assert.Equal(expected, TerminalCanvas.Modifiers(key, mods, down));

    [Fact]
    public async Task CtrlHeldWithAStillPointerMarksLinksAndAHandUntilReleasedOrLeft()
    {
        await UiSession.RunAsync(async () =>
        {
            using var model = new TerminalViewModel(null, () => null);
            model.Emulator.Feed("see https://example.com/path and /srv/atlas\r\nhttps://two.example/");
            var opened = new List<string>();
            var canvas = new TerminalCanvas { Model = model, OpenLink = url => { opened.Add(url); return true; } };
            var window = new Window { Width = 900, Height = 500, Content = canvas };
            window.Show();
            try
            {
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var (w, h) = TerminalCanvas.BaseCellMetrics();
                var onLink = new Point(w * 8.5, h / 2);
                var offLink = new Point(w * 40.5, h / 2);
                window.MouseMove(onLink, RawInputModifiers.None);
                Assert.Empty(canvas.LinkMarks().Links);
                Assert.Equal(StandardCursorType.Ibeam, canvas.CursorKind);
                // Ctrl pressed and released with the pointer still.
                window.KeyPressQwerty(PhysicalKey.ControlLeft, RawInputModifiers.Control);
                var (links, hovered) = canvas.LinkMarks();
                Assert.Equal(new[] { new LinkSpan(0, 4, 28, "https://example.com/path"), new LinkSpan(1, 0, 20, "https://two.example/") }, links);
                Assert.Equal("https://example.com/path", hovered);
                Assert.Equal(StandardCursorType.Hand, canvas.CursorKind);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                window.MouseMove(offLink, RawInputModifiers.Control);
                Assert.Null(canvas.LinkMarks().Hovered);
                Assert.Equal(2, canvas.LinkMarks().Links.Count);
                Assert.Equal(StandardCursorType.Ibeam, canvas.CursorKind);
                window.MouseMove(onLink, RawInputModifiers.Control);
                Assert.Equal(StandardCursorType.Hand, canvas.CursorKind);
                // Ctrl+Shift is selection, not a link.
                window.KeyPressQwerty(PhysicalKey.ShiftLeft, RawInputModifiers.Control | RawInputModifiers.Shift);
                Assert.Empty(canvas.LinkMarks().Links);
                Assert.Equal(StandardCursorType.Ibeam, canvas.CursorKind);
                window.KeyReleaseQwerty(PhysicalKey.ShiftLeft, RawInputModifiers.Control);
                Assert.Equal(StandardCursorType.Hand, canvas.CursorKind);
                window.KeyReleaseQwerty(PhysicalKey.ControlLeft, RawInputModifiers.None);
                Assert.Empty(canvas.LinkMarks().Links);
                Assert.Equal(StandardCursorType.Ibeam, canvas.CursorKind);
                // The marks follow new output, and a click still opens the link.
                window.KeyPressQwerty(PhysicalKey.ControlLeft, RawInputModifiers.Control);
                model.Emulator.Feed("\r\n\u001b]8;;https://osc.example/\u0007docs\u001b]8;;\u0007");
                Assert.Contains(new LinkSpan(2, 0, 4, "https://osc.example/"), canvas.LinkMarks().Links);
                window.MouseDown(onLink, MouseButton.Left, RawInputModifiers.Control);
                window.MouseUp(onLink, MouseButton.Left, RawInputModifiers.Control);
                Assert.Equal(new[] { "https://example.com/path" }, opened);
                // The canvas has the focus now; with the pointer gone the focused pane still marks while Ctrl is held, until it loses focus.
                window.MouseMove(new Point(-5, -5), RawInputModifiers.Control);
                canvas.RaiseEvent(new PointerEventArgs(InputElement.PointerExitedEvent, canvas, new Pointer(0, PointerType.Mouse, true), window, default, 0,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.Control));
                Assert.True(canvas.IsFocused);
                Assert.NotEmpty(canvas.LinkMarks().Links);
                Assert.Null(canvas.LinkMarks().Hovered);
                window.Focus();
                canvas.Focusable = false;
                window.FocusManager?.ClearFocus();
                Assert.False(canvas.IsFocused);
                Assert.Empty(canvas.LinkMarks().Links);
                Assert.Equal(StandardCursorType.Ibeam, canvas.CursorKind);
                await Task.CompletedTask;
            }
            finally { window.Close(); }
        });
    }
}
