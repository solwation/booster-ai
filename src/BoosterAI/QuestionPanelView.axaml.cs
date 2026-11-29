using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>The questions behind a tab's question badge (#249); MainWindow shows it in a flyout below the badge.</summary>
public partial class QuestionPanelView : UserControl
{
    public QuestionPanelView() => InitializeComponent();

    private TabViewModel? _tab;

    /// <summary>
    /// Questions also leave without a click here: a stale one is removed at the tab's next reading (#328), or another
    /// window answered it. When the last one goes, the panel closes instead of staying open empty.
    /// </summary>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_tab is not null) _tab.PropertyChanged -= OnTabChanged;
        _tab = DataContext as TabViewModel;
        if (_tab is not null) _tab.PropertyChanged += OnTabChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_tab is not null) _tab.PropertyChanged -= OnTabChanged;
        _tab = null;
    }

    private void OnTabChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabViewModel.HasQuestionBadge)) Avalonia.Threading.Dispatcher.UIThread.Post(CheckEmpty);
    }

    /// <summary>The last question was answered or went stale and was removed (#328): the panel has nothing left to show.</summary>
    internal event Action? Emptied;

    private void OnOption(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: QuestionOption option }) option.Choose();
        CheckEmpty();
    }

    private void OnSend(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: QuestionViewModel question }) question.SendFreeText();
        CheckEmpty();
    }

    private void OnFreeTextKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox { DataContext: QuestionViewModel question }) return;
        e.Handled = true;
        question.SendFreeText();
        CheckEmpty();
    }

    private void CheckEmpty()
    {
        if (DataContext is TabViewModel { HasQuestionBadge: false }) Emptied?.Invoke();
    }

    /// <summary>Keyboard focus goes to the first answer control (an option or the free text), else the panel.</summary>
    internal void FocusContent()
    {
        var first = this.GetVisualDescendants().OfType<Control>()
            .FirstOrDefault(c => c is Button or TextBox && c.IsEffectivelyVisible && c.IsEffectivelyEnabled);
        if (first is not null) first.Focus(NavigationMethod.Tab);
        else QuestionScroll.Focus(NavigationMethod.Tab);
    }
}
