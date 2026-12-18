using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary>The boost question as a floating card (#525, #527). It asks about one tab at a time: its <c>DataContext</c>.</summary>
public partial class BoostOfferView : UserControl
{
    /// <summary>
    /// The card comes by itself, on top of what the user may be about to click, and the next tab's question takes the answered one's
    /// place. A click this soon after a question appeared was not meant for it. Tests set it to zero.
    /// </summary>
    internal static TimeSpan ClickDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    private long _asked = Stopwatch.GetTimestamp();

    public BoostOfferView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _asked = Stopwatch.GetTimestamp();
        // Ticked for one tab's question, not for the next one's.
        if (Always is not null) Always.IsChecked = false;
    }

    private TabViewModel? Answered => Stopwatch.GetElapsedTime(_asked) >= ClickDelay ? DataContext as TabViewModel : null;

    private void OnStart(object? sender, RoutedEventArgs e) => Answered?.StartBoost(Always.IsChecked == true);
    private void OnDecline(object? sender, RoutedEventArgs e) => Answered?.DeclineBoost();
}
