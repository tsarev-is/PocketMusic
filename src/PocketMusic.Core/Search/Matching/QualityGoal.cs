using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Search.Matching;

/// <summary>
/// «Достаточное качество»: the quality the owner is content with. A file that reaches it is not searched for a better copy, and a copy that
/// reaches it is preferred to a bigger one.
/// </summary>
public enum QualityGoal
{
    /// <summary>
    /// «Обычное»: Opus from 128, MP3 and AAC from 256 kbit/s, MP3 V0, lossless.
    /// </summary>
    Standard = 0,

    /// <summary>
    /// «MP3 320»: MP3 320 or V0, AAC 256, Opus 160, lossless.
    /// </summary>
    High = 1,

    /// <summary>
    /// «Без потерь»: only a lossless file reaches it.
    /// </summary>
    Lossless = 2,
}

/// <summary>
/// «Достаточное качество» as the owner chose it. Every weighing of a copy reads the goal here, so that the check in the background, its offers,
/// «Найти копию лучше» and the report of the library agree.
/// </summary>
/// <param name="settings">
/// The preferences of the app.
/// </param>
public sealed class QualitySettings(IAppSettings settings)
{
    /// <summary>
    /// The key of «Достаточное качество».
    /// </summary>
    internal const string GoalKey = "quality.goal";

    /// <summary>
    /// Raised when the owner changed a choice.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// «Достаточное качество»; «Обычное» until the owner chooses.
    /// </summary>
    public QualityGoal Goal => Parse(settings.Get(GoalKey));

    /// <summary>
    /// Saves «Достаточное качество»; the next checks follow it.
    /// </summary>
    /// <param name="goal">
    /// The goal.
    /// </param>
    public void SetGoal(QualityGoal goal)
    {
        if (goal == Goal)
            return;
        settings.Set(GoalKey, Name(goal));
        Changed?.Invoke();
    }

    /// <summary>
    /// Reads «Достаточное качество» from the preferences.
    /// </summary>
    /// <param name="settings">
    /// The preferences, or <see langword="null"/> where there are none (a test).
    /// </param>
    /// <returns>
    /// The goal.
    /// </returns>
    public static QualityGoal GoalOf(IAppSettings? settings) => Parse(settings?.Get(GoalKey));

    /// <summary>
    /// Reads a saved goal.
    /// </summary>
    /// <param name="value">
    /// The saved name.
    /// </param>
    /// <returns>
    /// The goal; «Обычное» for anything else.
    /// </returns>
    internal static QualityGoal Parse(string? value) => value switch
    {
        "high" => QualityGoal.High,
        "lossless" => QualityGoal.Lossless,
        _ => QualityGoal.Standard,
    };

    private static string Name(QualityGoal goal) => goal switch
    {
        QualityGoal.High => "high",
        QualityGoal.Lossless => "lossless",
        _ => "standard",
    };
}
