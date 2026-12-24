using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Editions;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Home;

public sealed partial class HomeView
{
    private sealed class SlotHost : Border
    {
        internal PointerInteraction Interaction { get; }
        internal HomeSlot? Shown { get; set; }
        internal long[] Covers { get; set; } = [];

        internal SlotHost() => Interaction = new(this);
    }

    private static double ReservedHeight(HomeSection section) => section switch
    {
        HomeSection.Radio => RadioCard.ReservedHeight,
        HomeSection.ForYou => 60 + EditionCard.ReservedHeight,
        _ => 220,
    };

    private readonly Dictionary<HomeSection, SlotHost> _places = [];
    private readonly HashSet<HomeSection> _near = [];
    private readonly Dictionary<(RadioArtist Artist, bool Large), Covered<ArtistCard>> _artistCards = [];
    private bool _large;
    private bool _recentNear;
    private bool _startupDelayElapsed;

    private void AddSlots()
    {
        foreach (var slot in _model.Slots)
        {
            var section = slot.Section;
            switch (section)
            {
                case HomeSection.Continue:
                    // The moods stand under the card of the radio they start, above the shelves.
                    if (_moods is not null) _sections.Children.Add(_moods);
                    _sections.Children.Add(_continue);
                    break;
                case HomeSection.Recent:
                    // «Итоги» keep their place right after the editions.
                    _sections.Children.AddRange([_recaps, _recent]);
                    _recentNear = !_model.HasSurfaces;
                    _recent.EffectiveViewportChanged += (_, e) =>
                    {
                        if (_recentNear || !Near(_recent, e.EffectiveViewport)) return;
                        _recentNear = true;
                        UpdateRecent(_model.Snapshot);
                    };
                    break;
                case HomeSection.Favorites:
                    _sections.Children.AddRange([_favoritesSkeleton, _favorites]);
                    break;
                default:
                    if (!_model.HasSurfaces) break;
                    var place = new SlotHost
                    {
                        Name = "Home" + section,
                        MinHeight = ReservedHeight(section),
                    };
                    _places[section] = place;
                    _sections.Children.Add(place);
                    place.Interaction.Ended += () => RefreshPlace(section);
                    place.EffectiveViewportChanged += (_, e) =>
                    {
                        if (Near(place, e.EffectiveViewport) && _near.Add(section)) RefreshPlace(section);
                    };
                    break;
            }
        }
    }

    // Only the fixed-height hosts are measured ahead of time. Keep a materialized shelf and its horizontal offset.
    private static bool Near(Control control, Rect viewport) =>
        viewport.Bottom >= -180 && viewport.Top <= control.Bounds.Height + 180;

    /// <summary>
    /// How long the screen stands still before the next shelf below the fold is built.
    /// </summary>
    internal static readonly TimeSpan PrepareDelay = TimeSpan.FromMilliseconds(250);

    private bool _preparing;
    private double _preparedAt;

    // A shelf takes several frames to build. Built one by one while nothing moves, they do not hold up the first scroll.
    private void PrepareShelves()
    {
        if (_preparing || !_model.IsLoaded || !_model.HasSurfaces || _recentNear && _near.Count == _places.Count)
        {
            return;
        }

        _preparing = true;
        DispatcherTimer.RunOnce(() =>
        {
            _preparing = false;
            if (!IsEffectivelyVisible)
            {
                // The next change of the model or the next visit goes on.
                return;
            }

            var still = _preparedAt == _scroll.Offset.Y && !_recentInteraction.IsActive && _places.Values.All(place => !place.Interaction.IsActive);
            _preparedAt = _scroll.Offset.Y;
            if (still)
            {
                PrepareNext();
            }

            PrepareShelves();
        }, PrepareDelay);
    }

    private void PrepareNext()
    {
        foreach (var section in _places.Keys)
        {
            if (_near.Add(section))
            {
                RefreshPlace(section);
                return;
            }
        }

        _recentNear = true;
        UpdateRecent(_model.Snapshot);
    }

    private void RefreshPlace(HomeSection section)
    {
        var place = _places[section];
        if (place.Interaction.IsActive) return;
        var slot = _model.Slot(section);
        var hint = slot.State is SlotState.Hint or SlotState.Error;
        // Set the height even below the fold so preparing a hint cannot move the next shelf.
        place.IsVisible = !_model.IsEmpty && !(slot.State == SlotState.Hint && section is HomeSection.Forgotten or HomeSection.Artists);
        place.MinHeight = hint ? 48 : ReservedHeight(section);
        if (!place.IsVisible || !_near.Contains(section)) return;
        if (section == HomeSection.Radio)
        {
            var covers = (slot.Artists.Count == 0 ? _model.Snapshot.Recent.Select(a => a.ArtworkId) :
                slot.Artists.Select(a => a.ArtworkId)).OfType<long>().Distinct().Take(4).ToArray();
            if (ReferenceEquals(place.Shown, slot) && place.Covers.SequenceEqual(covers)) return;
            place.Shown = slot;
            place.Covers = covers;
            place.Child = slot.State == SlotState.Loading
                ? slot.Skeleton ? new Skeleton { Height = 112, Margin = new(16, 0), IsHitTestVisible = false } : null
                : Radio(slot.Artists, covers);
            return;
        }

        if (ReferenceEquals(place.Shown, slot)) return;
        place.Shown = slot;
        var heading = section switch
        {
            HomeSection.ForYou => Strings.Home_ForYou,
            HomeSection.Radar => Strings.Home_Radar,
            HomeSection.Discoveries => Strings.Home_Discoveries,
            HomeSection.Forgotten => EditionCatalog.ForgottenFavorites.Title,
            _ => Strings.Home_ArtistsRadio,
        };
        if (hint)
        {
            place.Child = section switch
            {
                _ when slot.State == SlotState.Error => new ShelfHint(Strings.Home_MixFailed, Strings.Retry, () => _ = _model.ReadSectionAsync(section)),
                HomeSection.ForYou => new ShelfHint(heading, HistoryImportTexts.HomeButton, _model.OpenHistoryImport, Strings.Home_ForYouHint),
                HomeSection.Radar => new ShelfHint(heading, Strings.Home_Artists, _model.OpenArtists, Strings.Home_RadarHint),
                _ => new ShelfHint(heading, EditionTexts.Open, _model.OpenDiscoveries, Strings.Home_DiscoveriesHint),
            };
            place.Padding = new(16, 0);
            return;
        }

        place.Padding = default;
        var shelf = place.Child as Shelf;
        if (shelf is null)
        {
            shelf = new Shelf(heading, []) { Name = section + "Shelf" };
            shelf.AllRequested += () => _model.OpenShelf(section);
            place.Child = shelf;
        }
        shelf.ConfigureCards(section == HomeSection.ForYou ? 4 : 12,
            section is not HomeSection.Artists && slot.State == SlotState.Data);
        if (section == HomeSection.Artists && slot.State == SlotState.Data)
        {
            SetCards(shelf, _artistCards, slot.Artists, Artist, artist => (artist, _large));
            return;
        }

        shelf.SetItems(slot.State switch
        {
            SlotState.Loading => Placeholders(slot),
            _ => EditionCatalog.All.SelectMany(list => slot.Awaited.Contains(list) ? [Awaited(list)]
                : slot.Editions.Where(state => state.List == list).Select(Control (state) => Edition(state, slot.Today, section != HomeSection.ForYou))),
        });
    }

    private static IEnumerable<Control> Placeholders(HomeSlot slot)
    {
        var multi = slot.Section is HomeSection.ForYou or HomeSection.Artists;
        for (int i = 0; i < (multi ? 3 : 1); i++)
        {
            var artist = slot.Section == HomeSection.Artists;
            var height = artist ? 120 : multi || !HostFeatures.Current.IsPhone ? EditionCard.ReservedHeight : 160;
            Control placeholder = slot.Skeleton ? new Skeleton { CornerRadius = new(artist ? 60 : 10) } : new Border();
            placeholder.Width = artist ? 120 : multi || !HostFeatures.Current.IsPhone ? EditionCard.Edge : double.NaN;
            placeholder.Height = height;
            placeholder.IsHitTestVisible = false;
            yield return placeholder;
        }
    }

    private RadioCard Radio(IReadOnlyList<RadioArtist> artists, long[] covers)
    {
        var target = HomeViewModel.RadioPage(artists);
        var card = new RadioCard(target.Subtitle, () => _model.OpenRadio(target), _model.StartRadio);
        if (_model.Artwork is { } art)
            HomeArtwork.Bind(card, () => art.LoadAsync(covers, Color.Parse("#344574")),
                bitmap => card.Mosaic.Background = bitmap is null ? null : new ImageBrush(bitmap) { Stretch = Stretch.Fill });
        return card;
    }

    private Covered<ArtistCard> Artist(RadioArtist artist)
    {
        var card = new ArtistCard(artist.Name, wrap: _large) { Width = 120, Name = "ArtistRadioCard" };
        AutomationProperties.SetName(card, Loc.Format(Strings.Home_ArtistRadio, artist.Name));
        card.Click += (_, _) => _model.PlayArtist(artist);
        // The card may leave the shelf under the open menu: the menu reads a picture of its own.
        card.MenuRequested += () => Menu(card, artist.Name, EditionTexts.Radio, picture =>
            {
                if (artist.ArtworkId is { } artwork) HomeArtwork.Bind(picture, () => ReadCoverAsync(artwork), bitmap => picture.Source = bitmap);
            },
            Command(Strings.Home_PlayRadio, Icons.GraphicEq, () => _model.PlayArtist(artist)),
            Command(Strings.Home_OpenArtist, Icons.Person, () => _model.OpenArtist(artist)));
        return Cover(card, card.Picture, artist.ArtworkId);
    }

    private EditionCard Edition(EditionState state, DateOnly today, bool wide)
    {
        var issue = state.IssueId!.Value;
        var card = new EditionCard(state, today, _large, wide && HostFeatures.Current.IsPhone);
        card.Click += (_, _) => _model.OpenEdition(state);
        card.MenuRequested += () => Menu(card, state.Title, EditionTexts.Title,
            picture => HomeArtwork.Bind(picture, LoadAsync, bitmap => picture.Source = bitmap),
            Command(EditionTexts.Play, Icons.PlayArrow, () => _model.ActOnEdition(issue)),
            Command(EditionTexts.Shuffle, Icons.Shuffle, () => _model.ActOnEdition(issue, shuffle: true)),
            Command(EditionTexts.Save, Icons.PlaylistAdd, () => _model.ActOnEdition(issue, save: true)));
        HomeArtwork.Bind(card, LoadAsync, bitmap => card.Mosaic.Source = bitmap);

        async Task<Bitmap?> LoadAsync() => _model.Artwork is { } art
            ? await art.LoadAsync(await _model.CoversAsync(issue), card.Tint, issue) : null;
        return card;
    }

    private EditionHintCard Awaited(EditionList list)
    {
        var card = new EditionHintCard(list, list == EditionCatalog.WeeklyMood ? EditionTexts.MoodHint : EditionTexts.RightNowHint);
        card.Click += (_, _) => _model.OpenList(list);
        return card;
    }

    private static MenuAction Command(string label, string icon, Action run) => new(label, icon, () => { run(); return null; });

    private void Menu(Control invoker, string title, string subtitle, Action<Artwork> loadCover, params MenuAction[] actions)
    {
        if (_model.Library is { Sheets: { } sheets } library)
            sheets.Show(ActionMenu.Create(title, subtitle, null, [actions], sheets, library.Messages, loadCover: loadCover), invoker);
    }
}
