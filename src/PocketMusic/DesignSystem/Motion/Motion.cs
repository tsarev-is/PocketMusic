using Avalonia;
using Avalonia.Rendering.Composition;
using Avalonia.Animation.Easings;
using PocketMusic.Core.Platform;

namespace PocketMusic.DesignSystem.Motion;

/// <summary>
/// Defines shared animation durations and creates transitions for the user's motion preference.
/// </summary>
public static class Motion
{
    /// <summary>
    /// Durations shared by navigation, button feedback and playback animations.
    /// </summary>
    public static readonly TimeSpan Press = TimeSpan.FromMilliseconds(100), Short = TimeSpan.FromMilliseconds(180),
        Medium = TimeSpan.FromMilliseconds(280), Long = TimeSpan.FromMilliseconds(400), Extra = TimeSpan.FromMilliseconds(520),
        Exit = TimeSpan.FromMilliseconds(200), Reduced = TimeSpan.FromMilliseconds(120), Favorite = TimeSpan.FromMilliseconds(220),
        Queue = TimeSpan.FromSeconds(1), Play = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Creates a page transition respecting the current animation preference.
    /// </summary>
    public static PageTransition Create(TransitionKind kind, IMotionPreferences preferences) =>
        new(preferences.AnimationsEnabled ? kind : TransitionKind.ReducedFade);

    // StopAnimation leaves the last frame on the renderer. Force the cached client
    // value to change so that the next composition batch includes the resting value.
    internal static void RestoreOpacity(Visual target)
    {
        target.Opacity = 1;
        if (ElementComposition.GetElementVisual(target) is not { } visual) return;
        visual.StopAnimation("Opacity");
        visual.Opacity = 0;
        visual.Opacity = 1;
    }

    internal static void RestoreOffset(Visual target)
    {
        if (ElementComposition.GetElementVisual(target) is not { } visual) return;
        visual.StopAnimation("Offset");
        var origin = new Vector3D(target.Bounds.X, target.Bounds.Y, 0);
        visual.Offset = origin + new Vector3D(0, 1, 0);
        visual.Offset = origin;
    }

    internal static void AnimateVector(Visual target, string property, TimeSpan duration, Vector3D start, Vector3D end,
        Easing? easing = null, Vector3D? middle = null)
    {
        if (ElementComposition.GetElementVisual(target) is not { } visual) return;
        var animation = visual.Compositor.CreateVector3DKeyFrameAnimation();
        animation.Duration = duration;
        animation.InsertKeyFrame(0, start);
        if (middle.HasValue) animation.InsertKeyFrame(.5f, middle.Value);
        animation.InsertKeyFrame(1, end, easing ?? new LinearEasing());
        visual.StartAnimation(property, animation);
    }

    // Sample the trajectory once. The compositor interpolates it without a UI thread callback on each frame.
    internal static void AnimatePath(Visual target, string property, TimeSpan duration, Func<double, Vector3D> path)
    {
        if (ElementComposition.GetElementVisual(target) is not { } visual) return;
        var animation = visual.Compositor.CreateVector3DKeyFrameAnimation();
        animation.Duration = duration;
        const int steps = 32;
        for (var i = 0; i <= steps; i++)
        {
            var t = (float)i / steps;
            animation.InsertKeyFrame(t, path(t));
        }
        visual.StartAnimation(property, animation);
    }

    internal static void SlideY(Visual target, TimeSpan duration, double from, double to)
    {
        if (ElementComposition.GetElementVisual(target) is not { } visual) return;
        var origin = visual.Offset;
        AnimateVector(target, "Offset", duration, origin + new Vector3D(0, from, 0), origin + new Vector3D(0, to, 0));
    }

    internal static void Animate(Visual target, string property, TimeSpan duration, float start, float end,
        Easing? easing = null, float? middle = null)
    {
        if (ElementComposition.GetElementVisual(target) is not { } visual) return;
        var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
        animation.Duration = duration;
        animation.InsertKeyFrame(0, start);
        if (middle.HasValue) animation.InsertKeyFrame(.5f, middle.Value);
        animation.InsertKeyFrame(1, end, easing ?? new LinearEasing());
        visual.StartAnimation(property, animation);
    }
}
