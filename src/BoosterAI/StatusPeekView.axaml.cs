using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>What a <see cref="StatusPeekView"/> shows (#509): the clickable popup everything, a hover preview only what it points at.</summary>
public enum PeekPart
{
    All,
    /// <summary>The tab, its status and the CPU, memory and GPU load: hovering the status dot and its working arc.</summary>
    Performance,
    /// <summary>The tab, its agent, account and model, plan limits, credits and the usage chart: hovering the usage meters or the agent box.</summary>
    Usage,
}

/// <summary>Compact status details (header, explanation, load, plan limits) for the pointer previews and the clickable popup.</summary>
public partial class StatusPeekView : UserControl
{
    private bool _showsActions;
    private PeekResourceChart[] _resourceCharts = [];

    public StatusPeekView()
    {
        ChartTimeLink.Enable(this);
        InitializeComponent();
        DataContextChanged += (_, _) => Watch();
    }

    private PeekPart _part;

    /// <summary>The part this view shows (#509); everything unless a preview asks for less.</summary>
    public PeekPart Part
    {
        get => _part;
        set
        {
            _part = value;
            UpdateResourceCharts();
            UpdateParts();
        }
    }

    /// <summary>The clickable popup (not the hover preview) offers ↻ after the CLI exited with an error.</summary>
    internal bool ShowsActions
    {
        get => _showsActions;
        set { _showsActions = value; UpdateRestart(); }
    }

    internal event Action? RestartRequested;

    /// <summary>"Använd reset" (#293) in the clickable popup; the window asks and redeems through the tab's account row.</summary>
    internal event Action? UseResetRequested;

    /// <summary>"Användning och historik" in the clickable popup: the usage detail view (#350), the keyboard's way to it.</summary>
    internal event Action? DetailsRequested;
    internal event Action? ResourcesRequested;

    private TabViewModel? _watched;

    private void Watch()
    {
        if (_watched is not null) _watched.PropertyChanged -= OnTabChanged;
        _watched = DataContext as TabViewModel;
        if (_watched is not null) _watched.PropertyChanged += OnTabChanged;
        UpdateRestart();
        UpdateResourceCharts();
        UpdateParts();
    }

    private void OnTabChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TabViewModel.IsExitError) or nameof(TabViewModel.ShowReload) or nameof(TabViewModel.CanPeekUseReset)) UpdateRestart();
        if (e.PropertyName == TabViewModel.ResourceReading && _part == PeekPart.Performance && this.IsAttachedToVisualTree())
        {
            UpdateResourceCharts();
            UpdateParts();
        }
        if (e.PropertyName is null or "" || PartProperties.Contains(e.PropertyName)) UpdateParts();
    }

    private void UpdateResourceCharts()
    {
        // #658: the range last chosen in the resource history, which the popup names.
        var minutes = _watched?.ResourceHistoryMinutes ?? ChartSpans.DefaultResourceMinutes;
        ResourceHistogramData[] charts = _part == PeekPart.Performance && this.IsAttachedToVisualTree() && _watched?.ResourceHistory is { } history
            ? ResourceHistory.Build(history, DateTime.UtcNow, TimeSpan.FromMinutes(minutes)).Where(chart => chart.HasReadings).ToArray()
            : [];
        if (!_resourceCharts.Select(chart => chart.Data.Key).SequenceEqual(charts.Select(chart => chart.Key)))
        {
            _resourceCharts = charts.Select(chart => new PeekResourceChart(chart)).ToArray();
            PeekResourceCharts.ItemsSource = _resourceCharts;
        }
        else
        {
            for (var i = 0; i < charts.Length; i++) _resourceCharts[i].Data = charts[i];
        }
        PeekResourceSpan.Text = Loc.FormatCount("resource.history.span", minutes);
        PeekResourceBlock.IsVisible = charts.Length > 0;
    }

    private static readonly HashSet<string> PartProperties =
    [
        nameof(TabViewModel.PeekHeader), nameof(TabViewModel.HasStatusText), nameof(TabViewModel.PeekExplanation), nameof(TabViewModel.ShowPeekLoad), nameof(TabViewModel.PeekLoad),
        nameof(TabViewModel.HasShowTerminalProblem), nameof(TabViewModel.HasPeekBlock), nameof(TabViewModel.HasPeekLimit), nameof(TabViewModel.HasPeekResets),
        nameof(TabViewModel.HasPeekMonthly), nameof(TabViewModel.HasPeekUsage), nameof(TabViewModel.HasPeekUsagePending), nameof(TabViewModel.HasPeekLimitMissing),
    ];

    private void UpdateParts()
    {
        if (_watched is not { } tab) return;
        var performance = _part != PeekPart.Usage;
        var usage = _part != PeekPart.Performance;
        AutomationProperties.SetName(PeekHeaderGrid, _part switch
        {
            PeekPart.Performance => tab.PeekPerformanceHeader,
            PeekPart.Usage => tab.PeekUsageHeader,
            _ => tab.PeekHeader,
        });
        PeekStatusChip.IsVisible = performance && tab.HasStatusText;
        PeekAgentRow.IsVisible = usage;
        // The quota save notice is about usage, the rest of the explanation about the status.
        var explanation = _part switch
        {
            PeekPart.Performance => tab.PeekStatusExplanation,
            PeekPart.Usage => tab.PeekSaveNotice,
            _ => tab.PeekExplanation,
        };
        PeekExplanationText.Text = explanation;
        PeekExplanationText.IsVisible = explanation.Length > 0;
        var load = _part switch
        {
            PeekPart.Performance => tab.PeekReadings,
            PeekPart.Usage => "",
            _ => tab.ShowPeekLoad ? tab.PeekLoad : "",
        };
        PeekLoadText.Text = load;
        PeekLoadBar.IsVisible = load.Length > 0;
        ProblemRow.IsVisible = performance && tab.HasShowTerminalProblem;
        PeekLimitsBlock.IsVisible = usage && tab.HasPeekBlock;
        PeekUsageBlock.IsVisible = usage && tab.HasPeekUsage;
        PeekUsagePendingText.IsVisible = usage && tab.HasPeekUsagePending;
        PeekLimitMissingText.IsVisible = usage && tab.HasPeekLimitMissing;
        var missing = _part switch
        {
            PeekPart.Performance when load.Length == 0 && !PeekResourceBlock.IsVisible => Loc.Get("peek.performance.missing"),
            PeekPart.Usage when !(tab.HasPeekBlock || tab.HasPeekUsage || tab.HasPeekUsagePending || tab.HasPeekLimitMissing) => Loc.Get("peek.usage.missing"),
            _ => "",
        };
        PeekPartMissingText.Text = missing;
        PeekPartMissingText.IsVisible = missing.Length > 0;
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_watched is not null) _watched.PropertyChanged -= OnTabChanged;
        _watched = null;
        UpdateResourceCharts();
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Watch();
    }

    private void UpdateRestart()
    {
        RestartButton.IsVisible = _showsActions && _watched is { IsExitError: true, ShowReload: true };
        UseResetButton.IsVisible = _showsActions && _watched is { CanPeekUseReset: true };
        Actions.IsVisible = DetailsButton.IsVisible = ResourcesButton.IsVisible = _showsActions && _watched is not null;
    }

    internal void DockActions(bool opensAbove)
    {
        DockPanel.SetDock(Actions, opensAbove ? Dock.Bottom : Dock.Top);
        Actions.Margin = opensAbove ? new Thickness(0, 8, 0, 0) : new Thickness(0, 0, 0, 8);
    }

    private void OnUseReset(object? sender, RoutedEventArgs e) => RequestUseReset();

    internal void RequestUseReset()
    {
        if (UseResetButton.IsVisible) UseResetRequested?.Invoke();
    }

    private void OnDetails(object? sender, RoutedEventArgs e) => RequestDetails();

    internal void RequestDetails()
    {
        if (DetailsButton.IsVisible) DetailsRequested?.Invoke();
    }

    private void OnResources(object? sender, RoutedEventArgs e) => RequestResources();

    internal void RequestResources()
    {
        if (ResourcesButton.IsVisible) ResourcesRequested?.Invoke();
    }

    private void OnRestart(object? sender, RoutedEventArgs e) => RequestRestart();

    internal void RequestRestart()
    {
        if (RestartButton.IsVisible) RestartRequested?.Invoke();
    }

    internal void FocusContent() => OutputScroll.Focus(Avalonia.Input.NavigationMethod.Tab);
}

// Keep the chart controls while new readings arrive, so the active hover readout can refresh in place.
internal sealed class PeekResourceChart(ResourceHistogramData data) : Observable
{
    private ResourceHistogramData _data = data;
    public ResourceHistogramData Data { get => _data; set => Set(ref _data, value); }
}
