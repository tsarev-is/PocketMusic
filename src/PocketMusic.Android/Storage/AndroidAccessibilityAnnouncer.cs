using Android.Content;
using Android.OS;
using Android.Views.Accessibility;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Storage;

/// <summary>
/// Speaks a message through TalkBack with <c>TYPE_ANNOUNCEMENT</c>; Avalonia 12.2 does not pass live regions to Android.
/// </summary>
internal sealed class AndroidAccessibilityAnnouncer : IAccessibilityAnnouncer
{
    private readonly Context _context;
    private readonly Handler _main = new(Looper.MainLooper!);

    public AndroidAccessibilityAnnouncer(Context context)
    {
        _context = context;
    }

    /// <inheritdoc />
    public void Announce(string message)
    {
        _main.Post(() =>
        {
            if (_context.GetSystemService(Context.AccessibilityService) is not AccessibilityManager { IsEnabled: true } manager)
            {
                return;
            }

            var announcement = new AccessibilityEvent { EventType = EventTypes.Announcement };
            announcement.Text?.Add(new Java.Lang.String(message));
            manager.SendAccessibilityEvent(announcement);
        });
    }
}
