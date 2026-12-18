using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace BoosterAI;

internal partial class AgentModelPickerWindow : ZoomableWindow
{
    internal AgentModelPickerViewModel Model { get; }
    private readonly DispatcherTimer _validity = new() { Interval = TimeSpan.FromMilliseconds(300) };
    internal Func<TabConfig, bool, Task<PickerRestartAnswer>>? ConfirmForTest;
    internal Action<TabViewModel>? RestartForTest;
    internal AgentModelPickerWindow(AgentModelPickerViewModel model)
    {
        Model = model; DataContext = model; InitializeComponent();
        Opened += (_, _) =>
        {
            _validity.Start();
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsVisible) return;
                AgentCards.UpdateLayout();
                if (AgentCards.SelectedItem is { } selected && AgentCards.ContainerFromItem(selected) is Control item) item.Focus(NavigationMethod.Tab);
                else AgentCards.Focus(NavigationMethod.Tab);
            });
        };
        _validity.Tick += (_, _) => model.RefreshValidity();
        Closed += (_, _) => { _validity.Stop(); model.Dispose(); };
        Closing += (_, e) => { if (model.Busy && e.CloseReason == WindowCloseReason.WindowClosing) e.Cancel = true; };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; if (!model.Busy) Close(false); }
        }, RoutingStrategies.Tunnel);
    }
    private async void OnApply(object? sender, RoutedEventArgs e)
    {
        if (await Model.ApplyAsync(ConfirmForTest ?? Confirm, RestartForTest)) Close(true);
    }
    private async Task<PickerRestartAnswer> Confirm(TabConfig next, bool askContext)
    {
        var question = new ConfirmRestartWindow(Model.Tab, next, askContext);
        var choice = await question.ShowDialog<RestartChoice>(this);
        return new(choice, askContext ? question.SendContext : null);
    }
    private void OnCancel(object? sender, RoutedEventArgs e) { if (!Model.Busy) Close(false); }
}
