using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// Published builds are trimmed (TrimMode=full, tools/publish.sh), so a reflection binding can lose the property it names
/// and show nothing in a release while Debug and these tests work (#450, #470). Views use compiled bindings or trim-safe
/// code instead; tools/publish.sh also fails on any IL2026 trimming warning for BoosterAI's own code.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TrimSafeBindingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("booster-trim-bindings-").FullName;
    private readonly string _language = Loc.Language;

    public TrimSafeBindingTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "BoosterAI.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }

    [Fact]
    public void NoViewUsesReflectionBindings()
    {
        var src = Path.Combine(RepoRoot(), "src", "BoosterAI");
        var offenders = Directory.EnumerateFiles(src, "*.axaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: Path.GetFileName(f), Line: i + 1, Text: line)))
            .Where(l => l.Text.Contains("ReflectionBinding", StringComparison.Ordinal) || l.Text.Contains("CompileBindings=\"False\"", StringComparison.OrdinalIgnoreCase))
            .Select(l => $"{l.File}:{l.Line}")
            .ToArray();
        Assert.Empty(offenders);
        Assert.Contains("<AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>",
            File.ReadAllText(Path.Combine(src, "BoosterAI.csproj")));
    }

    [Fact]
    public void PublishFailsOnIl2026ForBoosterAisOwnCode()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "tools", "publish.sh"));
        Assert.Contains("-p:PublishTrimmed=true -p:TrimMode=full", script);
        Assert.Contains("warning IL2026", script);
        Assert.Contains("exit 1", script);
    }

    [Theory]
    [InlineData("sv")]
    [InlineData("en")]
    public void AccountStatisticsDropdownsShowTheirLabelsWithoutReflection(string language)
    {
        var texts = UiSession.Run(() =>
        {
            Loc.Use(language);
            using var vm = new MainViewModel(new AppConfig { ShowModelGauges = true });
            vm.ReadTokenStatistics = (_, _, _, _, _, _, _) => Task.FromResult(TokenReport.Without(TokenReportState.Available));
            vm.ShowSampleLimitsForAll();
            vm.RefreshModelGauges();
            var window = new MainWindow(vm) { Width = 1200, Height = 820 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var restore = WithoutReflectionBindings();
            try
            {
                var model = window.OpenAccountStatistics(vm.ModelGaugeItems.First(c => c.Agent == "codex"), sample: true);
                var now = vm.LimitsClock();
                model.SetReport(new(TokenReportState.Available, [new(now.AddHours(-1), "gpt-atlas", null, 100, 10)]), now);
                Dispatcher.UIThread.RunJobs();
                var view = window.GetVisualDescendants().OfType<AccountStatisticsView>().Single();
                return Dropdowns(view, 4);
            }
            finally
            {
                restore();
                window.Close();
            }
        });
        Assert.All(texts, t => Assert.Equal(t.Expected, t.Shown));
        Assert.Contains(texts, t => t.Expected == "gpt-atlas");
    }

    [Theory]
    [InlineData("sv")]
    [InlineData("en")]
    public void UsageDetailDropdownsShowTheirLabelsWithoutReflection(string language)
    {
        var texts = UiSession.Run(() =>
        {
            Loc.Use(language);
            using var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true }] });
            vm.ReadTokenStatistics = (_, _, _, _, _, _, _) => Task.FromResult(TokenReport.Without(TokenReportState.Available));
            vm.ShowSampleLimitsForAll();
            vm.Tabs[0].SetState(TabState.Running, null);
            var window = new MainWindow(vm) { Width = 1200, Height = 900 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var restore = WithoutReflectionBindings();
            try
            {
                window.OpenUsageDetail(vm.Tabs[0], sample: true);
                window.UsageDetailModel!.ShowSampleTokens();
                Dispatcher.UIThread.RunJobs();
                var view = window.GetVisualDescendants().OfType<UsageDetailView>().Single();
                return Dropdowns(view, 2);
            }
            finally
            {
                restore();
                window.Close();
            }
        });
        Assert.All(texts, t => Assert.Equal(t.Expected, t.Shown));
    }

    /// <summary>Opens each of the view's <paramref name="count"/> visible dropdowns and returns, for the selection box and every
    /// list entry, the label the item carries and the text actually shown.</summary>
    private static List<(string Expected, string Shown)> Dropdowns(Control view, int count)
    {
        var boxes = view.GetVisualDescendants().OfType<ComboBox>().Where(b => b.IsEffectivelyVisible).ToList();
        Assert.Equal(count, boxes.Count);
        var result = new List<(string, string)>();
        foreach (var box in boxes)
        {
            result.Add((Label(box.SelectedItem), Shown(box)));
            box.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            var items = box.GetRealizedContainers().OfType<ComboBoxItem>().ToList();
            Assert.Equal(box.ItemCount, items.Count);
            result.AddRange(items.Select(item => (Label(item.Content), Shown(item))));
            box.IsDropDownOpen = false;
            Dispatcher.UIThread.RunJobs();
        }
        return result;
    }

    private static string Label(object? item) => item switch
    {
        StatisticsPeriod p => p.Label,
        StatisticsMetric m => m.Label,
        StatisticsFilter<string?> f => f.Label,
        StatisticsFilter<int> f => f.Label,
        _ => throw new InvalidOperationException($"Unexpected dropdown item {item?.GetType().Name}"),
    };

    private static string Shown(Control control) =>
        string.Concat(control.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text));

    /// <summary>Removes the reflection bindings' property accessors (what trimming takes away); returns the restore action.</summary>
    private static Action WithoutReflectionBindings()
    {
#pragma warning disable CS0618 // BindingPlugins is the reflection bindings' only extension point.
        var accessors = Avalonia.Data.Core.Plugins.BindingPlugins.PropertyAccessors;
#pragma warning restore CS0618
        var saved = accessors.ToList();
        accessors.Clear();
        return () =>
        {
            accessors.Clear();
            foreach (var a in saved) accessors.Add(a);
        };
    }
}
