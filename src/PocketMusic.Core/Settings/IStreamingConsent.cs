namespace PocketMusic.Core.Settings;

/// <summary>
/// The owner's consent to streams from the network, as the player sees it: a switch and its changes, without the network types behind it.
/// </summary>
public interface IStreamingConsent
{
    /// <summary>
    /// Raised after a change of the consent is committed.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Whether the owner allows the streams now; off until the consent is read.
    /// </summary>
    bool Enabled { get; }

    /// <summary>
    /// Completes when the stored consent is read.
    /// </summary>
    Task Ready { get; }
}
