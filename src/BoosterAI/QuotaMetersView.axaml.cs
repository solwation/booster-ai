using Avalonia.Controls;

namespace BoosterAI;

/// <summary>
/// The tab's two usage meters (#309, #313, #330): in the usage column, beside the status column; each a window icon, a bar and its
/// own percentage.
/// </summary>
public partial class QuotaMetersView : UserControl
{
    /// <summary>
    /// The least length a track may get (#313): the bars fill the usage column's fixed width (#330), so the layout test checks
    /// that none is squeezed below this.
    /// </summary>
    public const double MeterWidth = 30;

    public QuotaMetersView() => InitializeComponent();
}
