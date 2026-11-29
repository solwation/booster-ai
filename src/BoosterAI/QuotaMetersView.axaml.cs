using Avalonia.Controls;

namespace BoosterAI;

/// <summary>
/// The tab's two usage meters (#309, #313): beside the status dot in the status column, or on their own there for a tab without a
/// status; each a window icon, a bar and its own percentage.
/// </summary>
public partial class QuotaMetersView : UserControl
{
    /// <summary>
    /// The least length a track may get (#313): the bars fill the status cell's free width, which depends on the window width, so the
    /// layout test checks that none is squeezed below this.
    /// </summary>
    public const double MeterWidth = 30;

    public QuotaMetersView() => InitializeComponent();
}
