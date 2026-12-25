using Microsoft.Extensions.Logging;
using PocketMusic.Core.Sharing;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Sharing;

/// <summary>
/// «Поделиться» of a track wherever it stands: the share sheet, or on a computer the clipboard, with a link to the same copy, or the reason why
/// there is nothing to send yet.
/// </summary>
public sealed class TrackShareActions : IDisposable
{
    private readonly TrackSharing _tracks;
    private readonly IShareText _share;
    private readonly SnackbarQueue _messages;
    private readonly INavigator _navigator;
    private readonly ILogger<TrackShareActions> _logger;
    private readonly SoulseekSession? _soulseek;
    private (bool CanUse, bool Share)? _conditions;

    /// <summary>
    /// Begins to follow the Soulseek settings.
    /// </summary>
    /// <param name="tracks">
    /// Finds what to send.
    /// </param>
    /// <param name="share">
    /// The share sheet of the system.
    /// </param>
    /// <param name="messages">
    /// The snackbars.
    /// </param>
    /// <param name="navigator">
    /// Opens the Soulseek settings.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="soulseek">
    /// The Soulseek client.
    /// </param>
    public TrackShareActions(TrackSharing tracks, IShareText share, SnackbarQueue messages, INavigator navigator, ILogger<TrackShareActions> logger,
        SoulseekSession? soulseek = null)
    {
        (_tracks, _share, _messages, _navigator, _logger, _soulseek) = (tracks, share, messages, navigator, logger, soulseek);
        if (soulseek is not null)
        {
            soulseek.Changed += OnSoulseek;
        }
    }

    /// <summary>
    /// Raised on the UI thread when the answer of <see cref="BlockAsync"/> may differ from the last one.
    /// </summary>
    internal event Action? Changed;

    /// <summary>
    /// The last press, for the tests.
    /// </summary>
    internal Task Pending { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// What keeps a track from being shared now. A track that could not be read counts as one that can: the press tells the failure.
    /// </summary>
    internal Task Offered { get; private set; } = Task.CompletedTask;

    internal async Task<TrackShareBlock> BlockAsync(long trackId)
    {
        try
        {
            return (await _tracks.ReadAsync(trackId))?.Block ?? TrackShareBlock.None;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning("What a track can be shared by could not be read ({ErrorType}).", exception.GetType().Name);
            return TrackShareBlock.None;
        }
    }

    /// <summary>
    /// The reason in the words of the snackbar, or <see langword="null"/> when there is none.
    /// </summary>
    internal static string? Reason(TrackShareBlock block) => block switch
    {
        TrackShareBlock.SoulseekOff => Strings.Share_SoulseekOff,
        TrackShareBlock.SharingOff => Strings.Share_SharingOff,
        TrackShareBlock.NotInCollection => Strings.Share_NotInCollection,
        _ => null,
    };

    /// <summary>
    /// The item of a track menu: pale with its reason when the track cannot be shared now.
    /// </summary>
    internal async Task<MenuAction> ItemAsync(long trackId) => Item(trackId, await BlockAsync(trackId));

    internal MenuAction Item(long trackId, TrackShareBlock block) => new(ShellTexts.Share, Icons.Share, () =>
    {
        Share(trackId);
        return null;
    }, State: Reason(block), IsMuted: block != TrackShareBlock.None);

    /// <summary>
    /// Opens the share sheet, or tells why the track cannot be shared. The conditions are read anew: they may have changed since the button was drawn.
    /// </summary>
    internal void Share(long trackId) => Pending = ShareAsync(trackId);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_soulseek is not null)
        {
            _soulseek.Changed -= OnSoulseek;
        }
    }

    private async Task ShareAsync(long trackId)
    {
        try
        {
            var track = await _tracks.ReadAsync(trackId);
            if (track is not null && Reason(track.Block) is { } reason)
            {
                if (_messages.Current?.Text != reason)
                {
                    _messages.Show(track.Block == TrackShareBlock.NotInCollection ? new(reason)
                        : new(reason, ActionLabel: ShellTexts.Settings, Action: () => _navigator.Open(new SettingsSoulseekRef())));
                }

                return;
            }

            if (_share is ICopyText clipboard)
            {
                var copied = track is not null && SharedTrackText.Link(track) is { } link && await clipboard.CopyAsync(link);
                _messages.Show(new(!copied ? Strings.Share_Failed : track!.File is null ? Strings.Share_LinkCopied : Strings.Share_FileLinkCopied));
                if (copied && track!.File is not null) Offered = _soulseek is null ? Task.CompletedTask : OfferAsync(_soulseek);
                return;
            }

            var text = track is null ? null : SharedTrackText.Build(track, Strings.Share_FileHint);
            var opened = text is not null && (track!.File is null ? _share.Share(text) : _share.Share(text,
                () => Offered = _soulseek is null ? Task.CompletedTask : OfferAsync(_soulseek),
                () => _messages.Show(new(Strings.Share_FileSent))));
            if (!opened)
            {
                _messages.Show(new(Strings.Share_Failed));
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning("A track could not be shared ({ErrorType}).", exception.GetType().Name);
            _messages.Show(new(Strings.Share_Failed));
        }
    }

    // The link is already in the share sheet: a server that does not answer now is asked again when the app is opened next.
    private async Task OfferAsync(SoulseekSession soulseek)
    {
        try
        {
            await soulseek.OfferAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogInformation("Soulseek did not come online for a shared track ({ErrorType}).", exception.GetType().Name);
        }
    }

    // The client reports every step of a connection; only its switches change what a track can be shared by.
    private void OnSoulseek(object? sender, EventArgs e)
    {
        var conditions = (_soulseek!.CanUse, _soulseek.Preferences.Share);
        if (_conditions == conditions)
        {
            return;
        }

        _conditions = conditions;
        UiThread.Run(() => Changed?.Invoke());
    }
}
