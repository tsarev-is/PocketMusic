using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.NetworkTracks;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// The list of the queue sheet. Rows have no swipe; each has «⋮» with the menu of its track, a row of «Далее» also the drag handle and «Убрать», «Выше», «Ниже».
/// On a computer the menu is under the right button, and a row of «Далее» has a cross instead: Delete and Alt with the arrows do the same from the keyboard.
/// </summary>
public sealed class QueueSheetView : ItemsControl
{
    private readonly QueueSheetViewModel _model;
    private readonly SharedCovers _covers;
    private readonly KeptRows _rows;
    private readonly QueueDragTracker _drag = new();
    private readonly DispatcherTimer _autoScroll = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly System.Diagnostics.Stopwatch _autoScrollClock = new();
    private TopLevel? _inputRoot;
    private bool _keyboardInput;
    private Control? _dragged;
    private double _viewportY;
    private double _grab;
    private IInputElement? _activeBefore;

    /// <summary>
    /// Creates the list.
    /// </summary>
    /// <param name="model">
    /// The queue.
    /// </param>
    public QueueSheetView(QueueSheetViewModel model)
    {
        _model = model;
        _covers = new(this, model.Covers);
        Name = "QueueList";

        // The rows reach past the list to the sides of the sheet.
        ClipToBounds = false;
        DataContext = model;
        ItemsSource = model.Rows;
        _rows = new(this, LogicalChildren, item => item is QueueRow { Kind: QueueRowKind.History or QueueRowKind.Current or QueueRowKind.Manual
            or QueueRowKind.Source or QueueRowKind.Autoplay }, item => CreateRow((QueueRow)item));
        ItemsPanel = new FuncTemplate<Panel?>(_rows.CreatePanel);
        _autoScroll.Tick += (_, _) => AutoScroll();
        ViewLifetime.While(this, () => model.ScrollToRequested += ScrollTo, () => model.ScrollToRequested -= ScrollTo);
        ViewLifetime.While(this, () => model.FocusRequested += FocusRow, () => model.FocusRequested -= FocusRow);
        ViewLifetime.While(this, WatchInput, UnwatchInput);
        ViewLifetime.While(this, () => model.Opened(this), () => model.Closed(this));
        DetachedFromVisualTree += (_, _) => CancelDrag();
    }

    /// <summary>
    /// Gets or sets the sheet the list is in, for the menu of a row and the autoscroll.
    /// </summary>
    internal BottomSheet? Sheet { get; set; }

    /// <summary>
    /// Raised when the menu of a row is asked for.
    /// </summary>
    public event Action<QueueRow, Control>? RowMenuRequested;

    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(ItemsControl);

    /// <inheritdoc />
    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        recycleKey = _rows.KeyOf(item);
        return true;
    }

    /// <inheritdoc />
    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) => _rows.Create(recycleKey);

    /// <inheritdoc />
    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        _rows.Prepare(container, item, index);
        base.PrepareContainerForItemOverride(container, item, index);
    }

    /// <inheritdoc />
    protected override void ContainerIndexChangedOverride(Control container, int oldIndex, int newIndex)
    {
        base.ContainerIndexChangedOverride(container, oldIndex, newIndex);
        if (container is RowPlace place) place.Index = newIndex;
    }

    /// <inheritdoc />
    protected override void ClearContainerForItemOverride(Control container)
    {
        (container as RowPlace)?.Release();
        base.ClearContainerForItemOverride(container);
    }

    private ScrollViewer? Scroller => Sheet?.Body ?? this.FindAncestorOfType<ScrollViewer>();

    /// <summary>
    /// Starts dragging a row of «Далее» by its handle.
    /// </summary>
    /// <param name="row">
    /// The row.
    /// </param>
    /// <param name="control">
    /// Its control.
    /// </param>
    /// <param name="e">
    /// The press.
    /// </param>
    internal void StartDrag(QueueRow row, Control control, PointerEventArgs e)
    {
        var upcoming = _model.Rows.Count(r => r.IsUpcoming);
        _dragged = control;
        _dragged.RenderTransform = new TranslateTransform();
        _viewportY = e.GetPosition(Viewport).Y;
        _grab = ListY(_viewportY) - LayoutTop(control);
        _drag.Start(row.UpcomingIndex, 0, Math.Max(1, control.Bounds.Height), upcoming);

        // The sheet would take a drag downwards for its own swipe and close.
        Sheet?.CancelDismissGesture();

        // The virtualizing panel keeps the active element of the list realized: the autoscroll may carry the list far from
        // where the dragged row stood, and a recycled row would lose the pointer.
        _activeBefore = KeyboardNavigation.GetTabOnceActiveElement(this);
        KeyboardNavigation.SetTabOnceActiveElement(this, ContainerFromIndex(_model.Rows.IndexOf(row)));
        _dragged.ZIndex = 1;

        // The lifted row has a surface of its own: it passes over the others without mixing its text with theirs.
        if (_dragged is Panel lifted)
        {
            lifted.Role(Panel.BackgroundProperty, "Surface3");
        }
        _model.DragStarted();
        _autoScroll.Start();
        _autoScrollClock.Restart();
    }

    /// <summary>
    /// Moves the dragged row.
    /// </summary>
    /// <param name="e">
    /// The move.
    /// </param>
    internal void MoveDrag(PointerEventArgs e)
    {
        _viewportY = e.GetPosition(Viewport).Y;
        Follow();
    }

    /// <summary>
    /// Puts the dragged row under the finger. The position is measured afresh each time, against where the row is laid out
    /// now: the panel re-estimates the rows while it scrolls, so a sum of deltas would drift away from the finger.
    /// </summary>
    private void Follow()
    {
        if (!_drag.Active || _dragged is null)
        {
            return;
        }

        var offset = ListY(_viewportY) - _grab - LayoutTop(_dragged);
        _model.DragPassed(_drag.Move(offset));
        if (_dragged.RenderTransform is TranslateTransform translate)
        {
            translate.Y = _drag.Offset;
        }
    }

    private Visual Viewport => Scroller ?? (Visual)this;

    private double ListY(double viewportY) => Viewport.TranslatePoint(new Point(0, viewportY), this)?.Y ?? viewportY;

    private double LayoutTop(Control control)
    {
        var shift = control.RenderTransform is TranslateTransform translate ? translate.Y : 0;
        return (control.TranslatePoint(default, this)?.Y ?? 0) - shift;
    }

    /// <summary>
    /// Drops the dragged row: the new order is committed.
    /// </summary>
    internal void EndDrag()
    {
        var result = _drag.Release();
        Reset();
        if (result is { } move)
        {
            _model.DragCommitted(move.From, move.To);
        }
    }

    /// <summary>
    /// The drag was interrupted (a call, a lost capture): the order stays.
    /// </summary>
    internal void CancelDrag()
    {
        if (_drag.Active)
        {
            _drag.Cancel();
            _model.DragCancelled();
        }

        Reset();
    }

    private void Reset()
    {
        _autoScroll.Stop();
        if (_dragged is not null)
        {
            _dragged.RenderTransform = null;
            _dragged.ZIndex = 0;
            if (_dragged is Panel lifted)
            {
                lifted.ClearValue(Panel.BackgroundProperty);
            }

            _dragged = null;
            KeyboardNavigation.SetTabOnceActiveElement(this, _activeBefore);
            _activeBefore = null;
        }
    }

    private void AutoScroll()
    {
        if (!_drag.Active || Scroller is not { } scroller)
        {
            _autoScroll.Stop();
            return;
        }

        // The distance follows the time that passed, not the number of ticks: a busy frame does not slow the list down.
        var elapsed = Math.Min(_autoScrollClock.Elapsed.TotalSeconds, .1);
        _autoScrollClock.Restart();
        var speed = QueueDragTracker.AutoScrollSpeed(_viewportY, scroller.Viewport.Height);
        if (speed == 0)
        {
            return;
        }

        var before = scroller.Offset.Y;
        var max = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
        var after = Math.Clamp(before + speed * elapsed, 0, max);
        if (after == before)
        {
            return;
        }

        scroller.Offset = new Vector(scroller.Offset.X, after);
        scroller.UpdateLayout();
        Follow();
    }

    /// <summary>
    /// Returns the focus to a moved row: to its «⋮», so that the next «Выше» or «Ниже» is one step away, on a computer to the row itself.
    /// </summary>
    /// <param name="entryId">
    /// The entry of the row.
    /// </param>
    private void FocusRow(long entryId)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var index = _model.Rows.ToList().FindIndex(row => row.EntryId == entryId);
            if (index < 0)
            {
                return;
            }

            ScrollIntoView(index);
            UpdateLayout();
            var target = ContainerFromIndex(index)?.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == (HostFeatures.Current.IsPhone ? "QueueRowMenu" : "QueuePlay"));
            target?.Focus(_keyboardInput ? NavigationMethod.Directional : NavigationMethod.Unspecified);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// The focus returned to a row shows its ring only after the keyboard: after a touch or a TalkBack gesture the ring would stay
    /// on the screen with nothing to point at (TalkBack follows the focus either way).
    /// </summary>
    private void WatchInput()
    {
        _inputRoot = TopLevel.GetTopLevel(this);
        _inputRoot?.AddHandler(KeyDownEvent, OnAnyKey, RoutingStrategies.Tunnel, handledEventsToo: true);
        _inputRoot?.AddHandler(PointerPressedEvent, OnAnyPointer, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void UnwatchInput()
    {
        _inputRoot?.RemoveHandler(KeyDownEvent, OnAnyKey);
        _inputRoot?.RemoveHandler(PointerPressedEvent, OnAnyPointer);
        _inputRoot = null;
    }

    private void OnAnyKey(object? sender, KeyEventArgs e) => _keyboardInput = true;

    private void OnAnyPointer(object? sender, PointerPressedEventArgs e) => _keyboardInput = false;

    private void ScrollTo(int index)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (index >= 0 && index < ItemCount && ContainerFromIndex(index) is { } container)
            {
                container.BringIntoView();
            }
            else if (index >= 0 && index < ItemCount)
            {
                ScrollIntoView(index);
            }
        }, DispatcherPriority.Loaded);
    }

    private Control CreateRow(QueueRow row)
    {
        switch (row.Kind)
        {
            case QueueRowKind.HistoryHeader:
            {
                var button = PlayerSheets.Row(ShellTexts.History, () => _model.Tap(row), "HistoryHeader");
                var arrow = new PmIcon();
                button.Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { Ui.Text(ShellTexts.History, "Headline"), arrow },
                };
                AutomationProperties.SetHeadingLevel(button, 2);

                // The row stays in the list when the history opens: it turns its arrow by itself.
                void ShowOpen()
                {
                    arrow.Text = _model.IsHistoryExpanded ? Icons.ExpandLess : Icons.ExpandMore;
                    AutomationProperties.SetItemStatus(button, _model.IsHistoryExpanded ? Strings.Downloads_Expanded : Strings.Downloads_Collapsed);
                }

                ShowOpen();
                ViewLifetime.Observe(button, _model, property =>
                {
                    if (property is null or nameof(QueueSheetViewModel.IsHistoryExpanded))
                    {
                        ShowOpen();
                    }
                });
                return button;
            }

            case QueueRowKind.CurrentHeader or QueueRowKind.UpcomingHeader:
            {
                var header = Ui.Text(row.Text, "Headline");
                header.Margin = new Thickness(0, 12, 0, 4);
                AutomationProperties.SetHeadingLevel(header, 2);
                return header;
            }

            case QueueRowKind.SourceHeader:
            {
                var header = Ui.Text(row.Text, "Subhead", 2);
                header.Name = "SourceSubheading";
                header.Margin = new Thickness(0, 8, 0, 4);
                header.Role(TextBlock.ForegroundProperty, "Text.Secondary");
                AutomationProperties.SetHeadingLevel(header, 3);
                return header;
            }

            case QueueRowKind.AutoplayHeader:
            {
                var autoplay = SettingsLayout.Toggle(row.Text, () => _model.Tap(row));
                autoplay.Name = "AutoplaySwitch";
                autoplay.Description = EditionTexts.AutoplayHint;
                ViewLifetime.Observe(autoplay, _model, _ => autoplay.IsOn = _model.IsAutoplayOn);
                autoplay.IsOn = _model.IsAutoplayOn;
                autoplay.Margin = new Thickness(0, 8, 0, 0);
                AutomationProperties.SetHeadingLevel(autoplay.FocusTarget, 2);
                return autoplay;
            }

            case QueueRowKind.Empty:
            {
                var title = Ui.Text(row.Text, "Body");
                title.Name = "NothingNext";
                var hint = Ui.Text(row.Secondary ?? string.Empty, "Subhead", 3);
                hint.Role(TextBlock.ForegroundProperty, "Text.Secondary");
                return new StackPanel { Margin = new Thickness(0, 8), Spacing = 4, Children = { title, hint } };
            }

            default:
                return new QueueTrackRow(this, row, _model);
        }
    }

    /// <summary>
    /// A track in the queue. Only history and upcoming tracks can be played from here.
    /// </summary>
    private sealed class QueueTrackRow : Grid
    {
        private readonly QueueSheetView _owner;
        private readonly QueueRow _row;

        public QueueTrackRow(QueueSheetView owner, QueueRow row, QueueSheetViewModel model)
        {
            _owner = owner;
            _row = row;
            Name = "QueueRow" + row.EntryId;

            // The press fill reaches the sides of the sheet, the cover stands level with its heading.
            Margin = new Thickness(-BottomSheet.Inset, 0);
            var title = Ui.Text(row.Text, "Body");
            if (row.Kind == QueueRowKind.Current)
            {
                title.Role(TextBlock.ForegroundProperty, "Accent");
                title.FontWeight = FontWeight.Medium;
            }

            var artist = Ui.Text(row.Secondary ?? string.Empty, "Subhead");
            artist.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, artist } };
            if (row.IsInserted)
            {
                var mark = Ui.Badge(EditionTexts.Inserted);
                mark.Name = "QueueInserted";
                labels.Children.Add(mark);
            }

            var network = row is { IsNetwork: true, Entry: { } entry } && (row.IsUpcoming || row.Kind == QueueRowKind.Current) && model.Network is { } tracks
                ? new NetworkTrackButtons(tracks, entry.TrackId, row.Text, PlaybackSurfaces.QueueManual, answers: !row.IsUpcoming) : null;
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, BottomSheet.Inset, 0) };
            // Beside the cover, the handle and «⋮» a second button would leave no room for the title: a row of «Далее» has the answers in its menu.
            if (network is not null) actions.Children.Add(network);
            void Menu() => owner.RowMenuRequested?.Invoke(row, this);
            var phone = HostFeatures.Current.IsPhone;
            void AddMenu()
            {
                if (!phone) return;
                var more = Ui.IconButton(Icons.MoreVert, ShellTexts.More + ": " + row.Text, Menu);
                more.Name = "QueueRowMenu";
                actions.Children.Add(more);
            }

            // Only the rows around the screen exist, and a cover loads when its row does.
            var cover = new Artwork { Fallback = row.Placeholder };
            owner._covers.Show(cover, row.Cover, image => cover.Source = image);
            var face = new Grid
            {
                ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 12,
                Margin = new Thickness(BottomSheet.Inset, 4, 0, 4),
            };
            face.Place(cover, 0);
            face.Place(labels, 1);
            if (row.IsPassedOver) face.Opacity = .5;
            if (row.IsNetwork)
            {
                // The mark stands in the middle of the row, as the time of a track does, not beside the first of its lines.
                var cloud = NetworkTrackButtons.Cloud();
                cloud.VerticalAlignment = VerticalAlignment.Center;
                face.Place(cloud, 2);
            }
            var name = string.Join(", ", new[] { row.Text, row.Secondary, row.IsNetwork ? NetworkTrackTexts.FromNetwork : null,
                row.IsInserted ? EditionTexts.Inserted : null }.Where(part => !string.IsNullOrEmpty(part)));
            if (row.Kind == QueueRowKind.Current)
            {
                ColumnDefinitions = new("*,Auto");
                var info = new RowInfo { Child = face, MinHeight = 56 };
                AutomationProperties.SetName(info, name);
                this.Place(info, 0);
                // Nothing happens on a press of what plays; the right button opens its menu, as on every other row.
                info.Background = Brushes.Transparent;
                info.PointerPressed += (_, e) =>
                {
                    if (!e.GetCurrentPoint(info).Properties.IsRightButtonPressed) return;
                    e.Handled = true;
                    Menu();
                };
                AddMenu();
                this.Place(actions, 1);
                return;
            }

            var line = new ItemRow(name, () => model.Tap(row), face, actions);
            line.Surface.Name = "QueuePlay";
            if (row is { IsNetwork: true, Entry: { } touched } && model.Network is { } intents)
            {
                // The address is asked for as the finger comes down: the tap that follows finds it.
                line.Surface.AddHandler(PointerPressedEvent, (_, _) => intents.Intend(touched.TrackId), RoutingStrategies.Tunnel, handledEventsToo: true);
            }

            line.Surface.MenuRequested += Menu;
            Children.Add(line);
            if (!row.IsUpcoming)
            {
                AddMenu();
                return;
            }

            var handle = new Border
            {
                Name = "DragHandle",
                Width = 48,
                Height = 48,
                Background = Brushes.Transparent,
                Child = new PmIcon { Text = Icons.DragHandle, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                Cursor = new Cursor(StandardCursorType.SizeNorthSouth),
            };
            AutomationProperties.SetName(handle, ShellTexts.DragHandle);
            handle.PointerPressed += OnHandlePressed;
            handle.PointerMoved += OnHandleMoved;
            handle.PointerReleased += OnHandleReleased;
            handle.PointerCaptureLost += (_, _) => owner.CancelDrag();
            actions.Children.Add(handle);
            AddMenu();
            if (phone) return;
            var remove = Ui.IconButton(Icons.Close, ShellTexts.Remove + ": " + row.Text, () => model.Remove(row));
            remove.Name = "QueueRowRemove";
            ToolTip.SetTip(remove, ShellTexts.Remove);
            actions.Children.Add(remove);
            KeyDown += (_, e) =>
            {
                Action<QueueRow>? act = (e.Key, e.KeyModifiers) switch
                {
                    (Key.Delete, KeyModifiers.None) => model.Remove,
                    (Key.Up, KeyModifiers.Alt) when row.CanMoveUp => model.MoveUp,
                    (Key.Down, KeyModifiers.Alt) when row.CanMoveDown => model.MoveDown,
                    _ => null,
                };
                if (act is null) return;
                e.Handled = true;
                act(row);
            };
        }

        private void OnHandlePressed(object? sender, PointerPressedEventArgs e)
        {
            e.Pointer.Capture(sender as IInputElement);
            e.Handled = true;

            // On a touch screen the list's scroll gesture would take a vertical move of the handle for itself, and the drag
            // would lose the pointer: the handle keeps the whole gesture.
            e.PreventGestureRecognition();
            _owner.StartDrag(_row, this, e);
        }

        private void OnHandleMoved(object? sender, PointerEventArgs e)
        {
            e.PreventGestureRecognition();
            _owner.MoveDrag(e);
        }

        private void OnHandleReleased(object? sender, PointerReleasedEventArgs e)
        {
            e.Handled = true;
            _owner.EndDrag();
            e.Pointer.Capture(null);
        }
    }
}
