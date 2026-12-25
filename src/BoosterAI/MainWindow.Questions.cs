using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>The question badge's panel (#249), opened by a click on the badge, Enter/Space on it, or a notification's click.</summary>
public partial class MainWindow
{
    private Flyout? _questionFlyout;
    private Control? _questionTarget;
    /// <summary>The open question panel; the screenshot draws it.</summary>
    internal QuestionPanelView? QuestionPanel { get; private set; }

    private void OnQuestionBadge(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TabViewModel tab } target) return;
        if (_questionTarget == target && _questionFlyout?.IsOpen == true) { CloseQuestions(restoreFocus: true); return; }
        ShowQuestions(target, tab);
    }

    /// <summary>A notification's click: the questions of the tab that asked last (MainViewModel.QuestionTarget), if any is open.</summary>
    public void OpenLatestQuestion()
    {
        // A permission prompt notified after the latest question (#295): its click goes to that tab instead.
        if (_vm.ApprovalClickTarget() is { } waiting) { Dispatcher.UIThread.Post(() => GoToApproval(waiting), DispatcherPriority.Loaded); return; }
        // A done notification (#620): its click shows the tab's terminal, once (#627).
        if (_vm.TakeDoneClickTarget() is { } done) { Dispatcher.UIThread.Post(() => GoToApproval(done), DispatcherPriority.Loaded); return; }
        if (_vm.QuestionTarget() is not { } tab) return;
        if (_detached.FirstOrDefault(w => w.Shows(tab)) is { } detached) { detached.ShowQuestion(tab); return; }
        // The terminal view hides the main page and its badges (#386): it shows the asking tab (focusing its pane or switching the active pane)
        // with the keyboard in its question, which the view shows in place.
        if (_terminalOpen)
        {
            OpenQuestionInTerminalView(tab);
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (QuestionBadge(tab) is not { } target) return;
            target.BringIntoView();
            ShowQuestions(target, tab);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Shows <paramref name="tab"/> in the open terminal view with the keyboard in its first open question (#386, #399).</summary>
    internal void OpenQuestionInTerminalView(TabViewModel tab)
    {
        // #482: a usage page opened over the view gives way to it first.
        CloseUsageDetail();
        CloseAccountStatistics();
        if (_effectiveLayout.IsMulti)
        {
            var existing = _panes.FindIndex(m => m?.Tab == tab);
            if (existing >= 0)
            {
                _focusedPane = existing;
                TerminalPage.SetFocusedPane(existing, focusKeyboard: false);
            }
            else
            {
                SwitchPaneTab(_focusedPane, tab);
            }
            Dispatcher.UIThread.Post(TerminalPage.FocusQuestion, DispatcherPriority.Loaded);
            return;
        }
        if (TerminalViewTab != tab) OpenTerminalView(tab);
        // After the view's own focus on the terminal (posted by OpenTerminalView at the same priority).
        Dispatcher.UIThread.Post(TerminalPage.FocusQuestion, DispatcherPriority.Loaded);
    }

    /// <summary>The "!" badge (#295): goes to the tab whose permission prompt waits (on a project, the first waiting one).</summary>
    private void OnApprovalBadge(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TabViewModel { ApprovalTarget: { } tab } }) GoToApproval(tab);
    }

    /// <summary>#666: AI monitoring's marker goes to the tab, as the approval badge does.</summary>
    private void OnMonitorBadge(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TabViewModel tab }) GoToApproval(tab);
    }

    /// <summary>Shows the tab's terminal tab (#253); where that cannot be done, its status popup with the explanation.</summary>
    internal void GoToApproval(TabViewModel tab)
    {
        if (tab.CanShowTerminal) ShowTerminal(tab);
        else OpenStatusPeek(tab);
    }

    internal Button? QuestionBadge(TabViewModel tab) =>
        this.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("question-badge") && !b.Classes.Contains("approval-badge") && b.DataContext == tab && b.IsEffectivelyVisible);

    internal void ShowQuestions(Control target, TabViewModel tab)
    {
        CloseQuestions(restoreFocus: false);
        var content = new QuestionPanelView { DataContext = tab, MaxHeight = Math.Max(140, ClientSize.Height - 48) };
        var flyout = new Flyout { Content = content, Placement = PlacementMode.Bottom };
        flyout.FlyoutPresenterClasses.Add("status-output");
        _questionFlyout = flyout;
        _questionTarget = target;
        QuestionPanel = content;
        content.Emptied += () => CloseQuestions(restoreFocus: true);
        content.AddHandler(KeyDownEvent, (_, key) =>
        {
            if (TryHandleWindowKey(key)) return;
            if (key.Key != Key.Escape) return;
            key.Handled = true;
            CloseQuestions(restoreFocus: true);
        }, RoutingStrategies.Tunnel);
        flyout.Opened += (_, _) => content.FocusContent();
        flyout.Closed += (_, _) =>
        {
            if (_questionFlyout != flyout) return;
            _questionFlyout = null;
            _questionTarget = null;
            QuestionPanel = null;
        };
        flyout.ShowAt(target);
    }

    private void CloseQuestions(bool restoreFocus)
    {
        var target = _questionTarget;
        _questionFlyout?.Hide();
        if (!restoreFocus || target is null) return;
        // The badge is gone once its last question is answered: focus the row's status instead.
        if (target.IsEffectivelyVisible) target.Focus(NavigationMethod.Tab);
        else if (target.DataContext is TabViewModel tab
            && this.GetVisualDescendants().OfType<StatusPeekButton>().FirstOrDefault(b => b.DataContext == tab && b.IsEffectivelyVisible) is { } status)
            status.Focus(NavigationMethod.Tab);
    }
}
