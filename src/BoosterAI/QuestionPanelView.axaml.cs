using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// The questions behind a tab's question badge (#249); MainWindow shows it in a flyout below the badge, and the embedded terminal
/// view (#386) in place (<see cref="Embedded"/>).
/// </summary>
public partial class QuestionPanelView : UserControl
{
    public QuestionPanelView()
    {
        InitializeComponent();
        // Handle Enter before the multiline TextBox inserts a line break. Shift+Enter stays native.
        AddHandler(KeyDownEvent, OnFreeTextKeyDown, RoutingStrategies.Tunnel);
    }

    private TabViewModel? _tab;
    private bool _embedded;

    /// <summary>
    /// In the terminal view (#386): the tab's own questions (<see cref="TabViewModel.TerminalQuestions"/>, not its subtabs'), as wide
    /// as the view, on a surface without the popup's margin and shadow.
    /// </summary>
    public bool Embedded
    {
        get => _embedded;
        set
        {
            if (_embedded == value) return;
            // Embedded is only ever switched on (from XAML); it replaces the XAML GroupQuestions binding for good.
            if (!value) throw new InvalidOperationException("An embedded question panel cannot be switched back");
            _embedded = true;
            QuestionList.Width = double.NaN;
            Surface.Classes.Set("embedded", true);
            // #450: no reflection Binding here. Published builds are trimmed (TrimMode=full), which strips the property
            // metadata a reflection binding needs, so the embedded panel opened empty while Debug builds and tests worked.
            QuestionList.ClearValue(ItemsControl.ItemsSourceProperty);
            ShowTerminalQuestions();
        }
    }

    /// <summary>
    /// The embedded panel's questions are assigned directly from the tab (trim-safe); the XAML's compiled
    /// <see cref="TabViewModel.GroupQuestions"/> binding applies otherwise.
    /// </summary>
    private void ShowTerminalQuestions()
    {
        if (_embedded) QuestionList.ItemsSource = (DataContext as TabViewModel)?.TerminalQuestions;
    }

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
        ShowTerminalQuestions();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_tab is not null) _tab.PropertyChanged -= OnTabChanged;
        _tab = null;
    }

    private void OnTabChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_embedded && e.PropertyName == nameof(TabViewModel.TerminalQuestions))
        {
            ShowTerminalQuestions();
            // The old answer control can disappear while the agent replaces its question.
            // Keep the keyboard in the panel without preselecting a new answer.
            if (_tab is { HasTerminalQuestions: true } && IsEffectivelyVisible && !IsKeyboardFocusWithin)
            {
                QuestionScroll.ScrollToHome();
                QuestionScroll.Focus(NavigationMethod.Tab);
            }
        }
        if (e.PropertyName == (_embedded ? nameof(TabViewModel.HasTerminalQuestions) : nameof(TabViewModel.HasQuestionBadge)))
            Avalonia.Threading.Dispatcher.UIThread.Post(CheckEmpty);
    }

    /// <summary>The last question was answered or went stale and was removed (#328): the panel has nothing left to show.</summary>
    internal event Action? Emptied;

    /// <summary>A question here was answered (or turned out answered elsewhere); not raised when writing the answer failed.</summary>
    internal event Action? Answered;

    private void OnOption(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: QuestionOption option }) Done(option.Choose());
        CheckEmpty();
    }

    private void OnSend(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: QuestionViewModel question }) Done(question.SendFreeText());
        CheckEmpty();
    }

    private void OnFreeTextKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || e.Source is not TextBox { DataContext: QuestionViewModel question }) return;
        e.Handled = true;
        Done(question.SendFreeText());
        CheckEmpty();
    }

    private void Done(AnswerResult? result)
    {
        if (result is AnswerResult.Answered or AnswerResult.AlreadyAnswered or AnswerResult.UnknownQuestion) Answered?.Invoke();
    }

    private void CheckEmpty()
    {
        if (DataContext is TabViewModel tab && !(_embedded ? tab.HasTerminalQuestions : tab.HasQuestionBadge)) Emptied?.Invoke();
    }

    /// <summary>Focus a visible answer control. Never scroll past the question to reach one.</summary>
    internal void FocusContent()
    {
        QuestionScroll.ScrollToHome();
        UpdateLayout();
        var first = this.GetVisualDescendants().OfType<Control>()
            .FirstOrDefault(c => c is Button or TextBox && c.IsEffectivelyVisible && c.IsEffectivelyEnabled);
        if (first is not null && first.TranslatePoint(new Point(0, first.Bounds.Height), QuestionScroll) is { } bottom
            && bottom.Y <= QuestionScroll.Bounds.Height) first.Focus(NavigationMethod.Tab);
        else QuestionScroll.Focus(NavigationMethod.Tab);
    }
}
