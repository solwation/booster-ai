using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// #348: the wheel over a closed ComboBox scrolls the surrounding list in every window, not only in the settings (#347); a
/// chosen agent or model in a project row survives a scroll back up over it.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ComboBoxWheelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-combowheel-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public ComboBoxWheelTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose()
    {
        Loc.Use(_language);
        Directory.Delete(_root, recursive: true);
    }

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheMouseWheelOverAProjectRowsAgentOrModelScrollsTheListInsteadOfChangingTheChoice(bool model)
    {
        var tabs = Enumerable.Range(0, 30).Select(i => new TabConfig { Name = "P" + i, Directory = "/srv/p" + i, Enabled = true, Llm = "claude", Model = "opus" }).ToList();
        var result = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(new AppConfig { MainZoomPercent = 100, MainZoomAuto = false, Tabs = tabs });
            var window = new MainWindow(vm) { Width = 1100, Height = 500 };
            window.Show();
            Settle(window);
            try
            {
                var combo = window.GetVisualDescendants().OfType<ComboBox>()
                    .Where(c => c.IsEffectivelyVisible && c.Bounds.Height > 0 && c.IsEditable == model && (model || c.Classes.Contains("agent-choice"))).ElementAt(3);
                var list = combo.GetVisualAncestors().OfType<ScrollViewer>().First(s => s.Extent.Height > s.Viewport.Height);
                combo.Focus();
                Settle(window);
                var row = (TabViewModel)combo.DataContext!;
                var agent = row.SelectedAgentChoice?.Name;
                var llm = row.Llm;
                var text = row.Model;
                Point Centre() => combo.TranslatePoint(new Point(combo.Bounds.Width / 2, combo.Bounds.Height / 2), window)!.Value;
                window.MouseMove(Centre());
                window.MouseWheel(Centre(), new Vector(0, -1));
                Settle(window);
                var down = list.Offset.Y;
                for (var i = 0; i < 3; i++) { window.MouseWheel(Centre(), new Vector(0, 1)); Settle(window); }
                return (down, up: list.Offset.Y, same: agent == row.SelectedAgentChoice?.Name && llm == row.Llm && text == row.Model, row.Llm, row.Model);
            }
            finally { window.Close(); }
        });
        Assert.True(result.down > 0, $"the list scrolled down ({result.down})");
        Assert.Equal(0, result.up);
        Assert.True(result.same, $"the choice survived ({result.Llm}, {result.Model})");
    }
}
