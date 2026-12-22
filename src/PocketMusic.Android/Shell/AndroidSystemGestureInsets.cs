using Android.Views;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Shell;

/// <summary>
/// Reads the system gesture areas from the decor view's root window insets, in device-independent pixels.
/// </summary>
public sealed class AndroidSystemGestureInsets : ISystemGestureInsets
{
    /// <inheritdoc />
    public GestureInsets Current { get; private set; }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>
    /// Reads the areas again: on resume and on a configuration change (navigation mode, back gesture sensitivity, rotation).
    /// </summary>
    /// <param name="activity">
    /// The activity.
    /// </param>
    public void Refresh(global::Android.App.Activity activity)
    {
        // The window of an activity that goes is still laid out for a moment after the next one has come.
        if ((MainActivity.Current is { } current && current != activity)
            || activity.Window?.DecorView is not { } decor || decor.RootWindowInsets is not { } insets)
        {
            return;
        }

        var gestures = insets.GetInsets(WindowInsets.Type.SystemGestures());
        var mandatory = insets.GetInsets(WindowInsets.Type.MandatorySystemGestures());
        var density = activity.Resources?.DisplayMetrics?.Density ?? 1;
        var areas = new GestureInsets(
            Math.Max(gestures.Left, mandatory.Left) / density,
            Math.Max(gestures.Top, mandatory.Top) / density,
            Math.Max(gestures.Right, mandatory.Right) / density,
            Math.Max(gestures.Bottom, mandatory.Bottom) / density);
        if (areas != Current)
        {
            Current = areas;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Follows the insets of the decor view.
    /// </summary>
    /// <param name="activity">
    /// The activity.
    /// </param>
    public void Attach(global::Android.App.Activity activity)
    {
        if (activity.Window?.DecorView is not { } decor)
        {
            return;
        }

        decor.ViewTreeObserver?.AddOnGlobalLayoutListener(new LayoutListener(() => Refresh(activity)));
        Refresh(activity);
    }

    private sealed class LayoutListener(Action changed) : Java.Lang.Object, ViewTreeObserver.IOnGlobalLayoutListener
    {
        public void OnGlobalLayout() => changed();
    }
}
