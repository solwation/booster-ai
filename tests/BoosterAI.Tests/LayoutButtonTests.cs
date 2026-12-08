using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;
using PathShape = Avalonia.Controls.Shapes.Path;

namespace BoosterAI.Tests;

/// <summary>
/// The terminal view's Layout dropdown button (#419):
/// quiet at rest (no frame or chevron until hover, focus or open) with zero layout shift,
/// and a vertically centred chevron aligned with the layout glyph and label.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class LayoutButtonTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-layout-btn").FullName;
    private readonly string _language = Loc.Language;

    public LayoutButtonTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("en");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static Rect BoundsIn(Visual control, Visual ancestor)
    {
        var origin = control.TranslatePoint(new Point(0, 0), ancestor) ?? default;
        return new Rect(origin, control.Bounds.Size);
    }

    [Fact]
    public void LayoutButtonIsQuietAtRestShowsFrameAndChevronWhenHoveredOrOpenAndCentersChevronVertically()
    {
        var (classesOk, restBgOpacity, restChevronOpacity, hotBgOpacity, hotChevronOpacity, openBgOpacity, openChevronOpacity,
            shiftX, chevronCenterDelta, chevronHeightRatio) = UiSession.Run(() =>
        {
            var vm = new MainViewModel(new AppConfig
            {
                TerminalLayout = "grid-2x2",
                Tabs =
                [
                    new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true },
                    new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Enabled = true },
                ],
            });
            foreach (var tab in vm.Tabs)
            {
                tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab" + tab.Name);
                tab.LaunchedAs = tab.ToConfig(forLaunch: true);
                tab.SetState(TabState.Running, null, activity: Activity.Idle);
            }

            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                void Pump()
                {
                    for (var i = 0; i < 6; i++)
                    {
                        Dispatcher.UIThread.RunJobs();
                        window.UpdateLayout();
                        Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        Thread.Sleep(60);
                    }
                }

                window.OpenTerminalView(vm.Tabs[0]);
                Pump();

                var view = window.TerminalViewControl;
                var button = view.FindControl<Button>("LayoutButton")!;
                var glyph = view.FindControl<LayoutGlyph>("LayoutButtonGlyph")!;
                var chevron = view.FindControl<PathShape>("LayoutChevron")!;
                var bg = button.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Background");

                var hasClasses = button.Classes.Contains("agent-info") && button.Classes.Contains("layout-btn") && button.Classes.Contains("quiet");
                var restBg = bg.Opacity;
                var restChev = chevron.Opacity;
                var restGlyphX = BoundsIn(glyph, button).X;

                var glyphRect = BoundsIn(glyph, button);
                var chevRect = BoundsIn(chevron, button);
                var centerDelta = Math.Abs(chevRect.Center.Y - glyphRect.Center.Y);
                var ratio = chevRect.Width > 0 ? chevRect.Height / chevRect.Width : 0;

                button.Classes.Add("hot");
                Pump();
                var hotBg = bg.Opacity;
                var hotChev = chevron.Opacity;
                var hotGlyphX = BoundsIn(glyph, button).X;
                button.Classes.Remove("hot");
                Pump();

                view.OpenLayoutMenu();
                Pump();
                var openBg = bg.Opacity;
                var openChev = chevron.Opacity;
                button.Flyout?.Hide();
                Pump();

                return (hasClasses, restBg, restChev, hotBg, hotChev, openBg, openChev,
                    Math.Abs(hotGlyphX - restGlyphX), centerDelta, ratio);
            }
            finally { window.Close(); }
        });

        Assert.True(classesOk);
        Assert.Equal(0, restBgOpacity);
        Assert.Equal(0, restChevronOpacity);
        Assert.Equal(1, hotBgOpacity);
        Assert.Equal(1, hotChevronOpacity);
        Assert.Equal(1, openBgOpacity);
        Assert.Equal(1, openChevronOpacity);
        Assert.True(shiftX <= 0.1, $"Expected no horizontal shift on hover, got {shiftX}");
        Assert.True(chevronCenterDelta <= 1.5, $"Expected chevron vertically centred with glyph, delta={chevronCenterDelta}");
        Assert.True(chevronHeightRatio < 0.75, $"Expected compact chevron height/width ratio, got {chevronHeightRatio}");
    }
}
