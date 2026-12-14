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

    // Beside the cards that always stand on the shelf: the first of them is in sight.
    private const double NarrowHint = 240;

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
                        MinHeight = section switch
                        {
                            HomeSection.Radio => RadioCard.ReservedHeight,
                            HomeSection.Artists => 220,
                            HomeSection.ForYou => 60 + EditionCard.ReservedHeight,
                            _ => 220,
                        },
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
        place.IsVisible = !_model.IsEmpty;
        if (!place.IsVisible || !_near.Contains(section) || place.Interaction.IsActive) return;
        var slot = _model.Slot(section);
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
        var shelf = place.Child as Shelf;
        if (shelf is null)
        {
            var heading = section switch
            {
                HomeSection.ForYou => Strings.Home_ForYou,
                HomeSection.Radar => Strings.Home_Radar,
                HomeSection.Discoveries => Strings.Home_Discoveries,
                HomeSection.Forgotten => EditionCatalog.ForgottenFavorites.Title,
                _ => Strings.Home_ArtistsRadio,
            };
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
            SlotState.Error => [new ShelfHint(Strings.Home_MixFailed, Strings.Retry, () => _ = _model.ReadSectionAsync(section))],
            SlotState.Hint => Empty(slot),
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
            var height = artist ? 120 : multi ? EditionCard.ReservedHeight : 160;
            Control placeholder = slot.Skeleton ? new Skeleton { CornerRadius = new(artist ? 60 : 10) } : new Border();
            placeholder.Width = artist ? 120 : multi ? EditionCard.Edge : double.NaN;
            placeholder.Height = height;
            placeholder.IsHitTestVisible = false;
            yield return placeholder;
        }
    }

    private IEnumerable<Control> Empty(HomeSlot slot)
    {
        var hint = HintFor(slot.Section);
        if (slot.Awaited.Count > 0) hint.Width = NarrowHint;
        return slot.Awaited.Select(Control (list) => Awaited(list)).Prepend(hint);
    }

    private Control HintFor(HomeSection section) => section switch
    {
        HomeSection.ForYou => new ShelfHint(Strings.Home_ForYouHint, HistoryImportTexts.HomeButton, _model.OpenHistoryImport, Icons.GraphicEq),
        HomeSection.Radar => new ShelfHint(Strings.Home_RadarHint, Strings.Home_Artists, _model.OpenArtists),
        HomeSection.Discoveries => new ShelfHint(Strings.Home_DiscoveriesHint, EditionTexts.Open, _model.OpenDiscoveries),
        HomeSection.Forgotten => new ShelfHint(Strings.Home_ForgottenHint),
        _ => new ShelfHint(Strings.Home_RadioHint),
    };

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
        var card = new EditionCard(state, today, _large, wide);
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
