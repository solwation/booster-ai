using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace BoosterAI;

public partial class MainWindow
{
    private AgentModelPickerWindow? _agentModelPicker;
    private async void OnAgentModelPicker(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TabViewModel tab } control) await OpenAgentModelPickerAsync(tab, control);
    }
    internal async Task OpenAgentModelPickerAsync(TabViewModel tab, Control? origin = null)
    {
        if (_agentModelPicker is { } current) { current.Activate(); return; }
        if (!_vm.Tabs.Contains(tab) || _vm.IsClosingAll || tab.IsClosing) return;
        var picker = _agentModelPicker = new AgentModelPickerWindow(new(tab)) { ZoomState = _vm.WindowZoom };
        origin?.Classes.Add("open");
        try { await picker.ShowDialog<bool>(DialogOwner); }
        finally
        {
            _agentModelPicker = null;
            origin?.Classes.Remove("open");
            Dispatcher.UIThread.Post(() =>
            {
                if (_terminalOpen && TerminalViewTab == tab) TerminalPage.FocusTerminal();
                else if (origin?.IsEffectivelyVisible == true) origin.Focus(NavigationMethod.Tab);
            });
        }
    }
}
