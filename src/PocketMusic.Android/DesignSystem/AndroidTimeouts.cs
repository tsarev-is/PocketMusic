using Android.Content;
using Android.Views.Accessibility;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.DesignSystem;

internal sealed class AndroidTimeouts(Context context) : IAccessibilityTimeouts
{
    public TimeSpan Recommended(TimeSpan normal)
    {
        var manager = (AccessibilityManager?)context.GetSystemService(Context.AccessibilityService);
        int millis = (int)normal.TotalMilliseconds;
        return TimeSpan.FromMilliseconds(manager?.GetRecommendedTimeoutMillis(millis, ContentMode.Text | ContentMode.Controls) ?? millis);
    }
}
