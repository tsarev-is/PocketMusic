using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Reactive;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Paints the sliders of a control in the accent of its place.
/// </summary>
internal static class AccentSliders
{
    /// <summary>
    /// Follows the accent for the sliders in <paramref name="scope" />.
    /// </summary>
    /// <param name="owner">
    /// Where the accent is read. It is outside of <paramref name="scope" />: a scope that listened to itself would answer its own change.
    /// </param>
    /// <param name="scope">
    /// The slider, or what holds several.
    /// </param>
    public static void Follow(Control owner, Control scope) => owner.GetResourceObservable("Accent").Subscribe(new AnonymousObserver<object?>(accent =>
    {
        if (accent is not IBrush brush)
            return;
        // The Fluent slider reads these brushes from its nearest resource scope.
        foreach (var key in new[] { "SliderThumbBackground", "SliderTrackValueFill" })
        {
            scope.Resources[key] = brush;
            scope.Resources[key + "PointerOver"] = brush;
            scope.Resources[key + "Pressed"] = brush;
        }
    }));
}
