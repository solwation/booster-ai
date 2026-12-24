using Avalonia.Controls;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#751: a folder picker that fails in "Hitta projekt" says so and keeps the list.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ImportPickerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-importpicker-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public ImportPickerTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailingPickerShowsAnErrorAndKeepsTheList(bool withResults)
    {
        var (before, after, visible, text, cleared, expected) = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new ImportViewModel([]);
            if (withResults) vm.ShowSample("/srv");
            var window = new ImportProjectsWindow(vm);
            window.Show();
            try
            {
                var count = vm.Items.Count;
                var error = window.FindControl<SelectableTextBlock>("PickerFailed")!;
                window.PickRootAsync(() => Task.FromException<string?>(new InvalidOperationException("boom"))).GetAwaiter().GetResult();
                var shown = (vm.Items.Count, error.IsVisible, error.Text);
                window.PickRootAsync(() => Task.FromResult<string?>(null)).GetAwaiter().GetResult();
                return (count, shown.Count, shown.IsVisible, shown.Text, !error.IsVisible, Loc.Format("status.pickerFailed", "boom"));
            }
            finally { window.Close(); }
        });
        Assert.Equal(withResults, before > 0);
        Assert.Equal(before, after);
        Assert.True(visible);
        Assert.Equal(expected, text);
        Assert.True(cleared);
    }
}
