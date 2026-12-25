using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Library;

internal static class LibraryDrag
{
    private const double MouseSlop = 4;

    public static void Pin(Control handle, Panel panel, int index, IHaptics? haptics, Action<int> commit, Action menu)
    {
        Attach(handle, panel, index, haptics, point =>
        {
            for (var i = 0; i < panel.Children.Count; i++)
                if (panel.Children[i].Bounds.Contains(point)) return i;
            return index;
        }, commit, menu);
    }

    public static void Track(Control handle, ListBox list, int index, int count, IHaptics? haptics, Action<int> commit)
    {
        Attach(handle, list, index, haptics, p =>
        {
            foreach (var row in list.GetRealizedContainers())
                if (row.DataContext is ListSlot slot && slot.Source != null && row.TranslatePoint(default, list) is { } origin
                    && p.Y >= origin.Y && p.Y < origin.Y + row.Bounds.Height) return Math.Clamp(slot.Index, 0, count - 1);
            return index;
        }, commit, null, p =>
        {
            var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            if (scroll != null) scroll.Offset = new(scroll.Offset.X, scroll.Offset.Y + QueueDragTracker.AutoScrollSpeed(p.Y, list.Bounds.Height) * .016);
        });
    }

    private static void Attach(Control handle, Control area, int original, IHaptics? haptics, Func<Point, int> locate, Action<int> commit, Action? menu, Action<Point>? scroll = null)
    {
        var timer = new DispatcherTimer();
        IPointer? pointer = null;
        Point origin = default, point = default;
        bool holding = false, moved = false, mouse = false;
        int target = original;

        void UpdateTarget()
        {
            var next = locate(point);
            if (next == target) return;
            moved = true;
            haptics?.Perform(Haptic.Tick);
            target = next;
        }

        void Reset()
        {
            timer.Stop();
            area.PointerMoved -= Drag;
            area.RemoveHandler(InputElement.PointerReleasedEvent, Release);
            area.PointerCaptureLost -= Lost;
            area.DetachedFromVisualTree -= Detached;
            pointer = null;
            holding = moved = false;
            target = original;
        }

        void Drag(object? sender, PointerEventArgs e)
        {
            if (e.Pointer != pointer) return;
            point = e.GetPosition(area);
            UpdateTarget();
            e.Handled = true;
        }

        void Release(object? sender, PointerReleasedEventArgs e)
        {
            if (e.Pointer != pointer) return;
            point = e.GetPosition(area);
            UpdateTarget();
            var to = target;
            var dragged = moved;
            Reset();
            e.Handled = true;
            e.Pointer.Capture(null);
            if (to != original) commit(to);
            else if (!dragged) menu?.Invoke();
        }

        void Lost(object? sender, PointerCaptureLostEventArgs e)
        {
            if (e.Source == area) Reset();
        }

        void Detached(object? sender, VisualTreeAttachmentEventArgs e) => Reset();

        void Begin()
        {
            holding = true;
            // Keep capture on the list even when auto-scroll recycles the original row.
            area.PointerMoved += Drag;
            area.AddHandler(InputElement.PointerReleasedEvent, Release, RoutingStrategies.Tunnel);
            area.PointerCaptureLost += Lost;
            area.DetachedFromVisualTree += Detached;
            pointer!.Capture(area);
            haptics?.Perform(Haptic.LongPress);
            timer.Interval = TimeSpan.FromMilliseconds(16);
        }

        timer.Tick += (_, _) =>
        {
            if (pointer == null) return;
            if (!holding) Begin();
            else scroll?.Invoke(point);
            UpdateTarget();
        };
        handle.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            Reset();
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            origin = point = e.GetPosition(area);
            pointer = e.Pointer;
            timer.Interval = TimeSpan.FromMilliseconds(400);
            mouse = !Touch.Is(e);
            if (!mouse) timer.Start();
        }, RoutingStrategies.Tunnel);
        handle.PointerMoved += (_, e) =>
        {
            if (holding || pointer != e.Pointer) return;
            point = e.GetPosition(area);
            if (mouse)
            {
                // Nothing scrolls under a mouse: the row goes with it at once.
                if (Math.Abs(point.X - origin.X) <= MouseSlop && Math.Abs(point.Y - origin.Y) <= MouseSlop) return;
                Begin();
                timer.Start();
                UpdateTarget();
                return;
            }

            if (Math.Abs(point.X - origin.X) > 12 || Math.Abs(point.Y - origin.Y) > 12) Reset();
        };
        handle.AddHandler(InputElement.PointerReleasedEvent, (_, _) => { if (!holding) Reset(); }, RoutingStrategies.Tunnel);
        handle.PointerCaptureLost += (_, _) => { if (!holding) Reset(); };
        handle.DetachedFromVisualTree += (_, _) => { if (!holding) Reset(); };
    }
}
