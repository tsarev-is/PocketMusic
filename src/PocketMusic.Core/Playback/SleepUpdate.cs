namespace PocketMusic.Core.Playback;

/// <summary>
/// The timer result for an observed player position and clock time.
/// </summary>
public readonly record struct SleepUpdate(SleepState State, float Volume, bool Expired);
