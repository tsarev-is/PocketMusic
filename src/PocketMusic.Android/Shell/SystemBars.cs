using Android.Graphics;
using Android.Views;

namespace PocketMusic.Android.Shell;

/// <summary>
/// Lets the app draw under clear system bars on every supported version.
/// </summary>
internal static class SystemBars
{
    /// <summary>
    /// Gets or sets whether the content under the bars is dark, so the bars draw light icons.
    /// </summary>
    public static bool Dark { get; set; }

    /// <summary>
    /// Applies the clear bars and the icons for <see cref="Dark"/>. The activity calls it again when its window regains the
    /// focus: coming back, Avalonia restores the bar theme of the app's own light or dark theme, not that of the page on top.
    /// </summary>
    /// <param name="window">
    /// The window of the activity.
    /// </param>
    public static void Apply(Window window)
    {
        MakeTransparent(window);

        if (AndroidX.Core.View.WindowCompat.GetInsetsController(window, window.DecorView) is { } controller)
        {
            controller.AppearanceLightStatusBars = !Dark;
            controller.AppearanceLightNavigationBars = !Dark;
        }
    }

    /// <summary>
    /// Applies the bars again whenever the drawing surface is made. Avalonia then writes the bar theme it read from the window at the
    /// start, and on a slow first start that came after the page had set its own: a dark page kept a black clock.
    /// </summary>
    /// <param name="activity">
    /// The activity, with its view set.
    /// </param>
    public static void KeepAfterSurface(global::Android.App.Activity activity)
    {
        if (activity.Window is { } window && FindSurface(window.DecorView) is { Holder: { } holder })
        {
            holder.AddCallback(new SurfaceListener(window));
        }
    }

    private static SurfaceView? FindSurface(View view)
    {
        if (view is SurfaceView surface)
        {
            return surface;
        }

        if (view is ViewGroup group)
        {
            for (var i = 0; i < group.ChildCount; i++)
            {
                if (group.GetChildAt(i) is { } child && FindSurface(child) is { } found)
                {
                    return found;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Before Android 15 Avalonia draws behind the bars with the old translucent flags, and the system then lays grey scrims over
    /// both bars. The flags give way to transparent bar colours; the window keeps drawing behind the bars. Android 15 and later
    /// draw edge to edge on their own, and there only the contrast scrim of the navigation bar is switched off.
    /// </summary>
    /// <param name="window">
    /// The window of the activity.
    /// </param>
    public static void MakeTransparent(Window window)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
            window.ClearFlags(WindowManagerFlags.TranslucentStatus | WindowManagerFlags.TranslucentNavigation);
            window.AddFlags(WindowManagerFlags.DrawsSystemBarBackgrounds);
#pragma warning disable CA1422 // The bar colours are deprecated from Android 15, where this branch does not run.
            window.SetStatusBarColor(Color.Transparent);
            window.SetNavigationBarColor(Color.Transparent);
#pragma warning restore CA1422
        }

        // Android 15 ignores the status bar scrim; only older versions need it switched off.
        if (OperatingSystem.IsAndroidVersionAtLeast(29) && !OperatingSystem.IsAndroidVersionAtLeast(35))
        {
            window.StatusBarContrastEnforced = false;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            window.NavigationBarContrastEnforced = false;
        }
    }

    private sealed class SurfaceListener(Window window) : Java.Lang.Object, ISurfaceHolderCallback
    {
        // Posted, so that it runs after everything Avalonia does for the same surface.
        public void SurfaceCreated(ISurfaceHolder holder) => window.DecorView.Post(() => Apply(window));

        public void SurfaceChanged(ISurfaceHolder holder, [global::Android.Runtime.GeneratedEnum] Format format, int width, int height)
        {
        }

        public void SurfaceDestroyed(ISurfaceHolder holder)
        {
        }
    }
}
