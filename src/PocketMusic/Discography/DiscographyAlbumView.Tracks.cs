using Avalonia.Automation;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Discography;

internal sealed partial class DiscographyAlbumView
{
    private sealed record RowState(bool Owned, bool Hidden, bool Closed, long? JobId, DownloadState? State, DownloadReason? Reason,
        StopKind? Stop, string? Error, string? Source, int? Percent, bool CanDownload);

    // The track of the library at this position, also a hidden one whose file is gone.
    private OwnedTrack? Owned(DiscographyTrack track) =>
        _model.Presence?.Tracks.GetValueOrDefault(track.Position) ?? _model.Presence?.HiddenMissing.GetValueOrDefault(track.Position);

    private static string Restriction(DiscographyEdition edition, DiscographyTrack track) =>
        edition.Source == SourceIds.Bandcamp ? OnlineSearchTexts.BandcampPurchase :
        OnlineSearchTexts.RestrictionText(track.SoundCloudCopy?.Restriction ?? SourceRestriction.None) ?? DiscographyText.StreamUnavailable;

    private void UpdateTrack(TrackRow row, DiscographyEdition edition, DiscographyTrack track)
    {
        var job = _model.TrackJobs.GetValueOrDefault(track.Position);
        var local = Owned(track);
        var hidden = local is { Hidden: true };
        var owned = local is not null;
        var closed = !owned && track.StreamAvailable == false;
        int? percent = job is { State: DownloadState.Downloading, BytesTotal: > 0 }
            ? (int)Math.Round(Math.Clamp(100d * job.BytesDone / job.BytesTotal.Value, 0, 100)) : null;
        var state = new RowState(owned, hidden, closed, job?.Id, job?.State, job?.Reason, job?.StopKind, job?.ErrorDetail, job?.Source, percent,
            CanDownload(edition, track, job));
        if (row.Tag is RowState previous && previous == state)
            return;
        row.Tag = state;
        var status = owned ? null : closed ? Restriction(edition, track) : job switch
        {
            _ when percent is { } done => Loc.Format(Strings.Discography_DownloadingPercent, TextFormat.Percent(done)),
            { Reason: DownloadReason.NoMatchingCopy } => DiscographyText.NoSource,
            null or { State: DownloadState.Cancelled or DownloadState.Imported } => null,
            _ => DownloadTexts.Status(job),
        };
        var mark = hidden ? Strings.LibHiddenTrack : status ?? (owned ? CollectionMark.AccessibleName : DiscographyText.Missing);
        row.Model = new(track.Title, track.Artist ?? edition.Artist, edition.Title, TimeSpan.FromMilliseconds(track.DurationMs ?? 0),
            RowVariant.Album, UnavailableReason: hidden ? Strings.LibHiddenTrack : null, AlbumArtist: edition.Artist, Number: track.Number, Badges: !owned && status is null ? [DiscographyText.Missing] : [])
            { Status = status, CanQueue = owned };
        row.SetOwned(owned && !hidden);
        row.TrackId = Owned(track)?.Id;
        row.SetFullAlbumTrackTitle(closed);
        AutomationProperties.SetName(row, $"{track.Title} · {mark}");
        // «Дополнить альбом»: a missing track that can be downloaded has «Скачать» on its row, not only in its menu.
        row.SetInlineAction(state.CanDownload ? DiscographyText.Download : null, () => Run(() => DownloadTrackAsync(edition, track)), Icons.Download);
    }

    private bool CanDownload(DiscographyEdition edition, DiscographyTrack track, DownloadJob? job) =>
        _model.Target.Completion is not null && Owned(track) is null && _pages.Downloads.SourceEnabled(edition.Source)
        && track.StreamAvailable != false && track.SoundCloudCopy is not { Restriction: not SourceRestriction.None }
        && (job is null || job.IsFinished) && (KnownCopy(edition, track) is not null || EditionTrackCopies.CanFind(edition));

    // «Скачать трек»: «Дополнить альбом» takes it from the copy the album came from (its Soulseek folder, its MP3 320) when that copy has it.
    private async Task DownloadTrackAsync(DiscographyEdition edition, DiscographyTrack track)
    {
        if (_model.Edition != edition)
            return;
        var found = _model.Found.GetValueOrDefault((edition.Id, track.Position));
        AlbumCandidate? from = null;
        if (_model.Target.Completion is { } completion)
        {
            from = PocketMusic.Core.Library.Health.AlbumCompletion.TrackCopy(await _model.CompletionCopiesAsync(edition), completion, track.Position);
        }

        if (_model.Edition != edition || !this.IsAttachedToVisualTree())
            return;
        if (await _pages.Downloads.StartTrackAsync(edition, track.Position, found, _model.Cover, from) is { } id && _model.Edition == edition)
        {
            _pages.Message(Strings.Discography_TrackAdded, OnlineSearchTexts.Open, () => _pages.Navigator?.Open(new DownloadsRef(DownloadSegment.Downloads, id)));
            _awaitingChoice = id;
            await _model.RefreshJobAsync();
        }
    }

    private void Activate(DiscographyEdition edition, DiscographyTrack track)
    {
        _preview?.Cancel();
        if (Owned(track) is { } local)
        {
            Run(() => _pages.Playback.PlayContext(new(new(PlaybackSurfaces.Album, Title: edition.Title), [local.Id])));
            return;
        }

        var known = KnownCopy(edition, track);
        var playable = _pages.Downloads.SourceEnabled(edition.Source) && track.StreamAvailable != false &&
            track.SoundCloudCopy is not { Restriction: not SourceRestriction.None } && _pages.Network is not null;
        // A position the edition does not list is looked up the way a download looks it up.
        if (!playable || _pages.Network is not { } network || (known is null ? !EditionTrackCopies.CanFind(edition) : !network.CanPreview(known)))
        {
            ShowMenu(edition, track);
            return;
        }

        if (_pages.Offline)
        {
            _pages.Message(Strings.Discography_NoNetwork);
            return;
        }

        // The copy may have to be found first: what the owner starts meanwhile is newer than this press.
        var choice = network.ChoosePreview();
        Run(async () =>
        {
            using var pending = _preview = new CancellationTokenSource();
            try
            {
                var copy = known ?? await FindAsync(edition, track, pending.Token);
                if (pending.IsCancellationRequested)
                    return;
                if (copy is null || !network.CanPreview(copy))
                {
                    _pages.Message(DiscographyText.NoSource);
                    return;
                }
                _pages.Session?.SetPreviewCover(copy.Ref, _model.Cover);
                await network.PreviewAsync(copy, pending.Token, choice);
            }
            finally { if (_preview == pending) _preview = null; }
        });
    }

    /// <summary>
    /// Finds the copy of a position: listed on the edition, matched by an earlier download, or looked up from this page.
    /// </summary>
    /// <param name="edition">
    /// The shown edition.
    /// </param>
    /// <param name="track">
    /// The position.
    /// </param>
    /// <returns>
    /// The copy, or null when it is still to be looked up.
    /// </returns>
    private NormalizedCopy? KnownCopy(DiscographyEdition edition, DiscographyTrack track) =>
        EditionTrackCopies.Direct(edition, track) ??
        _model.PositionJobs.GetValueOrDefault(track.Position, []).Select(job => EditionTrackCopies.FromPosition(edition, track, job))
            .FirstOrDefault(copy => copy is not null) ??
        _model.Found.GetValueOrDefault((edition.Id, track.Position))?.Options.FirstOrDefault()?.Copy;

    private async Task<NormalizedCopy?> FindAsync(DiscographyEdition edition, DiscographyTrack track, CancellationToken token)
    {
        var key = (edition.Id, track.Position);
        if (!_model.Found.TryGetValue(key, out var found))
        {
            try
            {
                found = await _pages.Downloads.FindTrackCopyAsync(edition, track.Position, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return null;
            }
            // Nothing found, or the source could not be reached: the next tap asks again.
            if (found.Outcome != TargetOutcome.None)
                _model.Found[key] = found;
        }
        // Several close copies: the best one plays; the download still asks which one to take.
        return found.Options.FirstOrDefault()?.Copy;
    }

    private void ShowMenu(DiscographyEdition edition, DiscographyTrack track) => Run(() => ShowMenuAsync(edition, track));

    private async Task ShowMenuAsync(DiscographyEdition edition, DiscographyTrack track)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host) return;
        var job = _model.TrackJobs.GetValueOrDefault(track.Position);
        var known = KnownCopy(edition, track);
        var actions = new List<MenuAction>();
        var label = OnlineSearchTexts.SourceLabel(edition.Source);
        var enabled = _pages.Downloads.SourceEnabled(edition.Source);
        var subtitle = !enabled ? OnlineSearchTexts.SourceOff :
            track.SoundCloudCopy?.OriginalOnSite == true ? OnlineSearchTexts.OriginalOnSite : label;
        void Add(string text, string icon, Func<Task> command) =>
            actions.Add(new(text, icon, () => { Run(command); return null; }));

        var owned = Owned(track);
        var closed = track.StreamAvailable == false || track.SoundCloudCopy is { Restriction: not SourceRestriction.None };
        if (owned is { Hidden: true })
            subtitle = Strings.LibHiddenTrack;
        else if (owned is { } local)
        {
            if (HostFeatures.Current.IsPhone)
                Add(Strings.Discography_PlayNext, Icons.PlayArrow, () => _pages.Playback.PlayNext([local.Id], track.Title));
            if (HostFeatures.Current.IsPhone || !_pages.Playback.State.Queue.Entries.Any(entry => entry.TrackId == local.Id))
                Add(Strings.Discography_AddToEnd, Icons.PlaylistAdd, () => _pages.Playback.AddToEnd([local.Id]));
        }
        else if (enabled && closed)
            subtitle = Restriction(edition, track);
        else if (enabled && job is { State: DownloadState.Failed } && DownloadActions.For(job).Contains(DownloadAction.Retry))
            Add(DiscographyText.Retry, Icons.Download, () => _pages.Queue.RetryAsync(job.Id));
        else if (enabled && (job is null || job.IsFinished) && (known is not null || EditionTrackCopies.CanFind(edition)))
            Add(Strings.Discography_DownloadTrack, Icons.Download, () => DownloadTrackAsync(edition, track));
        if (job is { State: DownloadState.WaitingForUser, Reason: DownloadReason.ChoiceRequired, CandidatesJson: not null } && enabled)
            actions.Add(new(Strings.Discography_ChooseCopy, Icons.LibraryMusic, () => { ShowChoice(host, job); return null; }));
        if (job is not null && DownloadStateMachine.IsUnfinished(job.State) && job.State != DownloadState.Publishing)
            Add(Strings.Discography_Cancel, Icons.Close, () => _pages.Queue.CancelAsync(job.Id));
        var url = known?.Raw.PageUrl ?? known?.Raw.Url ?? track.SourceUrl ??
            (known is { Raw.Source: "YouTube" or "YouTubeMusic" } ? NetworkDownloads.UrlOf(known.Raw) : null);
        var open = edition.Source == SourceIds.Bandcamp ? OnlineSearchTexts.OpenBandcamp :
            OnlineSearchTexts.OpenIn(OnlineSearchTexts.SourceLabel(known?.Raw.Source ?? (EditionTrackCopies.CanFind(edition) ? "YouTubeMusic" : edition.Source)));
        if (enabled && url is not null)
            actions.Add(new(open, Icons.ChevronRight, () => { _pages.OpenSource(url); return null; }));
        else if (enabled && owned is null && !closed && EditionTrackCopies.CanFind(edition))
            // The page of a copy not looked up yet: the lookup runs on the tap, as for a preview.
            Add(open, Icons.ChevronRight, async () =>
            {
                if (_pages.Offline)
                {
                    _pages.Message(Strings.Discography_NoNetwork);
                    return;
                }
                if (await FindAsync(edition, track, CancellationToken.None) is { } found)
                    _pages.OpenSource(found.Raw.PageUrl ?? NetworkDownloads.UrlOf(found.Raw));
                else
                    _pages.Message(DiscographyText.NoSource);
            });

        var origin = known is not null ? new SearchCopyOrigin(known.Raw.Source, known.Raw.Id)
            : SearchCopyOrigin.Create(edition.Source, track.VideoId);
        actions.Add(FindElsewhere.Action(SearchIntent.Track(track.Artist ?? edition.Artist, track.Title, origin), _pages.Shell));

        var cover = await MenuCoverAsync();
        if (!this.IsAttachedToVisualTree() || _model.Edition != edition)
        {
            cover?.Dispose();
            return;
        }
        var sheet = ActionMenu.Create(track.Title, subtitle, cover, [actions], host, _pages.Messages, Placeholder(edition),
            tellsMore: subtitle != label);
        sheet.DetachedFromVisualTree += (_, _) => cover?.Dispose();
        host.Show(sheet);
    }

    private async Task<CoverImage?> MenuCoverAsync()
    {
        if (_model.Cover is not { } path)
            return null;
        var bitmap = await Task.Run(() =>
        {
            try
            {
                using var stream = File.OpenRead(path);
                return Bitmap.DecodeToWidth(stream, 160);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                return null;
            }
        });
        return bitmap is null ? null : new CoverImage(bitmap);
    }

    private void ShowChoice(SheetHost host, DownloadJob job) =>
        host.Show(CandidateSheet.Create(host, job.Title, DownloadCandidates.Read(job.CandidatesJson), _pages.CandidatePreview,
            candidate => _pages.Queue.ChooseAsync(job.Id, candidate), () => _pages.Queue.RejectCandidatesAsync(job.Id)));

    private async void Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _pages.Logger<DiscographyAlbumView>().LogWarning(ex, "The album track action failed.");
            _pages.Message(Strings.Discography_ActionFailed);
        }
    }
}
