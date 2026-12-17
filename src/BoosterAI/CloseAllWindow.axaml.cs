using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

public partial class CloseAllWindow : ZoomableWindow
{
    private readonly CloseAllOperation _operation;
    public CloseAllWindow() : this(new MainViewModel(new AppConfig()).PrepareCloseAll()) { }
    public CloseAllWindow(CloseAllOperation operation)
    {
        _operation = operation;
        DataContext = operation;
        InitializeComponent();
        Closing += (_, _) => operation.Cancel();
        operation.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CloseAllOperation.Active) && operation.Started && !operation.Active) Close();
        };
        // Exit (#393) starts the operation before the dialog opens; one that already finished closes the dialog at once.
        // Never give initial focus to Force close (#607).
        Opened += (_, _) =>
        {
            if (operation.Started && !operation.Active) { Close(); return; }
            (operation.NotStarted ? StartButton : CancelButton).Focus();
        };
    }
    private void OnStart(object? sender, RoutedEventArgs e) => _operation.Start();
    private void OnForce(object? sender, RoutedEventArgs e) => _operation.Force();
    private void OnCancel(object? sender, RoutedEventArgs e) { _operation.Cancel(); Close(); }
}

/// <summary>
/// The Close all row's spinner (#630): with the "spin" class it turns once a second on BoosterAI's shared animation pace
/// (<see cref="AnimationPace"/>), so it steps only while its row can be seen; without it, it rests at twelve o'clock.
/// </summary>
public sealed class SpinnerArc : Avalonia.Controls.Shapes.Arc
{
    protected override Type StyleKeyOverride => typeof(Avalonia.Controls.Shapes.Arc);

    public SpinnerArc()
    {
        var rotate = new Avalonia.Media.RotateTransform();
        RenderTransform = rotate;
        AnimationPace.Loop(this, "spin", s => rotate.Angle = AngleAt(s), () => rotate.Angle = 0);
    }

    /// <summary>The spinner's angle <paramref name="seconds"/> into the shared time: one turn a second.</summary>
    internal static double AngleAt(double seconds) => seconds % 1 * 360;
}
