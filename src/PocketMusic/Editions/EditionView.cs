using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Health;
using PocketMusic.Library;
using PocketMusic.NetworkTracks;
using PocketMusic.Player;
using PocketMusic.Recommendations;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Editions;

/// <summary>
/// The page of an edition: its tracks with their reasons, the buttons of the whole list, and under «Открытия недели» what can be
/// downloaded.
/// </summary>
public sealed class EditionView : UserControl
{
    private readonly EditionViewModel _model;
    private readonly LibraryActions _actions;
    private readonly IHealthNavigation? _find;
    private readonly RowWatcher _watcher;
    private readonly KeptRowsList _list;
    private readonly SharedCovers _covers;
    private readonly EmptyState _error;
    private bool _canResume;

    /// <summary>
    /// Creates the page.
    /// </summary>
    /// <param name="model">
    /// The edition.
    /// </param>
    /// <param name="actions">
    /// The playback, the menus and the covers of the library.
    /// </param>
    /// <param name="find">
    /// Opens the search for a copy of a missing file.
    /// </param>
    public EditionView(EditionViewModel model, LibraryActions actions, IHealthNavigation? find = null)
    {
        _model = model;
        _actions = actions;
        _find = find;
        _list = new KeptRowsList(item => item is TrackItem or OfferItem)
        {
            Name = "EditionRows", ItemsSource = model.Items,
            ItemTemplate = new FuncDataTemplate<EditionItem>((item, _) => item is null ? null : Row(item)),
        };
        _covers = new(_list, actions.Artwork);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _error = new ErrorState(EditionTexts.Failed, Strings.Editions_ReadFailed, "", new RelayCommand(model.Refresh)) { Name = "EditionFailed", IsVisible = false };
        var page = (Panel)SettingsLayout.PageWithContent(model.Title, new Panel { Children = { _list, _error.InPage() } });
        Content = page;
        // A page opened before its edition is read may learn the number of its mix only then.
        var title = page.Children.OfType<RootHeader>().Single().Title;
        _watcher = new RowWatcher(this, model, () => actions.Shell, model.Clock, OnScreen, Shown);
        _list.AddHandler(ScrollViewer.ScrollChangedEvent, (_, e) =>
        {
            _watcher.Watch();
            // The large title beside the picture names the page until it is scrolled away.
            if (!HostFeatures.Current.IsPhone && e.Source is ScrollViewer scroll) title.Opacity = scroll.Offset.Y > 100 ? 1 : 0;
        });
        ViewLifetime.Observe(this, model, _ =>
        {
            title.Text = model.Title;
            _error.IsVisible = model.Failed;
            _list.IsVisible = !model.Failed;
            _watcher.Watch();
        });
        ViewLifetime.While(this, model.Activate, model.Deactivate);
    }

    internal RowWatcher Watcher => _watcher;

    /// <summary>
    /// The last reading of the edition, for the tests.
    /// </summary>
    internal Task Pending => _model.Pending;

    private Control Row(EditionItem item) => item switch
    {
        HeaderItem header => Header(header),
        TrackItem { Row.NetworkId: not null } track => NetworkTrack(track),
        TrackItem track => Track(track.Row),
        OfferItem offer => Offer(offer),
        SkeletonItem => Placeholder(),
        HintItem hint => Hint(hint),
        HeadingItem heading => Heading(heading.Text),
        NoteItem note => Note(note.Text),
        _ => new Panel(),
    };

    private Control Header(HeaderItem item)
    {
        var header = new StackPanel { Name = "EditionHeader", Margin = new Thickness(16, 0, 16, 8), Spacing = 8 };
        if (!HostFeatures.Current.IsPhone)
        {
            var heading = Ui.Text(_model.Title, "Display", 2);
            AutomationProperties.SetHeadingLevel(heading, 1);
            header.Children.Add(heading);
        }

        if (item.HasSubtitle)
        {
            var subtitle = Ui.Text(item.Subtitle!, "Body", 2);
            subtitle.Name = "EditionSubtitle";
            header.Children.Add(subtitle);
        }

        var info = Ui.Paragraph(item.Info, "Subhead");
        info.Name = "EditionInfo";
        info.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        AutomationProperties.SetName(info, item.Loading ? EditionTexts.Loading : item.Info.Trim());
        info.Opacity = item.Loading ? 0 : 1;
        header.Children.Add(info);
        var stacked = TopLevel.GetTopLevel(this) is not null && this.TryFindResource("Font.Scale", out var scale) && scale is >= 1.5;
        var playback = PlaybackButtons.Create(stacked, shuffle => Play(null, shuffle));
        playback.IsEnabled = item.CanPlay;
        header.Children.Add(playback);
        var save = Ui.Button(EditionTexts.Save, Save, "link");
        save.Name = "EditionSave";
        save.IsEnabled = item.CanSave;
        var previous = Ui.Button(EditionTexts.Previous, OpenPrevious, "link");
        previous.Name = "EditionPrevious";
        previous.IsVisible = item.HasPrevious;
        var resume = Ui.Button(Strings.LibContinue, Resume, "link");
        resume.Name = "EditionContinue";
        resume.IsVisible = _canResume;
        if (_model.Edition is { } edition) _actions.Run(async () => resume.IsVisible = _canResume = await CanResumeAsync(edition));
        header.Children.Add(new WrapPanel { ItemSpacing = 16, Children = { resume, save, previous } });
        if (HostFeatures.Current.IsPhone)
            return header;

        PlaybackButtons.KeepToLabels(playback, true);
        header.Name = null;
        header.Margin = default;
        var picture = new Artwork(200, 12);
        picture.Placeholder.Text = Icons.GraphicEq;
        if (_model.Edition is { } shown && Ui.Service<Home.HomeArtwork>() is { } art && Ui.Service<EditionStore>() is { } editions)
            Home.HomeArtwork.Bind(picture, async () => await art.LoadAsync(await editions.CoversAsync(shown.Id), RadioCard.Tint, shown.Id), bitmap => picture.Source = bitmap);
        var beside = new PictureHeading(picture) { Name = "EditionHeader", Margin = new Thickness(16, 8, 16, 20) };
        beside.Details.Children.Add(header);
        return beside;
    }

    // As on the page of an album: «Играть» starts from the first track, «Продолжить» from where this issue stopped.
    // Without a track of the collection that may begin there is nothing to continue.
    private async Task<bool> CanResumeAsync(Edition edition) =>
        edition.Rows.Any(row => row is { TrackId: > 0, Playable: true, PassedOver: false }) &&
        await _actions.Resume.GetPlaceAsync(new(ResumeObjectType.Edition, edition.Id)) is not null;

    private void Resume()
    {
        if (_model.Edition is { } edition) _actions.Run(() => _actions.ResumeAsync(new(ResumeObjectType.Edition, edition.Id)));
    }

    private TrackRow Track(EditionRow row)
    {
        var id = row.TrackId!.Value;
        var surface = _model.List.Generator;
        var track = new TrackRow
        {
            Name = "EditionTrack", Tag = row, TrackId = id, ArtworkFallback = ArtworkPlaceholders.ForTrack(id, null),
            Model = new(row.Title, row.Artist, row.Album ?? string.Empty, TimeSpan.FromMilliseconds(row.DurationMs), UnavailableReason: row.Playable ? null : Strings.FileMissing) { Disliked = SaidOf(row), Excluded = row.Excluded },
        };
        track.PlayRequested += () => Play(row.Position, false);
        void Menu() => _actions.ShowTrackMenu(id, surface, _actions.WhyItem(id, row.Reason, surface, track));
        track.MenuRequested += Menu;
        track.HoldRequested += Menu;
        track.QueueAtEndRequested += () => _actions.Run(() => _actions.AppendFromSwipeAsync(id));
        if (!row.Playable)
        {
            if (_find is { } find)
            {
                track.SetInlineAction(EditionTexts.FindCopy, () => find.FindCopy($"{row.Artist} {row.Title}".Trim()));
            }
        }
        else if (HostFeatures.Current.IsPhone && row.Reason is { } reason && _actions.Recommendations is { } recommendations)
        {
            track.SetInlineAction(RecommendationTexts.WhyTitle, () =>
            {
                if (_actions.Sheets is { } host)
                {
                    recommendations.Run(() => recommendations.ShowWhyAsync(host, id, reason, surface, track, _actions.Open));
                }
            }, Icons.Info);
        }

        _covers.Show(track, row.Cover, image => track.ArtworkSource = image);
        return track;
    }

    private static string? SaidOf(EditionRow row) => row.Excluded ? RecommendationTexts.ExcludedMark : row.Disliked ? RecommendationTexts.Disliked : null;

    // A track outside the collection: the mark of the network, ♥ and «Скачать»; without a network it is grey and its menu still opens.
    private TrackRow NetworkTrack(TrackItem item)
    {
        var (row, id, surface) = (item.Row, item.Row.TrackId!.Value, _model.List.Generator);
        var track = new TrackRow
        {
            Name = "EditionTrack", Tag = row, TrackId = id, ArtworkFallback = ArtworkPlaceholders.ForTrack(id, null),
            Model = new(row.Title, row.Artist, string.Empty, TimeSpan.FromMilliseconds(row.DurationMs), UnavailableReason: NetworkTrackTexts.Refusal(item.Refusal)) { FromNetwork = true, Disliked = SaidOf(row), Excluded = row.Excluded },
        };
        void Menu()
        {
            if (_model.Network is { } network && _actions.Sheets is { } host)
            {
                _actions.Run(() => network.ShowMenuAsync(host, id, surface, row.Reason, track));
            }
        }

        track.PlayRequested += () => Play(row.Position, false);
        track.MenuRequested += Menu;
        track.HoldRequested += Menu;
        track.QueueAtEndRequested += () => _actions.Run(() => _actions.AppendFromSwipeAsync(id));
        if (_model.Network is { } actions)
        {
            // The address is asked for as the finger comes down: the press that follows finds it.
            track.Touched += () => actions.Intend(id);
            track.SetInlineControl(new NetworkTrackButtons(actions, id, row.Title, surface));
        }

        _covers.Show(track, row.Cover, image => track.ArtworkSource = image);
        return track;
    }

    private ItemRow Offer(OfferItem item)
    {
        var (offer, actions, surface) = (item.Offer, _model.Offers, _model.List.Generator);
        var art = new Artwork(48, offer.Title is null ? 24 : 6)
        {
            Opacity = 0.5, Fallback = offer.Title is { } title ? ArtworkPlaceholders.ForNetworkRelease(offer.Artist, title, null)
                : ArtworkPlaceholders.ForArtist(offer.Artist, offer.ArtistMbid),
        };
        var face = ItemRow.ArtworkAndLabels(art, item.Title, item.Detail, item.Status);
        var buttons = new WrapPanel { Margin = new Thickness(64, 0, 4, 4) };
        void Add(string name, string label, Action act)
        {
            var button = Ui.Button(label, act);
            button.Name = name;
            button.IsEnabled = !item.Busy;
            AutomationProperties.SetName(button, label + ": " + item.Title);
            buttons.Children.Add(button);
        }

        // What the owner refused keeps its row in the edition, but asks for nothing more.
        if (actions is not null && !item.Refused)
        {
            Add("OfferPreview", EditionTexts.Preview, () => actions.Preview(offer));
            if (offer.Title is null)
            {
                Add("OfferDiscography", EditionTexts.Discography, () => actions.Open(offer));
            }
            else if (item.State != OfferStatus.Queued || item.Status is null)
            {
                Add("OfferDownload", item.Key.StartsWith("row.", StringComparison.Ordinal) ? EditionTexts.DownloadRelease : EditionTexts.Download,
                    () => actions.Download(offer, item.ListId, surface));
            }

            if (item.State == OfferStatus.Offered)
            {
                Add("OfferWish", EditionTexts.Wish, () => actions.Wish(offer));
            }

            if (item.State != OfferStatus.Queued || item.Status is null)
            {
                Add("OfferRefuse", EditionTexts.Refuse, () => actions.Refuse(offer));
            }
        }

        var name = string.Join(", ", new[] { item.Title, item.Detail, EditionTexts.NotInCollection, item.Status }.Where(part => !string.IsNullOrEmpty(part)).Distinct());
        void ShowMenu()
        {
            if (_actions.Sheets is { } host)
                actions?.ShowReleaseMenu(offer, host, _actions.Shell);
        }
        var more = actions is not null && offer.Title is not null && !item.Refused
            ? Ui.IconButton(Icons.MoreVert, ShellTexts.More, ShowMenu)
            : null;
        var row = new ItemRow(name, () => actions?.Open(offer), face, more, buttons) { Name = "EditionOffer", Tag = item };
        if (more is not null)
            row.Surface.MenuRequested += ShowMenu;
        return row;
    }

    // As high as the row that takes its place: the gap between two skeletons is inside.
    private static Panel Placeholder()
    {
        var row = new Panel { Name = "EditionSkeleton", Children = { new Skeleton { Margin = new Thickness(16, 4) } } };
        row.Role(HeightProperty, "Size.TrackRow");
        return row;
    }

    private EmptyState Hint(HintItem item) => item.HasPrevious
        ? new EmptyState(Icons.MusicNote, item.Title, item.Text, EditionTexts.Previous, new RelayCommand(OpenPrevious)) { Name = "EditionHint", Margin = new Thickness(24, 32) }
        : new EmptyState(Icons.MusicNote, item.Title, item.Text) { Name = "EditionHint", Margin = new Thickness(24, 32) };

    private static TextBlock Heading(string text)
    {
        var heading = SettingsLayout.Heading(text, "Title2", 2);
        heading.Name = "ShelfHeading";
        heading.Margin = new Thickness(16, 20, 16, 4);
        return heading;
    }

    private static TextBlock Note(string text)
    {
        var note = Ui.Paragraph(text, "Body");
        note.Name = "ShelfNote";
        note.Margin = new Thickness(16, 8);
        note.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        return note;
    }

    private void Play(int? position, bool shuffle) => _actions.Run(async () =>
    {
        var choice = _actions.Choose();
        if (await EditionViewModel.QueueAsync(_model.Edition, position, shuffle, _actions.Recommendations?.Exposures, _model.Refusal, _model.Network) is { } queue)
        {
            await _actions.PlayQueueAsync(queue with { Choice = choice });
        }
    });

    private void Save() => _actions.Run(async () =>
    {
        if (await EditionViewModel.SaveAsync(_model.Edition, _actions.Playlists) is { } playlist)
        {
            _actions.Messages.Show(new(EditionViewModel.SavedText(_model.Edition), ActionLabel: EditionTexts.Open, Action: () => _actions.Open(new PlaylistRef(playlist))));
        }
    });

    private void OpenPrevious()
    {
        if (_model.Previous is { } issue)
        {
            _actions.Open(new EditionRef(_model.List.Generator, _model.Slot, issue));
        }
    }

    // The numbers of the offers lie below those of the tracks of the network, which are negative too.
    private const long Offers = long.MinValue / 2;

    // A track counts by its number, an offer by its own among the lowest.
    private List<long> OnScreen()
    {
        var rows = new List<long>();
        if (_list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is not { } scroll)
        {
            return rows;
        }

        foreach (var row in _list.GetVisualDescendants().OfType<Control>())
        {
            long? id = row switch
            {
                TrackRow { Tag: EditionRow { TrackId: { } track } } => track,
                ItemRow { Tag: OfferItem offer } => Offers - offer.Offer.Id,
                _ => null,
            };
            if (id is { } shown && row.IsEffectivelyVisible && row.TranslatePoint(default, scroll) is { } top &&
                top.Y + row.Bounds.Height / 2 is var middle && middle >= 0 && middle <= scroll.Viewport.Height)
            {
                rows.Add(shown);
            }
        }

        return rows;
    }

    private void Shown(IReadOnlyCollection<long> rows)
    {
        if (_actions.Recommendations is { } recommendations && _model.Edition?.PlaylistId is { } playlist && rows.Where(id => id > Offers).ToArray() is { Length: > 0 } tracks)
        {
            recommendations.Run(() => recommendations.Exposures.ShownAsync(playlist, tracks));
        }

        if (_model.Offers is { } offers && rows.Where(id => id < Offers).Select(id => Offers - id).ToArray() is { Length: > 0 } outside)
        {
            foreach (var list in _model.OffersOf(outside).ToArray())
            {
                _actions.Run(() => offers.Offers.ShownAsync(list.Key, _model.List.Generator, list.ToArray()));
            }
        }
    }
}
