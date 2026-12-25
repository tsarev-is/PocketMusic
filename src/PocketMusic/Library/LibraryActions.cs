using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;
using static PocketMusic.Core.Library.Ui.LibraryAction;

namespace PocketMusic.Library;

public sealed class LibraryActions(LibraryCatalogue catalogue, ListStateStore states, PinService pins, PlaylistService playlists, SmartPlaylistService smart,
    ShellNavigator navigator, ILibraryCommands commands, IFavoritesService favorites, IPlaybackService playback,
    IContinueProvider resume, ITrackInfoSource artwork, SnackbarQueue messages, LibraryEvents changes,
    IStorageAccess storage, IAppDirectories directories, IImagePicker picker, TimeProvider time, ILogger<LibraryActions> logger,
    IHaptics? haptics = null, IAccessibilityAnnouncer? speech = null, Core.Library.Data.LibraryDbWriter? writer = null, Core.Library.Artwork.ThumbnailCache? thumbnails = null,
    IPublishFileSystem? files = null, LibraryScrollProbe? scrollProbe = null, Core.Metadata.CoverArt.CoverPolicy? covers = null,
    IAlbumFileActions? albumFiles = null, Recommendations.RecommendationActions? recommendations = null,
    Editions.RadioActions? radio = null, NetworkTracks.NetworkTrackActions? network = null,
    Sharing.TrackShareActions? share = null, PlaybackChoices? choices = null) : ITrackMenuPresenter
{
    /// <summary>
    /// The actions of the tracks outside the collection.
    /// </summary>
    internal NetworkTracks.NetworkTrackActions? Network => network;

    internal Recommendations.RecommendationActions? Recommendations => recommendations;
    internal Editions.RadioActions? Radio => radio;
    internal IPublishFileSystem Files { get; } = files ?? new LocalFileSystem();
    internal LibraryMosaicCache? Mosaics { get; } = thumbnails == null ? null : new(thumbnails);

    /// <summary>
    /// The picture of a playlist without its own cover, as the library shows it: the mosaic of four covers of its tracks, or the one
    /// cover when there are fewer; <see langword="null"/> when its tracks have none (the playlist placeholder is shown).
    /// The hashes are read here unless the caller knows them.
    /// </summary>
    internal async Task<Avalonia.Media.Imaging.Bitmap?> LoadPlaylistArtAsync(long playlistId, int size, IReadOnlyList<string>? known = null)
    {
        var covers = known ?? await catalogue.CoversAsync(playlistId, Section.Playlists).ConfigureAwait(false);
        if (covers.Count >= 4 && Mosaics is { } mosaics)
            return await mosaics.LoadAsync(covers).ConfigureAwait(false);
        return covers.Count > 0 ? await artwork.LoadCoverAsync(covers[0], size).ConfigureAwait(false) : null;
    }
    private LibraryPlaylistSheets? playlistSheets;
    internal LibraryPlaylistSheets PlaylistSheets => playlistSheets ??= new(this,messages);
    internal Task Ready => writer?.Ready ?? Task.CompletedTask;
    internal LibraryCatalogue Catalogue => catalogue;
    internal ListStateStore States => states;
    internal PinService Pins => pins;
    internal SmartPlaylistService Smart => smart;
    internal PlaylistService Playlists => playlists;
    internal IFavoritesService Favorites => favorites;
    internal IContinueProvider Resume => resume;
    internal ITrackInfoSource Artwork => artwork;
    internal IImagePicker Picker => picker;
    internal TimeProvider Time => time;
    internal SnackbarQueue Messages => messages;
    internal LibraryEvents Changes => changes;
    internal IHaptics? Haptics => haptics;
    internal string LibraryPath => storage.LibraryRoot;
    internal ShellViewModel? Shell => navigator.Host as ShellViewModel;
    internal SheetHost? Sheets => (Shell?.Surface as ShellView)?.Sheets;
    internal void Open(NavRef target) => navigator.Open(target);

    internal bool CanOpen(NavRef target) => navigator.CanOpen(target);
    internal void Announce(string message) => speech?.Announce(message);
    internal event Action? Changed;
    internal void Refresh() => Changed?.Invoke();

    private async Task ShowAlbumDetailsAsync(SheetHost host, ListRow album, AlbumCoverDetailsViewModel model)
    {
        await model.LoadAsync();
        if (model.Details.HasContent)
            host.Show(AlbumCoverDetailsSheet.Create(album.Title, album.AlbumArtist ?? album.Subtitle, model, Run));
        else
            Notice(Strings.CoverActionNotFound);
    }

    internal void Run(Func<Task> work) => _ = RunAsync(work);
    internal async Task RunAsync(Func<Task> work)
    {
        try { await work(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            logger.LogWarning(e, "A library action failed.");
            Notice(Strings.LibActionFailed);
        }
    }

    internal bool MeasureInertia => scrollProbe?.Enabled() == true;

    internal void LogInertiaWindow(long start, long end) =>
        logger.LogInformation("PMScroll window {Start} {End} {Frequency}", start, end, System.Diagnostics.Stopwatch.Frequency);

#if DEBUG
    internal void LogInertia(double longestMs, int rows, long allocated, int collections) =>
        logger.LogDebug("Library inertia: longest UI offset interval {IntervalMs:F1} ms, {Prepared} slots prepared, " +
            "{Bytes} UI bytes allocated, {Collections} process gen-0 collections in that interval.",
            longestMs, rows, allocated, collections);
#endif

    internal void LogListFailure(Exception exception) => logger.LogWarning(exception, "Could not load a library list.");

    internal void Notice(string text, LibraryUndo? undo = null)
    {
        messages.Show(new(text, undo == null ? null : new UndoAction(this, undo)));
    }

    private sealed class UndoAction(LibraryActions actions, LibraryUndo undo) : IUndoableOperation, IDisposable
    {
        public void Undo() => actions.Run(async () => { await undo.UndoAsync(); actions.Refresh(); });
        public void Dispose() => undo.Dispose();
    }

    internal async Task<ListRow?> ObjectAsync(NavRef target)
    {
        var spec = target switch
        {
            AlbumRef a => new ListSpec(Section.Albums, new(ListSort.Name), Album: a.ReleaseId),
            ArtistRef a => new ListSpec(Section.Artists, new(ListSort.Name), Artist: a.ArtistId),
            PlaylistRef p => new ListSpec(Section.Playlists, new(ListSort.Name), Playlist: p.PlaylistId),
            _ => null,
        };
        if (spec != null) return (await catalogue.List(spec).GetPageAsync(0)).FirstOrDefault();
        return target switch
        {
            FolderRef f => new(0, Path.GetFileName(f.Path), "", Section.Folders, Path: f.Path),
            FavoritesRef => new(0, Strings.LibFavorites, "", Section.Playlists),
            _ => null,
        };
    }

    public void Show(long trackId, TrackMenuContext context) => ShowTrackMenu(trackId, context switch
    {
        TrackMenuContext.NowPlaying => PlaybackSurfaces.NowPlaying,
        TrackMenuContext.Queue => PlaybackSurfaces.QueueManual,
        TrackMenuContext.Search => PlaybackSurfaces.Search,
        _ => throw new ArgumentOutOfRangeException(nameof(context)),
    });

    internal void ShowTrackMenu(long trackId, string surface, MenuAction? why = null) => Run(async () =>
    {
        if (Core.NetworkTracks.NetworkTrackIds.IsNetwork(trackId))
        {
            if (network is not null && Sheets is { } host) await network.ShowMenuAsync(host, trackId, surface);
            return;
        }

        var row = (await catalogue.List(new(Section.Tracks, new(ListSort.Name), Track: trackId)).GetPageAsync(0)).FirstOrDefault();
        if (row != null) await MenuAsync(row, null, surface, why: why);
    });

    /// <summary>
    /// The row of the menu of a track that tells why it stands in its list.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="reason">
    /// The saved reason.
    /// </param>
    /// <param name="surface">
    /// The list.
    /// </param>
    /// <param name="returnTo">
    /// Where the focus returns.
    /// </param>
    /// <returns>
    /// The row, or null on a phone, where the track has a button of its own for it.
    /// </returns>
    internal MenuAction? WhyItem(long trackId, Explanation? reason, string surface, Control returnTo) =>
        HostFeatures.Current.IsPhone || reason is null || recommendations is null ? null : new(RecommendationTexts.WhyTitle, Icons.Info, () =>
        {
            if (Sheets is { } host) recommendations.Run(() => recommendations.ShowWhyAsync(host, trackId, reason, surface, returnTo, Open));
            return null;
        });

    internal void ShowAlbumMenu(long releaseId) => Run(async () =>
    {
        if (await ObjectAsync(new AlbumRef(releaseId)) is { } row) await MenuAsync(row, null);
    });

    internal static NavRef NavTargetOf(PinTarget target) => target.Type switch
    {
        "artist" => new ArtistRef(target.Id),
        "release" => new AlbumRef(target.Id),
        "favorites" => new FavoritesRef(),
        _ => new PlaylistRef(target.Id),
    };

    internal static PinTarget PinOf(ListRow row) => row.Kind switch
    {
        Section.Artists => new("artist", row.Id),
        Section.Albums => new("release", row.Id),
        _ => new(row.Id == 0 ? "favorites" : "playlist", row.Id),
    };

    internal async Task MenuAsync(ListRow row, LibraryScreenModel? model, string surface = "library", IReadOnlyList<MenuAction>? extra = null, MenuAction? why = null)
    {
        await favorites.EnsureLoadedAsync();
        LibraryAction[][] groups;
        var excluded = false;
        if (row.Kind == Section.Tracks)
        {
            var artists = await catalogue.ArtistsAsync(row.Id);
            var menu = TrackMenuBuilder.Build(row.Status, favorites.IsTrackFavorite(row.Id), await catalogue.HasLyricsAsync(row.Id),
                model is { Target: PlaylistRef, Generated: false, Smart: false }, model?.Target is AlbumRef || row.ReleaseId == null,
                artists.Count == 0 || (model?.Target is ArtistRef a && artists.Count == 1 && artists[0].Id == a.ArtistId),
                recommendations is not null, await HasOthersAsync(row, model));
            if (model?.Editing == true) menu[0] = [Up, Down, .. menu[0]];
            groups = menu.ToArray();
        }
        else
        {
            groups = ObjectMenuBuilder.Build(row.Kind, (await pins.ReadAsync()).Any(p => p.Target == PinOf(row)),
                favorites.IsReleaseFavorite(row.Id), row.Kind == Section.Playlists && row.Id == 0, recommendations is not null, row.Status == "generated", row.Status == "smart", row.Status == "hidden");
            excluded = row.Kind == Section.Playlists && row.Id != 0 && recommendations is not null && await playlists.IsExcludedAsync(row.Id);
        }
        // The queue stands beside the page on a computer, where a track is dragged to its place.
        if (!HostFeatures.Current.IsPhone)
            groups = [.. groups.Select(group => group.Where(action => action != Next && (action != Append || row.Kind != Section.Tracks || !IsQueued(row.Id))).ToArray())];
        var items = groups.Select(group => group.Select(action =>
        {
            var item = Marked(Item(action, () => ExecuteAsync(action, row, model, surface)), action == ExcludeFromRecommendations && excluded);
            return action == LibraryAction.Radio && row.Kind == Section.Tracks ? item with { Label = EditionTexts.TrackRadio } : item;
        }).ToList()).ToList();
        if (row.Kind is Section.Albums or Section.Tracks)
        {
            // Extend the group for details and links, keeping hide and delete together at the end.
            var link = row.Kind == Section.Albums ? LibraryAction.Artist : Details;
            var index = Array.FindIndex(groups, group => group.Contains(link));
            var more = items[Math.Max(index, 0)];
            var intent = row.Kind == Section.Albums
                ? SearchIntent.Album(row.AlbumArtist, row.Title)
                : SearchIntent.Track(row.Subtitle, row.Title);
            if (share is not null && row.Kind == Section.Tracks && row.Status is not ("missing" or "hidden" or "trashed"))
                more.Add(await share.ItemAsync(row.Id));
            more.Add(FindElsewhere.Action(intent, Shell, online: false));
            if (row.Kind == Section.Tracks && row.Status == "visible" && Ui.Service<ITrackFileActions>() is { } files)
                more.Add(new(ShellTexts.FindBetterCopy, Icons.ManageSearch, () => { files.FindBetterCopy(row.Id); return null; }));
            if (row.Kind == Section.Albums && covers is not null && Sheets is { } albumHost)
            {
                var details = new AlbumCoverDetailsViewModel(row.Id, covers);
                await details.LoadAsync();
                if (details.Details.HasContent)
                    more.Add(new MenuAction(Strings.CoverAlbumDetails, Icons.Album, () =>
                    {
                        Run(() => ShowAlbumDetailsAsync(albumHost, row, details));
                        return null;
                    }));
            }
            if (row.Kind == Section.Albums && albumFiles is not null)
            {
                var release = row.Id;
                more.Add(new(ShellTexts.FindBetterCopy, Icons.ManageSearch, () => { albumFiles.FindBetterCopy(release); return null; }));
                more.Add(new(ShellTexts.CompleteAlbum, Icons.Download, () => { albumFiles.Complete(release); return null; }));
                more.Add(new(ShellTexts.EditTags, Icons.Edit, () => { albumFiles.EditTags(release); return null; }));
            }
        }
        if (recommendations is not null && row.Kind == Section.Tracks && Sheets is { } choice && items.FindIndex(group => group.Exists(item => item.Label == LibraryLabels.Action(LessLike))) is >= 0 and var last)
            items[last].InsertRange(items[last].FindIndex(item => item.Label == LibraryLabels.Action(LessLike)) + 1, await recommendations.ArtistItemsAsync(choice, row.Id, surface));
        // The reason stands above the answers to it, as in the menu of a track of the network.
        if (why is not null && items.Find(group => group.Exists(item => item.Label == LibraryLabels.Action(LessLike))) is { } answers) answers.Insert(0, why);
        // An artist that is excluded already is taken back at the same place.
        if (row.Kind == Section.Artists && recommendations is { } reactions && Array.FindIndex(groups, group => group.Contains(Never)) is >= 0 and var never
            && await reactions.Reactions.ArtistNeverAsync(row.Title, null, row.Id) is { } said)
            items[never] = [new(RecommendationTexts.ReturnArtist, Icons.Undo, () => { reactions.Run(() => reactions.AllowArtistAsync(said)); return null; })];
        if (row.Kind == Section.Artists && Ui.Service<Core.Acquisition.Follow.ArtistFollows>() is { } follows)
            items.Insert(1, [await FollowItemAsync(follows, row)]);
        if (row is { Kind: Section.Artists, Id: > 0 } && Ui.Service<ArtistCorrectionFlow>() is { } corrections && Sheets is { } artistHost
            && await corrections.MenuAsync(artistHost, row.Id) is { Count: > 0 } correct)
            items.Insert(items.Count > 1 && items[^1].Exists(item => item.IsDestructive || item.Label == LibraryLabels.Action(Never) || item.Label == RecommendationTexts.ReturnArtist) ? items.Count - 1 : items.Count, [.. correct]);
        if (extra?.Count > 0) items[0].InsertRange(0, extra);
        items.RemoveAll(group => group.Count == 0);
        // An artist has no photo in the library: its sheet shows the artist picture, as its row does.
        var bitmap = row.Cover == null || row.Kind == Section.Artists ? null : await artwork.LoadCoverAsync(row.Cover, 160);
        var cover = bitmap == null ? null : new CoverImage(bitmap);
        if (Sheets is not { } host) { cover?.Dispose(); return; }
        var sheet = ActionMenu.Create(row.Title, row.Subtitle, cover, items, host, messages, LibraryScreen.Fallback(row));
        sheet.DetachedFromVisualTree += (_, _) => cover?.Dispose();
        host.Show(sheet);
    }

    // «Подписаться» or «Отписаться»: the subscription takes the artist of MusicBrainz the discography of the artist chose, if any.
    private async Task<MenuAction> FollowItemAsync(Core.Acquisition.Follow.ArtistFollows follows, ListRow row)
    {
        if (!follows.Loaded)
            await follows.LoadAsync();
        var artistId = row.Id;
        var name = row.Title;
        if (follows.Find(artistId) is not null)
            return new MenuAction(FollowTexts.Unfollow, Icons.Remove, () => { Run(() => Discography.ArtistFollowUi.UnfollowAsync(artistId)); return null; });
        return new MenuAction(FollowTexts.Follow, Icons.Add, () =>
        {
            Run(async () =>
            {
                var mbid = Ui.Service<Core.Acquisition.Discography.DiscographyStore>() is { } store
                    ? (await store.OptionsAsync(new(name, artistId))).ArtistMbid
                    : null;
                await Discography.ArtistFollowUi.FollowAsync(Sheets, new(name, artistId, mbid), null, null);
            });
            return null;
        });
    }

    internal MenuAction Item(LibraryAction action, Func<Task> execute) => new(LibraryLabels.Action(action), action switch
    {
        Play => Icons.PlayArrow,
        Shuffle => Icons.Shuffle,
        SmartShuffle => Icons.AutoAwesome,
        LibraryAction.Radio => Icons.GraphicEq,
        Like or Unlike => Icons.Favorite,
        Trash or Delete => Icons.Delete,
        LibraryAction.Pin or Unpin => Icons.PushPin,
        LibraryAction.Album => Icons.Album,
        LibraryAction.Artist => Icons.Person,
        Unhide => Icons.Undo,
        Next => Icons.SkipNext,
        Append => Icons.QueueMusic,
        Replace => Icons.SwapHoriz,
        Details => Icons.Info,
        Find => Icons.ManageSearch,
        Edit => Icons.Edit,
        Remove => Icons.PlaylistRemove,
        RemoveMissing => Icons.Remove,
        Restore => Icons.Restore,
        Up or Earlier => Icons.KeyboardArrowUp,
        Down or Later => Icons.KeyboardArrowDown,
        ToFolder => Icons.Folder,
        EditRules => Icons.Settings,
        CopyPlaylist => Icons.ContentCopy,
        ToPlaylist => Icons.PlaylistAdd,
        Lyrics => Icons.Lyrics,
        LessLike => Icons.ThumbDown,
        Hide => Icons.VisibilityOff,
        HideOthers or Never or ExcludeFromRecommendations => Icons.Block,
        _ => Icons.ChevronRight,
    }, () => { Run(execute); return null; }, IsDestructive: action is Trash or Delete);

    private static MenuAction Marked(MenuAction item, bool on) =>
        on ? item with { Glyph = Icons.Check, State = RecommendationTexts.On } : item;

    internal void Menu(string title, string subtitle, IEnumerable<IEnumerable<MenuAction>> groups)
    {
        if (Sheets is { } host) host.Show(ActionMenu.Create(title, subtitle, null, groups, host, messages));
    }

    /// <summary>
    /// Whether a track is in the queue already.
    /// </summary>
    internal bool IsQueued(long track) => playback.State.Queue.Entries.Any(entry => entry.TrackId == track);

    internal Task AppendFromSwipeAsync(long track) => playback.AddToEnd([track]);

    internal Task PlayQueueAsync(QueueContext queue) => playback.PlayContext(queue);

    /// <summary>
    /// Takes the place of a queue among what the owner starts, at the press, when its tracks are read before it is sent.
    /// </summary>
    internal long? Choose() => choices?.Take();

    /// <summary>
    /// «Продолжить» on the page of a list; says so when nothing of it can play any more.
    /// </summary>
    internal async Task ResumeAsync(ContinueObjectRef target)
    {
        if (!await resume.ResumeAsync(target))
            Notice(Strings.LibActionFailed);
    }

    private (long Track, ListSpec Spec, string Title, long? Entry)? lyricsOrigin;

    /// <summary>
    /// Starts a track from a line of its lyrics (the lyrics screen of a track that does not play): in the list the menu «Текст»
    /// was opened from, or on its own when the screen was opened another way.
    /// </summary>
    internal async Task PlayFromLineAsync(long trackId, long positionMs)
    {
        var choice = Choose();
        // The position goes with the queue: a seek sent after it is lost when the previous queue had played to its end.
        var started = lyricsOrigin is { } origin && origin.Track == trackId && await PlayAsync(origin.Spec, origin.Title, trackId, startPositionMs: positionMs, startEntry: origin.Entry, choice: choice);
        if (!started)
        {
            var row = (await catalogue.List(new(Section.Tracks, new(ListSort.Name), Track: trackId)).GetPageAsync(0)).FirstOrDefault();
            if (row != null) await PlayAsync(new(Section.Tracks, new(ListSort.Name), Track: trackId), row.Title, trackId, startPositionMs: positionMs, choice: choice);
        }
    }

    internal async Task<bool> PlayAsync(ListSpec spec, string title, long? start = null, bool shuffle = false, bool replace = false,
        long startPositionMs = 0, QueueOrder order = QueueOrder.Owner, long? startEntry = null, long? choice = null)
    {
        choice ??= Choose();
        var source = catalogue.List(spec);
        List<long> ids;
        int index;
        if (spec.Playlist != null && startEntry is long entry)
        {
            var entries = await source.EntriesAsync();
            index = entries.FindIndex(item => item.Entry == entry);
            ids = entries.Select(item => item.Track).ToList();
        }
        else
        {
            ids = await source.IdsAsync(true);
            if (spec.Section == Section.Albums)
                ids = await catalogue.TrackIdsForAlbumsAsync(ids, playableOnly: true);
            index = start == null ? 0 : ids.IndexOf(start.Value);
        }
        if (ids.Count == 0 || index < 0) return false;
        var context = new QueueContext(LibraryScreenModel.Source(spec, title), ids, index, shuffle, Math.Max(0, startPositionMs), Order: order) { AsWhole = start is null && startEntry is null, Choice = choice };
        if (spec.Playlist is { } list && recommendations is not null && await recommendations.Exposures.EditionAsync(list, ids) is { } edition)
            context = context with { ListId = edition.ListId, ListRows = edition.Rows };
        if (replace) await playback.ReplaceQueue(context);
        else await playback.PlayContext(context);
        return true;
    }

    internal async Task ExecuteAsync(LibraryAction action, ListRow row, LibraryScreenModel? model, string surface = "library")
    {
        var track = row.Kind == Section.Tracks;
        var spec = track ? model?.MakeSpec() ?? new(Section.Tracks, new(ListSort.Name))
            : LibraryScreenModel.Contents(LibraryScreenModel.TargetOf(row));
        switch (action)
        {
            case Play:
            case Shuffle:
            case Replace:
                await PlayAsync(spec, row.Title, track ? row.Id : null, action == Shuffle, action == Replace, startEntry: row.PlaylistEntryId);
                return;
            case LibraryAction.Radio:
                if (radio is not null && row.Kind is (Section.Tracks or Section.Artists or Section.Albums or Section.Playlists))
                    await radio.StartAsync(new(row.Kind switch
                    {
                        Section.Tracks => RadioSeedKind.Track,
                        Section.Artists => RadioSeedKind.Artist,
                        Section.Albums => RadioSeedKind.Album,
                        _ => RadioSeedKind.Playlist,
                    }, row.Id), EditionTexts.RadioOf(row.Title));
                return;
            case SmartShuffle:
                if (radio is not null)
                    await radio.SmartShuffleAsync(LibraryScreenModel.Source(spec, row.Title), await catalogue.List(spec).IdsAsync(true));
                return;
            case Next:
            case Append:
            case ToPlaylist:
            case Hide:
            case Trash:
                var ids = track ? [row.Id] : await catalogue.List(spec).IdsAsync(action is Append or Next);
                if (row is { Kind: Section.Playlists, Status: "generated" } && recommendations is not null)
                    ids = await recommendations.Reactions.WithoutDislikedAsync(ids);
                await BatchAsync(action, ids, model, row);
                return;
            case Like:
            case Unlike:
                if (track && speech != null)
                {
                    using var favorite = new FavoriteStateViewModel(favorites, speech, haptics, messages, surface);
                    favorite.BindTrack(row.Id);
                    if (action == Unlike) await favorite.RemoveFromMenuAsync();
                    else await favorite.AddFromDoubleTapAsync();
                    return;
                }
                var change = track ? await favorites.ToggleAsync(row.Id, surface) : await favorites.ToggleReleaseAsync(row.Id, surface);
                if (change.IsFavorite) haptics?.Perform(Haptic.Confirm);
                else Notice(Strings.FavoriteRemoved, change.UndoToken is Guid token ? new(() => favorites.UndoAsync(token)) : null);
                return;
            case LibraryAction.Artist:
                var artists = track ? await catalogue.ArtistsAsync(row.Id) : await catalogue.AlbumArtistsAsync(row.Id);
                if (artists.Count == 1) Open(new ArtistRef(artists[0].Id));
                else Choices(Strings.LibActionArtist, artists.Select(a => (a.Name, (Action)(() => Open(new ArtistRef(a.Id))))));
                return;
            case LibraryAction.Album: if (row.ReleaseId is long album) Open(new AlbumRef(album)); return;
            case Details: (Shell?.NowPlaying as ITrackDetailsPresenter)?.Show(row.Id); return;
            case Lyrics:
                // A touch on a line of a track that does not play starts it in the list this menu was opened from.
                lyricsOrigin = (row.Id, spec, row.Title, row.PlaylistEntryId);
                Open(new TrackLyricsRef(row.Id));
                return;
            case HideOthers:
                if (row.ReleaseId is long own)
                {
                    var others = await catalogue.List(LibraryScreenModel.Contents(new AlbumRef(own))).IdsAsync();
                    others.Remove(row.Id);
                    await BatchAsync(Hide, others, model);
                }
                return;
            case Restore: await commands.RestoreTracksAsync([row.Id]); return;
            case Unhide:
                if (track) await UnhideAsync([row.Id], row.ReleaseId);
                else await UnhideAlbumAsync(row.Id);
                return;
            case Find:
                SearchingFile = row.Id;
                FindingChanged?.Invoke();
                try
                {
                    if (await commands.FindFileAsync(row.Id) == FindFileResult.NotFound)
                        messages.Show(new(HostFeatures.Current.IsPhone ? Strings.LibReturnFile : Strings.LibReturnFileComputer, ActionLabel: Strings.LibRemove,
                            Action: () => Run(() => ExecuteAsync(spec.Playlist != null ? Remove : RemoveMissing, row, model))));
                }
                finally { SearchingFile = null; FindingChanged?.Invoke(); Refresh(); }
                return;
            case RemoveMissing:
                Notice(Strings.LibRemovedFromLibrary, await commands.ChangeVisibilityAsync([row.Id], true));
                return;
            case Remove:
                if (spec.Playlist is long ownerId && row.PlaylistEntryId is long entryId)
                    await RemoveEntriesAsync(ownerId, [entryId]);
                return;
            case LibraryAction.Pin:
                var pinned = await pins.PinAsync(PinOf(row));
                if (pinned == PinResult.PinLimitReached)
                {
                    haptics?.Perform(Haptic.Reject);
                    Notice(Strings.LibPinLimit);
                }
                else if (pinned == PinResult.Added) Notice(Strings.LibPinned);
                Refresh();
                return;
            case Unpin:
                if (await pins.UnpinAsync(PinOf(row)) is { } removed) Notice(Strings.LibUnpinned, new(() => pins.RestoreAsync(removed)));
                Refresh();
                return;
            case EditRules:
                await SmartPlaylistEditor.OpenAsync(this, row);
                return;
            case CopyPlaylist:
                PlaylistSheets.Copy(row);
                return;
            case ToFolder:
                await PlaylistSheets.MoveAsync(row.Id);
                return;
            case Edit:
                if (model?.Target != new PlaylistRef(row.Id)) Open(new PlaylistRef(row.Id));
                if (Shell?.SelectedTab.Stack.Top.View is LibraryScreen view) view.BeginEdit();
                return;
            case Delete:
                var undo = await playlists.DeleteAsync(row.Id, Path.Combine(directories.CacheDirectory, "undo"));
                if (Shell?.SelectedTab.Stack.Top.Target == new PlaylistRef(row.Id)) Shell.SelectedTab.Stack.Pop();
                Notice(string.Format(Strings.LibPlaylistDeleted, row.Title), undo);
                return;
            case LessLike:
                if (recommendations is not null && Sheets is { } reactionHost) await recommendations.ShowLessLikeAsync(reactionHost, row.Id, surface);
                return;
            case Never:
                if (recommendations is not null) await recommendations.NeverAsync(new(FeedbackTargetType.Artist, row.Id, row.Title), surface);
                return;
            case ExcludeFromRecommendations:
                await SetExcludedAsync(row.Id, !await playlists.IsExcludedAsync(row.Id));
                return;
            case Up:
            case Down:
                if (spec.Playlist is long playlist)
                {
                    var items = await playlists.ItemsAsync(playlist);
                    if (row.PlaylistEntryId is not long entry || items.FindIndex(i => i.EntryId == entry) is not (>= 0 and var index))
                        return;
                    var pos = Math.Clamp(index + (action == Up ? -1 : 1), 0, items.Count - 1);
                    await playlists.MoveEntryAsync(playlist, entry, pos);
                    Announce(string.Format(Strings.LibPositionOf, TextFormat.Number(pos + 1), TextFormat.Number(items.Count)));
                }
                return;
        }
    }

    private async Task<bool> HasOthersAsync(ListRow track, LibraryScreenModel? model) =>
        model?.Target is AlbumRef album && album.ReleaseId == track.ReleaseId
        && await catalogue.List(LibraryScreenModel.Contents(album)).CountAsync() > 1;

    private static ListSpec HiddenOf(long release) => LibraryScreenModel.Contents(new AlbumRef(release)) with { Hidden = true };

    /// <summary>
    /// «Вернуть все»: the hidden tracks of an album come back with one undo.
    /// </summary>
    internal async Task UnhideAlbumAsync(long release) => await UnhideAsync(await catalogue.List(HiddenOf(release)).IdsAsync(), release);

    /// <summary>
    /// Returns hidden tracks to the library with one undo.
    /// </summary>
    /// <param name="ids">
    /// The tracks.
    /// </param>
    /// <param name="release">
    /// Their album. When it was hidden as a whole, its other tracks stay hidden one by one.
    /// </param>
    internal async Task UnhideAsync(IReadOnlyList<long> ids, long? release)
    {
        if (ids.Count == 0) return;
        var undo = await commands.UnhideWithUndoAsync(ids, release);
        Notice(ids.Count == 1 ? Strings.SettingsReturned : Counted("Library.TracksReturned", ids.Count), undo);
    }

    private static string Counted(string key, int tracks) => Loc.Format(Loc.Plural(key).Form(tracks), Nouns.Track.Count(tracks));

    internal async Task SetExcludedAsync(long playlist, bool excluded)
    {
        await playlists.SetExcludedAsync(playlist, excluded);
        Notice(excluded ? RecommendationTexts.PlaylistExcluded : RecommendationTexts.PlaylistCounted,
            new(() => playlists.SetExcludedAsync(playlist, !excluded)));
    }

    /// <summary>
    /// Why the file of a track is missing. On a computer the owner can choose another music folder; the tracks of the former one say so,
    /// because nothing is wrong with their files.
    /// </summary>
    internal string MissingReason(ListRow row) => !HostFeatures.Current.IsPhone && row.Path is { Length: > 0 } path
        && !path.StartsWith(storage.LibraryRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? Strings.FileInAnotherFolder
            : Strings.FileMissing;

    internal event Action? FindingChanged;
    internal long? SearchingFile { get; private set; }

    internal async Task BatchAsync(LibraryAction action, List<long> ids, LibraryScreenModel? model, ListRow? row = null)
    {
        if (ids.Count == 0) return;
        switch (action)
        {
            case Play:
                await playback.PlayContext(new(LibraryScreenModel.Source(model!.MakeSpec(), row?.Title), ids));
                break;
            case Next:
            case Append:
                haptics?.Perform(Haptic.Confirm);
                if (action == Next) await playback.PlayNext(ids, row?.Title);
                else await playback.AddToEnd(ids);
                break;
            case ToPlaylist: await PlaylistSheets.ChoosePlaylistAsync(ids); break;
            case Like:
                await favorites.AddManyAsync(ids, "library");
                haptics?.Perform(Haptic.Confirm);
                break;
            case Hide:
            case Trash:
                bool album = row?.Kind == Section.Albums;
                var undo = await commands.ChangeVisibilityAsync(ids, action == Trash, album && action == Hide ? row!.Id : null);
                var label = action == Hide ? Strings.LibHidden : Strings.LibMovedToTrash;
                if (album) label = string.Format(action == Hide ? Strings.LibAlbumHidden : Strings.LibAlbumTrashed, row!.Title);
                else if (ids.Count > 1) label = action == Hide ? Counted("Library.TracksHidden", ids.Count) : label + " " + Nouns.Track.Count(ids.Count);
                Notice(label, undo);
                break;
        }
    }

    internal async Task RemoveEntriesAsync(long playlist, IReadOnlyCollection<long> entries)
    {
        if (entries.Count == 0) return;
        var owner = await ObjectAsync(new PlaylistRef(playlist));
        var undo = await playlists.RemoveEntriesAsync(playlist, entries);
        Notice(entries.Count == 1 ? string.Format(Strings.LibRemovedFromPlaylist, owner?.Title)
            : string.Format(Strings.LibTracksRemovedFromPlaylist, Nouns.Track.Count(entries.Count), owner?.Title), undo);
    }

    internal void Choices(string title, IEnumerable<(string Label, Action Choose)> choices)
    {
        if (Sheets is { } sheets) PlayerSheets.Choices(sheets, title, choices);
    }

}
