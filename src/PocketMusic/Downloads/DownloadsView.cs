using PocketMusic.Player;
using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Text;
using PocketMusic.Settings;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.DesignSystem;
using PocketMusic.Discography;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Downloads;

/// <summary>
/// The page «Загрузки»: the segments, the banner after «Стоп», the header actions and the list of sections with their rows.
/// </summary>
public sealed class DownloadsView : Grid
{
    private readonly DownloadsViewModel _model;
    private readonly ScrollViewer _scroll = new() { Name = "DownloadsScroll" };
    private readonly ItemsControl _list;
    private readonly Button _downloadsSegment;
    private readonly Button _wishlistSegment;
    private readonly Border _banner;
    private readonly StackPanel _toolbar;
    private readonly Button _pauseAll;
    private readonly Button _resumeAll;
    private readonly SettingsRow _wifiOnly;
    private readonly EmptyState _empty;
    private readonly EmptyState _wishlistEmpty;
    private readonly Control? _recheck;
    private readonly Control? _qualityPrompt;
    private readonly SharedCovers? _offerCovers;
    private readonly ItemsControl _wishlist;
    private readonly WrapPanel _wishlistActions;
    private readonly Button _findAll;
    private readonly Button _downloadAll;

    /// <summary>
    /// Creates the view.
    /// </summary>
    /// <param name="model">
    /// The model of «Загрузки».
    /// </param>
    public DownloadsView(DownloadsViewModel model)
    {
        _model = model;
        Name = "Downloads";
        DataContext = model;
        RowDefinitions = new RowDefinitions("Auto,*");

        var header = new StackPanel { Spacing = 8 };
        var back = Ui.IconButton(Icons.ArrowBack, Strings.LibBack, () => this.FindAncestorOfType<ShellView>()?.HandleBack());
        back.Name = "DownloadsBack";
        header.Children.Add(new RootHeader(DownloadTexts.Downloads, "RootHeader", back: back));
        _downloadsSegment = Ui.Segment(DownloadTexts.Downloads, "SegmentDownloads", () => model.SelectSegment(DownloadSegment.Downloads));
        _wishlistSegment = Ui.Segment(DownloadTexts.Wishlist, "SegmentWishlist", () => model.SelectSegment(DownloadSegment.Wishlist));
        var segments = new UniformGrid { Columns = 2, ColumnSpacing = 8, Margin = new Thickness(16, 0), Children = { _downloadsSegment, _wishlistSegment } };
        header.Children.Add(WideLayout.Limit(segments, 480));

        // «Продолжить все» under it takes the downloads up again: one button for that, not two.
        var bannerText = Ui.Text(DownloadTexts.StoppedBanner, "Body", 2);
        _banner = new Border { Name = "StopBanner", Child = bannerText, Padding = new Thickness(16, 12), Margin = new Thickness(16, 0), CornerRadius = new CornerRadius(12) };
        _banner.Role(Border.BackgroundProperty, "Surface2");
        AutomationProperties.SetLiveSetting(_banner, AutomationLiveSetting.Polite);
        header.Children.Add(_banner);

        _pauseAll = Ui.Button(DownloadTexts.PauseAll, () => _ = model.PauseAllAsync(), "secondary");
        _pauseAll.Name = "PauseAllButton";
        _resumeAll = Ui.Button(DownloadTexts.ResumeAll, () => _ = model.ResumeAllAsync(), "secondary");
        _resumeAll.Name = "ResumeAllButton";
        // Both stand side by side while some downloads run and others are paused: no need to resume them one by one.
        var allButtons = new WrapPanel { ItemSpacing = 8, Children = { _pauseAll, _resumeAll } };
        _wifiOnly = new SettingsRow(DownloadTexts.WifiOnly, Strings.SettingsSwitch, () => _ = model.ToggleWifiOnlyAsync(), Strings.SettingsOn, Strings.SettingsOff)
        {
            Name = "WifiOnlyRow", IsVisible = HostFeatures.Current.IsPhone,
        };
        _toolbar = new StackPanel { Name = "DownloadsToolbar", Margin = new Thickness(16, 0), Children = { allButtons, _wifiOnly } };
        header.Children.Add(_toolbar);
        this.Place(header, 0);

        _empty = new EmptyState(Icons.Download, DownloadTexts.EmptyTitle, DownloadTexts.EmptyText, DownloadTexts.FindMusic,
            new RelayCommand(model.FindMusic))
        {
            Name = "DownloadsEmpty",
            Margin = new Thickness(24, 48),
        };
        foreach (var button in _empty.Children.OfType<Button>())
        {
            button.Name = "FindMusicButton";
            button.HorizontalAlignment = HorizontalAlignment.Center;
            AutomationProperties.SetName(button, DownloadTexts.FindMusic);
        }

        _wishlistEmpty = new EmptyState(Icons.Favorite, DownloadTexts.WishlistEmptyTitle, DownloadTexts.WishlistEmptyText,
            DownloadTexts.FindMusic, new RelayCommand(model.FindMusic))
        {
            Name = "WishlistEmpty",
            Margin = new Thickness(24, 48),
        };

        // A flat list of section headers and rows, realized only where it is seen: an open playlist of hundreds of tracks
        // costs the rows on screen, and a change of one row replaces only that part of the list.
        _list = new ReboundRows<DownloadRowModel, DownloadRowView>(() => new DownloadRowView(), (view, row) => view.Show(row))
        {
            Name = "DownloadList",
            ItemsSource = model.Items,
            ItemTemplate = new FuncDataTemplate<object>((item, _) => item switch
            {
                DownloadSectionHeader header => SectionHeader(header),
                DownloadsViewModel.ReviewHeading => Heading(FileSwapTexts.ReviewHeading),
                DownloadsViewModel.OffersHeading => Heading(AlbumQualityTexts.Found),
                DownloadsViewModel.ReplacedHeading => Heading(AlbumQualityTexts.Replaced),
                DownloadsViewModel.ComparingCopy => new SettingsRow(FileSwapTexts.Comparing) { Margin = new Thickness(16, 0) },
                FileSwapReview review => ReviewRow(review),
                DownloadsViewModel.ReplacingCopy copy => new SettingsRow(copy.Title)
                {
                    Margin = new Thickness(16, 0), Description = Strings.Downloads_ReplacingFile,
                },
                PocketMusic.Core.Upgrades.MarkFind find => FindRow(find),
                QualityOffer offer => OfferRow(offer),
                AutoReplaced replaced => ReplacedRow(replaced),
                _ => new Control(),
            }, supportsRecycling: false),
        };
        var interaction = new PointerInteraction(_list);
        interaction.Ended += model.ResumeUpdates;
        ViewLifetime.While(this, () => model.Interactions.Add(interaction), () =>
        {
            model.Interactions.Remove(interaction);
            model.ResumeUpdates();
            model.RowCovers.ReleaseResting();
        });
        var content = new StackPanel { Children = { _list, _empty }, Margin = new Thickness(0, 0, 0, 24) };
        // Both are the work of a night, which only the phone does.
        if (model.AlbumQuality is { } quality && HostFeatures.Current.IsPhone)
            content.Children.Insert(0, _qualityPrompt = new Panel { Children = { Upgrades.AlbumQualityControls.Prompt(quality) } });
        if (model.Covers is { } covers)
            _offerCovers = new SharedCovers(_list, covers);
        if (model.Recheck is { } recheck && HostFeatures.Current.IsPhone)
            content.Children.Add(_recheck = WishlistRecheckControls.Header(recheck));
        _findAll = Ui.Button(Strings.Wishlist_FindAll, () => _ = model.FindAllWishlistAsync(), "secondary");
        _downloadAll = Ui.Button(Strings.Wishlist_DownloadAll, () => _ = DownloadAllWishedAsync(), "secondary");
        _wishlistActions = new WrapPanel { Name = "WishlistActions", Margin = new Thickness(16, 0), ItemSpacing = 8, Children = { _findAll, _downloadAll } };
        // As the list of the downloads: only the rows in sight exist, and a nightly check of one wish changes its row alone.
        _wishlist = new ReboundRows<WishRow, WishRowView>(() => new WishRowView(row => _ = _model.FindWishlistAsync(row.Item), row => OpenWishlistMenu(row.Item)),
            (view, row) => view.Show(row))
        {
            Name = "WishlistList",
            ItemsSource = model.WishRows,
        };
        content.Children.Add(_wishlistEmpty);
        content.Children.Add(_wishlistActions);
        content.Children.Add(_wishlist);
        _scroll.Content = content;
        this.Place(_scroll, 0, 1);

        ViewLifetime.Observe(this, model, OnModelChanged);
        ViewLifetime.While(this, Subscribe, Unsubscribe);
        // Coming back to the list (from the storage page after «Освободить место», for example) ends the waits whose cause is gone.
        AttachedToVisualTree += (_, _) => _ = model.ActivatedAsync();
    }

    /// <summary>
    /// Gets the scroller of the root.
    /// </summary>
    public ScrollViewer Scroller => _scroll;

    // The page can be open in two tabs over the one model: only the one on the screen answers it with a sheet.
    private SheetHost? Sheets => IsEffectivelyVisible ? this.FindAncestorOfType<SheetHost>() : null;

    // After the layout: a page just opened has no rows yet, and only now it is known which page is on the screen.
    private void Reveal() => Dispatcher.UIThread.Post(() =>
    {
        if (IsEffectivelyVisible && _model.TakeRowToReveal() is { } row)
        {
            _list.ScrollIntoView(row);
        }
    }, DispatcherPriority.Loaded);

    private void Subscribe()
    {
        _model.RevealRequested += Reveal;
        _model.ChoiceRequested += OpenChoice;
        _model.CancelConfirmationRequested += OpenCancel;
        _model.DetailsRequested += OpenDetails;
        _model.ReviewRequested += OpenRequestedReview;
        Reveal();
    }

    private void Unsubscribe()
    {
        _model.RevealRequested -= Reveal;
        _model.ChoiceRequested -= OpenChoice;
        _model.CancelConfirmationRequested -= OpenCancel;
        _model.DetailsRequested -= OpenDetails;
        _model.ReviewRequested -= OpenRequestedReview;
    }

    private void OnModelChanged(string? property)
    {
        var downloads = _model.IsDownloadsSegment;
        Ui.SelectSegment(_downloadsSegment, downloads);
        Ui.SelectSegment(_wishlistSegment, !downloads);
        _banner.IsVisible = downloads && _model.HasStopBanner;
        _toolbar.IsVisible = downloads && !_model.IsEmpty;
        _pauseAll.IsVisible = _model.CanPauseAll;
        _resumeAll.IsVisible = _model.CanResumeAll;
        _wifiOnly.IsOn = _model.WifiOnly;
        _list.IsVisible = downloads;
        if (_qualityPrompt is not null)
            _qualityPrompt.IsVisible = downloads;
        _empty.IsVisible = downloads && _model.IsLoaded && _model.IsEmpty;
        UpdateWishlist(downloads);
    }

    private void UpdateWishlist(bool downloads)
    {
        var any = _model.WishlistItems.Count > 0;
        if (_recheck is not null)
            _recheck.IsVisible = !downloads;
        _wishlist.IsVisible = _wishlistActions.IsVisible = !downloads && any;
        _wishlistEmpty.IsVisible = !downloads && !any;
        if (downloads)
            return;
        // «искали вчера» moves on with the day.
        _model.RefreshWishRows();
        _findAll.IsEnabled = !_model.IsFindingAll;
        _downloadAll.IsEnabled = !_model.IsDownloadingAll && _model.WishlistItems.Any(i => i.SearchState == WishlistSearchState.Found);
    }

    internal static string WishlistSubtitle(WishlistItem item)
    {
        var origin = item.Origin switch
        {
            "discography" => Strings.Wishlist_FromDiscography,
            "import" => "",
            "playlist" => Strings.Wishlist_FromPlaylist,
            "subscription" => Texts.FollowTexts.WishlistOrigin,
            "radio" => Texts.RadioTexts.WishlistOrigin,
            _ => Strings.Wishlist_FromSearch,
        };
        return string.Join(" · ", new[] { item.Kind == WishlistKind.Release ? Strings.Downloads_KindAlbum : null, item.Artist, origin, item.ImportLabels }.Where(p => !string.IsNullOrEmpty(p)));
    }

    internal static PlaceholderArt Fallback(WishlistItem item) => ArtworkPlaceholders.ForAlbum(item.Artist, item.Title);

    private void OpenWishlistMenu(PocketMusic.Core.Acquisition.WishlistItem item)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host ||
            this.FindAncestorOfType<ShellView>()?.DataContext is not ShellViewModel { Snackbars: { } messages })
        {
            return;
        }

        var actions = new List<MenuAction>
        {
            new(DiscographyText.FindCopies, Icons.Search, () =>
            {
                _ = _model.FindWishlistAsync(item);
                return null;
            }),
        };
        if (item.SearchState is WishlistSearchState.Found or WishlistSearchState.NeedsChoice or WishlistSearchState.BelowTarget)
            actions.Add(new(item.SearchState == WishlistSearchState.NeedsChoice ? DownloadTexts.ChoiceTitle : PocketMusic.Search.OnlineSearchTexts.WishlistDownload,
                Icons.Download, () => { _ = DownloadWished(item, messages); return null; }));
        // An album is checked at night only for a whole copy: it has no choice of the quality.
        if (_model.Recheck is not null && item.Kind == WishlistKind.Recording)
            actions.Add(new(RecheckTexts.Mode + ": " + ModeText(item.Mode), Icons.GraphicEq, () => { OpenMode(host, item); return null; }));
        actions.Add(new(PocketMusic.Search.OnlineSearchTexts.WishlistRemove, Icons.Delete, () =>
        {
            _ = RemoveWishedAsync(item, messages);
            return null;
        }, true, true));
        host.Show(ActionMenu.Create(item.Title, item.Artist ?? "", null, [actions], host, messages, Fallback(item)));
    }

    private static string ModeText(WishlistMode mode) => mode == WishlistMode.Better ? RecheckTexts.Better : RecheckTexts.Any;

    private void OpenMode(SheetHost host, WishlistItem item)
    {
        var body = new StackPanel { Name = "WishMode" };
        foreach (var mode in new[] { WishlistMode.Any, WishlistMode.Better })
        {
            var option = new RadioButton
            {
                Content = Ui.Text(ModeText(mode), "Body", 2), IsChecked = item.Mode == mode, GroupName = "WishMode", MinHeight = 48,
                HorizontalAlignment = HorizontalAlignment.Stretch, Name = "WishMode." + mode,
            };
            option.Classes.Add("choice");
            AutomationProperties.SetName(option, ModeText(mode));
            option.Click += (_, _) =>
            {
                host.TryCloseTop();
                _ = _model.SetWishModeAsync(item, mode);
            };
            body.Children.Add(option);
        }

        host.Show(new BottomSheet(Ui.Text(RecheckTexts.Mode, "Title2", 2), body));
    }

    private async Task DownloadAllWishedAsync()
    {
        if (await _model.DownloadAllWishlistAsync() is { } summary)
            Ui.Service<SnackbarQueue>()?.Show(new SnackbarMessage(summary));
    }

    private async Task RemoveWishedAsync(WishlistItem item, SnackbarQueue messages)
    {
        if (await _model.RemoveWishlistAsync(item) is { } removed)
            messages.Show(new SnackbarMessage(Strings.Wishlist_Removed, new WishlistUndo(() => _ = _model.UndoRemoveWishlistAsync(removed))));
    }

    private sealed class WishlistUndo(Action undo) : IUndoableOperation
    {
        public void Undo() => undo();
    }

    internal static string WishlistStatus(WishlistItem item, bool finding, DateTimeOffset now, bool ownedBelow = false)
    {
        var mode = item.Mode == WishlistMode.Better ? RecheckTexts.Better + " · " : "";
        if (finding)
            return mode + Strings.Wishlist_FindingCopy;
        var n = item.CopyCount;
        var state = item.SearchState switch
        {
            WishlistSearchState.Found => Loc.Format(Loc.Plural("Wishlist.CopiesFound").Form(n), PocketMusic.Core.Text.Nouns.Copy.Count(n)),
            WishlistSearchState.NoSource => Strings.Wishlist_NoSource,
            WishlistSearchState.NeedsChoice => Strings.Wishlist_ChoiceNeeded + (n > 0 ? " · " + Loc.Count("Wishlist.Options", n) : ""),
            WishlistSearchState.Unavailable => Strings.Wishlist_SourceUnavailable,
            WishlistSearchState.BelowTarget => Strings.Wishlist_BelowTarget + (item.FoundBelowTarget is { } quality ? ": " + quality : ""),
            _ => Strings.Wishlist_NotSearched,
        };
        // What the owner can do about it stays in sight: a choice, or a source that did not answer.
        if (ownedBelow)
            state = RecheckTexts.OwnedBelow + (item.SearchState is WishlistSearchState.NeedsChoice or WishlistSearchState.Unavailable ? " · " + state : "");
        if (item.SearchState == WishlistSearchState.New && !ownedBelow || (item.SearchedAtNight ? item.RecheckedAt : item.LastSearchedAt) is not { } at)
            return mode + state;
        var date = at.ToLocalTime().Date;
        var today = now.ToLocalTime().Date;
        // The night of today is «ночью»; an earlier one is told with its date.
        var when = date == today ? item.SearchedAtNight ? "" : Strings.Wishlist_Today : date == today.AddDays(-1) ? Strings.Wishlist_Yesterday
            : date.ToString("d", PocketMusic.Core.Text.TextFormat.Current.Culture);
        return mode + state + " · " + Loc.Format(Strings.Wishlist_Searched,
            string.Join(' ', new[] { when, item.SearchedAtNight ? Strings.Wishlist_AtNight : "" }.Where(part => part.Length > 0)));
    }

    private async Task DownloadWished(PocketMusic.Core.Acquisition.WishlistItem item, SnackbarQueue messages)
    {
        if (item.Kind == WishlistKind.Release && item.SearchState == WishlistSearchState.NeedsChoice &&
            this.FindAncestorOfType<SheetHost>() is { } host)
        {
            var total = item.Edition?.Tracks.Count ?? 0;
            var choices = (await _model.AlbumWishChoicesAsync(item)).Select(edition => (
                    Line: DownloadTexts.AlbumLine(edition),
                    Sample: edition.Tracks.Where(track => track.VideoId is not null).Select(track => new DownloadCandidate(edition.Source + ":" + track.VideoId, track.Title,
                        null, null, edition.Source, track.DurationMs, null)).FirstOrDefault(),
                    Download: (Func<Task<string?>>)(() => _model.DownloadAlbumWishChoiceAsync(item, edition.Id))))
                .Concat((await _model.AlbumWishOptionsAsync(item)).Select(copy => (
                    Line: DownloadTexts.AlbumLine(copy, total),
                    Sample: copy.Matches.OrderBy(match => match.Key).Select(match => DownloadTexts.SampleOf(copy.Copy, match.Value)).FirstOrDefault(),
                    Download: (Func<Task<string?>>)(() => _model.DownloadAlbumWishOptionAsync(item, copy))))).ToList();
            if (choices.Count > 0)
            {
                var body = new StackPanel { Name = "AlbumChoices", Spacing = 4 };
                foreach (var choice in choices)
                {
                    var label = Ui.Text(choice.Line, "Body", 3);
                    label.Margin = new Thickness(12, 4);
                    var play = choice.Sample is { } sample && _model.Preview is { } preview && preview.CanPlay(sample)
                        ? Ui.IconButton(Icons.PlayArrow, DownloadTexts.Preview, () => preview.Play(sample)) : null;
                    body.Children.Add(new ItemRow(choice.Line, async () =>
                    {
                        host.TryCloseTop();
                        if (await choice.Download() is { } notice)
                            messages.Show(new SnackbarMessage(notice));
                    }, label, play));
                }

                var none = Ui.Button(DownloadTexts.NoneFits, () =>
                {
                    host.TryCloseTop();
                    _ = _model.RejectWishOptionsAsync(item);
                });
                none.Name = "NoneFitsButton";
                host.Show(new BottomSheet(PlayerSheets.Header(Strings.Wishlist_ChooseAlbumCopy), body, none));
                return;
            }
        }

        if (item is { Kind: WishlistKind.Recording, SearchState: WishlistSearchState.NeedsChoice } && this.FindAncestorOfType<SheetHost>() is { } sheets
            && await _model.WishOptionsAsync(item) is { Count: > 0 } options)
        {
            var title = item.Artist is { Length: > 0 } artist ? artist + " - " + item.Title : item.Title;
            sheets.Show(CandidateSheet.Create(sheets, title, options.Select(option => option.Candidate).ToList(), _model.Preview, async candidate =>
            {
                if (await _model.DownloadWishOptionAsync(item, options.First(option => option.Candidate == candidate)) is { } notice)
                    messages.Show(new SnackbarMessage(notice));
            }, () => _model.RejectWishOptionsAsync(item)));
            return;
        }

        if (await _model.DownloadWishlistAsync(item) is { } text)
        {
            messages.Show(new SnackbarMessage(text));
        }
    }


    private Control SectionHeader(DownloadSectionHeader header)
    {
        var title = Ui.Text(header.Title, "Title2", 2);
        title.Name = "Section." + header.Section;
        AutomationProperties.SetHeadingLevel(title, 2);
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(16, 0, 16, 0) };
        layout.Place(title, 0);
        if (header.CanClear)
        {
            var clear = Ui.Button(DownloadTexts.Clear, () => _ = _model.ClearDoneAsync(), "text");
            clear.Role(Button.ForegroundProperty, "Accent");
            clear.Name = "ClearDoneButton";
            AutomationProperties.SetName(clear, DownloadTexts.Clear);
            layout.Place(clear, 1);
        }

        return layout;
    }

    // A better copy of an album or a track: «Заменить» downloads the copy the check found. Without one, or when its peer is offline, it opens the
    // sheet that looks for another copy, so the press always leads on; the row says that the copy it names could not be had.
    private ItemRow OfferRow(QualityOffer offer)
    {
        // The names of the album offers are as before; a track carries its kind.
        var (id, rowName, placeholder) = offer switch
        {
            AlbumQualityOffer album => (album.ReleaseId.ToString(System.Globalization.CultureInfo.InvariantCulture), "AlbumOffer.",
                ArtworkPlaceholders.ForRelease(album.ReleaseId)),
            TrackQualityOffer track => ("Track" + track.TrackId.ToString(System.Globalization.CultureInfo.InvariantCulture), "TrackOffer.",
                ArtworkPlaceholders.ForTrack(track.TrackId, track.ReleaseId)),
            _ => ("", "Offer.", ArtworkPlaceholders.ForRelease(0)),
        };
        var art = new Artwork(48, 8) { Fallback = placeholder, VerticalAlignment = VerticalAlignment.Center };
        var detail = AlbumQualityTexts.Offer(offer);
        var artist = Ui.Text(offer.Artist, "Subhead");
        var quality = Ui.Text(detail, "Caption", 3);
        var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Ui.Text(offer.Title, "Body", 2), artist, quality } };
        if (offer.Unavailable)
        {
            var unavailable = Ui.Text(AlbumQualityTexts.Unavailable, "Caption", 4);
            unavailable.Name = "OfferUnavailable." + id;
            lines.Children.Add(unavailable);
        }

        foreach (var text in lines.Children.OfType<TextBlock>().Skip(1))
            text.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var face = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, Margin = new Thickness(16, 8, 16, 0) };
        face.Place(art, 0);
        face.Place(lines, 1);

        Button? replace = null;
        replace = Ui.Button(FileSwapTexts.Replace, () => _ = ReplaceOfferAsync(offer, replace!), "secondary");
        replace.Name = "OfferReplace." + id;
        AutomationProperties.SetName(replace, FileSwapTexts.Replace + ": " + offer.Title);
        var refuse = Ui.Button(AlbumQualityTexts.Refuse, () => _ = _model.RefuseOfferAsync(offer));
        refuse.Name = "OfferRefuse." + id;
        AutomationProperties.SetName(refuse, AlbumQualityTexts.Refuse + ": " + offer.Title);
        var actions = new WrapPanel { ItemSpacing = 8, Margin = new Thickness(76, 4, 16, 8), Children = { replace } };
        actions.Children.Add(refuse);
        var spoken = offer.Unavailable ? string.Join(", ", offer.Title, offer.Artist, detail, AlbumQualityTexts.Unavailable)
            : string.Join(", ", offer.Title, offer.Artist, detail);
        var row = new ItemRow(spoken, () => _model.OpenOffer(offer), face, footer: actions)
        {
            Name = rowName + (offer is TrackQualityOffer single ? single.TrackId.ToString(System.Globalization.CultureInfo.InvariantCulture) : id),
        };
        _offerCovers?.Show(row, offer.Cover, image => art.Source = image);
        return row;
    }

    // While the copy is looked at, which takes seconds with a peer that does not answer, the button says so and waits; what came of it is told in
    // a snackbar.
    private async Task ReplaceOfferAsync(QualityOffer offer, Button button)
    {
        var label = button.Content;
        button.IsEnabled = false;
        button.Content = AlbumQualityTexts.Checking;
        try
        {
            var start = await _model.ReplaceOfferAsync(offer);
            if (start is not { } started)
                return;
            var messages = Ui.Service<SnackbarQueue>();
            messages?.Show(started switch
            {
                BetterCopyStart.Queued => new(HealthTexts.ReplaceQueued),
                BetterCopyStart.AlreadyQueued => new(HealthTexts.ReplaceAlreadyQueued),
                BetterCopyStart.NoAccess => new(HealthTexts.ReplaceNoAccess),
                BetterCopyStart.Unavailable => new(AlbumQualityTexts.LooksForAnother),
                BetterCopyStart.NoNetwork => new(HealthTexts.NoNetwork),
                _ => new(HealthTexts.ReplaceChanged),
            });
        }
        finally
        {
            button.Content = label;
            button.IsEnabled = true;
        }
    }

    // An album or a track «Заменять автоматически» replaced: what came instead of what, and «Вернуть прежнюю».
    private ItemRow ReplacedRow(AutoReplaced replaced)
    {
        var id = replaced.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var placeholder = replaced.ReleaseId is { } release ? ArtworkPlaceholders.ForRelease(release) : ArtworkPlaceholders.ForTrack(replaced.TrackId ?? 0, null);
        var art = new Artwork(48, 8) { Fallback = placeholder, VerticalAlignment = VerticalAlignment.Center };
        var detail = AlbumQualityTexts.Replacement(replaced);
        var lines = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { Ui.Text(replaced.Title, "Body", 2), Ui.Text(replaced.Artist, "Subhead"), Ui.Text(detail, "Caption", 3) },
        };
        foreach (var text in lines.Children.OfType<TextBlock>().Skip(1))
            text.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var face = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, Margin = new Thickness(16, 8, 16, 0) };
        face.Place(art, 0);
        face.Place(lines, 1);

        Button? restore = null;
        restore = Ui.Button(AlbumQualityTexts.Restore, () => _ = RestoreAsync(replaced, restore!), "secondary");
        restore.Name = "ReplacedRestore." + id;
        AutomationProperties.SetName(restore, AlbumQualityTexts.Restore + ": " + replaced.Title);
        var actions = new WrapPanel { ItemSpacing = 8, Margin = new Thickness(76, 4, 16, 8), Children = { restore } };
        var row = new ItemRow(string.Join(", ", replaced.Title, replaced.Artist, detail), () => _model.OpenReplaced(replaced), face, footer: actions)
        {
            Name = "AutoReplaced." + id,
        };
        _offerCovers?.Show(row, replaced.Cover, image => art.Source = image);
        return row;
    }

    // While the files come back the button waits; what came of it is told in a snackbar.
    private async Task RestoreAsync(AutoReplaced replaced, Button button)
    {
        button.IsEnabled = false;
        try
        {
            var result = await _model.RestoreReplacedAsync(replaced);
            Ui.Service<SnackbarQueue>()?.Show(new(result.Switched ? Strings.SettingsRestored : FileSwapTexts.UndoUnavailable(result)));
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private static Control Heading(string text)
    {
        var title = Ui.Text(text, "Title2", 2);
        title.Margin = new Thickness(16, 8, 16, 0);
        AutomationProperties.SetHeadingLevel(title, 2);
        return title;
    }

    private Control ReviewRow(FileSwapReview review)
    {
        var expired = review.Status.State == "expired";
        var row = new SettingsRow(review.Title)
        {
            Margin = new Thickness(16, 0),
            Description = expired ? FileSwapTexts.ReviewExpired
                : review.Status is { Reason: FileSwapService.Changed, TrackPosition: { } position }
                ? FileSwapTexts.Cancelled(position)
                : FileSwapTexts.Reason(review) ?? Nouns.Track.Count(review.Candidates.Count),
        };
        row.SetAction(expired
            ? Ui.Button(Strings.LibActionHide, () => _ = _model.DismissSwapReviewAsync(review), "text")
            : Ui.Button(FileSwapTexts.Review, () => OpenSwapReview(review), "secondary"));
        return row;
    }

    // A copy a mark for Soulseek found: nothing is downloaded until «Скачать и заменить».
    private SettingsRow FindRow(PocketMusic.Core.Upgrades.MarkFind find)
    {
        var row = new SettingsRow(find.Artist.Length == 0 ? find.Title : $"{find.Artist} - {find.Title}")
        {
            Margin = new Thickness(16, 0), Description = UpgradeTexts.Find(find),
        };
        row.SetAction(Ui.Button(FileSwapTexts.Review, () => OpenFind(find), "secondary"));
        return row;
    }

    private void OpenFind(PocketMusic.Core.Upgrades.MarkFind find)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host) return;
        var messages = Ui.Service<SnackbarQueue>();
        var replace = Ui.Button(HealthTexts.DownloadAndReplace, () => _ = ReplaceAsync(), "primary");
        replace.Name = "FindReplace";
        var refuse = Ui.Button(UpgradeTexts.NotSuitable, () =>
        {
            if (host.TryCloseTop()) _ = RejectAsync();
        }, "secondary");
        refuse.Name = "FindReject";
        var actions = new StackPanel
        {
            Spacing = 8,
            Children = { Ui.Text(UpgradeTexts.Find(find), "Body", 3), replace, refuse, Ui.Button(FileSwapTexts.DecideLater, () => host.TryCloseTop(), "text") },
        };
        host.Show(new BottomSheet(Ui.Text(find.Title, "Title2", 2), actions));

        async Task RejectAsync()
        {
            if (!await _model.RejectFindAsync(find)) messages?.Show(new(UpgradeTexts.FindChanged));
        }

        async Task ReplaceAsync()
        {
            if (!host.TryCloseTop()) return;
            var start = await _model.DownloadFindAsync(find);
            messages?.Show(new(start switch
            {
                PocketMusic.Core.Library.Health.BetterCopyStart.Queued => HealthTexts.ReplaceQueued,
                PocketMusic.Core.Library.Health.BetterCopyStart.AlreadyQueued => HealthTexts.ReplaceAlreadyQueued,
                PocketMusic.Core.Library.Health.BetterCopyStart.NoAccess => HealthTexts.ReplaceNoAccess,
                PocketMusic.Core.Library.Health.BetterCopyStart.Changed => UpgradeTexts.FindChanged,
                _ => HealthTexts.Failed,
            }));
        }
    }

    // The copy «Послушать новую» plays: the one the check doubted, or the only one.
    private static FileSwapCandidate? ListenCandidate(FileSwapReview review) =>
        (review.Candidates.FirstOrDefault(c => c.Decision?.Decision == PocketMusic.Core.Analysis.CopyDecision.NeedsReview)
            ?? (review.Candidates.Count == 1 ? review.Candidates[0] : null)) is { StagingPath.Length: > 0 } candidate && File.Exists(candidate.StagingPath)
            ? candidate : null;

    // «Открыть» of a candidate that waits for review: «Нужна проверка» is at the top of the list, and its row's sheet opens.
    private void OpenRequestedReview(FileSwapReview review)
    {
        _scroll.Offset = default;
        OpenSwapReview(review);
    }

    private void OpenSwapReview(FileSwapReview review)
    {
        if (Sheets is not { } host) return;
        var messages = Ui.Service<SnackbarQueue>();
        var actions = new StackPanel { Spacing = 8 };
        if (FileSwapTexts.Reason(review) is { } conflict)
            actions.Children.Add(Ui.Text(conflict, "Body", 2));
        if (Ui.Service<IStagedCopyPreview>() is { } preview && ListenCandidate(review) is { } listen)
        {
            var play = Ui.Button(FileSwapTexts.ListenNew, () => preview.Play(listen.StagingPath, review.Title), "secondary");
            play.Name = "ListenNew";
            actions.Children.Add(play);
        }
        // A copy the check doubted («нужна проверка»), of «Найти копию лучше» or of an import, is replaced only «всё равно».
        var replace = review.Kind is not (FileSwapKind.Import or FileSwapKind.Manual) && review.Status.VerifierVersion is not null
            && review.Status.Reason is null ? FileSwapTexts.Replace : FileSwapTexts.ReplaceAnyway;
        actions.Children.Add(Ui.Button(replace, () => _ = ApplyAsync(asNew: false), "secondary"));
        if (review.Kind == FileSwapKind.Import)
            actions.Children.Add(Ui.Button(FileSwapTexts.AddAsNew, () => _ = ApplyAsync(asNew: true), "secondary"));
        else
            actions.Children.Add(Ui.Button(FileSwapTexts.Keep, () => _ = KeepAsync(), "secondary"));
        actions.Children.Add(Ui.Button(FileSwapTexts.DecideLater, () => host.TryCloseTop(), "text"));
        host.Show(new BottomSheet(Ui.Text(review.Title, "Title2", 2), actions));

        async Task ApplyAsync(bool asNew)
        {
            if (!host.TryCloseTop()) return;
            var result = await _model.ApplySwapReviewAsync(review, asNew);
            var text = result.Reason switch
            {
                FileSwapService.Changed when result.TrackPosition is { } position => FileSwapTexts.Cancelled(position),
                "review_expired" => FileSwapTexts.ReviewExpired,
                _ when result.AddedAsNew => FileSwapTexts.TracksAdded,
                _ when result.Switched && review.Candidates.Count == 1 => HealthTexts.CopyReplaced,
                _ when result.Switched && review.Kind == FileSwapKind.Manual => HealthTexts.AlbumReplaced,
                _ when result.Switched => FileSwapTexts.CopiesReplaced,
                _ => Strings.SettingsFailed,
            };
            messages?.Show(new(text, result.Switched ? new SwapUndo(() => _ = UndoAsync(result.Id)) : null));
        }

        async Task KeepAsync()
        {
            if (!host.TryCloseTop()) return;
            var result = await _model.KeepSwapReviewAsync(review);
            messages?.Show(new(result.Reason == FileSwapService.Kept ? FileSwapTexts.Kept : Strings.SettingsFailed));
        }

        async Task UndoAsync(long id)
        {
            var result = await _model.UndoSwapAsync(id);
            messages?.Show(new(result.Switched ? Strings.SettingsRestored : FileSwapTexts.UndoUnavailable(result)));
        }
    }

    private sealed class SwapUndo(Action undo) : IUndoableOperation
    {
        public void Undo() => undo();
    }

    private void OpenChoice(DownloadRowModel row)
    {
        if (Sheets is not { } host)
        {
            return;
        }

        if (row.Job is { Kind: DownloadKind.Album, Discography.CandidateCount: > 0 } &&
            _model.DiscographyPages is { } discography)
        {
            _ = OpenAlbumChoiceAsync(host, row.Job, discography);
            return;
        }

        var subtitle = DownloadTexts.SourceLine(row.Job) is { Length: > 0 } source ? $"{row.Title} · {source}" : row.Title;
        host.Show(CandidateSheet.Create(host, subtitle, DownloadCandidates.Read(row.Job.CandidatesJson), _model.Preview,
            candidate => _model.ChooseAsync(row, candidate), () => _model.RejectCandidatesAsync(row)));
    }

    private static async Task OpenAlbumChoiceAsync(SheetHost host, DownloadJob album, DiscographyPages pages)
    {
        if (await pages.Jobs.GetAsync(album.Id) is not { Discography: { Edition: { } edition, Candidates.Count: > 0 } plan })
            return;
        var presence = await pages.Downloads.PresenceAsync(edition);
        DiscographyConfirmation.ShowCandidates(host, new PreparedAlbum(edition, presence, plan.Candidates!, Selected: plan.CandidateIndex),
            index => _ = pages.ChooseAsync(album, index));
    }

    private void OpenCancel(DownloadRowModel row, int tracks)
    {
        if (Sheets is not { } host)
        {
            return;
        }

        var heading = Ui.Text(DownloadTexts.CancelQuestion(row.Job.Kind), "Title2", 2);
        heading.Name = "CancelSheetTitle";
        var body = Ui.Text(row.Job is { Kind: DownloadKind.Discography, Discography: not null }
            ? Loc.Format(Strings.Downloads_NotDownloadedAlbums, PocketMusic.Core.Text.Nouns.Album.Count(tracks)) : DownloadTexts.NotDownloaded(tracks), "Body", 2);
        body.Name = "CancelSheetText";
        var keep = Ui.Button(DownloadTexts.KeepDownloading, () => host.TryCloseTop(), "secondary");
        keep.Name = "KeepDownloadingButton";
        var cancel = Ui.Button(DownloadTexts.CancelDownload, () =>
        {
            host.TryCloseTop();
            _ = _model.ConfirmCancelAsync(row);
        }, "primary");
        cancel.Name = "ConfirmCancelButton";
        var footer = new WrapPanel { ItemSpacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { keep, cancel } };
        host.Show(new BottomSheet(heading, body, footer));
    }

    private void OpenDetails(DownloadRowModel row)
    {
        if (Sheets is not { } host)
        {
            return;
        }

        var body = new StackPanel { Name = "DetailsLines", Spacing = 4 };
        foreach (var text in DownloadTexts.DetailLines(row.Job))
        {
            var line = Ui.Text(text, "Body", 4);
            line.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            body.Children.Add(line);
        }

        var heading = Ui.Text(DownloadTexts.Details, "Title2");
        heading.Name = "DetailsSheetTitle";
        host.Show(new BottomSheet(heading, body));
    }
}
