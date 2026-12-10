using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BoosterAI;

/// <summary>Identical compact status details (header, explanation, plan limits) for pointer preview and keyboard-opened details.</summary>
public partial class StatusPeekView : UserControl
{
    private bool _showsActions;

    public StatusPeekView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Watch();
    }

    /// <summary>The clickable popup (not the hover preview) offers ↻ after the CLI exited with an error.</summary>
    internal bool ShowsActions
    {
        get => _showsActions;
        set { _showsActions = value; UpdateRestart(); }
    }

    internal event Action? RestartRequested;

    /// <summary>"Använd reset" (#293) in the clickable popup; the window asks and redeems through the tab's account row.</summary>
    internal event Action? UseResetRequested;

    /// <summary>"Användning och historik" in the clickable popup: the usage detail view (#350), the keyboard's way to it.</summary>
    internal event Action? DetailsRequested;
    internal event Action? ResourcesRequested;

    private TabViewModel? _watched;

    private void Watch()
    {
        if (_watched is not null) _watched.PropertyChanged -= OnTabChanged;
        _watched = DataContext as TabViewModel;
        if (_watched is not null) _watched.PropertyChanged += OnTabChanged;
        UpdateRestart();
    }

    private void OnTabChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TabViewModel.IsExitError) or nameof(TabViewModel.ShowReload) or nameof(TabViewModel.CanPeekUseReset)) UpdateRestart();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_watched is not null) _watched.PropertyChanged -= OnTabChanged;
        _watched = null;
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Watch();
    }

    private void UpdateRestart()
    {
        RestartButton.IsVisible = _showsActions && _watched is { IsExitError: true, ShowReload: true };
        UseResetButton.IsVisible = _showsActions && _watched is { CanPeekUseReset: true };
        Actions.IsVisible = DetailsButton.IsVisible = ResourcesButton.IsVisible = _showsActions && _watched is not null;
    }

    internal void DockActions(bool opensAbove)
    {
        DockPanel.SetDock(Actions, opensAbove ? Dock.Bottom : Dock.Top);
        Actions.Margin = opensAbove ? new Thickness(0, 8, 0, 0) : new Thickness(0, 0, 0, 8);
    }

    private void OnUseReset(object? sender, RoutedEventArgs e) => RequestUseReset();

    internal void RequestUseReset()
    {
        if (UseResetButton.IsVisible) UseResetRequested?.Invoke();
    }

    private void OnDetails(object? sender, RoutedEventArgs e) => RequestDetails();

    internal void RequestDetails()
    {
        if (DetailsButton.IsVisible) DetailsRequested?.Invoke();
    }

    private void OnResources(object? sender, RoutedEventArgs e) => RequestResources();

    internal void RequestResources()
    {
        if (ResourcesButton.IsVisible) ResourcesRequested?.Invoke();
    }

    private void OnRestart(object? sender, RoutedEventArgs e) => RequestRestart();

    internal void RequestRestart()
    {
        if (RestartButton.IsVisible) RestartRequested?.Invoke();
    }

    internal void FocusContent() => OutputScroll.Focus(Avalonia.Input.NavigationMethod.Tab);
}
