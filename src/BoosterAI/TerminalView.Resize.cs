using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace BoosterAI;

/// <summary>Star weights for one layout. Invalid or obsolete settings fall back to equal panes.</summary>
public sealed record TerminalPaneSizes(string LayoutId, double[] Columns, double[] Rows)
{
    internal bool Matches(TerminalLayoutSpec layout) => LayoutId == layout.Id
        && Valid(Columns, layout.Columns) && Valid(Rows, layout.Rows);

    private static bool Valid(double[]? weights, int count) =>
        weights?.Length == count && weights.All(w => w > 0 && double.IsFinite(w)) && double.IsFinite(weights.Sum());
}

public partial class TerminalView
{
    // Only the main window has a saved layout. Each detached window keeps its own grid while open.
    internal Func<TerminalPaneSizes?>? SavedPaneSizes { get; set; }
    internal event Action<TerminalPaneSizes>? PanesResized;

    private void BuildPaneTracks(TerminalLayoutSpec layout)
    {
        var sizes = SavedPaneSizes?.Invoke();
        if (sizes?.Matches(layout) != true) sizes = null;
        var cols = PaneGrid.ColumnDefinitions;
        var rows = PaneGrid.RowDefinitions;
        cols.Clear();
        rows.Clear();
        for (var c = 0; c < layout.Columns; c++)
        {
            if (c > 0) cols.Add(new ColumnDefinition(TerminalLayout.PaneGap, GridUnitType.Pixel));
            cols.Add(new ColumnDefinition(sizes?.Columns[c] ?? 1, GridUnitType.Star));
        }
        for (var r = 0; r < layout.Rows; r++)
        {
            if (r > 0) rows.Add(new RowDefinition(TerminalLayout.PaneGap, GridUnitType.Pixel));
            rows.Add(new RowDefinition(sizes?.Rows[r] ?? 1, GridUnitType.Star));
        }

        // Every odd track is a gap. Leave the inside of spanning panes alone (the left pane of 1 + 2).
        for (var x = 0; x < cols.Count; x++)
        for (var y = 0; y < rows.Count; y++)
        {
            if (layout.Slots.Any(s => x >= 2 * s.Column && x <= 2 * (s.Column + s.ColumnSpan - 1)
                                   && y >= 2 * s.Row && y <= 2 * (s.Row + s.RowSpan - 1))) continue;
            var divider = new PaneDivider(PaneGrid, x, y, () => PanesResized?.Invoke(new(layout.Id,
                cols.Where(c => c.Width.IsStar).Select(c => c.Width.Value).ToArray(),
                rows.Where(r => r.Height.IsStar).Select(r => r.Height.Value).ToArray())));
            Grid.SetColumn(divider, x);
            Grid.SetRow(divider, y);
            PaneGrid.Children.Add(divider);
        }
    }

    private void UpdatePaneDividers()
    {
        // A maximized pane must still fill a window too small for the hidden layout.
        var (cw, ch) = TerminalCanvas.BaseCellMetrics();
        var (minW, minH) = TerminalLayout.MinPaneSize(cw, ch);
        foreach (var column in PaneGrid.ColumnDefinitions.Where(c => c.Width.IsStar))
            column.MinWidth = !_maximized && _effectiveLayout.Columns > 1 ? minW : 0;
        foreach (var row in PaneGrid.RowDefinitions.Where(r => r.Height.IsStar))
            row.MinHeight = !_maximized && _effectiveLayout.Rows > 1 ? minH : 0;
        foreach (var divider in PaneGrid.Children.OfType<PaneDivider>()) divider.IsVisible = !_maximized;
    }

    /// <summary>Capture in the gap, measure in grid coordinates so zoom and the handle's own motion cancel out.</summary>
    private sealed class PaneDivider : Border
    {
        private readonly Grid _grid;
        private readonly Action _save;
        private readonly int _column, _row;
        private Point _start;
        private (double Actual, GridLength Weight)[] _widths = [], _heights = [];
        private bool _changed;

        internal PaneDivider(Grid grid, int x, int y, Action save)
        {
            _grid = grid;
            _save = save;
            _column = x % 2 == 1 ? x / 2 : -1;
            _row = y % 2 == 1 ? y / 2 : -1;
            Cursor = new Cursor(_column < 0 ? StandardCursorType.SizeNorthSouth
                : _row < 0 ? StandardCursorType.SizeWestEast : StandardCursorType.SizeAll);
            Classes.Add("pane-divider");
        }

        protected override Type StyleKeyOverride => typeof(Border);

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _start = e.GetPosition(_grid);
            _widths = _grid.ColumnDefinitions.Where(c => c.Width.IsStar).Select(c => (c.ActualWidth, c.Width)).ToArray();
            _heights = _grid.RowDefinitions.Where(r => r.Height.IsStar).Select(r => (r.ActualHeight, r.Height)).ToArray();
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            if (e.Pointer.Captured != this) return;
            var delta = e.GetPosition(_grid) - _start;
            var cols = _grid.ColumnDefinitions;
            var rows = _grid.RowDefinitions;
            _changed = Move(_column, _widths, delta.X, cols[0].MinWidth, (i, length) => cols[i].Width = length);
            _changed |= Move(_row, _heights, delta.Y, rows[0].MinHeight, (i, length) => rows[i].Height = length);
            e.Handled = true;
        }

        // Use the actual sizes at press time, including any minimums the grid applied after a window resize.
        // Adjust just the neighbouring pair, keeping all other tracks and the total size unchanged.
        private static bool Move(int index, (double Actual, GridLength Weight)[] initial, double delta, double min, Action<int, GridLength> set)
        {
            if (index < 0) return false;
            var lower = min - initial[index].Actual;
            var upper = initial[index + 1].Actual - min;
            if (lower > upper) return false;
            delta = Math.Clamp(delta, lower, upper);
            for (var i = 0; i < initial.Length; i++)
            {
                var size = initial[i].Actual + (i == index ? delta : i == index + 1 ? -delta : 0);
                // Do not replace untouched proportions with rounded or temporarily clamped pixel sizes.
                set(2 * i, delta == 0 ? initial[i].Weight : new GridLength(size, GridUnitType.Star));
            }
            return delta != 0;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            if (e.Pointer.Captured != this) return;
            e.Pointer.Capture(null);
            e.Handled = true;
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            if (!_changed) return;
            _changed = false;
            _save();
        }
    }
}
