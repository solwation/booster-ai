using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace BoosterAI;

public partial class QuotaHistoryChart : UserControl
{
    public static readonly StyledProperty<UsageChartData?> DataProperty =
        AvaloniaProperty.Register<QuotaHistoryChart, UsageChartData?>(nameof(Data));
    public static readonly StyledProperty<double> ChartHeightProperty =
        AvaloniaProperty.Register<QuotaHistoryChart, double>(nameof(ChartHeight), 210);

    public UsageChartData? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public double ChartHeight { get => GetValue(ChartHeightProperty); set => SetValue(ChartHeightProperty, value); }

    public static readonly StyledProperty<bool> ShowChoicesProperty =
        AvaloniaProperty.Register<QuotaHistoryChart, bool>(nameof(ShowChoices), true);

    public bool ShowChoices { get => GetValue(ShowChoicesProperty); set => SetValue(ShowChoicesProperty, value); }

    /// <summary>
    /// Remembered windows to hide (#775), shared with other charts: the statistics pane's. Without it, every window starts shown and the
    /// choice lasts as long as the chart's data context.
    /// </summary>
    public static readonly StyledProperty<QuotaSeriesSelection?> SelectionProperty =
        AvaloniaProperty.Register<QuotaHistoryChart, QuotaSeriesSelection?>(nameof(Selection));

    public QuotaSeriesSelection? Selection { get => GetValue(SelectionProperty); set => SetValue(SelectionProperty, value); }
    private QuotaSeriesSelection? _watched;

    private readonly Dictionary<UsageKind, QuotaSeriesChoice> _choices = new();
    private QuotaSeriesChoice[] _available = [];

    public QuotaHistoryChart()
    {
        InitializeComponent();
        FilteredChart.MinHeight = ChartHeight;
        DataContextChanged += (_, _) =>
        {
            _choices.Clear();
            UpdateSeries();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ChartHeightProperty) FilteredChart.MinHeight = ChartHeight;
        if (change.Property == SelectionProperty)
        {
            Watch(VisualRoot is not null);
            _choices.Clear();
            UpdateSeries();
        }
        if (change.Property == DataProperty || change.Property == ShowChoicesProperty) UpdateSeries();
        if (change.Property == ThemeVariantScope.ActualThemeVariantProperty)
            foreach (var choice in _choices.Values) choice.UpdateBrush();
    }

    private void UpdateSeries()
    {
        // #725: several accounts' lines of one window share its choice.
        var choices = (Data?.Lines ?? []).DistinctBy(line => line.Kind).Select(line =>
        {
            if (!_choices.TryGetValue(line.Kind, out var choice))
            {
                choice = new QuotaSeriesChoice(line.Kind, Selection?.Includes(line.Kind) ?? true, Toggled);
                _choices.Add(line.Kind, choice);
            }
            choice.Label = line.Window ?? line.Label;
            return choice;
        }).ToArray();
        if (!_available.SequenceEqual(choices))
        {
            _available = choices;
            SeriesChoices.ItemsSource = choices;
        }
        ApplyFilter();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Watch(true);
        // Another pane may have changed the shared choice while this one was away.
        TakeSelection();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Watch(false);
    }

    /// <summary>Follows the shared selection only while on screen, so a closed pane's chart is not kept alive by it.</summary>
    private void Watch(bool attached)
    {
        var target = attached ? Selection : null;
        if (ReferenceEquals(target, _watched)) return;
        if (_watched is not null) _watched.Changed -= TakeSelection;
        _watched = target;
        if (_watched is not null) _watched.Changed += TakeSelection;
    }

    private void TakeSelection()
    {
        if (Selection is not { } selection) return;
        foreach (var choice in _choices.Values) choice.Included = selection.Includes(choice.Kind);
    }

    private void Toggled(QuotaSeriesChoice choice)
    {
        Selection?.Include(choice.Kind, choice.Included);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        // Keep a hidden series discoverable even when the pane's filter controls are collapsed.
        SeriesChoices.IsVisible = (ShowChoices && _available.Length > 1) || _available.Any(choice => !choice.Included);
        FilteredChart.ShowSeriesLegend = !SeriesChoices.IsVisible || Data?.Lines.Any(line => line.Window is { } window && window != line.Label) == true;
        var lines = Data?.Lines.Where(line => _choices[line.Kind].Included).ToArray() ?? [];
        FilteredChart.Data = Data is { } data && lines.Length > 0 ? data with { Lines = lines } : null;
        FilteredChart.IsVisible = FilteredChart.Data is not null;
        NoSeries.IsVisible = Data is not null && lines.Length == 0;
    }
}

internal sealed class QuotaSeriesChoice(UsageKind kind, bool included, Action<QuotaSeriesChoice> changed) : Observable
{
    private bool _included = included;
    private string _label = "";
    public UsageKind Kind => kind;
    public string Label { get => _label; set => Set(ref _label, value); }
    public IBrush Brush => ThemeBrushes.Get(UsageChart.BrushKey(kind));
    public bool Included
    {
        get => _included;
        set { if (Set(ref _included, value)) changed(this); }
    }

    internal void UpdateBrush() => Raise(nameof(Brush));
}
