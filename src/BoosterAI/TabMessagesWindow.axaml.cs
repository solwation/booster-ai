using Avalonia.Input;

namespace BoosterAI;

/// <summary>The messages between a project's tabs (#791); Escape closes it.</summary>
public partial class TabMessagesWindow : ZoomableWindow
{
    // Required by the XAML previewer.
    public TabMessagesWindow() : this(Preview()) { }
    private static TabMessagesViewModel Preview()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new()] });
        return new(vm, vm.Tabs[0]);
    }

    internal TabMessagesWindow(TabMessagesViewModel model)
    {
        DataContext = model;
        InitializeComponent();
        model.Follow();
        Closed += (_, _) => model.Stop();
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
            e.Handled = true;
            Close();
        };
    }
}
