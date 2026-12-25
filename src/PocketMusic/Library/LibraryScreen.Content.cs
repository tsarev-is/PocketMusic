using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.ViewModels;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Library;

public sealed partial class LibraryScreen
{
    private int nestedFolders;
    private int playlistFolders;
    private string? albumLabel;
    private int metadataWrites;
    private TextBox? nameField, descriptionField;
    private Control Empty(ListSpec spec)
    {
        if (spec.Query.Length > 0 || spec.State.Active.Count > 0)
            return new EmptyState(Icons.Search, spec.Query.Length > 0 ? string.Format(Strings.LibNoMatches, spec.Query) : Strings.LibEmptyFilters, "",
                Strings.LibResetFilters, spec.State.Active.Count == 0 ? null : new RelayCommand(() => Change(spec.State with { Filters = new() })));
        if (model.Target is FavoritesRef) return new EmptyState(Icons.Favorite, Strings.LibNothingYet, Strings.LibEmptyFavoritesHint);
        if (model.Target is ArtistRef && owner == null) return new EmptyState(Icons.Person, Strings.LibEmptyArtist, "",
            Strings.LibGoToLibrary, new RelayCommand(() => { actions.Shell?.SelectTab(TabId.Library); actions.Shell?.SelectedTab.Stack.PopToRoot(); }));
        if (model.Smart) return new EmptyState(Icons.PlaylistPlay, SmartPlaylistEditor.Empty, "");
        if (model.Target is PlaylistFolderRef) return new EmptyState(Icons.Folder, Strings.EmptyPlaylists, Strings.Library_EmptyFolderHint);
        if (model.Target is PlaylistRef p) return new EmptyState(Icons.PlaylistPlay, Strings.LibEmptyPlaylist, "",
            Strings.LibAddTracks, new RelayCommand(() => actions.Open(new AddTracksRef(p.PlaylistId, owner?.Title ?? ""))));
        return new EmptyState(Icons.LibraryMusic, spec.Section switch
        {
            Section.Albums => Strings.LibEmptyAlbums,
            Section.Artists => Strings.LibEmptyArtists,
            Section.Playlists => Strings.EmptyPlaylists,
            Section.Folders => Strings.LibEmptyFolders,
            _ => Strings.LibEmptyTracks,
        }, HostFeatures.Current.IsPhone ? Strings.LibEmptyHint : Strings.LibEmptyHintComputer, Strings.LibAddFiles, actions.Shell?.ImportEntry?.AddFilesCommand);
    }

    private async Task<bool> AddOverview(PagedItems items, bool overview, bool noPlaylists)
    {
        if (overview)
        {
            await AddPins(items);
            await AddShelf(items, Strings.LibRecentlyAdded, new(Section.Albums, SortCatalog.Default(Section.Albums), Limit: RecentAlbums), new RecentlyAddedRef());
            await AddShelf(items, Strings.LibSectionHistory, new(Section.History, new(ListSort.LastPlayed, true)), new RecentlyPlayedRef());
        }
        items.Add(Keep("playlist heading", "", PlaylistHeading));
        var likes = await actions.Catalogue.List(new(Section.Tracks, new(ListSort.Liked, true), Favorites: true)).CountAsync();
        var liked = new ListRow(0, Strings.LibFavorites, likes == 0 ? Strings.LibNothingYet : Nouns.Track.Count(likes), Section.Playlists);
        items.Add(Keep("liked", liked, () => ObjectRow(liked, false)));
        if (Ui.Service<Core.Recommendations.Editions.EditionStore>() is not null)
        {
            items.Add(Keep("editions", "", () => new ItemRow(EditionTexts.Mixes + ", " + EditionTexts.Subtitle,
                () => actions.Open(new Editions.EditionsRef()), PlaylistFace(Tile(Icons.GraphicEq), EditionTexts.Mixes, EditionTexts.Subtitle))
                { Name = "EditionsEntry" }));
        }

        var folders = await actions.Playlists.FoldersAsync();
        playlistFolders = 0;
        foreach (var folder in folders.Where(f => f.Name.Contains(model.Query, StringComparison.CurrentCultureIgnoreCase)))
        {
            items.Add(Keep("folder." + folder.Id, folder, () => actions.PlaylistSheets.FolderRow(folder)));
            playlistFolders++;
        }
        var emptyPlaylists = noPlaylists && folders.All(folder => folder.Count == 0);
        if (emptyPlaylists)
        {
            items.Add(Keep("no playlists", "", () =>
            {
                var hint = Ui.Text(Strings.LibNoOwnPlaylists, "Subhead", 2);
                hint.Role(TextBlock.ForegroundProperty, "Text.Secondary");
                return new Border { Padding = new(0, 8), Child = hint };
            }));
        }
        if (overview && !itemsHaveMusic && likes == 0 && actions.Shell?.ImportEntry is { } entry)
            items.Add(new EmptyState(Icons.LibraryMusic, Strings.LibraryEmptyTitle,
                HostFeatures.Current.IsPhone ? Strings.LibraryEmptyText : Strings.LibraryEmptyTextComputer, Strings.LibAddFiles, entry.AddFilesCommand));
        return emptyPlaylists;
    }

    private Control PlaylistHeading()
    {
        var heading = Ui.Text(Strings.LibSectionPlaylists, "Title2");
        AutomationProperties.SetHeadingLevel(heading, 2);
        var line = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        line.Place(heading, 0);
        line.Place(Ui.IconButton(Icons.Add, Strings.LibCreate, () => actions.Choices(Strings.LibCreate, [
            (Strings.LibPlaylist, () => actions.PlaylistSheets.NewPlaylist()),
            (Strings.Library_SmartPlaylist, () => actions.Run(() => SmartPlaylistEditor.OpenAsync(actions))),
            (Strings.Player_Folder, () => actions.PlaylistSheets.FolderName()),
        ])), 1);
        return new Border { Child = line, Padding = new(0, 4) };
    }

    internal static Artwork Tile(string icon)
    {
        var art = new Artwork(48, 8);
        art.Placeholder.Text = icon;
        art.Placeholder.Role(TextBlock.ForegroundProperty, "Accent");
        return art;
    }

    internal static Grid PlaylistFace(Control art, string title, string subtitle)
    {
        var face = ItemRow.ArtworkAndLabels(art, title, subtitle);
        face.Margin = new(0, 8);
        return face;
    }

    private bool itemsHaveMusic;

    private async Task AddShelf(PagedItems items, string label, ListSpec spec, NavRef target, long? except = null)
    {
        var page = await actions.Catalogue.List(spec).GetPageAsync(0);
        var rows = page.Where(row => row.Id != except).Take(spec.Limit ?? 20).ToList();
        if (target is RecentlyAddedRef)
        {
            itemsHaveMusic = rows.Count != 0;
            rows = recentOrder.Arrange(rows, row => row.Id);
        }
        if (rows.Count == 0) return;
        var states = new List<(ListRow Row, string Covers)>();
        foreach (var row in rows)
            states.Add((ShownPart(row), await CoversOfAsync(row)));
        if (!shelves.TryGetValue(label, out var kept))
        {
            kept = new(new Shelf(label, []) { Margin = new(0, 0, 0, 12) }, []);
            kept.Shelf.AllRequested += () => actions.Open(target);
            shelves[label] = kept;
        }
        items.Add(kept.Shelf);
        items.WhenShown(() =>
        {
            var cards = rows.Zip(states, (row, state) => (State: state, Card: kept.Cards.Remove(state, out var card) ? card : ObjectRow(row, true))).ToList();
            kept.Cards.Clear();
            foreach (var (state, card) in cards) kept.Cards[state] = card;
            kept.Shelf.SetItems(cards.Select(card => card.Card));
        });
    }

    private sealed record KeptShelf(Shelf Shelf, Dictionary<(ListRow Row, string Covers), Control> Cards);
    private readonly Dictionary<string, KeptShelf> shelves = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (object State, Control Control)> keptRows = new(StringComparer.Ordinal);

    // The library changes after every downloaded track: what shows the same stays the same control, or its covers blink.
    private Control Keep(string key, object state, Func<Control> make)
    {
        if (!keptRows.TryGetValue(key, out var kept) || !Equals(kept.State, state))
            keptRows[key] = kept = (state, make());
        return kept.Control;
    }

    // What a card of an object shows of its row: the numbers an album does not show change with every track downloaded into it.
    private ListRow ShownPart(ListRow row) => row.Kind == Section.Albums
        ? row with { Timestamp = TrackBadges.IsNew(DateTimeOffset.FromUnixTimeMilliseconds(row.Timestamp), actions.Time.GetUtcNow()) ? 1 : 0, Tracks = 0, Duration = 0 }
        : row with { Timestamp = 0 };

    // Keep the ordered hashes with this page's row. Looking up the old row again after a reorder
    // would give both versions the new covers. Only rows that need a mosaic ask for them.
    private readonly ConditionalWeakTable<ListRow, Task<List<string>>> playlistCovers = new();

    private Task<List<string>> PlaylistCoversAsync(ListRow row) =>
        playlistCovers.GetValue(row, item => actions.Catalogue.CoversAsync(item.Id, Section.Playlists));

    private async Task<string> CoversOfAsync(ListRow row) => row is { Kind: Section.Playlists, Id: > 0, Cover: null, Status: not "smart" }
        ? string.Join('|', await PlaylistCoversAsync(row)) : string.Empty;

    // The built slots of the shown list that the new one shows the same way.
    private async Task<HashSet<int>> UnchangedAsync(PagedItems shown, PagedItems next)
    {
        var same = new HashSet<int>();
        foreach (var index in list.GetRealizedContainers().Select(list.IndexFromContainer).Where(i => i >= 0 && i < Math.Min(shown.Count, next.Count)).ToList())
        {
            if (shown[index] is not ListSlot before || next[index] is not ListSlot after) continue;
            if (before.Content is not null || after.Content is not null)
            {
                if (ReferenceEquals(before.Content, after.Content)) same.Add(index);
            }
            else if (!model.Selecting && before.Spec == after.Spec && before.Spec?.Section is Section.Albums or Section.Artists or Section.Playlists &&
                (before.Index, before.Columns, before.Length) == (after.Index, after.Columns, after.Length) &&
                await ShownAsync(before) is { } old && await ShownAsync(after) is { } now && old.SequenceEqual(now))
                same.Add(index);
        }

        return same;

        async Task<List<(ListRow, string)>?> ShownAsync(ListSlot slot)
        {
            var parts = new List<(ListRow, string)>();
            for (var i = slot.Index; i < slot.Index + slot.Length; i++)
            {
                var page = await slot.Source!.GetPageAsync(i / LibraryListSource.PageSize * LibraryListSource.PageSize);
                if (i % LibraryListSource.PageSize >= page.Count) return null;
                var row = page[i % LibraryListSource.PageSize];
                parts.Add((ShownPart(row), await CoversOfAsync(row)));
            }

            return parts;
        }
    }

    private async Task AddPins(PagedItems items)
    {
        var pins = await actions.Pins.ReadAsync();
        var columns = GetValue(FontScaleProperty) >= 1.5 ? 1 : 3;
        var state = columns.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var pin in pins)
            if (await actions.ObjectAsync(LibraryActions.NavTargetOf(pin.Target)) is { } shown)
                state += $"|{pin}|{ShownPart(shown)}|{await CoversOfAsync(shown)}";
        if (keptRows.TryGetValue("pins", out var kept) && Equals(kept.State, state))
        {
            if (kept.Control is UniformGrid { Children.Count: > 0 }) items.Add(kept.Control);
            return;
        }
        var panel = new UniformGrid { Columns = columns };
        for (var index = 0; index < pins.Count; index++)
        {
            var pin = pins[index];
            var target = LibraryActions.NavTargetOf(pin.Target);
            var row = await actions.ObjectAsync(target);
            if (row == null) continue;
            var position = index;
            var tile = new MediaCard(row.Title);
            tile.Click += (_, _) =>
            {
                if (pin.Action == "open") actions.Open(target);
                else actions.Run(() => actions.PlayAsync(LibraryScreenModel.Contents(target), row.Title, shuffle: pin.Action == "shuffle"));
            };
            var art = await ObjectArt(row, 104);
            var face = new Grid { Children = { art } };
            if (pin.Action != "open") face.Children.Add(new PmIcon
            {
                Text = pin.Action == "play" ? Icons.PlayArrow : Icons.Shuffle,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
            });
            var label = pin.Action switch { "open" => Strings.LibPinOpen, "play" => Strings.LibPinPlay, _ => Strings.LibPinShuffle };
            AutomationProperties.SetName(tile, string.Format(Strings.LibPinDescription, TypeName(row), row.Title, label));
            var overflow = Ui.IconButton(Icons.MoreVert, Strings.LibMore, () => PinMenu(pin, row, position, pins.Count));
            tile.Content = new StackPanel { Children = { face, Ui.Text(row.Title) } };
            var cell = new StackPanel { Children = { tile, overflow } };
            panel.Children.Add(cell);
            LibraryDrag.Pin(tile, panel, position, actions.Haptics,
                to => actions.Run(() => MovePin(pin, to, pins.Count)), () => PinMenu(pin, row, position, pins.Count));
        }
        keptRows["pins"] = (state, panel);
        if (panel.Children.Count > 0) items.Add(panel);
    }

    private static string TypeName(ListRow row) => row.Kind switch { Section.Artists => Strings.LibSortArtist, Section.Albums => Strings.LibSortAlbum, _ => Strings.LibPlaylist };

    private async Task MovePin(Pin pin, int to, int count)
    {
        await actions.Pins.MoveAsync(pin.Target, to);
        actions.Announce(string.Format(Strings.LibPositionOf, TextFormat.Number(to + 1), TextFormat.Number(count)));
        Reload();
    }

    private void PinMenu(Pin pin, ListRow row, int index, int count)
    {
        var group = new List<MenuAction>();
        foreach (var (value, label, icon) in new[]
        {
            ("open", Strings.Open, Icons.ChevronRight),
            ("play", Strings.LibActionPlay, Icons.PlayArrow),
            ("shuffle", Strings.LibActionShuffle, Icons.Shuffle),
        })
            group.Add(new(label, value == pin.Action ? Icons.Check : icon, () =>
            {
                actions.Run(async () => { await actions.Pins.SetActionAsync(pin.Target, value); Reload(); }); return null;
            }));
        var move = new List<MenuAction>();
        if (index > 0) move.Add(actions.Item(LibraryAction.Earlier, () => MovePin(pin, index - 1, count)));
        if (index + 1 < count) move.Add(actions.Item(LibraryAction.Later, () => MovePin(pin, index + 1, count)));
        actions.Menu(row.Title, TypeName(row), [group, move, [actions.Item(LibraryAction.Unpin, () => actions.ExecuteAsync(LibraryAction.Unpin, row, model))]]);
    }

    private async Task AddFollowedArtists(PagedItems items)
    {
        if (Ui.Service<Core.Acquisition.Follow.ArtistFollows>() is not { } follows)
            return;
        var count = (await follows.LoadAsync()).Count;
        var row = new SettingsRow(Texts.FollowTexts.Subscriptions(count), Strings.SettingsOpen,
            () => actions.Open(new PocketMusic.Discography.FollowedArtistsRef())) { Name = "FollowedArtistsEntry" };
        // A subscription made or ended from the menu of the list counts at once.
        void OnChanged() => Dispatcher.UIThread.Post(() => row.Label = Texts.FollowTexts.Subscriptions(follows.Current.Count));
        row.AttachedToVisualTree += (_, _) =>
        {
            follows.Changed += OnChanged;
            OnChanged();
        };
        row.DetachedFromVisualTree += (_, _) => follows.Changed -= OnChanged;
        items.Add(row);
    }

    private async Task AddTransferredArtists(PagedItems items)
    {
        if (Ui.Service<Core.Sources.Imports.AccountTransferService>() is not { } transfers)
            return;
        if (await transfers.ArtistCountAsync() is not (> 0 and var count))
            return;
        var label = $"{AccountTransferTexts.ImportedArtists} ({TextFormat.Number(count)})";
        items.Add(new SettingsRow(label, Strings.SettingsOpen, () => actions.Open(new Imports.TransferredArtistsRef())));
    }

    private async Task<(Core.Acquisition.Discography.DiscographyEdition Edition, int Missing, Action Download)?> KnownAlbumDownload(AlbumRef album, ListRow info)
    {
        if (Ui.Service<PocketMusic.Discography.DiscographyPages>() is not { } pages)
            return null;
        var identity = await actions.Catalogue.AlbumIdentityAsync(album.ReleaseId);
        if (identity.GroupMbid is not { } group)
            return null;
        var artist = new Core.Acquisition.Discography.DiscographyArtist(info.AlbumArtist, identity.Artist);
        var release = new Core.Acquisition.Discography.CatalogRelease(group, info.Title, Core.Acquisition.Discography.ReleaseTypes.Album);
        var cached = await pages.Catalog.EditionsAsync(artist, release, identity.ArtistMbid, fetch: false, default);
        var edition = identity.ReleaseMbid is { } mbid ? cached.FirstOrDefault(e => e.Id == mbid) :
            await pages.Catalog.SelectedEditionAsync(release, cached);
        if (edition is null)
            return null;
        var presence = await pages.Downloads.PresenceAsync(edition);
        var missing = presence.Wanted - presence.Tracks.Count;
        return missing <= 0 ? null : (edition, missing, () => pages.ShowConfirmation(this, artist, identity.ArtistMbid,
            [new(release, edition, MissingSingles: true)], albumOnly: true, () => { }));
    }

    private async Task AddHeader(PagedItems items, ListSpec spec, ListTotals total, ListRow? info)
    {
        if (info == null) return;
        if (model.Target is AlbumRef album)
        {
            await AddAlbumHeader(items, album, total, info);
            return;
        }

        if (model.Target is PlaylistRef)
        {
            await AddPlaylistHeader(items, spec, total, info);
            return;
        }

        if (model.Target is ArtistRef a)
        {
            var metadata = string.Format(Strings.LibArtistMetadata, Nouns.Album.Count(info.Albums), Nouns.Track.Count(info.Tracks));
            var cover = info.Cover ?? (await actions.Catalogue.CoversAsync(info.Id, info.Kind)).FirstOrDefault();
            var state = (ShownPart(info) with { Tracks = 0, Albums = 0, Duration = 0 }, cover, CompactPlayback);
            var header = (LibraryHeader)Keep("artist", state, () => ArtistHeader(info, cover));
            items.Add(header);
            items.WhenShown(() => header.Facts.Text = metadata);
            var picks = await actions.Catalogue.ArtistPicksAsync(a.ArtistId);
            if (picks.Count > 0)
            {
                var heading = Ui.Text(Strings.LibArtistPicks, "Title2");
                items.Add(new Border { Padding = new(0, 16, 0, 4), Child = heading });
                foreach (var id in picks)
                    if ((await actions.Catalogue.List(new(Section.Tracks, new(ListSort.Name), Track: id)).GetPageAsync(0)).FirstOrDefault() is { } pick)
                    {
                        items.Add(Track(pick, LibraryScreenModel.Contents(a), 0));
                    }
            }
            var types = artistTypes;
            // The albums that follow the picks stand under a title of their own.
            if (picks.Count > 0 && total.Count > 0)
                items.Add(new Border { Padding = new(0, 16, 0, types.Count > 1 ? 0 : 8), Child = Ui.Text(Strings.LibSectionAlbums, "Title2") });
            if (types.Count > 1)
            {
                var chips = new WrapPanel();
                foreach (var (type, count) in types)
                {
                    var label = type switch { "ep" => "EP", "single" => Strings.LibSingles, "compilation" => Strings.LibCompilations, _ => Strings.LibSectionAlbums };
                    chips.Children.Add(Chip(label + " " + TextFormat.Number(count), type == (model.ArtistType ?? types[0].Type), () =>
                    {
                        model.ArtistType = type; Reload();
                    }));
                }
                items.Add(chips);
            }
        }
        else
        {
            var playback = PlaybackButtons.Create(GetValue(FontScaleProperty) >= 1.5,
                shuffle => actions.Run(() => actions.PlayAsync(PlaySpec(), info.Title, shuffle: shuffle)));
            if (!HostFeatures.Current.IsPhone) PlaybackButtons.KeepToLabels(playback, true);
            items.Add(playback);
        }

        if (model.Target is FolderRef f)
        {
            var folders = new ListSpec(Section.Folders, new(ListSort.Name), model.Query, Folder: f.Path);
            var source = actions.Catalogue.List(folders);
            nestedFolders = await source.CountAsync();
            items.Add(source, folders, nestedFolders);
        }
    }

    private LibraryHeader ArtistHeader(ListRow info, string? cover)
    {
        var header = new LibraryHeader(this, info, Picture(info with { Cover = null }, 168, 84), "");
        var buttons = new WrapPanel { ItemSpacing = 8, Margin = new(0, 8, 0, 0) };
        if (PocketMusic.Discography.ArtistFollowUi.Button(
                () => new(info.Title, info.Id), () => discography, () => discographySection) is { } follow)
            buttons.Children.Add(follow);
        if (actions.Radio is not null)
        {
            var radio = Ui.Button(EditionTexts.Radio, () => actions.Run(() => actions.ExecuteAsync(LibraryAction.Radio, info, model)), "secondary");
            radio.Name = "ArtistRadio";
            buttons.Children.Add(radio);
        }
        if (buttons.Children.Count > 0) header.Details.Children.Add(buttons);
        ApplyHeaderColor(header, cover);
        return header;
    }

    private async Task AddPlaylistHeader(PagedItems items, ListSpec spec, ListTotals total, ListRow info)
    {
        if (model.Editing)
        {
            if (!keptRows.TryGetValue("playlistEditor", out var editor))
            {
                var version = generation;
                var artwork = await Mosaic(info, 128);
                if (version != generation) return;
                var fields = new StackPanel();
                AddEditor(fields, info, artwork);
                editor = (info.Id, fields);
                keptRows["playlistEditor"] = editor;
            }
            items.Add(editor.Control);
            return;
        }

        var date = new RelativeDate(actions.Time, TimeZoneInfo.Local).Format(DateTimeOffset.FromUnixTimeMilliseconds(info.Timestamp));
        var metadata = string.Format(Strings.LibPlaylistMetadata, total.Format(Section.Tracks), date);
        var saved = await SavedPlaceAsync(ResumeObjectType.Playlist, info.Id, generated: info.Status == "generated");
        var excluded = actions.Recommendations is not null && await actions.Playlists.IsExcludedAsync(info.Id);
        var state = (ShownPart(info) with { Tracks = 0, Duration = 0 }, await CoversOfAsync(info), saved, excluded, CompactPlayback);
        var playlist = (LibraryHeader)Keep("playlist", state, () =>
        {
            var result = new LibraryHeader(this, info, ArtSlot(info, HostFeatures.Current.IsPhone ? 144 : 200), metadata, saved);
            if (info.Subtitle.Length > 0) result.Details.Children.Add(Ui.Text(info.Subtitle, "Body", 4));
            if (excluded) result.Details.Children.Add(Ui.Text(RecommendationTexts.PlaylistExcluded, "Subhead", 3));
            var buttons = new WrapPanel { ItemSpacing = 16 };
            if (model.Smart)
                buttons.Children.Add(Ui.Button(LibraryLabels.Action(LibraryAction.EditRules),
                    () => actions.Run(() => SmartPlaylistEditor.OpenAsync(actions, info)), "link"));
            else if (!model.Generated)
            {
                buttons.Children.Add(Ui.Button(Strings.LibActionEdit, BeginEdit, "link"));
                buttons.Children.Add(Ui.Button(Strings.LibAddTracks, () => actions.Open(new AddTracksRef(info.Id, info.Title)), "link"));
            }
            if (buttons.Children.Count > 0) result.Details.Children.Add(buttons);
            return result;
        });
        items.WhenShown(() =>
        {
            playlist.Facts.Text = metadata;
            playlist.Playback.IsEnabled = total.Count > 0;
        });
        items.Add(playlist);
        if (!model.Selecting && ShowPlaylistTools(total.Count, spec))
            items.Add(Keep("playlist tools", spec.State, () => PlaylistTools(spec)));
    }

    // The accent of the header and the backdrop of the page follow the cover of the album or the photo of the artist.
    private void ApplyHeaderColor(Control header, string? cover)
    {
        var scope = (Application.Current as App)?.Theme.ForScreen(header);
        if (cover != null && Ui.Service<IArtworkPalette>() is { } palette && Ui.Service<Core.Library.Artwork.ThumbnailCache>() is { } thumbnails)
        {
            async Task Load()
            {
                var colors = await Task.Run(async () =>
                {
                    var path = await thumbnails.GetThumbnailAsync(cover, 160).ConfigureAwait(false);
                    return path == null ? null : await palette.ReadAsync(cover, () => actions.Files.OpenRead(path), default).ConfigureAwait(false);
                });
                if (colors == null) return;
                scope?.Set(colors);
                SetValue(AmbientBackground.PageColorsProperty, colors);
            }

            Task? pending = null;
            header.AttachedToVisualTree += (_, _) =>
            {
                if (pending == null || pending.IsFaulted)
                    actions.Run(() => pending = Load());
            };
        }
    }

    private ListSpec PlaySpec() => model.Target is ArtistRef or FolderRef
        ? LibraryScreenModel.Contents(model.Target) : model.MakeSpec();

    private async Task AddTail(PagedItems items)
    {
        if (model.Target is ArtistRef artist && owner != null || model.RootSection == Section.Folders)
        {
            var spec = model.Target is ArtistRef a ? LibraryScreenModel.Contents(a) :
                new ListSpec(Section.Tracks, new(ListSort.Path), model.Query, Folder: actions.LibraryPath);
            var tracks = actions.Catalogue.List(spec);
            var count = await tracks.CountAsync();
            if (count > 0)
            {
                if (model.Target is ArtistRef)
                {
                    if (count <= LibraryListSource.PageSize) await tracks.GetPageAsync(0);
                    items.Add(new Border { Padding = new(0, 16, 0, 4), Child = Ui.Text(Strings.LibAllTracks, "Title2") });
                }
                items.Add(tracks, spec, count);
            }
        }
        if (model.Target is AlbumRef album && owner != null)
        {
            if (albumLabel is { } label) items.Add(Keep("label", label, () => Ui.Text(label, "Subhead")));
            var id = (await actions.Catalogue.AlbumArtistsAsync(album.ReleaseId)).Select(a => a.Id).FirstOrDefault();
            if (id > 0)
                await AddShelf(items, Strings.LibMoreByArtist, new(Section.Albums, new(ListSort.Year, true), Artist: id), new ArtistRef(id), album.ReleaseId);
        }
    }

    private static string? Year(string? date) => date?.Length >= 4 ? date[..4] : date;
    internal static Grid SmartIcon(double size)
    {
        var art = new Grid { Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center };
        art.Children.Add(new PmIcon { Text = Icons.PlaylistPlay, FontSize = size * .72 });
        art.Children.Add(new PmIcon { Text = Icons.Settings, FontSize = size * .36,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom });
        return art;
    }

    private async Task<Control> Mosaic(ListRow row, double size)
    {
        // The library has no artist photos: an artist shows the round artist picture, not the covers of its albums.
        if (row.Status == "smart") return SmartIcon(size);
        if (row.Kind == Section.Artists) return Picture(row with { Cover = null }, size, size / 2);
        if (row.Kind == Section.Playlists && row.Cover is { } path && await Task.Run(() => actions.Files.FileExists(path))) return Picture(row, size, 12);
        var covers = await PlaylistCoversAsync(row);
        if (covers.Count < 4) return Picture(row with { Cover = covers.FirstOrDefault() }, size, 12);
        if (actions.Mosaics is { } cache)
        {
            var art = Picture(row with { Cover = null }, size, 12);
            AttachArt(art, () => cache.LoadAsync(covers), image => art.Source = image);
            return art;
        }
        var mosaic = new UniformGrid { Columns = 2, Rows = 2, Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var cover in covers) mosaic.Children.Add(Picture(row with { Cover = cover }, size / 2, 0));
        return mosaic;
    }

    private Task<Control> ObjectArt(ListRow row, double size) =>
        row.Kind is Section.Playlists or Section.Artists && row.Id != 0 ? Mosaic(row, size)
        : Task.FromResult<Control>(Picture(row, size, row.Kind == Section.Artists ? size / 2 : 8));

    private Border ArtSlot(ListRow row, double size)
    {
        var art = new Border { Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center };
        actions.Run(async () => art.Child = await ObjectArt(row, size));
        return art;
    }

    private Artwork Picture(ListRow row, double size, double radius)
    {
        var art = new Artwork(size, radius) { HorizontalAlignment = HorizontalAlignment.Center, Fallback = Fallback(row) };
        if (row.Kind == Section.Folders) art.Placeholder.Text = Icons.Folder;
        if (row.Cover != null && row.Kind != Section.Artists) LoadArt(art, row.Cover, size > 104 ? 480 : 160, image => art.Source = image);
        return art;
    }

    /// <summary>
    /// The placeholder picture of an object without a cover: its album's, the artist's or the playlist's; folders keep the glyph.
    /// </summary>
    internal static PlaceholderArt? Fallback(ListRow row) => row.Kind switch
    {
        Section.Albums => ArtworkPlaceholders.ForRelease(row.Id),
        Section.Artists => ArtworkPlaceholders.ForArtist(row.Title, row.ArtistMbid),
        Section.Playlists => PlaceholderArt.Playlist,
        Section.Tracks or Section.History => ArtworkPlaceholders.ForTrack(row.Id, row.ReleaseId),
        _ => null,
    };

    private void LoadArt(Control visual, string cover, int size, Action<IImage?> set)
        => AttachArt(visual, () => ReadCover(cover, size), set);

    private Task<Bitmap?> ReadCover(string cover, int size)
    {
        if (!Path.IsPathRooted(cover))
            return Task.Run(() => actions.Artwork.LoadCoverAsync(cover, size));
        // Custom playlist covers are private copies made by the picker.
        return Task.Run(() =>
        {
            if (!actions.Files.FileExists(cover)) return null;
            using var stream = actions.Files.OpenRead(cover);
            return Bitmap.DecodeToWidth(stream, size);
        });
    }

    private void AttachArt(Control visual, Func<Task<Bitmap?>> read, Action<IImage?> set)
    {
        CoverImage? bitmap = null;
        var load = 0;
        visual.AttachedToVisualTree += (_, _) => actions.Run(async () =>
        {
            int version = ++load;
            var image = await read();
            if (version != load) { image?.Dispose(); return; }
            bitmap = image == null ? null : new CoverImage(image);
            set(bitmap);
        });
        visual.DetachedFromVisualTree += (_, _) => { ++load; set(null); bitmap?.Dispose(); bitmap = null; };
    }

    internal Control Realize(ListSlot slot)
    {
        if (slot.Content is { } content)
        {
            // A row of a track has the margins of the page itself, and its press runs from edge to edge.
            if (content is not (Shelf or LibraryTrackCell)) content.Margin = new(16, 0);
            return content;
        }
        var spec = slot.Spec!;
        var height = spec.Section switch
        {
            Section.Artists => 56,
            Section.Albums when !model.Selecting && spec.State.Grid => GetValue(FontScaleProperty) >= 1.5 ? 64 : 200,
            _ => 64,
        };
        var albumGrid = spec.Section == Section.Albums && !model.Selecting && spec.State.Grid;
        var host = new Border { MinHeight = height, Margin = spec.Section == Section.Tracks || (model.Selecting && slot.Source == main) ? default : new(16, 0, 16, albumGrid ? 16 : 0) };
        actions.Run(async () =>
        {
            var cells = new Grid { ColumnSpacing = 16 };
            for (int i = 0; i < slot.Columns; i++) cells.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            for (int i = 0; i < slot.Length; i++)
            {
                var index = slot.Index + i;
                var page = await slot.Source!.GetPageAsync(index / LibraryListSource.PageSize * LibraryListSource.PageSize);
                if (index % LibraryListSource.PageSize >= page.Count) return;
                var row = page[index % LibraryListSource.PageSize];
                Control cell = model.Selecting && slot.Source == main ? Selectable(row, index) :
                    row.Kind == Section.Tracks ? Track(row, slot.Spec!, index) : ObjectRow(row, slot.Spec!.State.Grid, gridCell: true);
                cell.Tag = row;
                if (slot.Spec!.Album != null && discs > 1)
                {
                    var prev = index == 0 ? null : (await slot.Source.GetPageAsync((index - 1) / 200 * 200)).ElementAtOrDefault((index - 1) % 200);
                    if (prev?.Disc != row.Disc) cell = new StackPanel { Children = { Ui.Text(string.Format(Strings.LibDiscNumber, TextFormat.Number(row.Disc)), "Headline"), cell } };
                }
                cells.Place(cell, i);
            }
            host.Child = cells;
        });
        host.Child ??= new Skeleton();
        return host;
    }

    private string SecondLine(ListRow row) => row.Kind switch
    {
        _ when row.Status == "excluded" => RecommendationTexts.NotCounted,
        Section.Artists when row.Id < 0 => EditionTexts.NotInCollection,
        Section.Artists => $"{Nouns.Album.Count(row.Albums)} · {Nouns.Track.Count(row.Tracks)}",
        Section.Folders => Nouns.Track.Count(row.Tracks),
        Section.Playlists when row.Status == "smart" => Loc.Format(Strings.Library_SmartSubtitle, Nouns.Track.Count(row.Tracks)),
        Section.Playlists when row.Id != 0 => Nouns.Track.Count(row.Tracks),
        Section.Albums => TextFormat.JoinParts(row.Subtitle, Year(row.Date)),
        _ => row.Subtitle,
    };

    private Control ObjectRow(ListRow row, bool card, bool gridCell = false)
    {
        void Open() => actions.Open(LibraryScreenModel.TargetOf(row));
        void Menu() => actions.Run(() => actions.MenuAsync(row, model));
        var subtitle = SecondLine(row);
        if (card && row.Kind == Section.Albums)
        {
            var album = new AlbumCard(row.Title, subtitle, DateTimeOffset.FromUnixTimeMilliseconds(row.Timestamp), actions.Time);
            if (GetValue(FontScaleProperty) >= 1.5 && gridCell) album.UseLargeTypeRow();
            else if (gridCell) album.FillGridCell();
            album.Cover.Fallback = Fallback(row);
            if (row.Cover != null) LoadArt(album, row.Cover, 160, img => album.Cover.Source = img);
            album.Click += (_, _) => Open();
            album.MenuRequested += gridCell ? () => SelectRows(row.Id) : Menu;
            return album;
        }
        // On a shelf a playlist, a mix or an artist stands beside the albums: the same card, with its mosaic for a cover.
        if (card && !gridCell)
        {
            var tile = new AlbumCard(row.Title, subtitle, DateTimeOffset.MinValue, actions.Time);
            tile.Cover.Fallback = Fallback(row);
            actions.Run(async () => tile.SetPicture(await ObjectArt(row, tile.Cover.Width)));
            AutomationProperties.SetName(tile, row.Title + ", " + subtitle);
            tile.Click += (_, _) => Open();
            if (row.Id >= 0) tile.MenuRequested += Menu;
            return tile;
        }
        var size = row.Kind == Section.Artists ? 56 : 48;
        var art = ArtSlot(row, size);
        var face = row.Kind == Section.Playlists ? PlaylistFace(art, row.Title, subtitle) : ItemRow.ArtworkAndLabels(art, row.Title, subtitle);
        if (row.Kind != Section.Playlists) face.Margin = new(0, 4);

        // The actions of the menu are those of the collection; an artist outside of it only opens.
        if (row.Id < 0) return new ItemRow(row.Title + ", " + subtitle, Open, face);
        var line = new ItemRow(row.Title + ", " + subtitle, Open, face,
            Ui.IconButton(Icons.MoreVert, string.Format(Strings.LibMoreFor, row.Title), Menu));
        line.Surface.MenuRequested += Menu;
        return line;
    }

    private Control Track(ListRow row, ListSpec spec, int index)
    {
        var track = new LibraryTrackCell(this);
        track.Show(row, spec);
        if (!model.Editing || model.Target is not PlaylistRef p || row.PlaylistEntryId is not long entry) return track;
        var line = new Grid { ColumnDefinitions = new("Auto,*,Auto") };
        var handle = Ui.IconButton(Icons.DragHandle, Strings.LibMove, () => actions.Run(() => actions.MenuAsync(row, model)));
        line.Place(handle, 0); line.Place(track, 1);
        line.Place(Ui.IconButton(Icons.Remove, Strings.LibRemove, () => actions.Run(() => actions.ExecuteAsync(LibraryAction.Remove, row, model))), 2);
        LibraryDrag.Track(handle, list, index, totals.Count, actions.Haptics, to => actions.Run(() => MoveTrack(entry, p.PlaylistId, to)));
        return line;
    }

    private void ShowImportedTrackMenu(ListRow row)
    {
        actions.Menu(row.Title, HistoryImportTexts.NotInCollection, [[
            new MenuAction(HistoryImportTexts.FindOne, Icons.Search, () =>
            {
                actions.Run(async () =>
                {
                    var outcome = Ui.Service<WishlistDownloads>() is { } downloads
                        ? await downloads.FindPlaylistRecordingAsync(row.Subtitle, row.Title, row.Path)
                        : WishlistOutcome.Unavailable;
                    if (OnlineSearchTexts.WishlistNotice(outcome) is { } notice)
                        actions.Notice(notice);
                });
                return null;
            }),
        ]]);
    }

    private async Task MoveTrack(long id, long playlist, int listPosition)
    {
        if (listPosition < 0 || main is null) return;
        var rows = await main.GetPageAsync(listPosition / LibraryListSource.PageSize * LibraryListSource.PageSize);
        if (rows.ElementAtOrDefault(listPosition % LibraryListSource.PageSize)?.PlaylistEntryId is not long target) return;
        var all = await actions.Playlists.ItemsAsync(playlist);
        var pos = all.FindIndex(x => x.EntryId == target);
        if (pos >= 0)
        {
            await actions.Playlists.MoveEntryAsync(playlist, id, pos);
            actions.Announce(string.Format(Strings.LibPositionOf, TextFormat.Number(pos + 1), TextFormat.Number(all.Count)));
        }
    }

    internal void BeginEdit()
    {
        model.Selecting = false;
        model.Selection.Clear();
        bottom.Content = null;
        model.Editing = true;
        model.Searching = false; model.Query = "";
        query.SetText("");
        BuildTop(); Reload();
    }

    private void AddEditor(StackPanel header, ListRow info, Control artwork)
    {
        header.Spacing = 12;
        var cover = new ItemSurface(Strings.LibPickCover)
        {
            Name = "PlaylistCoverButton",
            Content = artwork,
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(12),
        };
        header.Children.Add(cover);
        nameField = new TextBox { Text = info.Title, PlaceholderText = Strings.LibSortName };
        descriptionField = new TextBox { Text = info.Subtitle, PlaceholderText = Strings.LibDescription, AcceptsReturn = true, MinLines = 2, MaxLines = 5 };
        AutomationProperties.SetName(nameField, Strings.LibSortName);
        AutomationProperties.SetName(descriptionField, Strings.LibDescription);
        nameField.OnSubmit(FinishEdit);
        descriptionField.OnSubmit(FinishEdit);
        nameField.TextChanged += (_, _) => actions.Run(() => SaveEdit(false));
        descriptionField.TextChanged += (_, _) => actions.Run(() => SaveEdit(false));
        header.Children.Add(nameField);
        header.Children.Add(descriptionField);
        SettingsRow restore = null!;
        restore = new SettingsRow(Strings.LibRestoreMosaic, activate: () => actions.Run(() => SaveCover(null)))
        {
            Icon = Icons.Restore,
            IsEnabled = info.Cover is not null,
        };
        cover.Click += (_, _) => Choose();
        var choose = new SettingsRow(Strings.LibPickCover, activate: Choose) { Icon = Icons.Album };
        var options = new SettingsCard(choose, restore);
        AddExcludeSwitch(options, info.Id);
        header.Children.Add(options);

        void Choose() => actions.Run(async () =>
        {
            if (await actions.Picker.PickCoverAsync(info.Id) is { } path) await SaveCover(path);
        });

        async Task SaveCover(string? path)
        {
            if (!model.Editing || owner is not { } current) return;
            metadataWrites++;
            try
            {
                // Each edit writes all three fields. Typing during this write must keep the new cover.
                owner = current with { Cover = path };
                await actions.Playlists.EditAsync(current.Id, current.Title, current.Subtitle, path);
                if (!model.Editing || owner is null || owner.Cover != path) return;
                restore.IsEnabled = path is not null;
                var artwork = await Mosaic(owner, 128);
                if (owner?.Cover == path) cover.Content = artwork;
            }
            finally { metadataWrites--; }
        }
    }

    private async Task SaveEdit(bool validate)
    {
        if (owner is not { } info || !model.Editing || nameField == null || descriptionField == null) return;
        var name = nameField.Text?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            if (validate)
            {
                nameField.Text = info.Title;
                actions.Notice(Strings.LibEmptyNameRejected);
            }
            name = info.Title;
        }
        var desc = descriptionField.Text ?? "";
        if (info.Title == name && info.Subtitle == desc) return;
        owner = info with { Title = name, Subtitle = desc };
        metadataWrites++;
        try { await actions.Playlists.EditAsync(info.Id, name, desc, info.Cover); }
        finally { metadataWrites--; }
    }

    private void FinishEdit() => actions.Run(async () =>
    {
        await SaveEdit(true);
        model.Editing = false;
        nameField = descriptionField = null;
        keptRows.Remove("playlistEditor");
        BuildTop();
        Reload();
    });
}
