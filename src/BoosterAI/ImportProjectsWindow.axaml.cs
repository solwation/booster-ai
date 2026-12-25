using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace BoosterAI;

/// <summary>"Hitta projekt": lists git/AI project folders under Documents; closes with the ones to import.</summary>
public partial class ImportProjectsWindow : ZoomableWindow
{
    private readonly ImportViewModel _vm;

    // Required by the XAML previewer.
    public ImportProjectsWindow() : this(new ImportViewModel([])) { }

    public ImportProjectsWindow(ImportViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        Closed += (_, _) => _vm.Cancel();
    }

    /// <summary>Shows the dialog over <paramref name="owner"/>, scanning the configured search folder (default Documents), and imports what is picked.</summary>
    public static async Task FindProjects(Window owner, MainViewModel main)
    {
        var vm = new ImportViewModel(main.ProjectPaths);
        var dialog = new ImportProjectsWindow(vm);
        var root = ProjectScanner.ResolveRoot(main.ProjectSearchRoot, out var isDefault);
        _ = vm.ScanAsync(root, includeRoot: !isDefault);
        if (await dialog.ShowDialog<IReadOnlyList<FoundProject>?>(owner) is { } picked) main.Import(picked);
    }

    private void OnImport(object? sender, RoutedEventArgs e) => Close(_vm.Selected);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private async void OnPickRoot(object? sender, RoutedEventArgs e) => await PickRootAsync(PickFolderAsync);

    private async Task<string?> PickFolderAsync()
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Loc.Get("import.root.tip"),
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(_vm.Root),
        });
        return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
    }

    /// <summary>Scans the folder <paramref name="pick"/> returns; a picker that fails says so and keeps the current list.</summary>
    internal async Task PickRootAsync(Func<Task<string?>> pick)
    {
        PickerFailed.IsVisible = false;
        string? path;
        try { path = await pick(); }
        catch (Exception ex)
        {
            PickerFailed.Text = Loc.Format("status.pickerFailed", ex.Message);
            PickerFailed.IsVisible = true;
            return;
        }
        if (path is not null) await _vm.ScanAsync(path);
    }
}
