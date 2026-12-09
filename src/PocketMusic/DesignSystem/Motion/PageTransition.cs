using Avalonia;
using Avalonia.Animation;
using Avalonia.Input;
using Avalonia.Rendering.Composition;
using Avalonia.Animation.Easings;

namespace PocketMusic.DesignSystem.Motion;

/// <summary>
/// Animates navigation and settles the active transition when the incoming page receives input.
/// </summary>
public sealed class PageTransition(TransitionKind kind) : IPageTransition
{
    private Action? finishActive;

    /// <summary>
    /// Gets the navigation motion selected for this transition.
    /// </summary>
    public TransitionKind Kind => kind;

    /// <summary>
    /// Gets the design-system duration of the selected transition.
    /// </summary>
    public TimeSpan Duration => kind switch
    {
        TransitionKind.ForwardSlide => Motion.Medium,
        TransitionKind.BackSlide => Motion.Exit,
        TransitionKind.CrossFade => Motion.Short,
        _ => Motion.Reduced
    };

    /// <summary>
    /// Settles the running transition at once, before a following one starts on the same pages.
    /// </summary>
    public void Finish() => finishActive?.Invoke();

    /// <summary>
    /// Runs the transition and settles both pages when interrupted.
    /// </summary>
    public async Task Start(Visual? from, Visual? to, bool forward, CancellationToken cancellationToken)
    {
        finishActive?.Invoke();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bool finished = false;
        bool slide = kind is TransitionKind.ForwardSlide or TransitionKind.BackSlide;
        bool reverse = kind == TransitionKind.BackSlide;
        var ease = reverse ? new SplineEasing(.3, 0, 1, 1) : new SplineEasing(0, 0, 0, 1);
        void Draw(Visual? target, bool entering)
        {
            if (target is null) return;
            target.IsVisible = true;
            Motion.Animate(target, "Opacity", Duration, entering ? 0 : 1, entering ? 1 : 0, ease);
            if (slide && ElementComposition.GetElementVisual(target) is { } visual)
            {
                var offset = visual.Offset;
                float shift = (float)target.Bounds.Width * (reverse ? (entering ? -.1f : .3f) : (entering ? .3f : -.1f));
                var delta = new Vector3D(shift, 0, 0);
                Motion.AnimateVector(target, "Offset", Duration, entering ? offset + delta : offset, entering ? offset : offset + delta, ease);
            }
        }
        Draw(from, false);
        Draw(to, true);
        var input = to as InputElement;
        var outgoing = from as InputElement;
        bool couldHit = outgoing?.IsHitTestVisible ?? false;
        if (outgoing != null) outgoing.IsHitTestVisible = false;

        void End()
        {
            if (finished) return;
            finished = true;
            run.Cancel();
            input?.RemoveHandler(InputElement.PointerPressedEvent, OnPress);
            if (outgoing != null) outgoing.IsHitTestVisible = couldHit;
            if (from != null) from.IsVisible = false;
            foreach (var target in new[] { from, to })
            {
                if (target == null || ElementComposition.GetElementVisual(target) is not { } visual) continue;
                // Replace queued or partially played compositor frames with the current layout values.
                var settle = TimeSpan.FromMilliseconds(1);
                Motion.Animate(target, "Opacity", settle, visual.Opacity, visual.Opacity);
                if (slide) Motion.AnimateVector(target, "Offset", settle, visual.Offset, visual.Offset);
            }
            finishActive = null;
        }
        void OnPress(object? sender, PointerPressedEventArgs args) => End();
        finishActive = End;
        input?.AddHandler(InputElement.PointerPressedEvent, OnPress, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        try { await Task.Delay(Duration, run.Token); }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        finally { End(); }
    }
}
