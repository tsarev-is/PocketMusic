namespace PocketMusic.Core.Playback;

/// <summary>
/// Maps platform audio device types to the routes shown in the app.
/// </summary>
public static class AudioOutputPolicy
{
    // Android AudioDeviceInfo.TYPE_* values (7 = TYPE_BLUETOOTH_SCO, 8 = TYPE_BLUETOOTH_A2DP, 23 = TYPE_HEARING_AID, 26/27/30 = BLE).
    /// <summary>
    /// Classifies an Android <c>AudioDeviceInfo</c> device type constant into an app output route kind.
    /// </summary>
    /// <param name="type">
    /// Platform <c>AudioDeviceInfo.TYPE_*</c> integer value.
    /// </param>
    /// <returns>
    /// Classified output kind.
    /// </returns>
    public static OutputKind Classify(int type) => type switch
    {
        2 => OutputKind.Speaker,
        3 or 4 or 22 => OutputKind.Wired,
        7 or 8 or 23 or 26 or 27 or 30 => OutputKind.Bluetooth,
        _ => OutputKind.Other
    };
}
