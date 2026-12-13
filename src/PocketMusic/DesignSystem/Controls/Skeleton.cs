using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using PocketMusic.Core.Platform;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Renders a placeholder that shimmers when animation is enabled.
/// </summary>
public sealed class Skeleton : Border
{
    private readonly IMotionPreferences? preferences;

    /// <summary>
    /// Indicates whether the visible placeholder is animating.
    /// </summary>
    public bool Shimmering { get; private set; }

    /// <summary>
    /// Creates a placeholder that follows changes in motion preferences.
    /// </summary>
    public Skeleton(IMotionPreferences? preferences = null)
    {
        this.preferences = preferences ?? Ui.Preferences;
        MinHeight = 48;
        CornerRadius = new(6);
        this.Role(BackgroundProperty, "Surface.Card");
        AttachedToVisualTree += (_, _) => { if (this.preferences != null) this.preferences.Changed += Update; Update(); };
        DetachedFromVisualTree += (_, _) => { if (this.preferences != null) this.preferences.Changed -= Update; Shimmering = false; };
    }

    private void Update()
    {
        if (ElementComposition.GetElementVisual(this) is not { } visual) return;
        Shimmering = preferences?.AnimationsEnabled ?? true;
        if (!Shimmering) { visual.StopAnimation("Opacity"); return; }
        var shimmer = visual.Compositor.CreateScalarKeyFrameAnimation();
        shimmer.Duration = TimeSpan.FromSeconds(1.2);
        shimmer.IterationBehavior = AnimationIterationBehavior.Forever;
        shimmer.InsertKeyFrame(0, 1); shimmer.InsertKeyFrame(.5f, .45f); shimmer.InsertKeyFrame(1, 1);
        visual.StartAnimation("Opacity", shimmer);
    }
}
