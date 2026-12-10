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
        await UiSession.Run(async () =>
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
                foreach (var mods in new[] { RawInputModifiers.None, RawInputModifiers.Control })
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
}
