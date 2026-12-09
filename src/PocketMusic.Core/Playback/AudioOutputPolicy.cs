namespace PocketMusic.Core.Playback;

/// <summary>
/// Maps platform audio device types to the routes shown in the app.
/// </summary>
public static class AudioOutputPolicy
{
    // Android AudioDeviceInfo.TYPE_* values.
    public static OutputKind Classify(int type) => type switch
    {
        2 => OutputKind.Speaker,
        3 or 4 or 22 => OutputKind.Wired,
        8 or 23 or 26 or 27 or 30 => OutputKind.Bluetooth,
        _ => OutputKind.Other
    };
}
