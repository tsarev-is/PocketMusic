using PocketMusic.Core.Sharing;
using PocketMusic.Sharing;

namespace PocketMusic.Player;

public sealed partial class NowPlayingViewModel
{
    private readonly TrackShareActions? _share;
    private int _shareRequest;

    /// <summary>
    /// Gets whether «Поделиться» is there: a station, an episode and a preview are no tracks to send.
    /// </summary>
    public bool CanShare => _share is not null && !IsRadio && !Session.IsPreview && Session.State.Episode is null && Session.Queue.Current is not null;

    /// <summary>
    /// Gets what keeps the current track from being shared; the button is pale then and a press tells the reason.
    /// </summary>
    public TrackShareBlock ShareBlock { get; private set; }

    /// <summary>
    /// «Поделиться» of the current track.
    /// </summary>
    public void Share()
    {
        if (CanShare && Session.Queue.Current is { } current)
        {
            _share!.Share(current.TrackId);
        }
    }

    internal DesignSystem.Controls.MenuAction? ShareItem() =>
        CanShare && Session.Queue.Current is { } current ? _share!.Item(current.TrackId, ShareBlock) : null;

    private void BindShare() => _ = BindShareAsync();

    private async Task BindShareAsync()
    {
        var request = ++_shareRequest;
        if (_share is null || Session.Queue.Current is not { } current)
        {
            return;
        }

        var block = await _share.BlockAsync(current.TrackId);
        if (request == _shareRequest && block != ShareBlock)
        {
            ShareBlock = block;
            OnPropertyChanged(nameof(ShareBlock));
        }
    }
}
