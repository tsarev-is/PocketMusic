using PocketMusic.Core.Analysis.Sound;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Editions;
using PocketMusic.Library;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Home;

internal enum HomeSection { Radio, Continue, ForYou, Radar, Discoveries, Forgotten, Recent, Favorites, Artists }
internal enum SlotState { Loading, Data, Hint, Error }

internal sealed record HomeSlot(HomeSection Section, SlotState State)
{
    internal IReadOnlyList<EditionState> Editions { get; init; } = [];

    /// <summary>
    /// The lists with a place of their own on the shelf that have nothing to show now: a hint stands there, also while the shelf has no edition at all.
    /// </summary>
    internal IReadOnlyList<EditionList> Awaited { get; init; } = [];
    internal IReadOnlyList<RadioArtist> Artists { get; init; } = [];
    internal bool Skeleton { get; init; }
    internal DateOnly Today { get; init; }
}

public sealed partial class HomeViewModel
{
    private readonly HomeSlot[] _slots = Enum.GetValues<HomeSection>()
        .Select(section => new HomeSlot(section, SlotState.Loading)).ToArray();
    private readonly Dictionary<HomeSection, int> _reads = [];
    private readonly EditionStore? _editions;
    private readonly AffinityStore? _affinities;
    private readonly EditionTimer? _timer;
    private readonly SoundModelInstaller? _soundModel;
    internal HomeArtwork? Artwork { get; }
    internal TimeProvider Clock { get; }
    internal bool HasSurfaces => _editions is not null;
    internal IReadOnlyList<HomeSlot> Slots => _slots;
    internal HomeSlot Slot(HomeSection section) => _slots[(int)section];
    internal LibraryActions? Library => _library;
    internal async Task<IReadOnlyList<long>> CoversAsync(long issue)
    {
        try { return await _editions!.CoversAsync(issue); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Could not read edition covers.");
            return [];
        }
    }

    private void Publish(HomeSlot slot)
    {
        var before = Slot(slot.Section);
        if (before.State == slot.State && before.Today == slot.Today && before.Skeleton == slot.Skeleton &&
            before.Editions.SequenceEqual(slot.Editions) && before.Awaited.SequenceEqual(slot.Awaited) && before.Artists.SequenceEqual(slot.Artists)) return;

        _slots[(int)slot.Section] = slot;
        OnPropertyChanged(nameof(Slots));
    }

    private void UpdateCollectionSlots()
    {
        void Update(HomeSection section, bool pending, bool present) =>
            Publish(new(section, pending ? _readFailed ? SlotState.Error : SlotState.Loading : present ? SlotState.Data : SlotState.Hint));
        Update(HomeSection.Continue, Snapshot.ContinuePending, HasContinue);
        Update(HomeSection.Recent, Snapshot.RecentPending, HasRecent);
        Update(HomeSection.Favorites, !IsLoaded, HasFavorites);
    }

    internal void StartSurfaces()
    {
        if (_editions is null) return;
        _editions.Changed += EditionsChanged;
        if (_soundModel is { MayDownload: false }) _soundModel.Changed += EditionsChanged;
        if (Recommendations is not null) Recommendations.Reactions.Changed += TasteChanged;
        _timer?.Start();
        ReloadEditions();
        _ = LoadArtistsAsync();
    }

    internal void StopSurfaces()
    {
        if (_editions is not null) _editions.Changed -= EditionsChanged;
        if (_soundModel is { MayDownload: false }) _soundModel.Changed -= EditionsChanged;
        if (Recommendations is not null) Recommendations.Reactions.Changed -= TasteChanged;
        _timer?.Stop();
    }

    private void TasteChanged() => UiThread.Post(() => _ = LoadArtistsAsync());

    private void EditionsChanged() => UiThread.Post(ReloadEditions);

    private void ReloadEditions()
    {
        foreach (var section in new[] { HomeSection.ForYou, HomeSection.Radar, HomeSection.Discoveries, HomeSection.Forgotten })
            _ = ReadSectionAsync(section);
    }

    internal async Task ReadSectionAsync(HomeSection section)
    {
        if (_editions is null) return;
        EditionList[] lists = section switch
        {
            HomeSection.ForYou => [EditionCatalog.Mix, EditionCatalog.OnRepeat, EditionCatalog.FavoritesMix, EditionCatalog.WeeklyMood, EditionCatalog.RightNow],
            HomeSection.Radar => [EditionCatalog.ReleaseRadar],
            HomeSection.Discoveries => [EditionCatalog.Discoveries],
            HomeSection.Forgotten => [EditionCatalog.ForgottenFavorites],
            _ => throw new ArgumentOutOfRangeException(nameof(section)),
        };

        var version = _reads[section] = _reads.GetValueOrDefault(section) + 1;
        if (Slot(section).State == SlotState.Error) Publish(new(section, SlotState.Loading));
        try
        {
            var result = await new DelayedLoading(Clock).RunAsync(ReadAsync(), show =>
            {
                if (show && version == _reads[section] && Slot(section).State == SlotState.Loading)
                    Publish(new(section, SlotState.Loading) { Skeleton = true });
            });
            if (version == _reads[section]) Publish(result);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Could not read Home section {Section}.", section);
            if (version == _reads[section]) Publish(new(section, SlotState.Error));
        }

        async Task<HomeSlot> ReadAsync()
        {
            var cards = new List<EditionState>();
            foreach (var list in lists)
                cards.AddRange((await _editions.HomeAsync(list).ConfigureAwait(false)).Where(state => state.IssueId.HasValue));
            return new(section, cards.Count == 0 ? SlotState.Hint : SlotState.Data)
            {
                Editions = cards,
                Awaited = lists.Where(list => (list == EditionCatalog.RightNow || list == EditionCatalog.WeeklyMood && _soundModel?.IsOffered == true)
                    && cards.All(card => card.List != list)).ToArray(),
                Today = DateOnly.FromDateTime(Clock.GetLocalNow().DateTime),
            };
        }
    }

    private async Task LoadArtistsAsync()
    {
        if (_editions is null) return;
        var version = _reads[HomeSection.Artists] = _reads.GetValueOrDefault(HomeSection.Artists) + 1;
        IReadOnlyList<RadioArtist> artists = [];
        try
        {
            if (_affinities is not null) artists = await new DelayedLoading(Clock).RunAsync(_affinities.RadioArtistsAsync(), show =>
            {
                if (!show || version != _reads[HomeSection.Artists]) return;
                foreach (var section in new[] { HomeSection.Radio, HomeSection.Artists })
                    if (Slot(section).State == SlotState.Loading) Publish(new(section, SlotState.Loading) { Skeleton = true });
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Could not read the artists for radio.");
        }

        if (version != _reads[HomeSection.Artists]) return;
        Publish(new(HomeSection.Radio, SlotState.Data) { Artists = artists });
        Publish(new(HomeSection.Artists, artists.Count == 0 ? SlotState.Hint : SlotState.Data) { Artists = artists });
    }

    internal void OpenArtists()
    {
        if (_library?.Shell is not { } shell) return;
        var library = shell.Tabs.First(tab => tab.Id == TabId.Library);
        library.Stack.PopToRoot();
        (library.Stack.Root.ViewModel as LibraryScreenModel)?.ShowSection(Section.Artists);
        shell.SelectTab(TabId.Library);
    }

    internal void OpenDiscoveries() => _navigator.Open(new EditionRef(EditionCatalog.Discoveries.Generator));
    internal void OpenShelf(HomeSection section) => _navigator.Open(section switch
    {
        HomeSection.ForYou => new EditionsRef(),
        HomeSection.Radar => new EditionRef(EditionCatalog.ReleaseRadar.Generator),
        HomeSection.Discoveries => new EditionRef(EditionCatalog.Discoveries.Generator),
        HomeSection.Forgotten => new EditionRef(EditionCatalog.ForgottenFavorites.Generator),
        _ => throw new ArgumentOutOfRangeException(nameof(section)),
    });
    internal void OpenList(EditionList list) => _navigator.Open(new EditionRef(list.Generator));
    internal void OpenEdition(EditionState card) =>
        _navigator.Open(new EditionRef(card.List.Generator, card.Slot, card.IssueId) { FromHome = true });
    internal void OpenRadio(MyRadioRef target) => _navigator.Open(target);

    /// <summary>
    /// The page of «Моё радио», named after the artists it starts from.
    /// </summary>
    internal static MyRadioRef RadioPage(IReadOnlyList<RadioArtist> artists) =>
        new(artists.ElementAtOrDefault(0)?.Name, artists.ElementAtOrDefault(1)?.Name);

    /// <summary>
    /// The page a tile of «Продолжить» opens; <see langword="null"/> when its object has none: the queue and the radio of a track only play.
    /// </summary>
    internal NavRef? PageOf(ContinueItem item)
    {
        NavRef? page = item.ObjectType switch
        {
            ResumeObjectType.Album or ResumeObjectType.AlbumRadio => new AlbumRef(item.ObjectId),
            ResumeObjectType.Playlist or ResumeObjectType.PlaylistRadio => new PlaylistRef(item.ObjectId),
            // The very issue that played, also when a newer one is out.
            ResumeObjectType.Edition when item.GeneratedList is { } list => new EditionRef(list.Generator, item.GeneratedSlot, item.ObjectId),
            ResumeObjectType.ArtistRadio => new ArtistRef(item.ObjectId),
            ResumeObjectType.MyRadio => RadioPage(Slot(HomeSection.Radio).Artists),
            _ => null,
        };
        return page is not null && _navigator.CanOpen(page) ? page : null;
    }

    internal Task OpenContinueAsync(ContinueItem item)
    {
        if (PageOf(item) is not { } page) return ResumeAsync(item);
        _navigator.Open(page);
        return Task.CompletedTask;
    }

    internal void StartRadio() => _library?.Radio?.StartMine();
    internal void OpenArtist(RadioArtist artist) => _navigator.Open(new ArtistRef(artist.Id));
    internal void PlayArtist(RadioArtist artist)
    {
        if (_library?.Radio is { } radio)
            radio.Run(() => radio.StartAsync(new(RadioSeedKind.Artist, artist.Id), EditionTexts.RadioOf(artist.Name)));
    }

    internal void ActOnEdition(long issue, bool shuffle = false, bool save = false) => _library?.Run(async () =>
    {
        var choice = save ? null : _library.Choose();
        var edition = await _editions!.OpenAsync(issue);
        if (save && await EditionViewModel.SaveAsync(edition, _library.Playlists) is { } playlist)
        {
            _library.Messages.Show(new(EditionViewModel.SavedText(edition), ActionLabel: EditionTexts.Open, Action: () => _library.Open(new PlaylistRef(playlist))));
        }
        else if (!save && await EditionViewModel.QueueAsync(edition, null, shuffle, Recommendations?.Exposures, _library.Network?.Refusal ?? Core.NetworkTracks.NetworkTrackRefusal.Off, _library.Network) is { } queue)
        {
            await _library.PlayQueueAsync(queue with { Choice = choice });
            await _editions.MarkSeenAsync(issue);
        }
        else _library.Messages.Show(new(EditionTexts.NothingToPlay));
    });
}
