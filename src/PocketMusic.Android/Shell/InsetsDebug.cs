#if DEBUG
using Android.Views;
using Avalonia.Controls;

namespace PocketMusic.Android.Shell;

/// <summary>
/// Debug only: logs what the window, the views and Avalonia say about the system bars (<c>--ez pm.insets true</c>).
/// </summary>
internal static class InsetsDebug
{
    private const string Tag = "PM_INSETS";

    /// <summary>
    /// Logs the insets when the intent asks for it.
    /// </summary>
    /// <param name="activity">
    /// The activity.
    /// </param>
    /// <param name="intent">
    /// The intent that started or came to the activity.
    /// </param>
    public static void Handle(global::Android.App.Activity activity, global::Android.Content.Intent? intent)
    {
        if (intent?.GetBooleanExtra("pm.insets", false) != true)
        {
            return;
        }

        activity.Window?.DecorView.PostDelayed(() => Log(activity), 1500);
    }

    private static void Log(global::Android.App.Activity activity)
    {
        if (activity.Window?.DecorView is not { } decor)
        {
            return;
        }

        var sdk = (int)global::Android.OS.Build.VERSION.SdkInt;
        global::Android.Util.Log.Info(Tag, $"sdk={sdk} density={activity.Resources?.DisplayMetrics?.Density}");
        if (decor.RootWindowInsets is { } insets)
        {
            global::Android.Util.Log.Info(Tag, $"status={insets.GetInsets(WindowInsets.Type.StatusBars())} nav={insets.GetInsets(WindowInsets.Type.NavigationBars())} cutout={insets.GetInsets(WindowInsets.Type.DisplayCutout())}");
        }

        Walk(decor, 0);
        if (Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<AndroidSystemGestureInsets>(MainApplication.Services) is { } gestures)
        {
            global::Android.Util.Log.Info(Tag, $"gestureInsets={gestures.Current}");
        }

        if (decor.RootWindowInsets is { } all)
        {
            global::Android.Util.Log.Info(Tag, $"systemGestures={all.GetInsets(WindowInsets.Type.SystemGestures())} mandatory={all.GetInsets(WindowInsets.Type.MandatorySystemGestures())}");
        }
        if (activity is Avalonia.Android.AvaloniaActivity { Content: Control main } && TopLevel.GetTopLevel(main) is { } top)
        {
            global::Android.Util.Log.Info(Tag, $"topLevel client={top.ClientSize} scaling={top.RenderScaling} padding={top.Padding} autoTop={TopLevel.GetAutoSafeAreaPadding(top)} autoMain={TopLevel.GetAutoSafeAreaPadding(main)}");
            if (top.InsetsManager is { } manager)
            {
                global::Android.Util.Log.Info(Tag, $"safe={manager.SafeAreaPadding} edgeToEdgePreference={manager.DisplayEdgeToEdgePreference} edgeToEdge={manager.DisplaysEdgeToEdge}");
            }

            global::Android.Util.Log.Info(Tag, $"main bounds={main.Bounds} margin={main.Margin} padding={(main as Avalonia.Controls.Primitives.TemplatedControl)?.Padding}");
        }
    }

    private static void Walk(View view, int depth)
    {
        var location = new int[2];
        view.GetLocationOnScreen(location);
        global::Android.Util.Log.Info(Tag, $"{new string(' ', depth * 2)}{view.GetType().Name} id={view.Id} at=({location[0]},{location[1]}) size={view.Width}x{view.Height} pad=({view.PaddingLeft},{view.PaddingTop},{view.PaddingRight},{view.PaddingBottom}) fits={view.FitsSystemWindows}");
        if (view is ViewGroup group && depth < 8)
        {
            for (var i = 0; i < group.ChildCount; i++)
            {
                if (group.GetChildAt(i) is { } child)
                {
                    Walk(child, depth + 1);
                }
            }
        }
    }
}
#endif
