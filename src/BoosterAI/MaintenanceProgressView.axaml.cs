using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

public partial class MaintenanceProgressView : UserControl
{
    private readonly List<Visual> _visibilityWatch = [];
    private MaintenanceProgress? _progress;

    public MaintenanceProgressView()
    {
        InitializeComponent();
        OutputText.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBlock.TextProperty) return;
            var follow = OutputScroll.Extent.Height - OutputScroll.Viewport.Height - OutputScroll.Offset.Y < 24;
            if (follow) Dispatcher.UIThread.Post(() => OutputScroll.ScrollToEnd(), DispatcherPriority.Background);
        };
        DataContextChanged += (_, _) => WatchProgress(DataContext as MaintenanceProgress);
        AttachedToVisualTree += (_, _) => { WatchVisibility(); SyncProgressBar(); };
        DetachedFromVisualTree += (_, _) => { UnwatchVisibility(); SyncProgressBar(); };
    }
    private void WatchProgress(MaintenanceProgress? progress)
    {
        if (_progress is not null) _progress.PropertyChanged -= OnProgressChanged;
        _progress = progress;
        if (_progress is not null) _progress.PropertyChanged += OnProgressChanged;
        SyncProgressBar();
    }
    private void OnProgressChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(MaintenanceProgress.IsBusy)) SyncProgressBar();
    }
    private void WatchVisibility()
    {
        UnwatchVisibility();
        _visibilityWatch.Add(this);
        foreach (var ancestor in this.GetVisualAncestors()) _visibilityWatch.Add(ancestor);
        foreach (var visual in _visibilityWatch) visual.PropertyChanged += OnVisibilityChanged;
    }
    private void UnwatchVisibility()
    {
        foreach (var visual in _visibilityWatch) visual.PropertyChanged -= OnVisibilityChanged;
        _visibilityWatch.Clear();
    }
    private void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) SyncProgressBar();
    }
    private void SyncProgressBar() =>
        BusyBar.IsIndeterminate = this.IsAttachedToVisualTree() && IsEffectivelyVisible && _progress is { IsBusy: true };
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
