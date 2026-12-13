using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary>The boost question at a heavy tab (#525).</summary>
public partial class BoostOfferView : UserControl
{
    public BoostOfferView() => InitializeComponent();

    private void OnStart(object? sender, RoutedEventArgs e) => (DataContext as TabViewModel)?.StartBoost(Always.IsChecked == true);
    private void OnDecline(object? sender, RoutedEventArgs e) => (DataContext as TabViewModel)?.DeclineBoost();
}
