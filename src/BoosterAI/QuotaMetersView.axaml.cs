using Avalonia.Controls;

namespace BoosterAI;

/// <summary>
/// The tab's two usage meters (#309): under the remaining share in the status column, or on their own there for a tab without a
/// status. Before #309 they lay along the closed Agent box's bottom edge, where they looked cramped.
/// </summary>
public partial class QuotaMetersView : UserControl
{
    /// <summary>
    /// The tracks' length: as wide as "100 %" beside the dot, and short enough that the dot, the meters and a closed tab's ↻ and
    /// *Continue* fit side by side in the fixed status column (<see cref="MainWindow.StatusColumnWidth"/>).
    /// </summary>
    public const double MeterWidth = 34;

    public QuotaMetersView() => InitializeComponent();
}
