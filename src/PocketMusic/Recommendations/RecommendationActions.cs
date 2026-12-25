using Microsoft.Extensions.Logging;
using PocketMusic.Core.NetworkTracks;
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
/// What the screens do with recommendations: the answers to a track with their «Отменить».
/// Every menu and sheet goes through here, so a reaction behaves the same wherever it is given.
/// </summary>
/// <param name="reactions">
/// Writes the reactions.
/// </param>
/// <param name="exposures">
/// The shown recommendations.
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
public sealed class RecommendationActions(TasteReactions reactions, ExposureLog exposures, ISettingsStore settings,
    IPlaybackService playback, SnackbarQueue messages, ILogger<RecommendationActions> logger, ArtistGraphStore? graph = null)
{
    internal TasteReactions Reactions => reactions;

    internal ExposureLog Exposures => exposures;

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
    /// «Не рекомендовать такое»: the track is offered no more, and what is like it less often. The same press again takes the answer back.
    /// A track the app put on gives way to the next one; what the owner chose plays to its end. Beside «Отменить» the message offers to
    /// exclude the artist, by name: the player may already show another one.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="surface">
    /// The list it stands in.
    /// </param>
    /// <param name="host">
    /// Where the choice of the artist to exclude opens.
    /// </param>
    /// <returns>
    /// A task that completes when the answer is written.
    /// </returns>
    internal async Task DislikeAsync(long trackId, string surface, SheetHost? host = null)
    {
        var current = playback.State.Queue.Current;
        var skip = current?.TrackId == trackId && playback.State.Preview is null && await IsChosenByAppAsync(current);
        if (await reactions.ToggleAsync(trackId, TasteReaction.LessLike, surface) is not { } receipt)
        {
            messages.Show(new(RecommendationTexts.Returned));
            return;
        }

        if (skip)
        {
            await playback.SkipForReaction(current!.EntryId);
        }

        var offer = host is not null && await reactions.TargetsAsync(trackId) is { Allowed.Count: > 0 } targets
            ? ExcludeItem(host, trackId, targets, surface, null) with { Label = RecommendationTexts.ExcludeNamed(targets.Allowed) } : null;
        messages.Show(new(RecommendationTexts.Noted, new Undoable(() => Run(() => reactions.UndoAsync(receipt))), offer?.Label,
            offer is null ? null : () => offer.Execute()));
    }

    private async Task<bool> IsChosenByAppAsync(QueueEntry entry)
    {
        if (NetworkTrackIds.IsNetwork(entry.TrackId) || playback.State.Queue.IsOffer(entry))
        {
            return true;
        }

        // An older list tells it by the reason that was saved with the track.
        var origin = entry.EffectiveOrigin;
        var fromList = origin.SurfaceType is PlaybackSurfaces.Playlist or PlaybackSurfaces.Continue;
        var issue = fromList ? EditionCatalog.ParseIssueId(origin.SurfaceId) : null;
        long? playlist = fromList && long.TryParse(origin.SurfaceId, out var id) ? id : null;
        return (origin.ExposureId is not null || playlist is not null || issue is not null) &&
            await exposures.WhyAsync(origin.ExposureId, playlist, entry.TrackId, issue) is not null;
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
    /// The answers to a track, the last group of its menu: «Исключить исполнителя» and, at the very end, «Не рекомендовать такое».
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
    /// The items; none for a track that is gone.
    /// </returns>
    internal async Task<IReadOnlyList<MenuAction>> AnswerItemsAsync(SheetHost host, long trackId, string surface, Avalonia.Controls.Control? returnTo = null) =>
        await reactions.TargetsAsync(trackId) is { } targets
            ? AnswerItems(host, trackId, targets, (await reactions.GivenAsync(trackId))?.Reaction, surface, returnTo) : [];

    internal MenuAction[] AnswerItems(SheetHost host, long trackId, ReactionTargets targets, TasteReaction? given, string surface, Avalonia.Controls.Control? returnTo) =>
    [
        .. ArtistItems(host, trackId, targets, surface, returnTo),
        Item(RecommendationTexts.LessLike, given == TasteReaction.LessLike ? Icons.Check : Icons.ThumbDown, () => DislikeAsync(trackId, surface, host))
            with { State = given == TasteReaction.LessLike ? RecommendationTexts.On : null },
    ];

    private static Core.Presentation.PlaceholderArt? PlaceholderOf(long trackId, ReactionTargets targets) =>
        Core.Presentation.ArtworkPlaceholders.ForTrack(trackId, targets.ReleaseId);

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
