using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#317: the main list's Agent, Model and Start command boxes show only their value at rest; the frame and chevron appear on hover, focus and while open.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class QuietBoxTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-quiet-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public QuietBoxTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void RowBoxesAreQuietAndOnlyTheirFrameAndChevronAppearWithoutMovingTheValue()
    {
        var r = UiSession.Run(() =>
        {
            var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true, Llm = "claude" }] });
            vm.ShowSampleCommands();
            var window = new MainWindow(vm) { Width = 1400, Height = 700 };
            window.Show();
            void Pump() { for (var i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Thread.Sleep(60); } }
            Pump();
            try
            {
                var boxes = window.GetVisualDescendants().OfType<ComboBox>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("field")).ToList();
                var quiet = boxes.Select(b => b.Classes.Contains("quiet")).ToList();
                var box = boxes.First(b => b.Classes.Contains("agent-choice"));
                var content = box.GetVisualDescendants().OfType<ContentControl>().Single(c => c.Name == "ContentPresenter");
                var frame = box.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Background");
                var glyph = box.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.TemplatedControl>().Single(g => g.Name == "DropDownGlyph");
                double X() => content.TranslatePoint(new Point(0, 0), window)!.Value.X;
                var (x0, f0, g0) = (X(), frame.Opacity, glyph.Opacity);
                box.Classes.Add("hot");
                Pump();
                
                Pump();
                var (x1, f1, g1) = (X(), frame.Opacity, glyph.Opacity);
                return (quiet, x0, f0, g0, x1, f1, g1);
            }
            finally { window.Close(); }
        });
        Assert.Equal(3, r.quiet.Count);
        Assert.All(r.quiet, Assert.True);
        Assert.Equal(0, r.f0);
        Assert.Equal(0, r.g0);
        Assert.True(r.f1 > 0, "the frame starts to appear on hover");
        Assert.True(r.g1 > 0, "the chevron starts to appear on hover");
        Assert.Equal(r.x0, r.x1, 0.01);
    }
}
