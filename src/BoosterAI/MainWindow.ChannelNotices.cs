using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Controls;

namespace BoosterAI;

public partial class MainWindow
{
    // #604: watch only the visible panes. A switch, a restored pane or a rejoined tab starts with
    // its existing status already seen, even if the first poll of its events file comes later.
    private readonly Dictionary<TabViewModel, (long Since, AgentStatus? Seen)> _watchedStatuses = [];
    private long _statusUntil;
    private (TabViewModel Tab, AgentStatus Status)? _latestStatus;

    private void SetUpChannelNotices()
    {
        TerminalPage.VisiblePanesChanged += WatchVisibleStatuses;
        TerminalPage.PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            _vm.SetMonitorTerminal(TerminalPage.IsVisible);
            WatchVisibleStatuses();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) WatchVisibleStatuses();
        };
        _vm.AnswerReceipts.CollectionChanged += OnReceiptsChanged;
        _vm.ChannelNoticeTick += ExpireStatusNotice;
        Closed += (_, _) =>
        {
            ClearStatusNotice();
            _vm.ChannelNoticeTick -= ExpireStatusNotice;
            _vm.AnswerReceipts.CollectionChanged -= OnReceiptsChanged;
            foreach (var tab in _watchedStatuses.Keys) tab.PropertyChanged -= OnPaneStatusChanged;
            _watchedStatuses.Clear();
        };
    }

    private void WatchVisibleStatuses()
    {
        var visible = TerminalPage.PaneViews.Where(p => p.IsVisible && TerminalPage.IsVisible && IsVisible
            && WindowState != WindowState.Minimized).Select(p => p.Model?.Tab).OfType<TabViewModel>().ToHashSet();
        foreach (var tab in _watchedStatuses.Keys.Except(visible).ToArray())
        {
            tab.PropertyChanged -= OnPaneStatusChanged;
            _watchedStatuses.Remove(tab);
            if (_latestStatus?.Tab == tab) ClearStatusNotice();
        }
        foreach (var tab in visible)
            if (_watchedStatuses.TryAdd(tab, (_vm.Clock().ToUnixTimeMilliseconds(), tab.Channel.Status)))
                tab.PropertyChanged += OnPaneStatusChanged;
    }

    private void OnPaneStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TabViewModel.ShowTerminalStatus) || sender is not TabViewModel tab
            || !_watchedStatuses.TryGetValue(tab, out var watch)) return;
        var current = tab.Channel.Status;
        if (_latestStatus?.Tab == tab && !tab.ShowTerminalStatus) ClearStatusNotice();
        if (current is null || current == watch.Seen || current.At < watch.Since || current.At < watch.Seen?.At) return;
        _watchedStatuses[tab] = (watch.Since, current);
        if (!tab.ShowTerminalStatus || current.State == watch.Seen?.State && current.Text == watch.Seen.Text
            && current.ActiveIssues == watch.Seen.ActiveIssues
            || current.At < _latestStatus?.Status.At) return;
        _latestStatus = (tab, current);
        if (_vm.AnswerReceipts.Count == 0) ShowStatusNotice();
    }

    private void OnReceiptsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Never replay an interrupted status. Only a new one arriving during the receipts can follow them.
        if (_vm.TerminalSummaryMode) _vm.RaiseStrip();
        if (StatusNotice.IsVisible) ClearStatusNotice();
        if (_vm.AnswerReceipts.Count == 0) ShowStatusNotice();
    }

    private void ShowStatusNotice()
    {
        if (_latestStatus is not { } latest) return;
        var (tab, status) = latest;
        // Allow a status to wait for the full acknowledgement cycle, but drop old reports even for blocked tabs.
        if (_vm.TerminalSummaryMode || !tab.ShowTerminalStatus || _vm.Clock().ToUnixTimeMilliseconds() - status.At > 12000)
        {
            ClearStatusNotice();
            return;
        }
        StatusSource.Text = tab.Name.Trim();
        StatusMessage.Text = tab.AgentStatusText;
        StatusNotice.IsVisible = true;
        if (TabViewModel.SpinAnimates) StatusMessage.Sweep();
        _statusUntil = Environment.TickCount64 + 3000;
    }

    private void ExpireStatusNotice(long now)
    {
        if (StatusNotice.IsVisible && now >= _statusUntil) ClearStatusNotice();
    }

    private void ClearStatusNotice()
    {
        StatusMessage.Stop();
        StatusNotice.IsVisible = false;
        _latestStatus = null;
    }
}
