using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

internal partial class VoicePromptWindow : ZoomableWindow
{
    internal VoicePromptViewModel Model { get; }
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    internal Action<KeyEventArgs>? PushToTalkDown, PushToTalkUp;
    internal Action? PushToTalkLostFocus;
    internal bool Sample;
    internal Action<Key>? DismissKey;
    internal Func<IReadOnlyList<VoiceRecipient>>? RefreshRecipients;
    internal Task Cleanup { get; private set; } = Task.CompletedTask;

    internal VoicePromptWindow(VoicePromptViewModel model)
    {
        Model = model; DataContext = model; InitializeComponent();
        _timer.Tick += (_, _) => model.Tick();
        model.Sent += Close;
        Opened += async (_, _) => { if (!Sample) { _timer.Start(); await model.StartAsync(); } };
        Closed += (_, _) => { _timer.Stop(); model.Sent -= Close; Cleanup = model.DisposeAsync().AsTask(); };
        AddHandler(KeyDownEvent, OnDialogKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, e) => PushToTalkUp?.Invoke(e), RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            var control = e.Source as Control;
            if (control == StopButton || control?.GetVisualAncestors().Contains(StopButton) == true) return;
            model.UserInteracted();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) => _ = StopForFocusLossAsync();
    }
    internal Task StopForFocusLossAsync()
    {
        // KeyUp may go to another application after Alt+Tab. Do not retain a held key indefinitely.
        PushToTalkLostFocus?.Invoke();
        Model.UserInteracted();
        return Model.StopAsync();
    }
    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        PushToTalkDown?.Invoke(e);
        if (e.Handled) return;
        Model.UserInteracted();
        if (e.Key == Key.Escape) { e.Handled = true; DismissKey?.Invoke(e.Key); Close(); }
        else if (e.Key == Key.Return && e.KeyModifiers == KeyModifiers.None && AnswerText.IsKeyboardFocusWithin)
        {
            // Enter in the answer field answers the question (#568); it never sends.
            e.Handled = true; _ = Model.AnswerAsync();
        }
        else if (e.Key == Key.Return && e.KeyModifiers == KeyModifiers.None)
        {
            // Return is consumed even while loading; it must never reach the recipient terminal.
            e.Handled = true; DismissKey?.Invoke(e.Key); _ = Model.SendAsync();
        }
    }
    private void OnRecipientsOpened(object? sender, EventArgs e)
    {
        Model.UserInteracted();
        if (RefreshRecipients is not null) Model.UpdateRecipients(RefreshRecipients());
    }
    private async void OnStop(object? sender, RoutedEventArgs e) => await Model.StopAsync();
    private async void OnAgain(object? sender, RoutedEventArgs e)
    {
        if (RefreshRecipients is not null) Model.UpdateRecipients(RefreshRecipients());
        await Model.StartAsync();
    }
    private async void OnRewrite(object? sender, RoutedEventArgs e) => await Model.RewriteAsync();
    private async void OnAnswer(object? sender, RoutedEventArgs e) => await Model.AnswerAsync();
    private void OnSkipQuestion(object? sender, RoutedEventArgs e) => Model.SkipQuestion();
    private void OnRestore(object? sender, RoutedEventArgs e) => Model.Restore();
    private void OnClear(object? sender, RoutedEventArgs e) => Model.Clear();
    private void OnSend(object? sender, RoutedEventArgs e) => _ = Model.SendAsync();
    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
