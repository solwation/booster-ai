using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

public partial class PaneStatisticsView : UserControl
{
    /// <summary>
    /// #725: the least height of the pane's content. Below it the pane scrolls, so the quota chart above keeps a readable size and the
    /// account quotas and model list below keep room for a few rows each.
    /// </summary>
    private const double MinBodyHeight = 600;

    public PaneStatisticsView()
    {
        InitializeComponent();
        // The quota chart grows with the pane (maximized) and stays short in a 2×2 grid.
        SizeChanged += (_, e) =>
        {
            QuotaChart.ChartHeight = Math.Clamp(Math.Round(e.NewSize.Height * 0.32), 150, 340);
            Body.Height = Math.Max(MinBodyHeight, e.NewSize.Height - Body.Margin.Top - Body.Margin.Bottom);
        };
    }

    private void OnResetQuota(object? sender, RoutedEventArgs e) => (DataContext as PaneStatistics)?.Quota.Reset();
}
