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

    private readonly Dictionary<UsageKind, QuotaSeriesChoice> _choices = new();
    private QuotaSeriesChoice[] _available = [];

    public QuotaHistoryChart()
    {
        InitializeComponent();
        FilteredChart.Height = ChartHeight;
        DataContextChanged += (_, _) =>
        {
            _choices.Clear();
            UpdateSeries();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ChartHeightProperty) FilteredChart.Height = ChartHeight;
        if (change.Property == DataProperty) UpdateSeries();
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
                choice = new QuotaSeriesChoice(line.Kind, ApplyFilter);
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
        SeriesChoices.IsVisible = choices.Length > 1 || choices.Any(choice => !choice.Included);
        // The legend repeats the choices, except where it tells accounts apart (#725).
        FilteredChart.ShowSeriesLegend = !SeriesChoices.IsVisible || Data?.Lines.Any(line => line.Window is { } window && window != line.Label) == true;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var lines = Data?.Lines.Where(line => _choices[line.Kind].Included).ToArray() ?? [];
        FilteredChart.Data = Data is { } data && lines.Length > 0 ? data with { Lines = lines } : null;
        FilteredChart.IsVisible = FilteredChart.Data is not null;
        NoSeries.IsVisible = Data is not null && lines.Length == 0;
    }
}

internal sealed class QuotaSeriesChoice(UsageKind kind, Action changed) : Observable
{
    private bool _included = true;
    private string _label = "";
    public string Label { get => _label; set => Set(ref _label, value); }
    public IBrush Brush => ThemeBrushes.Get(UsageChart.BrushKey(kind));
    public bool Included
    {
        get => _included;
        set { if (Set(ref _included, value)) changed(); }
    }

    internal void UpdateBrush() => Raise(nameof(Brush));
}
