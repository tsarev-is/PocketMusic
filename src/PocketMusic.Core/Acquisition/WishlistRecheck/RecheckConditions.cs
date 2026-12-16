using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Upgrades;

namespace PocketMusic.Core.Acquisition.WishlistRecheck;

/// <summary>
/// The conditions of a pass: those of the upgrades (the power, a network without a tariff, the folder, the heat), the night, and the silence
/// of the player for 15 minutes.
/// </summary>
/// <param name="phone">
/// The conditions the phone tells.
/// </param>
/// <param name="night">
/// The night.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
/// <param name="playing">
/// The player.
/// </param>
public sealed class RecheckConditions(IUpgradeConditions phone, RecheckNight night, TimeProvider time, IPlayingTracks? playing = null) : IUpgradeConditions
{
    private readonly Lock _gate = new();
    private bool _followed;
    private bool _sounded;
    private DateTimeOffset? _silentSince;

    /// <inheritdoc />
    public bool Metered => phone.Metered;

    /// <summary>
    /// Whether music plays this moment: no request leaves meanwhile.
    /// </summary>
    internal bool IsPlaying => playing is { IsPlaying: true };

    /// <inheritdoc />
    public UpgradeBlocker Blocker => !night.IsOpen ? UpgradeBlocker.Window : IsMusicRecent ? UpgradeBlocker.Music : phone.Blocker;

    private bool IsMusicRecent
    {
        get
        {
            Look();
            lock (_gate)
                return _sounded || !OwnerRun.IsAsked && _silentSince is { } since && time.GetUtcNow() - since < RecheckNight.Retry;
        }
    }

    private void Look()
    {
        if (playing is null)
            return;
        lock (_gate)
        {
            if (!_followed)
            {
                _followed = true;
                playing.Changed += (_, _) => Look();
            }

            var sounds = playing.IsPlaying;
            if (_sounded && !sounds)
                _silentSince = time.GetUtcNow();
            _sounded = sounds;
        }
    }
}
