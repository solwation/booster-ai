using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace BoosterAI;

public partial class MaintenanceProgressView : UserControl
{
    public MaintenanceProgressView()
    {
        InitializeComponent();
        OutputText.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBlock.TextProperty) return;
            var follow = OutputScroll.Extent.Height - OutputScroll.Viewport.Height - OutputScroll.Offset.Y < 24;
            if (follow) Dispatcher.UIThread.Post(() => OutputScroll.ScrollToEnd(), DispatcherPriority.Background);
        };
    }
    private void OnPointerEntered(object? sender, PointerEventArgs e)
    { if (DataContext is MaintenanceProgress progress) progress.IsOpen = true; }
    private void OnPointerExited(object? sender, PointerEventArgs e)
    { if (!IsKeyboardFocusWithin && DataContext is MaintenanceProgress { IsPinned: false } progress) progress.IsOpen = false; }
    private void OnToggle(object? sender, RoutedEventArgs e)
    { if (DataContext is MaintenanceProgress progress) { progress.IsPinned = !progress.IsPinned; progress.IsOpen = progress.IsPinned; } }
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || DataContext is not MaintenanceProgress progress || !progress.IsOpen) return;
        progress.IsOpen = false; OutputButton.Focus(); e.Handled = true;
    }
}
