using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Displays operation progress and announces its start, focus and completion.
/// </summary>
public sealed class ProgressIndicator : StackPanel
{
    private readonly Arc arc = new() { Width = 24, Height = 24, StrokeThickness = 3, StartAngle = -90 };
    private readonly ProgressBar bar = new() { Height = 4, Maximum = 1 };
    private readonly TextBlock label = Ui.Text("", "Caption");
    private readonly TextBlock announcement = Ui.Text("", "Caption");
    private readonly bool ring;
    private readonly IMotionPreferences? motion = Ui.Preferences;
    private string? spoken;
    private bool started, complete;

    /// <summary>
    /// Raised with the text published to the live region.
    /// </summary>
    public event Action<string>? Announced;

    /// <summary>
    /// Creates either a ring or a horizontal bar with a progress label.
    /// </summary>
    public ProgressIndicator(bool ring = false)
    {
        this.ring = ring;
        Focusable = true;
        arc.Role(Shape.StrokeProperty, "Accent");
        bar.Role(ProgressBar.ForegroundProperty, "Accent");
        Children.Add(ring ? arc : bar);
        if (!ring) Children.Add(label);
        AutomationProperties.SetAccessibilityView(bar, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(label, AccessibilityView.Raw);
        AutomationProperties.SetLiveSetting(announcement, AutomationLiveSetting.Polite);
        announcement.Height = 0;
        Children.Add(announcement);
        GotFocus += (_, _) => { if (spoken != null) Announce(spoken); };
        AttachedToVisualTree += (_, _) => { if (motion != null) motion.Changed += Spin; Spin(); };
        DetachedFromVisualTree += (_, _) => { if (motion != null) motion.Changed -= Spin; };
    }

    /// <summary>
    /// Updates progress and announces boundary changes. A missing total is indeterminate.
    /// </summary>
    public void Report(string operation, long processed, long? total)
    {
        var fraction = total > 0 ? Math.Clamp((double)processed / total.Value, 0, 1) : 0;
        bool modeChanged = bar.IsIndeterminate != (total == null);
        bar.IsIndeterminate = total == null;
        bar.Value = fraction;
        arc.SweepAngle = total == null ? 90 : fraction * 360;
        if (modeChanged) Spin();
        spoken = total == null ? operation : string.Format(Strings.ProgressOfEstimate, operation, TextFormat.Number(processed), TextFormat.Number(total.Value));
        label.Text = spoken;
        AutomationProperties.SetName(this, spoken);
        bool finished = total.HasValue && processed >= total.Value;
        if (!finished && (!started || complete)) Announce(string.Format(Strings.ActionState, operation, Strings.Started));
        if (finished && !complete) Announce(string.Format(Strings.ActionState, operation, Strings.Finished));
        complete = finished; started = true;
    }

    private void Announce(string text)
    {
        announcement.Text = text;
        AutomationProperties.SetName(announcement, text);
        Announced?.Invoke(text);
    }

    private void Spin()
    {
        if (!ring || ElementComposition.GetElementVisual(arc) is not { } visual) return;
        if (!bar.IsIndeterminate || !Ui.Animations) { visual.StopAnimation("RotationAngle"); return; }
        var rotate = visual.Compositor.CreateScalarKeyFrameAnimation();
        rotate.Duration = TimeSpan.FromSeconds(1.2);
        rotate.IterationBehavior = AnimationIterationBehavior.Forever;
        rotate.InsertKeyFrame(0, 0); rotate.InsertKeyFrame(1, MathF.Tau);
        visual.CenterPoint = new(12, 12, 0);
        visual.StartAnimation("RotationAngle", rotate);
    }
}
