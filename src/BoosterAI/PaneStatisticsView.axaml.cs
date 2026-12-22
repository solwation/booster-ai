using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

public partial class PaneStatisticsView : UserControl
{
    public PaneStatisticsView()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            ResourcesRow.Classes.Set("compact", e.NewSize.Width < 570);
            QuotaChart.ChartHeight = Math.Clamp(Math.Round(e.NewSize.Height * 0.30), 130, 320);
        };
        // Reflow in place so the current selection, keyboard focus and chart survive a pane resize.
        Details.SizeChanged += (_, _) => ArrangeDetails();
        Quotas.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) ArrangeDetails();
        };
    }

    private void ArrangeDetails()
    {
        var stack = Details.Bounds.Width < 600 && Quotas.IsVisible;
        var split = !stack && Quotas.IsVisible;
        Grid.SetColumnSpan(Quotas, split ? 1 : 2);
        Grid.SetColumn(Tokens, split ? 1 : 0);
        Grid.SetColumnSpan(Tokens, split ? 1 : 2);
        Grid.SetRow(Tokens, stack ? 1 : 0);
        Tokens.Margin = stack ? new Thickness(0, 8, 0, 0) : default;
    }

    private void OnResetQuota(object? sender, RoutedEventArgs e) => (DataContext as PaneStatistics)?.Quota.Reset();
}
