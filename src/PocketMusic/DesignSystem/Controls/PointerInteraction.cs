using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace PocketMusic.DesignSystem.Controls;

// Keep the pressed control in the tree until its release handler has acted on the original item.
internal sealed class PointerInteraction
{
    private IPointer? pointer;
    internal bool IsActive => pointer is not null;
    internal event Action? Ended;

    internal PointerInteraction(InputElement surface)
    {
        surface.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) pointer = e.Pointer;
        }, RoutingStrategies.Tunnel);
        surface.AddHandler(InputElement.PointerReleasedEvent, (_, e) => End(e.Pointer), RoutingStrategies.Tunnel, true);
        surface.AddHandler(InputElement.PointerCaptureLostEvent, (_, e) => End(e.Pointer),
            RoutingStrategies.Bubble | RoutingStrategies.Direct, true);
        surface.DetachedFromVisualTree += (_, _) => pointer = null;
    }

    private void End(IPointer released)
    {
        if (pointer != released) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (pointer != released) return;
            pointer = null;
            Ended?.Invoke();
        });
    }
}
