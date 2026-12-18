using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace BoosterAI;

/// <summary>
/// AI monitoring's summary line (#666). Its content binds to <see cref="Model"/>, whatever the page around it binds to, and it
/// shows only while the model's <see cref="MainViewModel.ShowMonitorSummary"/> is true; <see cref="Compact"/> keeps it to one line.
/// </summary>
public sealed partial class MonitorSummaryView : UserControl
{
    private MainViewModel? _model;

    public MonitorSummaryView()
    {
        InitializeComponent();
        IsVisible = false;
    }

    /// <summary>The main view model whose summary the line shows; null hides it.</summary>
    internal MainViewModel? Model
    {
        get => _model;
        set
        {
            if (ReferenceEquals(_model, value)) return;
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = value;
            if (_model is not null) _model.PropertyChanged += OnModelChanged;
            Frame.DataContext = value;
            Update();
        }
    }

    /// <summary>One line, trimmed, with less padding: the terminal view's top row.</summary>
    public bool Compact
    {
        get => SummaryText.MaxLines == 1;
        set
        {
            SummaryText.MaxLines = value ? 1 : 2;
            SummaryText.TextWrapping = value ? TextWrapping.NoWrap : TextWrapping.Wrap;
            Frame.Classes.Set("compact", value);
        }
    }

    internal TextBlock Summary => SummaryText;

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.ShowMonitorSummary) or null) Update();
    }

    private void Update() => IsVisible = _model?.ShowMonitorSummary == true;

    private void OnHide(object? sender, RoutedEventArgs e) => _model?.HideMonitorSummary();
}
