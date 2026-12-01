using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// The usage detail view (#350) inside the main window. It raises <see cref="BackRequested"/> for Tillbaka, Esc and Backspace
/// (never for a Backspace typed in a text field: <see cref="ClosesOn"/>), and the status popup's actions for the window to run.
/// </summary>
public partial class UsageDetailView : UserControl
{
    public UsageDetailView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Bubble);
        // Tunnel: the TextBox inserts a new line for Enter itself (AcceptsReturn) before a bubbling handler would see the key.
        CommandBox.AddHandler(KeyDownEvent, OnCommandKeyDown, RoutingStrategies.Tunnel);
    }

    internal event Action? BackRequested;
    internal event Action? RestartRequested;
    internal event Action? UseResetRequested;

    /// <summary>
    /// Esc, or Backspace outside a text field, closes the view. Without modifiers only: Alt+Backspace and the like stay with
    /// whatever has the focus.
    /// </summary>
    internal static bool ClosesOn(Key key, KeyModifiers modifiers, object? source) =>
        modifiers == KeyModifiers.None && (key == Key.Escape || key == Key.Back && !InTextField(source));

    private static bool InTextField(object? source) =>
        source is TextBox || source is Visual v && v.GetVisualAncestors().OfType<TextBox>().Any();

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled || !ClosesOn(e.Key, e.KeyModifiers, e.Source)) return;
        e.Handled = true;
        BackRequested?.Invoke();
    }

    private void OnBack(object? sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void OnRestart(object? sender, RoutedEventArgs e)
    {
        if (DataContext is UsageDetailViewModel { CanRestart: true }) RestartRequested?.Invoke();
    }

    private void OnUseReset(object? sender, RoutedEventArgs e)
    {
        if (DataContext is UsageDetailViewModel { CanUseReset: true }) UseResetRequested?.Invoke();
    }

    // #351: an open question is answered through the tab's QuestionViewModel, as in the main window's question panel.
    private void OnMessageOption(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: QuestionOption option }) option.Choose();
    }

    private void OnMessageSend(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentMessageItem item }) item.SendFreeText();
    }

    private void OnMessageFreeTextKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox { DataContext: AgentMessageItem item }) return;
        e.Handled = true;
        item.SendFreeText();
    }

    // #353: Enter sends (or queues), Shift+Enter is a new line; text typed later than the receipt stays in the box.
    internal static bool SendsOn(Key key, KeyModifiers modifiers) => key == Key.Enter && modifiers == KeyModifiers.None;

    private void OnCommandKeyDown(object? sender, KeyEventArgs e)
    {
        if (!SendsOn(e.Key, e.KeyModifiers) || DataContext is not UsageDetailViewModel vm) return;
        e.Handled = true;
        vm.SendCommand();
    }

    private void OnCommandSend(object? sender, RoutedEventArgs e) => (DataContext as UsageDetailViewModel)?.SendCommand();

    private void OnCommandCancel(object? sender, RoutedEventArgs e) => (DataContext as UsageDetailViewModel)?.CancelCommand();

    /// <summary>
    /// The view opens with the focus on Tillbaka, so the keyboard starts at the top; its focus frame shows only when the keyboard
    /// opened the view (<paramref name="method"/> Tab), not after a click.
    /// </summary>
    internal void FocusBack(NavigationMethod method) => BackButton.Focus(method == NavigationMethod.Tab ? NavigationMethod.Tab : NavigationMethod.Unspecified);
}
