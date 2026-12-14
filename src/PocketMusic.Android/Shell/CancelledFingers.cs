using Android.Views;
using Avalonia.Android;

namespace PocketMusic.Android.Shell;

/// <summary>
/// Ends every finger of a gesture the system has taken away, as «Back» from the edge does. Avalonia ends only the first one, and what the others
/// hold would stay pressed for good.
/// </summary>
internal static class CancelledFingers
{
    /// <summary>
    /// Cancels the fingers Avalonia will not hear about. The event itself goes its usual way afterwards.
    /// </summary>
    /// <param name="activity">
    /// The window of the app.
    /// </param>
    /// <param name="touch">
    /// Any touch of the window.
    /// </param>
    public static void End(global::Android.App.Activity activity, MotionEvent? touch)
    {
        if (touch is not { ActionMasked: MotionEventActions.Cancel, PointerCount: > 1 }) return;
        // Not through the window: the first cancellation would take the view off the gesture, and the rest would not reach it.
        if (activity.FindViewById<ViewGroup>(global::Android.Resource.Id.Content)?.GetChildAt(0) is not AvaloniaView view) return;

        for (var index = 1; index < touch.PointerCount; index++)
        {
            using var finger = new MotionEvent.PointerProperties();
            using var place = new MotionEvent.PointerCoords();
            touch.GetPointerProperties(index, finger);
            touch.GetPointerCoords(index, place);
            if (MotionEvent.Obtain(touch.DownTime, touch.EventTime, MotionEventActions.Cancel, 1, [finger], [place], touch.MetaState, 0,
                touch.XPrecision, touch.YPrecision, touch.DeviceId, touch.EdgeFlags, touch.Source, touch.Flags) is not { } cancel) continue;
            view.DispatchTouchEvent(cancel);
            cancel.Recycle();
        }
    }
}
