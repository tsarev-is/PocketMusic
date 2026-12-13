using Android.Views;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.DesignSystem;

internal sealed class AndroidFeedback : IHaptics
{
    public void Perform(Haptic feedback)
    {
        MainActivity.Current?.Window?.DecorView.PerformHapticFeedback(feedback switch
        {
            Haptic.Tick => FeedbackConstants.SegmentTick,
            Haptic.Confirm => FeedbackConstants.Confirm,
            Haptic.LongPress => FeedbackConstants.LongPress,
            _ => FeedbackConstants.Reject
        });
    }
}
