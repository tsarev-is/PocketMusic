using PocketMusic.Core.Platform;

namespace PocketMusic.Onboarding;

/// <summary>
/// The steps of the first run, in their order.
/// </summary>
public enum OnboardingStep
{
    /// <summary>
    /// «Ваша музыка»: access to files.
    /// </summary>
    Access,

    /// <summary>
    /// «Восстановить?»: only when a backup was found.
    /// </summary>
    Restore,

    /// <summary>
    /// «Где музыка»: only when folders with music were found.
    /// </summary>
    Folders,

    /// <summary>
    /// The first run is over: the library.
    /// </summary>
    Done,
}

/// <summary>
/// What a step of the first run waits for.
/// </summary>
public interface IOnboardingConditions
{
    /// <summary>
    /// Gets whether every step already knows if it has a question (the backup and folder searches have answered); until then the
    /// first run does not end by itself.
    /// </summary>
    bool IsSettled { get; }

    /// <summary>
    /// Gets whether a step has something to ask now: access is missing, a backup is offered, folders were found.
    /// </summary>
    /// <param name="step">
    /// The step.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the step must be shown.
    /// </returns>
    bool IsPending(OnboardingStep step);

    /// <summary>
    /// Gets whether a step that was already shown can be shown again by «назад» (an answered backup offer cannot).
    /// </summary>
    /// <param name="step">
    /// The step.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the step can be shown again.
    /// </returns>
    bool CanRevisit(OnboardingStep step);
}

/// <summary>
/// What «назад» on a step of the first run did.
/// </summary>
public enum OnboardingBack
{
    /// <summary>
    /// No step is shown: the event goes on along the back route.
    /// </summary>
    NotHandled,

    /// <summary>
    /// The previous step is shown again.
    /// </summary>
    Previous,

    /// <summary>
    /// The first shown step: the app goes to the background, the step stays for the next open.
    /// </summary>
    MoveToBack,
}

/// <summary>
/// The automaton of the first run «Ваша музыка» -> «Восстановить?» -> «Где музыка» -> library. Each step is shown once and in order;
/// the reached step is saved (<c>onboarding.step</c>), so an interrupted first run goes on from the unfinished step.
/// </summary>
public sealed class OnboardingCoordinator
{
    /// <summary>
    /// The setting that keeps the reached step.
    /// </summary>
    public const string StepKey = "onboarding.step";

    /// <summary>
    /// The setting that keeps the steps shown so far, for «назад».
    /// </summary>
    public const string VisitedKey = "onboarding.visited";

    private static readonly OnboardingStep[] Order = [OnboardingStep.Access, OnboardingStep.Restore, OnboardingStep.Folders];

    private readonly IAppSettings _settings;
    private readonly IOnboardingConditions _conditions;
    private readonly List<OnboardingStep> _visited = [];

    /// <summary>
    /// Creates the coordinator at the saved step.
    /// </summary>
    /// <param name="settings">
    /// Keeps the reached step.
    /// </param>
    /// <param name="conditions">
    /// What each step waits for.
    /// </param>
    public OnboardingCoordinator(IAppSettings settings, IOnboardingConditions conditions)
    {
        _settings = settings;
        _conditions = conditions;
        Current = Enum.TryParse<OnboardingStep>(settings.Get(StepKey), out var saved) ? saved : OnboardingStep.Access;
        foreach (var part in (settings.Get(VisitedKey) ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Enum.TryParse<OnboardingStep>(part, out var step))
            {
                _visited.Add(step);
            }
        }

        Refresh();
    }

    /// <summary>
    /// Raised when <see cref="Current"/> changes.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Gets the step shown now.
    /// </summary>
    public OnboardingStep Current { get; private set; }

    /// <summary>
    /// Gets whether a step of the first run covers the app.
    /// </summary>
    public bool IsActive => Current != OnboardingStep.Done;

    /// <summary>
    /// Re-reads the conditions: a step whose question was answered (access granted, backup answered, folders chosen) gives way to
    /// the next pending one; nothing pending ends the first run. A finished first run is never shown again.
    /// </summary>
    public void Refresh()
    {
        if (Current == OnboardingStep.Done)
        {
            return;
        }

        var next = OnboardingStep.Done;
        foreach (var step in Order.Where(s => s >= Current))
        {
            if (_conditions.IsPending(step))
            {
                next = step;
                break;
            }
        }

        if (next == OnboardingStep.Done && !_conditions.IsSettled)
        {
            return;
        }

        // A step the owner went back to stays while it can be shown.
        if (Current < next && _conditions.CanRevisit(Current) && _visited.Contains(Current))
        {
            next = Current;
        }

        Move(next);
    }

    /// <summary>
    /// The owner finished the step shown now (for example «Пропустить» or «Начать»).
    /// </summary>
    public void CompleteCurrent()
    {
        if (Current == OnboardingStep.Done)
        {
            return;
        }

        var next = Order.Where(s => s > Current).FirstOrDefault(_conditions.IsPending, OnboardingStep.Done);
        Move(next);
    }

    /// <summary>
    /// Handles «назад» on a step.
    /// </summary>
    /// <returns>
    /// What happened.
    /// </returns>
    public OnboardingBack Back()
    {
        if (Current == OnboardingStep.Done)
        {
            return OnboardingBack.NotHandled;
        }

        var index = _visited.IndexOf(Current);
        var earlier = index < 0 ? _visited : _visited.Take(index).ToList();
        for (var i = earlier.Count - 1; i >= 0; i--)
        {
            if (earlier[i] < Current && _conditions.CanRevisit(earlier[i]))
            {
                Move(earlier[i]);
                return OnboardingBack.Previous;
            }
        }

        return OnboardingBack.MoveToBack;
    }

    private void Move(OnboardingStep step)
    {
        if (step != OnboardingStep.Done && !_visited.Contains(step))
        {
            _visited.Add(step);
            _settings.Set(VisitedKey, string.Join(',', _visited));
        }

        if (step == Current && _settings.Get(StepKey) is not null)
        {
            return;
        }

        var changed = step != Current;
        Current = step;
        _settings.Set(StepKey, step.ToString());
        if (changed)
        {
            Changed?.Invoke();
        }
    }
}
