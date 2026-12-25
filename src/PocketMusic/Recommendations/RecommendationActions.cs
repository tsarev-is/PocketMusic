using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Recommendations;

/// <summary>
/// What the screens do with recommendations: the reactions with their «Отменить», the reason of a track, and the session that is not
/// counted. Every menu and sheet goes through here, so a reaction behaves the same wherever it is given.
/// </summary>
/// <param name="reactions">
/// Writes the reactions.
/// </param>
/// <param name="exposures">
/// The shown recommendations and their reasons.
/// </param>
/// <param name="session">
/// The session that is not counted.
/// </param>
/// <param name="settings">
/// The settings with the slider.
/// </param>
/// <param name="playback">
/// The playback.
/// </param>
/// <param name="messages">
/// The snackbar.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
/// <param name="graph">
/// The graph of artists, for the page of an artist.
/// </param>
public sealed class RecommendationActions(TasteReactions reactions, ExposureLog exposures, ExcludedSession session, ISettingsStore settings,
    IPlaybackService playback, SnackbarQueue messages, ILogger<RecommendationActions> logger, ArtistGraphStore? graph = null)
{
    internal TasteReactions Reactions => reactions;

    internal ExposureLog Exposures => exposures;

    internal ExcludedSession Session => session;

    internal ISettingsStore Settings => settings;

    internal ArtistGraphStore? Graph => graph;

    internal SnackbarQueue Messages => messages;

    /// <summary>
    /// Runs the work of a tap; a failure is logged and said in the snackbar.
    /// </summary>
    internal void Run(Func<Task> work) => _ = RunAsync(work);

    internal async Task RunAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "A recommendation action failed.");
            messages.Show(new(RecommendationTexts.Failed));
        }
    }

    /// <summary>
    /// The reason a track of the queue was chosen by the app.
    /// </summary>
    /// <returns>
    /// The reason, or <see langword="null"/> when the owner chose the track.
    /// </returns>
    internal Task<(Explanation Reason, string Surface)?> WhyAsync(QueueEntry entry)
    {
        var origin = entry.EffectiveOrigin;
        var fromList = origin.SurfaceType is PlaybackSurfaces.Playlist or PlaybackSurfaces.Continue;
        var issue = fromList ? EditionCatalog.ParseIssueId(origin.SurfaceId) : null;
        long? playlist = fromList && long.TryParse(origin.SurfaceId, out var id) ? id : null;
        return origin.ExposureId is null && playlist is null && issue is null ? Task.FromResult<(Explanation, string)?>(null)
            : exposures.WhyAsync(origin.ExposureId, playlist, entry.TrackId, issue);
    }

    internal async Task ReactAsync(long trackId, TasteReaction reaction, string surface)
    {
        // The track stops only when the app had put it on: what the owner chose plays to its end.
        var current = playback.State.Queue.Current;
        var skip = reaction == TasteReaction.NotNow && current?.TrackId == trackId && playback.State.Preview is null &&
            (RecommendationSurfaces.IsAutomatic(current.EffectiveOrigin.SurfaceType) || await WhyAsync(current) is not null);
        // A track has one thumb, in the menus as on «Сейчас играет»: the same answer again takes it back.
        if (await (reaction == TasteReaction.NotNow ? reactions.ReactAsync(trackId, reaction, surface) : reactions.ToggleAsync(trackId, reaction, surface)) is not { } receipt)
        {
            if (reaction != TasteReaction.NotNow)
                messages.Show(new(RecommendationTexts.Returned));
            return;
        }

        if (skip)
        {
            await playback.SkipForReaction(current!.EntryId);
        }

        Say(reaction == TasteReaction.NotNow ? RecommendationTexts.NotNow : RecommendationTexts.Noted, receipt);
    }

    /// <summary>
    /// A thumb on «Сейчас играет». The same thumb again takes the answer back; the other one replaces it. Thumb down also starts the
    /// next track: the app put this one on, and it does not fit. Beside «Отменить» it offers to exclude the artist, by name: the player
    /// already shows another one.
    /// </summary>
    internal async Task ToggleAsync(QueueEntry entry, TasteReaction reaction, string surface, SheetHost? host = null)
    {
        if (await reactions.ToggleAsync(entry.TrackId, reaction, surface) is not { } receipt)
        {
            return;
        }

        if (reaction == TasteReaction.LessLike && playback.State.Queue.Current?.EntryId == entry.EntryId && playback.State.Preview is null)
        {
            await playback.SkipForReaction(entry.EntryId);
        }

        var offer = reaction == TasteReaction.LessLike && host is not null && await reactions.TargetsAsync(entry.TrackId) is { Allowed.Count: > 0 } targets
            ? ExcludeItem(host, entry.TrackId, targets, surface, null) with { Label = RecommendationTexts.ExcludeNamed(targets.Allowed) } : null;
        Say(RecommendationTexts.Noted, receipt, offer);
    }

    internal async Task NeverAsync(NeverTarget target, string surface, long? trackId = null) =>
        Say(RecommendationTexts.Excluded(target.Type), await reactions.NeverAsync(target, surface, trackId));

    /// <summary>
    /// «Не играть никогда» of the artist of a page of the network, with «Отменить».
    /// </summary>
    internal async Task NeverArtistAsync(string name, string? mbid, long? libraryId, string surface) =>
        Say(RecommendationTexts.ArtistExcluded, await reactions.NeverArtistAsync(name, mbid, libraryId, surface));

    /// <summary>
    /// «Вернуть исполнителя».
    /// </summary>
    internal async Task AllowArtistAsync(NeverTarget artist)
    {
        await reactions.AllowAsync(artist);
        messages.Show(new(RecommendationTexts.Returned));
    }

    /// <summary>
    /// «Исключить исполнителя» and «Вернуть исполнителя» for the menu of a track.
    /// </summary>
    /// <param name="host">
    /// Where the choice between several artists opens.
    /// </param>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="surface">
    /// The list it stands in.
    /// </param>
    /// <param name="returnTo">
    /// Takes the focus when the choice closes.
    /// </param>
    /// <returns>
    /// The items; none for a track without a known artist.
    /// </returns>
    internal async Task<IReadOnlyList<MenuAction>> ArtistItemsAsync(SheetHost host, long trackId, string surface, Avalonia.Controls.Control? returnTo = null) =>
        await reactions.TargetsAsync(trackId) is { } targets ? ArtistItems(host, trackId, targets, surface, returnTo) : [];

    internal MenuAction[] ArtistItems(SheetHost host, long trackId, ReactionTargets targets, string surface, Avalonia.Controls.Control? returnTo) =>
    [
        .. targets.Allowed.Count > 0 ? [ExcludeItem(host, trackId, targets, surface, returnTo)] : Array.Empty<MenuAction>(),
        .. targets.Excluded.Count > 0 ? [ArtistItem(RecommendationTexts.ReturnArtist, Icons.Undo, targets.Excluded, AllowArtistAsync, host, trackId, targets, returnTo)] : Array.Empty<MenuAction>(),
    ];

    private MenuAction ExcludeItem(SheetHost host, long trackId, ReactionTargets targets, string surface, Avalonia.Controls.Control? returnTo) =>
        ArtistItem(RecommendationTexts.ExcludeArtist, Icons.Block, targets.Allowed, artist => NeverAsync(artist, surface, trackId), host, trackId, targets, returnTo);

    // One artist takes one press; a track with several asks which one.
    private MenuAction ArtistItem(string label, string glyph, IReadOnlyList<NeverTarget> artists, Func<NeverTarget, Task> act, SheetHost host, long trackId, ReactionTargets targets,
        Avalonia.Controls.Control? returnTo) => artists.Count == 1
        ? Item(label, glyph, () => act(artists[0])) with { State = artists[0].Name }
        : Item(label, glyph, () =>
        {
            host.Show(ActionMenu.Create(label, targets.Track.Name, null, [artists.Select(artist => Item(artist.Name, Icons.Person, () => act(artist)))], host, messages,
                PlaceholderOf(trackId, targets), tellsMore: true), returnTo);
            return Task.CompletedTask;
        });

    /// <summary>
    /// Opens «Меньше такого» of a track: the reaction itself and what can be excluded for good.
    /// </summary>
    internal async Task ShowLessLikeAsync(SheetHost host, long trackId, string surface)
    {
        if (await reactions.TargetsAsync(trackId) is not { } targets)
        {
            return;
        }

        host.Show(ActionMenu.Create(RecommendationTexts.LessLike, targets.Track.Name, null,
            [[Thumb(TasteReaction.LessLike, trackId, surface, (await reactions.GivenAsync(trackId))?.Reaction)], Excludable(targets, trackId, surface)],
            host, messages, PlaceholderOf(trackId, targets), tellsMore: true));
    }

    /// <summary>
    /// Opens «Почему этот трек» with the saved reason and the reactions.
    /// </summary>
    internal async Task ShowWhyAsync(SheetHost host, long trackId, Explanation reason, string surface, Avalonia.Controls.Control? returnTo = null,
        Action<NavRef>? open = null)
    {
        if (await reactions.TargetsAsync(trackId) is not { } targets)
        {
            return;
        }

        // The track the reason names may be gone or hidden since: then there is nothing to open.
        MenuAction? like = null;
        if (open is not null && reason.TrackId is { } named && named != trackId && await reactions.PlaceAsync(named) is { } found)
        {
            like = new(RecommendationTexts.OpenTrack, Icons.MusicNote, () =>
            {
                open(found.ReleaseId is { } album ? new AlbumRef(album, found.TrackId) : new FolderRef(found.Folder!, found.TrackId));
                return null;
            }, State: found.Title);
        }

        host.Show(WhySheet.Create(targets.Track, reason, like, await ReactionMenuAsync(host, trackId, targets, surface, returnTo), host, messages), returnTo);
    }

    /// <summary>
    /// «Больше такого», «Меньше такого», «Не сейчас», the exclusion of the artist and «Никогда» for a menu.
    /// </summary>
    /// <param name="host">
    /// Where the choice of «Никогда» opens.
    /// </param>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="surface">
    /// The list it stands in.
    /// </param>
    /// <param name="returnTo">
    /// Takes the focus when the choice closes.
    /// </param>
    /// <returns>
    /// The items; none for a track that is gone.
    /// </returns>
    internal async Task<IReadOnlyList<MenuAction>> ReactionItemsAsync(SheetHost host, long trackId, string surface, Avalonia.Controls.Control? returnTo = null) =>
        await reactions.TargetsAsync(trackId) is { } targets ? await ReactionMenuAsync(host, trackId, targets, surface, returnTo) : [];

    private async Task<MenuAction[]> ReactionMenuAsync(SheetHost host, long trackId, ReactionTargets targets, string surface, Avalonia.Controls.Control? returnTo) =>
        ReactionMenu(host, trackId, targets, surface, returnTo, (await reactions.GivenAsync(trackId))?.Reaction);

    private MenuAction Thumb(TasteReaction reaction, long trackId, string surface, TasteReaction? given)
    {
        var (label, glyph) = reaction == TasteReaction.MoreLike ? (RecommendationTexts.MoreLike, Icons.Add) : (RecommendationTexts.LessLike, Icons.Remove);
        var item = Item(label, glyph, () => ReactAsync(trackId, reaction, surface));
        return given == reaction ? item with { Glyph = Icons.Check, State = RecommendationTexts.On } : item;
    }

    private MenuAction[] ReactionMenu(SheetHost host, long trackId, ReactionTargets targets, string surface, Avalonia.Controls.Control? returnTo, TasteReaction? given) =>
    [
        Thumb(TasteReaction.MoreLike, trackId, surface, given),
        Thumb(TasteReaction.LessLike, trackId, surface, given),
        Item(RecommendationTexts.NotNow, Icons.Timer, () => ReactAsync(trackId, TasteReaction.NotNow, surface)),
        .. ArtistItems(host, trackId, targets, surface, returnTo),
        Item(RecommendationTexts.Never, Icons.Block, () =>
        {
            host.Show(ActionMenu.Create(RecommendationTexts.NeverPlay, targets.Track.Name, null, [Excludable(targets, trackId, surface)], host, messages,
                PlaceholderOf(trackId, targets), tellsMore: true), returnTo);
            return Task.CompletedTask;
        }),
    ];

    /// <summary>
    /// The menu item «Не учитывать эту сессию», marked while the mode is on.
    /// </summary>
    internal MenuAction SessionItem() => new(RecommendationTexts.ExcludeSession, session.IsActive ? Icons.CheckCircle : Icons.Block, () =>
    {
        session.Set(!session.IsActive);
        if (session.IsActive) return new(RecommendationTexts.SessionExcluded, new Undoable(() => session.Set(false)));
        return null;
    }, State: session.IsActive ? RecommendationTexts.On : null);

    private static Core.Presentation.PlaceholderArt? PlaceholderOf(long trackId, ReactionTargets targets) =>
        Core.Presentation.ArtworkPlaceholders.ForTrack(trackId, targets.ReleaseId);

    private IEnumerable<MenuAction> Excludable(ReactionTargets targets, long trackId, string surface) =>
        new[] { targets.Track }.Concat(targets.Allowed).Concat(targets.Styles)
            .Select(target => Item(RecommendationTexts.NeverLabel(target), Icons.Block, () => NeverAsync(target, surface, trackId)));

    private MenuAction Item(string label, string glyph, Func<Task> act) => new(label, glyph, () =>
    {
        Run(act);
        return null;
    });

    private void Say(string text, ReactionReceipt receipt, MenuAction? offer = null) =>
        messages.Show(new(text, new Undoable(() => Run(() => reactions.UndoAsync(receipt))), offer?.Label, offer is null ? null : () => offer.Execute()));

    private sealed class Undoable(Action undo) : IUndoableOperation
    {
        public void Undo() => undo();
    }
}
