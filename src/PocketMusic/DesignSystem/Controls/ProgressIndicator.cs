using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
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
    /// Creates a horizontal bar with a progress label.
    /// </summary>
    public ProgressIndicator() : this(false)
    {
    }

    /// <summary>
    /// Creates either a ring or a horizontal bar with a progress label.
    /// </summary>
    public ProgressIndicator(bool ring)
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
    /// Whether the line under the bar is shown: without it a row above the bar already says the same.
    /// </summary>
    public bool ShowsLabel { get => label.IsVisible; init => label.IsVisible = value; }

    /// <summary>
    /// Updates progress and announces boundary changes. A missing total is indeterminate.
    /// </summary>
    public void Report(string operation, long processed, long? total)
    {
        var text = total == null ? operation : string.Format(Strings.ProgressOfEstimate, operation, TextFormat.Number(processed), TextFormat.Number(total.Value));
        Update(operation, total is null ? null : total > 0 ? (double)processed / total.Value : 0, text, text,
            finished: total.HasValue && processed >= total.Value);
    }

    /// <summary>
    /// Updates the progress of work that knows only its share, and announces its start and its end.
    /// </summary>
    /// <param name="operation">
    /// What is being done, the line under the bar.
    /// </param>
    /// <param name="fraction">
    /// The share that is done, from 0 to 1; <see langword="null"/> while it is not known.
    /// </param>
    public void ReportFraction(string operation, double? fraction) => Update(operation, fraction, operation,
        fraction is { } share ? string.Format(Strings.ActionState, operation, TextFormat.Percent((int)Math.Round(Math.Clamp(share, 0, 1) * 100))) : operation,
        finished: fraction >= 1);

    private void Update(string operation, double? share, string text, string name, bool finished)
    {
        var fraction = Math.Clamp(share ?? 0, 0, 1);
        bool modeChanged = bar.IsIndeterminate != (share == null);
        bar.IsIndeterminate = share == null;
        bar.Value = fraction;
        arc.SweepAngle = share == null ? 90 : fraction * 360;
        if (modeChanged) Spin();
        spoken = name;
        label.Text = text;
        AutomationProperties.SetName(this, spoken);
        if (!finished && (!started || complete)) Announce(string.Format(Strings.ActionState, operation, Strings.Started));
        if (finished && !complete) Announce(string.Format(Strings.ActionState, operation, Strings.Finished));
        complete = finished; started = true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // The work is over when its indicator goes: the next one is announced from its start again.
        if (change.Property == IsVisibleProperty && !IsVisible) started = complete = false;
    }

    // The ring stands inside a button that tells the state by its own name.
    protected override AutomationPeer OnCreateAutomationPeer() => ring ? base.OnCreateAutomationPeer() : new IndicatorPeer(this);

    // One element with the operation and how far it is; the live region beside it speaks by itself.
    private sealed class IndicatorPeer(ProgressIndicator owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;
        protected override IReadOnlyList<AutomationPeer> GetChildrenCore() => [CreatePeerForElement(owner.announcement)];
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
