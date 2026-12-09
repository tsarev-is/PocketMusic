namespace PocketMusic.Core.Playback;

/// <summary>
/// The active timer selection and its time remaining when applicable.
/// </summary>
public sealed record SleepState(SleepChoice Choice, TimeSpan? Remaining)
{
    public static SleepState Off { get; } = new(SleepChoice.Off, null);
}
