using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// One row of a <see cref="WindowedRows"/>.
/// </summary>
/// <param name="Key">
/// Names the row between two lists: a row with the same key and version stays the same control.
/// </param>
/// <param name="Version">
/// What the row shows; another version builds the row anew.
/// </param>
/// <param name="Make">
/// Builds the control.
/// </param>
internal sealed record WindowedRow(string Key, string Version, Func<Control> Make);

/// <summary>
/// A long column of rows of different heights inside a page that scrolls. Only the rows around the visible part exist as controls; the others
/// keep their place by the height they had, or by the average one. Hundreds of rows built at once stop the app for seconds.
/// </summary>
internal sealed class WindowedRows : Panel
{
    private const double FirstEstimate = 88;

    private readonly Dictionary<string, double> _heights = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Version, Control Control)> _live = new(StringComparer.Ordinal);
    private IReadOnlyList<WindowedRow> _rows = [];
    private Rect? _viewport;
    private double _width;
    private double _estimate = FirstEstimate;
    private double _shift;
    private bool _updating;

    /// <summary>
    /// Creates an empty column.
    /// </summary>
    internal WindowedRows()
    {
        EffectiveViewportChanged += (_, e) =>
        {
            // A hidden page has no visible part: it keeps the rows it had for the return.
            if (e.EffectiveViewport.Height > 0)
            {
                _viewport = e.EffectiveViewport;
                Realize();
            }
        };
        LayoutUpdated += (_, _) => ReportShift();
    }

    /// <summary>
    /// Raised after a layout in which rows above the visible part turned out taller or shorter than expected, with the difference: the page
    /// moves its offset by it, so that nothing jumps under the finger.
    /// </summary>
    internal event Action<double>? ShiftedAbove;

    /// <summary>
    /// The rows in their order.
    /// </summary>
    internal IReadOnlyList<WindowedRow> Rows => _rows;

    /// <summary>
    /// Shows a list. Rows that did not change keep their controls.
    /// </summary>
    /// <param name="rows">
    /// The rows; their keys differ.
    /// </param>
    internal void SetRows(IReadOnlyList<WindowedRow> rows)
    {
        _rows = rows;
        // The page keeps its own place over a new list; the difference of the old one means nothing any more.
        _shift = 0;
        var versions = new Dictionary<string, string>(rows.Count, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            versions[row.Key] = row.Version;
        }

        foreach (var key in _live.Where(live => versions.GetValueOrDefault(live.Key) != live.Value.Version).Select(live => live.Key).ToList())
        {
            Remove(key);
        }

        foreach (var key in _heights.Keys.Where(key => !versions.ContainsKey(key)).ToList())
        {
            _heights.Remove(key);
        }

        Realize();
        InvalidateMeasure();
    }

    /// <summary>
    /// Gets the key of a row that exists as a control.
    /// </summary>
    /// <param name="control">
    /// The control.
    /// </param>
    /// <returns>
    /// The key, or <see langword="null"/>.
    /// </returns>
    internal string? KeyOf(Control control) => _live.FirstOrDefault(live => ReferenceEquals(live.Value.Control, control)).Key;

    /// <summary>
    /// Gets the control of a row.
    /// </summary>
    /// <param name="key">
    /// The key.
    /// </param>
    /// <returns>
    /// The control, or <see langword="null"/> when the row is far from the visible part.
    /// </returns>
    internal Control? ControlOf(string key) => _live.TryGetValue(key, out var live) ? live.Control : null;

    /// <summary>
    /// Gets where a row starts, measured or estimated.
    /// </summary>
    /// <param name="key">
    /// The key.
    /// </param>
    /// <returns>
    /// The distance from the top of the column, or <see langword="null"/> for an unknown row.
    /// </returns>
    internal double? TopOf(string key)
    {
        var top = 0.0;
        foreach (var row in _rows)
        {
            if (row.Key == key)
            {
                return top;
            }

            top += HeightOf(row.Key);
        }

        return null;
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        // The first row in sight keeps its place, whatever this measure learns about the rows above it.
        var anchor = _viewport is { Top: > 0 } viewport ? RowAt(viewport.Top) : null;

        // Another width (a rotation) wraps the rows differently: the old heights say nothing then.
        if (double.IsFinite(availableSize.Width) && Math.Abs(availableSize.Width - _width) > 0.5)
        {
            _width = availableSize.Width;
            _heights.Clear();
        }

        var width = 0.0;
        foreach (var (key, (_, control)) in _live)
        {
            control.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            _heights[key] = control.DesiredSize.Height;
            width = Math.Max(width, control.DesiredSize.Width);
        }

        if (_heights.Count > 0)
        {
            _estimate = _heights.Values.Average();
        }

        if (anchor is { } kept && TopOf(kept.Key) is { } now)
        {
            _shift += now - kept.Top;
        }

        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : width, _rows.Sum(row => HeightOf(row.Key)));
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        var top = 0.0;
        foreach (var row in _rows)
        {
            var height = HeightOf(row.Key);
            if (_live.TryGetValue(row.Key, out var live))
            {
                live.Control.Arrange(new Rect(0, top, finalSize.Width, height));
            }

            top += height;
        }

        // Rows shorter than expected leave a part of the window empty: the next rows are built after this layout.
        if (!_updating && Window() is var (first, last) && _rows.Skip(first).Take(last - first + 1).Any(row => !_live.ContainsKey(row.Key)))
        {
            Dispatcher.UIThread.Post(Realize, DispatcherPriority.Render);
        }

        return new Size(finalSize.Width, top);
    }

    private (string Key, double Top)? RowAt(double y)
    {
        var top = 0.0;
        foreach (var row in _rows)
        {
            var height = HeightOf(row.Key);
            if (top + height > y)
            {
                return (row.Key, top);
            }

            top += height;
        }

        return null;
    }

    private double HeightOf(string key) => _heights.TryGetValue(key, out var height) ? height : _estimate;

    private void ReportShift()
    {
        if (Math.Abs(_shift) < 0.5)
        {
            return;
        }

        var shift = _shift;
        _shift = 0;
        ShiftedAbove?.Invoke(shift);
    }

    // The rows of the visible part and of a margin around it: a fling stays ahead of the building, and the screen reader always has a next row.
    private (int First, int Last) Window()
    {
        var viewport = _viewport is { Height: > 0 } known ? known : new Rect(0, 0, 0, 800);
        var margin = Math.Clamp(viewport.Height * 0.75, 400, 1000);
        var from = viewport.Top - margin;
        var to = viewport.Bottom + margin;
        int first = _rows.Count, last = -1;
        var top = 0.0;
        for (var i = 0; i < _rows.Count && top <= to; i++)
        {
            var height = HeightOf(_rows[i].Key);
            if (top + height >= from)
            {
                first = Math.Min(first, i);
                last = i;
            }

            top += height;
        }

        return (first, last);
    }

    private void Realize()
    {
        if (_updating)
        {
            return;
        }

        _updating = true;
        try
        {
            var (first, last) = Window();
            var wanted = new HashSet<string>(StringComparer.Ordinal);
            for (var i = first; i <= last; i++)
            {
                wanted.Add(_rows[i].Key);
            }

            // The row under the finger or the focus stays: without it the press and the place of the screen reader would be lost.
            foreach (var key in _live.Where(live => !wanted.Contains(live.Key) && !live.Value.Control.IsKeyboardFocusWithin).Select(live => live.Key).ToList())
            {
                Remove(key);
            }

            for (var i = first; i <= last; i++)
            {
                var row = _rows[i];
                if (!_live.ContainsKey(row.Key))
                {
                    var control = row.Make();
                    _live[row.Key] = (row.Version, control);
                    Children.Insert(PlaceOf(i), control);
                }
            }

            // Another order of the list moves the rows that stayed: the focus and the screen reader follow the children.
            var place = 0;
            foreach (var row in _rows)
            {
                if (_live.TryGetValue(row.Key, out var kept))
                {
                    var now = Children.IndexOf(kept.Control);
                    if (now != place)
                    {
                        Children.Move(now, place);
                    }

                    place++;
                }
            }
        }
        finally
        {
            _updating = false;
        }
    }

    // The children stand in the order of the rows: the screen reader goes through them so.
    private int PlaceOf(int index)
    {
        for (var i = index - 1; i >= 0; i--)
        {
            if (_live.TryGetValue(_rows[i].Key, out var before))
            {
                return Children.IndexOf(before.Control) + 1;
            }
        }

        return 0;
    }

    private void Remove(string key)
    {
        if (_live.Remove(key, out var live))
        {
            Children.Remove(live.Control);
        }
    }
}
