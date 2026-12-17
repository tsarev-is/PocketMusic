using System.Collections.Specialized;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// A row that a list shows again for another item.
/// </summary>
internal interface IRecycledRow
{
    /// <summary>
    /// Lets go of the item: its covers, its gesture and its subscriptions. The row stays hidden until it gets the next one.
    /// </summary>
    void Park();
}

/// <summary>
/// The place of a row in a virtualized list. It holds a control that is shown here once, or a row that stays in the place: for the items of its
/// kind one after another, or for the one item it belongs to.
/// </summary>
internal sealed class RowPlace : Control
{
    private readonly IAvaloniaList<ILogical> _siblings;
    private Control? _single;
    private IPointer? _touch;
    private object? _item;

    /// <summary>
    /// Creates an empty place.
    /// </summary>
    /// <param name="siblings">
    /// The logical children of the list.
    /// </param>
    internal RowPlace(IAvaloniaList<ILogical> siblings)
    {
        _siblings = siblings;
        AddHandler(PointerPressedEvent, (_, e) => _touch = e.Pointer, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, (_, _) => _touch = null, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>
    /// The row that stays in the place, if it has one.
    /// </summary>
    internal Control? Kept { get; private set; }

    /// <summary>
    /// Where the place stands in the list.
    /// </summary>
    internal int Index { get; set; }

    /// <summary>
    /// The key of the item the row belongs to, or <see langword="null"/> for a row of a kind.
    /// </summary>
    internal object? Owner { get; private set; }

    /// <summary>
    /// Raised when the row of an item is let go, with the key of the item and the item.
    /// </summary>
    internal event Action<object, object?>? Dropped;

    /// <summary>
    /// Puts a row into the place for good. The list is its logical parent, so that its styles outlive the place's way out of the list.
    /// </summary>
    /// <param name="make">
    /// Builds the row; not called for a place that has the one it needs.
    /// </param>
    /// <param name="owner">
    /// The key of the item, when the row belongs to it.
    /// </param>
    /// <param name="item">
    /// That item.
    /// </param>
    internal void Fill(Func<Control?> make, object? owner = null, object? item = null)
    {
        Release();
        if (Kept is not null && !(ReferenceEquals(Owner, owner) && ReferenceEquals(_item, item)))
        {
            Drop();
        }

        if (Kept is null && make() is { } row)
        {
            Kept = row;
            Owner = owner;
            _item = item;
            if (!_siblings.Contains(row))
            {
                _siblings.Add(row);
            }

            VisualChildren.Add(row);
        }
    }

    /// <summary>
    /// Gives the row to another place of the same item. It stays a child of the list, so that its styles stay too.
    /// </summary>
    /// <returns>
    /// The row.
    /// </returns>
    internal Control? Give()
    {
        var row = Kept;
        if (row is not null)
        {
            VisualChildren.Remove(row);
        }

        Kept = null;
        Owner = _item = null;
        return row;
    }

    /// <summary>
    /// Lets the row go: the next item gets a new one.
    /// </summary>
    internal void Drop()
    {
        if (Kept is not { } row)
        {
            return;
        }

        var (owner, item) = (Owner, _item);
        Kept = null;
        Owner = null;
        _item = null;
        VisualChildren.Remove(row);
        _siblings.Remove(row);
        // The panel keeps the empty place for another item: it must not hold the old one.
        ClearValue(DataContextProperty);
        if (owner is not null)
        {
            Dropped?.Invoke(owner, item);
        }
    }

    /// <summary>
    /// Shows a control that belongs to one item.
    /// </summary>
    /// <param name="control">
    /// The control.
    /// </param>
    internal void Show(Control control)
    {
        if (_single == control)
        {
            return;
        }

        Release();
        Drop();
        _single = control;
        LogicalChildren.Add(control);
        VisualChildren.Add(control);
    }

    /// <summary>
    /// Gives back the control of one item: the list may show it in another place.
    /// </summary>
    internal void Release()
    {
        if (_single is { } control)
        {
            _single = null;
            VisualChildren.Remove(control);
            LogicalChildren.Remove(control);
        }
    }

    /// <summary>
    /// The place leaves the list for good.
    /// </summary>
    internal void Leave()
    {
        Release();
        Drop();
        ClearValue(DataContextProperty);
        _siblings.Remove(this);
    }

    /// <summary>
    /// Takes the finger off the row: a press or a hold that began on one item must not end on the next one.
    /// </summary>
    internal void ReleaseTouch()
    {
        var touch = _touch;
        _touch = null;
        if (touch?.Captured is Visual held && this.IsVisualAncestorOf(held))
        {
            touch.Capture(null);
        }
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        if (Kept is { } row)
        {
            MeasureAnew(row);
        }

        var size = base.MeasureOverride(availableSize);

        // A row that grows or shrinks on its own tells the list first: the base panel forgets where its rows stand when one of them has another
        // height than at its last measuring, and shows other items.
        if (DesiredSize.Height > 0 && size.Height != DesiredSize.Height && this.GetVisualParent() is RecyclingRowsPanel { Measures: false } panel)
        {
            panel.Resize(this);
            return DesiredSize;
        }

        return size;
    }

    // A row that took another item while it was hidden changed deep inside, and a parent learns that only from the next layout pass. Until then
    // the row answers with the height of the item before, and the list loses its place when the height changes under it.
    private static bool MeasureAnew(Layoutable control)
    {
        var changed = !control.IsMeasureValid;
        foreach (var child in control.GetVisualChildren())
        {
            changed |= child is Layoutable part && MeasureAnew(part);
        }

        if (changed)
        {
            control.InvalidateMeasure();
        }

        return changed;
    }

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new PlacePeer(this);

    // Each row exposes its own actions, text and selection state. Its place is only layout.
    private sealed class PlacePeer(RowPlace owner) : ControlAutomationPeer(owner)
    {
        protected override string GetNameCore() => string.Empty;
    }
}

/// <summary>
/// The rows of a list that belong to their items: each is built once, ahead of the finger while the list stands still, waits hidden while it is
/// out of sight, and is let go when many others were shown after it. The list hands its container methods over to it.
/// </summary>
/// <param name="list">
/// The list.
/// </param>
/// <param name="siblings">
/// The logical children of the list.
/// </param>
/// <param name="keeps">
/// The items whose rows are kept. The others are built each time they come into sight, as they read more than the item when they are built.
/// </param>
/// <param name="make">
/// Builds the row of an item.
/// </param>
internal sealed class KeptRows(ItemsControl list, IAvaloniaList<ILogical> siblings, Func<object, bool> keeps, Func<object, Control?> make)
{
    // There are only as many keys as rows built: the key of a row that was let go serves the next item, so that a list of thousands leaves
    // nothing behind in the pool of the panel.
    // Two items may be equal, and an item may change in place: they are told by identity.
    private readonly Dictionary<object, object> _keys = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, object> _items = [];
    private readonly Stack<object> _free = new();

    /// <summary>
    /// Creates the panel of the list.
    /// </summary>
    /// <returns>
    /// The panel.
    /// </returns>
    internal Panel CreatePanel() => new RecyclingRowsPanel(BuildAhead);

    /// <summary>
    /// Gets the key under which the panel puts the row of an item aside, or <see langword="null"/> for a row that is not kept.
    /// </summary>
    /// <param name="item">
    /// The item.
    /// </param>
    /// <returns>
    /// The key.
    /// </returns>
    internal object? KeyOf(object? item)
    {
        if (item is null || !keeps(item))
        {
            return null;
        }

        if (!_keys.TryGetValue(item, out var key))
        {
            _keys[item] = key = _free.TryPop(out var free) ? free : new object();
            _items[key] = item;
        }

        return key;
    }

    /// <summary>
    /// Creates the place of an item, or gives the one that was built ahead.
    /// </summary>
    /// <param name="key">
    /// The key of the item.
    /// </param>
    /// <returns>
    /// The place.
    /// </returns>
    internal RowPlace Create(object? key) => Panel?.TakeReady(key) ?? NewPlace();

    private RecyclingRowsPanel? Panel => list.ItemsPanelRoot as RecyclingRowsPanel;

    /// <summary>
    /// Shows an item in a place.
    /// </summary>
    /// <param name="container">
    /// The place.
    /// </param>
    /// <param name="item">
    /// The item.
    /// </param>
    /// <param name="index">
    /// Where it stands.
    /// </param>
    internal void Prepare(Control container, object? item, int index)
    {
        if (container is not RowPlace place || item is null)
        {
            return;
        }

        place.Index = index;
        if (KeyOf(item) is { } key)
        {
            // The panel may have an empty place of its own for a row that was built ahead.
            place.Fill(() => Panel?.TakeReady(key, place) ?? make(item), key, item);
        }
        else if (make(item) is { } row)
        {
            place.Show(row);
        }
    }

    private RowPlace? BuildAhead(object? item, int index)
    {
        // An item with a key has its row.
        if (item is null || !keeps(item) || _keys.ContainsKey(item))
        {
            return null;
        }

        var place = NewPlace();
        Prepare(place, item, index);
        return place;
    }

    private RowPlace NewPlace()
    {
        var place = new RowPlace(siblings);
        place.Dropped += (key, item) =>
        {
            // The same item twice in a list shares its key: the key is free when it still stands for the item of this row.
            if (item is not null && ReferenceEquals(_items.GetValueOrDefault(key), item))
            {
                _items.Remove(key);
                _keys.Remove(item);
                _free.Push(key);
            }
        };
        return place;
    }
}

/// <summary>
/// A virtualizing column that keeps the rows out of sight in the tree, hidden, until they are used again. Taking a row of thirty controls out
/// of the tree and putting it back applies all its styles anew: fifteen times the work of showing another track in it, in the middle of a fling.
/// </summary>
internal sealed class RecyclingRowsPanel : VirtualizingStackPanel
{
    private const double ScreensAhead = 1.5;
    private const int MostParked = 48;

    private readonly LinkedList<RowPlace> _parked = new();
    private readonly List<RowPlace> _resized = [];
    private readonly Dictionary<object, RowPlace> _ready = [];
    private readonly Func<object?, int, RowPlace?>? _build;
    private readonly DispatcherTimer? _timer;
    private bool _itemsLeave;

    /// <summary>
    /// Creates a column.
    /// </summary>
    /// <param name="build">
    /// Builds the row of an item ahead of the finger, for a list whose rows belong to their items; <see langword="null"/> when the item has one.
    /// </param>
    internal RecyclingRowsPanel(Func<object?, int, RowPlace?>? build = null)
    {
        _build = build;
        if (build is null)
        {
            return;
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _timer.Tick += (_, _) => BuildAhead();
        EffectiveViewportChanged += (_, _) => _timer.Start();
        DetachedFromVisualTree += (_, _) => _timer.Stop();
    }

    // A row that belongs to its item goes with it; one of a kind only waits for the next item.
    private bool KeepsItems => _build is not null;

    /// <summary>
    /// Gives the place that was built ahead for an item; the panel adds it as any other.
    /// </summary>
    /// <param name="key">
    /// The key of the item.
    /// </param>
    /// <returns>
    /// The place, or <see langword="null"/>.
    /// </returns>
    internal RowPlace? TakeReady(object? key)
    {
        if (key is null || !_ready.Remove(key, out var place))
        {
            return null;
        }

        place.IsVisible = true;
        return place;
    }

    /// <summary>
    /// Gives the row that was built ahead for an item to another place of it.
    /// </summary>
    /// <param name="key">
    /// The key of the item.
    /// </param>
    /// <param name="place">
    /// The place that shows the item.
    /// </param>
    /// <returns>
    /// The row, or <see langword="null"/>.
    /// </returns>
    internal Control? TakeReady(object key, RowPlace place)
    {
        if (!_ready.TryGetValue(key, out var ready) || ready == place)
        {
            return null;
        }

        _ready.Remove(key);
        _parked.Remove(ready);
        VisualChildren.Remove(ready);
        return ready.Give();
    }

    /// <summary>
    /// Whether the column measures its rows now.
    /// </summary>
    internal bool Measures { get; private set; }

    /// <summary>
    /// Takes the new height of a row in the next layout pass.
    /// </summary>
    /// <param name="place">
    /// The place of the row.
    /// </param>
    internal void Resize(RowPlace place)
    {
        _resized.Add(place);
        InvalidateMeasure();
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var place in _resized)
        {
            place.InvalidateMeasure();
        }

        _resized.Clear();
        Measures = true;
        try
        {
            return base.MeasureOverride(availableSize);
        }
        finally
        {
            Measures = false;
        }
    }

    // One row at a time: a touch that comes now waits for one row at most.
    private void BuildAhead()
    {
        if (Ui.Scrolling)
        {
            return;
        }

        var items = Items;
        var (first, last) = (FirstRealizedIndex, LastRealizedIndex);
        if (last >= 0 && IsEffectivelyVisible && this.IsAttachedToVisualTree() && !Ui.InBackground)
        {
            var until = Math.Min(items.Count - 1, last + (int)Math.Ceiling((last - first + 1) * ScreensAhead));
            for (var i = last + 1; i <= until; i++)
            {
                if (_build!(items[i], i) is not { Kept: { } row, Owner: { } key } place)
                {
                    continue;
                }

                place.IsVisible = false;
                place.DataContext = items[i];
                VisualChildren.Add(place);
                row.Measure(new Size(Bounds.Width, double.PositiveInfinity));
                _ready[key] = place;
                Park(place);
                return;
            }
        }

        _timer!.Stop();
    }

    /// <inheritdoc />
    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        _itemsLeave = KeepsItems;
        try
        {
            base.OnItemsChanged(items, e);
        }
        finally
        {
            _itemsLeave = false;
        }

        if (KeepsItems && e.Action is not NotifyCollectionChangedAction.Add)
        {
            DropParked(place => e.OldItems?.Contains(place.DataContext) != false);
        }

        _timer?.Start();
    }

    /// <inheritdoc />
    protected override void ChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e)
        {
            // The base class hides a container before it puts it aside for another item; one that is gone for good is still visible here.
            case { Action: NotifyCollectionChangedAction.Remove, OldItems: [RowPlace { IsVisible: false, Kept: not null } left] } when !_itemsLeave:
                left.ReleaseTouch();
                Park(left);
                return;
            case { Action: NotifyCollectionChangedAction.Add, NewItems: [RowPlace place] }:
                if (!_parked.Remove(place))
                {
                    base.ChildrenChanged(sender, e);
                }

                PutInOrder(place);
                return;
            default:
                base.ChildrenChanged(sender, e);
                foreach (var gone in e.OldItems?.OfType<RowPlace>() ?? [])
                {
                    gone.Leave();
                }

                // The list took another panel.
                if (ItemsControl is null)
                {
                    DropParked(_ => true);
                }

                return;
        }
    }

    private void Park(RowPlace place)
    {
        _parked.AddLast(place);
        if (_parked.Count > MostParked)
        {
            var oldest = _parked.First!.Value;
            DropParked(parked => parked == oldest);
        }
    }

    private void DropParked(Func<RowPlace, bool> match)
    {
        foreach (var place in _parked.Where(match).ToList())
        {
            _parked.Remove(place);
            if (place.Owner is { } key)
            {
                _ready.Remove(key);
            }

            VisualChildren.Remove(place);
            place.Leave();
        }
    }

    // The screen reader and the keyboard go through the children: they stand in the order of the list, the hidden ones anywhere.
    private void PutInOrder(RowPlace place)
    {
        var now = VisualChildren.IndexOf(place);
        var before = -1;
        for (var i = 0; i < VisualChildren.Count; i++)
        {
            if (VisualChildren[i] is RowPlace { IsVisible: true } other && other != place && other.Index < place.Index &&
                (before < 0 || other.Index > ((RowPlace)VisualChildren[before]).Index))
            {
                before = i;
            }
        }

        var target = before < now ? before + 1 : before;
        if (target != now)
        {
            VisualChildren.Move(now, target);
        }
    }
}
