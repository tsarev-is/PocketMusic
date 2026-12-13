using Android.Animation;
using Android.Content;
using Android.Database;
using Android.OS;
using AndroidSettingsApi = global::Android.Provider.Settings;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.DesignSystem;

internal sealed class AndroidMotionPreferences : ContentObserver, IMotionPreferences
{
    public AndroidMotionPreferences(Context context) : base(new Handler(Looper.MainLooper!))
    {
        var uri = AndroidSettingsApi.Global.GetUriFor(AndroidSettingsApi.Global.AnimatorDurationScale)!;
        context.ContentResolver!.RegisterContentObserver(uri, false, this);
    }

    public bool AnimationsEnabled => ValueAnimator.AreAnimatorsEnabled();
    public event System.Action? Changed;
    public override void OnChange(bool selfChange) => Changed?.Invoke();
}
