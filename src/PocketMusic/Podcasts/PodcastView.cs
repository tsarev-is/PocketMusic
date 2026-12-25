using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Podcasts;

internal sealed class PodcastView : UserControl
{
    private readonly PodcastViewModel _model;
    private readonly RowListBox _list = new() { Name = "PodcastRows" };
    private readonly SearchField _query = new("PodcastQuery", Strings.Podcasts_QueryName) { Margin = new Thickness(0) };
    private readonly Button _find;
    private readonly StackPanel _top = new() { Margin = new Thickness(16, 8), Spacing = 6 };
    private readonly ProgressIndicator _loading = new() { Name = "PodcastLoading" };
    private readonly TextBlock _message = Ui.Paragraph("");
    private PodcastSegment? _segment = PodcastSegment.New;
    // The episodes chosen to be downloaded; null while none are being chosen.
    private Dictionary<string, Episode>? _chosen;
    private string? _link;
    private SheetHost? Host => this.FindAncestorOfType<SheetHost>();

    internal PodcastView(PodcastViewModel model, NavRef page)
    {
        _model = model;
        model.SearchPage = page is PodcastSearchRef;
        model.Show = (page as PodcastRef)?.Id;
        _link = (page as PodcastsRef)?.Link;
        if (page is PodcastSearchRef { Channels: true })
            model.SearchFor(true);
        if (model.Show is not null)
            _segment = PodcastSegment.Show;
        _message.Name = "PodcastMessage";
        _query.Box.IsUndoEnabled = false;
        _query.Box.FocusOnOpen();
        _query.Submitted += Find;
        _find = SettingsLayout.Button(Strings.Podcasts_Find, Find, "primary");
        _find.Name = "PodcastFind";
        _list.ItemTemplate = new FuncDataTemplate<object>((item, _) => item switch
        {
            Podcast show => ShowRow(show),
            HitLine line => HitRow(line),
            EpisodeLine line => EpisodeRow(line),
            OlderLine line => new OlderRow(model, line),
            Control control => control,
            _ => null,
        });
        double pull = 0;
        _list.AddHandler(ScrollGestureEvent, (_, e) =>
        {
            if (_list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()?.Offset.Y == 0)
                pull = Math.Max(0, pull - e.Delta.Y);
        }, RoutingStrategies.Bubble, true);
        _list.AddHandler(ScrollGestureEndedEvent, (_, _) =>
        {
            if (pull >= 72 && !model.SearchPage && model.Consent.Main.Enabled)
                _ = model.RefreshAsync(true);
            pull = 0;
        }, RoutingStrategies.Bubble, true);
        var panel = new DockPanel();
        DockPanel.SetDock(_top, Dock.Top);
        panel.Children.AddRange([_top, _list]);
        Content = SettingsLayout.PageWithContent(model.SearchPage ? Strings.Podcasts_FindPodcast : Strings.Podcasts_Title, panel);
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += Changed;
            model.EpisodeChanged += UpdateEpisode;
            model.OlderChanged += UpdateOlder;
            _ = model.EnterAsync();
            OfferLink();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= Changed;
            model.EpisodeChanged -= UpdateEpisode;
            model.OlderChanged -= UpdateOlder;
            _chosen = null;
            model.Leave();
            _query.SetText("");
            _list.ItemsSource = null;
        };
    }

    private void Changed(object? sender, PropertyChangedEventArgs args) => Render();

    private void Render()
    {
        var model = _model;
        var top = new List<Control>();
        var rows = new List<object>();
        if (!model.Consent.Main.Enabled)
        {
            _query.SetText("");
            rows.Add(Inset(Ui.Paragraph(Strings.Podcasts_Intro)));
            var button = SettingsLayout.Button(Strings.Podcasts_EnablePodcasts, () => model.Consent.Ask(this, model.Consent.Main), "primary");
            button.Name = "PodcastEnable";
            rows.Add(Inset(button));
            if (!model.SearchPage)
            {
                _segment = PodcastSegment.Downloads;
                rows.AddRange(EpisodeQueue.For(model.Episodes, _segment.Value));
            }
        }
        else if (model.SearchPage)
        {
            top.Add(new ChipStrip([Kind(Strings.Podcasts_Title, false), Kind(Strings.Podcasts_Channels, true)]));
            _query.SetPlaceholder(model.SearchChannels ? Strings.Podcasts_ChannelName : Strings.Podcasts_QueryName);
            if (model.SearchChannels && !model.AreVideosAllowed)
                _query.SetText("");
            else if (!model.SearchingAllowed)
            {
                _query.SetText("");
                rows.Add(Inset(SettingsLayout.Button(Strings.Podcasts_FindPodcast, AskSearch)));
            }
            else
            {
                _find.IsEnabled = !model.Busy;
                top.AddRange([_query, _find]);
                if (model.SearchChannels)
                    top.Add(Ui.Paragraph(Strings.Podcasts_FindChannelHint, "Subhead"));
                rows.AddRange(model.Results.Select(hit => new HitLine(hit, model.IsSubscribed(hit))));
            }
        }
        else if (model.Show is { } id)
        {
            if (model.Current is { } show)
            {
                var head = ShowRow(show, details: true);
                head.Tag = show;
                rows.Add(head);
                var description = show.IsVideos ? show.Description : FeedParser.PlainText(show.Description);
                if (!show.IsVideos || description.Length > 0)
                {
                    var about = Inset(Ui.Paragraph(description, "Subhead"));
                    about.Tag = description;
                    rows.Add(about);
                }
                // Nothing of YouTube is downloaded by itself: the owner chooses.
                rows.Add(show.IsVideos ? InsetRow(new(Strings.Podcasts_ChooseEpisodes, Strings.SettingsOpen, Choose) { Name = "PodcastChoose" })
                    : InsetRow(new(Strings.Podcasts_DownloadNew, Strings.SettingsSwitch,
                        () => _ = model.RunAsync(_ => model.Store.AutomaticAsync(id, model.Current is { Automatic: false }), Strings.Podcasts_SettingFailed),
                        Strings.SettingsOn, Strings.SettingsOff)
                    {
                        Name = "PodcastAutomatic", IsOn = show.Automatic, Description = Strings.Podcasts_DownloadNewHint,
                    }));
                rows.Add(Remove(show));
                _segment = PodcastSegment.Show;
                rows.AddRange(EpisodeQueue.For(model.Episodes, PodcastSegment.Show, id));
                if (model.HasOlder)
                    rows.Add(new OlderLine());
            }
            else if (!model.Busy)
                rows.Add(Inset(Ui.Paragraph(Strings.Podcasts_Unsubscribed)));
        }
        else
        {
            if (_segment == PodcastSegment.Downloads)
                _segment = PodcastSegment.New;
            top.Add(new ChipStrip([Segment(Strings.Podcasts_New, PodcastSegment.New), Segment(Strings.Podcasts_Continue, PodcastSegment.Continue),
                Segment(Strings.Podcasts_Subscriptions, null)]));
            rows.Add(Inset(new SettingsCard(
                new SettingsRow(Strings.Podcasts_FindPodcast, Strings.SettingsOpen, AskSearch) { Name = "PodcastSearch", Icon = Icons.Search },
                new SettingsRow(Strings.Podcasts_FindChannel, Strings.SettingsOpen, () => model.Open(new PodcastSearchRef(Channels: true)))
                    { Name = "PodcastChannelSearch", Icon = Icons.Search },
                new SettingsRow(Strings.Podcasts_AddByLink, Strings.SettingsOpen, () => AddLink()) { Name = "PodcastLink", Icon = Icons.Add },
                new SettingsRow(Strings.Podcasts_Opml, Strings.SettingsOpen, Transfer) { Name = "PodcastOpml", Icon = Icons.UploadFile })));
            var before = rows.Count;
            if (_segment is { } segment)
                rows.AddRange(EpisodeQueue.For(model.Episodes, segment));
            else
                rows.AddRange(model.Shows);
            if (!model.Busy && before == rows.Count)
                rows.Add(EmptySegment());
        }

        if (model.Consent.Main.Enabled && !model.AreVideosAllowed &&
            (model.NeedsYouTube || (model.SearchPage ? model.SearchChannels : model.Current is { IsVideos: true })))
            top.Add(YouTubeOff());
        if (_chosen is not null)
            top.Add(_choice);
        _message.Text = model.Message;
        _message.IsVisible = model.Message.Length > 0;
        _loading.IsVisible = model.Busy;
        top.AddRange([_message, _loading]);
        _top.SetChildren(top);
        ShowRows([.. rows.Select(item => item is Episode e ? new EpisodeLine(e) : item)]);
    }

    // The page is made anew at the beginning and at the end of every action. A list that got all its rows again would guess the heights of
    // those above the screen and move under the finger, so the rows that say the same stay.
    private void ShowRows(List<object> rows)
    {
        if (_list.ItemsSource is not ObservableCollection<object> shown || shown.Count != rows.Count ||
            !shown.Zip(rows).All(pair => IsSamePlace(pair.First, pair.Second)))
        {
            _list.ItemsSource = new ObservableCollection<object>(rows);
            return;
        }
        for (var i = 0; i < rows.Count; i++)
        {
            if (!Meaning(shown[i]).Equals(Meaning(rows[i])))
                shown[i] = rows[i];
            else if (shown[i] is EpisodeLine line)
            {
                line.Value = ((EpisodeLine)rows[i]).Value;
                line.Update?.Invoke();
            }
        }
    }

    private static bool IsSamePlace(object shown, object row) => (shown, row) switch
    {
        (EpisodeLine a, EpisodeLine b) => a.Value.Id == b.Value.Id,
        (Podcast a, Podcast b) => a.Id == b.Id,
        _ => shown.GetType() == row.GetType(),
    };

    // What a row says, without what an episode changes in its own row. A control that does not tell it is made anew each time.
    private static object Meaning(object row) => row switch
    {
        EpisodeLine line => line.Value with { Position = 0, Played = false, Duration = 0 },
        SettingsRow line => (line.Label, line.IsOn),
        Control { Tag: { } said } => said,
        _ => row,
    };

    private StackPanel YouTubeOff()
    {
        var open = SettingsLayout.Button(Strings.Podcasts_OpenSources, () => _model.Open(new SettingsSourcesRef()));
        open.Name = "PodcastOpenSources";
        return new StackPanel { Name = "PodcastYouTubeOff", Children = { Ui.Paragraph(Strings.Podcasts_VideosOff), open } };
    }

    private readonly StackPanel _choice = new() { Name = "PodcastChoice" };

    // Begins choosing the episodes to download, or gives it up.
    private void Choose()
    {
        _chosen = _chosen is null ? new(StringComparer.Ordinal) : null;
        ShowChoice();
        Render();
    }

    private void ShowChoice()
    {
        if (_chosen is not { } chosen)
            return;
        var download = SettingsLayout.Button(Loc.Format(Strings.Podcasts_DownloadChosen, Loc.Count("Podcasts.Episode", chosen.Count)), () =>
        {
            _chosen = null;
            _ = _model.DownloadAsync([.. chosen.Values.OrderByDescending(item => item.Published)]);
        }, "primary");
        download.Name = "PodcastDownloadChosen";
        download.IsEnabled = chosen.Count > 0;
        var cancel = SettingsLayout.Button(Strings.Podcasts_Cancel, Choose);
        cancel.Name = "PodcastChoiceCancel";
        _choice.SetChildren([SettingsLayout.Answers(download, cancel)]);
    }

    private static bool CanDownload(Episode item) => !item.Downloaded && !item.Pending;

    // Whether the touch chose the episode instead of playing it.
    private bool IsChoice(EpisodeLine line)
    {
        if (_chosen is not { } chosen)
            return false;
        if (!chosen.Remove(line.Value.Id) && CanDownload(line.Value))
            chosen.Add(line.Value.Id, line.Value);
        ShowChoice();
        line.Update?.Invoke();
        return true;
    }

    private void OfferLink()
    {
        if (_link is not { } link)
            return;
        // Once: coming back to the page does not ask again.
        _link = null;
        _model.Consent.Main.Ready.ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            if (TopLevel.GetTopLevel(this) is not null)
                _model.Consent.Ask(this, _model.Consent.Main, () => AddLink(link));
        }), TaskScheduler.Default);
    }

    // The rows that are there stay as they are, and so does the place the owner has scrolled to.
    private void UpdateOlder()
    {
        if (_model.Show is not { } show || _list.ItemsSource is not ObservableCollection<object> rows || rows.LastOrDefault() is not OlderLine older)
            return;
        older.Update?.Invoke();
        if (_model.IsLoadingOlder)
            return;
        var at = 0;
        while (at < rows.Count && rows[at] is not EpisodeLine && rows[at] is not OlderLine)
            at++;
        foreach (var item in EpisodeQueue.For(_model.Episodes, PodcastSegment.Show, show))
        {
            if (at == rows.Count || rows[at] is not EpisodeLine line || line.Value.Id != item.Id)
                rows.Insert(at, new EpisodeLine(item));
            at++;
        }
        if (!_model.HasOlder)
            rows.Remove(older);
    }

    // The place of the row at the end. The row itself is made anew each time it comes into sight: one that changes while the list takes it
    // away would come back without the styles of the app.
    private sealed class OlderLine
    {
        internal Action? Update { get; set; }
    }

    /// <summary>
    /// The end of the list of a channel: coming into sight, it loads older videos.
    /// </summary>
    private sealed class OlderRow : Border
    {
        private readonly PodcastViewModel _model;
        private readonly TextBlock _failure = Ui.Paragraph("");
        private readonly Button _more;
        private readonly ProgressIndicator _progress = new();

        internal OlderRow(PodcastViewModel model, OlderLine line)
        {
            _model = model;
            Name = "PodcastOlder";
            Padding = new Thickness(16, 8);
            _more = SettingsLayout.Button(Strings.Podcasts_OlderVideos, () => _ = model.OlderAsync());
            _more.Name = "PodcastOlderMore";
            AutomationProperties.SetName(_progress, Strings.Podcasts_OlderLoading);
            Child = new StackPanel { Spacing = 4, Children = { _failure, _more, _progress } };
            AttachedToVisualTree += (_, _) =>
            {
                line.Update = Update;
                Update();
                Dispatcher.UIThread.Post(() =>
                {
                    // After a failure the owner asks again.
                    if (TopLevel.GetTopLevel(this) is not null && !model.Busy && model.OlderMessage.Length == 0)
                        _ = model.OlderAsync();
                });
            };
            DetachedFromVisualTree += (_, _) => line.Update = null;
        }

        private void Update()
        {
            _failure.Text = _model.OlderMessage;
            _failure.IsVisible = _model.OlderMessage.Length > 0;
            _more.IsVisible = !_model.IsLoadingOlder;
            _progress.IsVisible = _model.IsLoadingOlder;
        }
    }

    private Border EmptySegment()
    {
        var empty = Inset(Ui.Paragraph(_segment switch
        {
            PodcastSegment.New when _model.Shows.Count > 0 => Strings.Podcasts_EmptyNew,
            PodcastSegment.Continue => Strings.Podcasts_EmptyContinue,
            _ => Strings.Podcasts_EmptySubscriptions,
        }));
        empty.Name = "PodcastEmpty";
        return empty;
    }

    private sealed class EpisodeLine(Episode item)
    {
        internal Episode Value { get; set; } = item;
        internal Action? Update { get; set; }
    }

    private void UpdateEpisode(Episode item)
    {
        if (_segment is not { } segment || _list.ItemsSource is not ObservableCollection<object> rows)
            return;
        var line = rows.OfType<EpisodeLine>().FirstOrDefault(row => row.Value.Id == item.Id);
        if (!EpisodeQueue.For([item], segment, _model.Show ?? 0).Any())
        {
            if (line is not null)
            {
                rows.Remove(line);
                if (!rows.OfType<EpisodeLine>().Any() && segment is PodcastSegment.Continue or PodcastSegment.New)
                    rows.Add(EmptySegment());
            }
            return;
        }
        if (line is null)
        {
            if (rows.LastOrDefault() is Border { Name: "PodcastEmpty" })
                rows.RemoveAt(rows.Count - 1);
            var next = rows.OfType<EpisodeLine>().FirstOrDefault(row => row.Value.Published < item.Published);
            rows.Insert(next is null ? rows.Count : rows.IndexOf(next), new EpisodeLine(item));
            return;
        }
        line.Value = item;
        line.Update?.Invoke();
    }

    private static SettingsRow InsetRow(SettingsRow row)
    {
        row.SetValue(SettingsRow.InsetProperty, SettingsCard.Inset);
        return row;
    }

    private static Border Inset(Control control) => new() { Padding = new Thickness(16, 8), Child = control };

    private Chip Segment(string label, PodcastSegment? segment)
    {
        var chip = new Chip(label, _segment == segment);
        chip.SelectionChanged += _ => { _segment = segment; Render(); };
        return chip;
    }

    private Chip Kind(string label, bool channels)
    {
        var chip = new Chip(label, _model.SearchChannels == channels);
        chip.SelectionChanged += _ => _model.SearchFor(channels);
        return chip;
    }

    private void AskSearch() => _model.Consent.Ask(this, _model.Consent.Search, () =>
    {
        if (!_model.SearchPage && TopLevel.GetTopLevel(this) is not null)
            _model.Open(new PodcastSearchRef());
    });

    private void Find() => _ = _model.FindAsync(_query.Box.Text ?? "");

    private sealed record HitLine(PodcastHit Hit, bool IsSubscribed);

    private ItemRow HitRow(HitLine line)
    {
        var (hit, subscribed) = line;
        var action = subscribed ? Strings.Podcasts_Subscribed : Strings.Podcasts_Subscribe;
        var place = YouTubeFeed.Is(hit.Feed) ? Strings.Podcasts_YouTubeChannel : hit.Feed.IdnHost;
        var labels = new StackPanel
        {
            Margin = new Thickness(16, 8), Spacing = 4,
            Children = { Ui.Paragraph(hit.Title, "Headline"), Ui.Paragraph(hit.Author, "Subhead"),
                Ui.Paragraph(place, "Subhead"), Ui.Paragraph(action) },
        };
        return new ItemRow($"{hit.Title}, {hit.Author}, {place}, {action}", () =>
        {
            if (!subscribed)
                _ = _model.SubscribeAsync(hit.Feed.AbsoluteUri);
        }, labels) { Name = "PodcastResult" };
    }

    private SettingsRow Remove(Podcast show) => InsetRow(new(Strings.Podcasts_Unsubscribe, Strings.SettingsOpen, () =>
    {
        if (Host is not { } host)
            return;
        var remove = SettingsLayout.Button(Strings.Podcasts_Unsubscribe, () =>
        {
            host.TryCloseTop();
            _ = _model.RunAsync(_ => _model.Store.RemoveAsync(show.Id), Strings.Podcasts_UnsubscribeFailed);
        });
        remove.Name = "PodcastRemoveConfirm";
        var cancel = SettingsLayout.Button(Strings.Podcasts_Cancel, () => host.TryCloseTop());
        host.Show(new BottomSheet(SettingsLayout.Heading(Strings.Podcasts_UnsubscribeQuestion),
            SettingsLayout.Text(Loc.Format(Strings.Podcasts_UnsubscribeText, show.Title)),
            new StackPanel { Children = { remove, cancel } }));
    }) { Name = "PodcastRemove" });

    private ItemRow ShowRow(Podcast show, bool details = false)
    {
        var art = new Artwork(details ? ArtworkSize.AlbumCard : ArtworkSize.Row);
        art.AttachedToVisualTree += async (_, _) =>
        {
            var path = _model.Store.Cover(show.Id);
            if (show.Image is null || !File.Exists(path))
                return;
            try
            {
                var image = await Task.Run(() =>
                {
                    using var file = File.OpenRead(path);
                    return Bitmap.DecodeToWidth(file, details ? 360 : 144);
                });
                if (TopLevel.GetTopLevel(art) is null)
                    image.Dispose();
                else
                    art.Source = image;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException) { }
        };
        art.DetachedFromVisualTree += (_, _) => { (art.Source as Bitmap)?.Dispose(); art.Source = null; };
        var unavailable = show.Failures >= 3;
        var line = !show.IsVideos ? unavailable ? Strings.Podcasts_FeedUnavailable : show.Author
            : unavailable ? Strings.Podcasts_VideosUnavailable
            : Join(" · ", details || show.Fresh == 0 ? "" : VideoTexts.New(show.Fresh), show.IsChannel ? Strings.Podcasts_YouTubeChannel : Strings.Podcasts_YouTubePlaylist);
        return new ItemRow($"{show.Title}, {line}", () =>
        {
            if (!details)
                _model.Open(new PodcastRef(show.Id));
        }, ItemRow.ArtworkAndLabels(art, show.Title, line), footer: unavailable && !details ? Remove(show) : null);
    }

    private ItemRow EpisodeRow(EpisodeLine line)
    {
        var item = line.Value;
        // A feed may leave the date out: it is saved as zero.
        var date = item.Published == 0 ? "" : item.IsDateRough ? VideoTexts.RoughDate(DateTimeOffset.FromUnixTimeMilliseconds(item.Published), _model.Time.GetUtcNow())
            : new RelativeDate(_model.Time, _model.Time.LocalTimeZone).Format(DateTimeOffset.FromUnixTimeMilliseconds(item.Published));
        var metadata = Ui.Paragraph("", "Subhead");
        var status = Ui.Paragraph("", "Subhead");
        var state = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
        if (item.Downloaded)
            state.Children.Add(new PmIcon { Text = Icons.Download, FontSize = 18 });
        state.Children.Add(status);
        var check = new PmIcon { Text = Icons.CheckCircle, FontSize = 24, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, IsVisible = false };
        var labels = new StackPanel { Spacing = 4, Children = { Ui.Paragraph(item.Title, "Headline"), metadata, state } };
        var face = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(16, 8) };
        face.Place(labels, 0);
        face.Place(check, 1);
        var more = Ui.IconButton(Icons.MoreVert, Loc.Format(Strings.Podcasts_Actions, item.Title), () => Menu(line.Value));
        var row = new ItemRow(item.Title, () =>
            {
                if (!IsChoice(line))
                    _ = _model.PlayAsync(line.Value, _segment ?? PodcastSegment.Show);
            }, face, more)
            { Name = "PodcastEpisode" };
        void Update()
        {
            var episode = line.Value;
            var duration = episode.Duration > 0 ? TextFormat.TrackTime(TimeSpan.FromMilliseconds(episode.Duration)) : "";
            var minutes = Math.Max(0, (episode.Duration - episode.Position + 59999) / 60000);
            var remaining = episode.Played ? Strings.Podcasts_Played : episode.Duration > 0 ? Loc.Format(Strings.Podcasts_MinutesLeft, minutes) : "";
            var spoken = episode.Played || episode.Duration <= 0 ? remaining : Loc.Format(Strings.Podcasts_SpokenLeft, Nouns.Minute.Count(minutes));
            var file = episode.Downloaded ? Strings.Podcasts_Downloaded : episode.Failed ? episode.Failure is { } reason ? VideoTexts.Failure(reason) : Strings.Podcasts_DownloadError
                : episode.Pending ? Strings.Podcasts_InDownloads : "";
            metadata.Text = Join(" · ", episode.Show, date, duration);
            var fresh = _model.IsFresh(episode) ? Strings.Podcasts_NewVideo : "";
            check.IsVisible = _chosen?.ContainsKey(episode.Id) == true;
            status.Text = Join(" · ", fresh, remaining, file);
            state.IsVisible = status.Text.Length > 0;
            AutomationProperties.SetName(row.Surface, Join(", ", check.IsVisible ? Strings.Podcasts_Chosen : "", episode.Title, episode.Show, date,
                duration, fresh, spoken, file));
        }
        row.AttachedToVisualTree += (_, _) => { line.Update = Update; Update(); };
        row.DetachedFromVisualTree += (_, _) => line.Update = null;
        return row;
    }

    private static string Join(string separator, params string[] values) => string.Join(separator, values.Where(s => s.Length > 0));

    private void Menu(Episode episode)
    {
        if (Host is not { } host)
            return;
        var menu = new StackPanel();
        void Add(string name, Func<Task> run) => menu.Children.Add(new SettingsRow(name, Strings.SettingsOpen, () =>
        {
            host.TryCloseTop();
            _ = run();
        }));
        if (!episode.Downloaded)
            Add(episode.Failed ? Strings.Podcasts_RetryDownload : episode.Pending ? Strings.Podcasts_ResumeDownload : Strings.Podcasts_Download, () => _model.DownloadAsync(episode));
        if (episode.Downloaded || episode.Pending || episode.Failed)
            Add(Strings.Podcasts_DeleteDownload, () => _model.RunAsync(_ => _model.Downloads.ClearAsync(episode.Id), Strings.Podcasts_DeleteDownloadFailed));
        if (!episode.Played)
            Add(Strings.Podcasts_MarkPlayed, () => _model.RunAsync(_ => _model.Store.ProgressAsync(episode, episode.Position, true), Strings.Podcasts_MarkFailed));
        Add(Strings.Podcasts_ResetProgress, () => _model.ResetAsync(episode));
        host.Show(new BottomSheet(SettingsLayout.Heading(episode.Title), menu) { Kind = SheetKind.Menu, IsBesideItsSubject = true });
    }

    private void AddLink(string address = "")
    {
        if (Host is not { } host)
            return;
        var link = new TextBox { Name = "PodcastAddress", PlaceholderText = Strings.Podcasts_FeedAddress, Text = address };
        AutomationProperties.SetName(link, Strings.Podcasts_FeedAddress);
        var add = SettingsLayout.Button(Strings.Podcasts_Subscribe, () =>
        {
            host.TryCloseTop();
            _segment = null;
            _ = _model.SubscribeAsync(link.Text ?? "");
        }, "primary");
        link.SubmitWith(add);
        host.Show(new BottomSheet(SettingsLayout.Heading(Strings.Podcasts_AddByLink), new StackPanel { Spacing = 8, Children = { SettingsLayout.Text(Strings.Podcasts_LinkHint), link } }, add));
        link.Focus();
    }

    private void Transfer()
    {
        if (Host is not { } host)
            return;
        var actions = new StackPanel();
        actions.Children.Add(new SettingsRow(Strings.Podcasts_ImportOpml, Strings.SettingsOpen, () =>
        {
            host.TryCloseTop();
            _ = _model.RunAsync(PickAsync, Strings.Podcasts_ReadOpmlFailed);
        }));
        actions.Children.Add(new SettingsRow(Strings.Podcasts_ExportOpml, Strings.SettingsOpen, () =>
        {
            host.TryCloseTop();
            _ = _model.ExportAsync();
        }));
        host.Show(new BottomSheet(SettingsLayout.Heading(Strings.Podcasts_Opml), actions));
    }

    private async Task PickAsync(CancellationToken token)
    {
        var storage = TopLevel.GetTopLevel(this)!.StorageProvider;
        var selected = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false, Title = Strings.Podcasts_ChooseOpml });
        using var file = selected.FirstOrDefault();
        if (file is null)
            return;
        await using var input = await file.OpenReadAsync();
        using var buffer = new MemoryStream();
        var data = new byte[16384];
        int length;
        while ((length = await input.ReadAsync(data, token)) > 0)
        {
            if (buffer.Length + length > FeedParser.Limit)
                throw new InvalidDataException();
            buffer.Write(data, 0, length);
        }
        Confirm(Opml.Read(buffer.ToArray()));
    }

    internal void Confirm(IReadOnlyList<Subscription> subscriptions)
    {
        if (Host is not { } host)
            return;
        var label = Loc.Format(Strings.Podcasts_SubscribeTo, Loc.Count("Podcasts.Podcast", subscriptions.Count));
        var list = new StackPanel { Spacing = 8 };
        foreach (var row in subscriptions)
            list.Children.Add(Ui.Paragraph($"{row.Title} · {row.Feed.IdnHost}"));
        var action = SettingsLayout.Button(Strings.Podcasts_Subscribe, () =>
        {
            host.TryCloseTop();
            _segment = null;
            _ = _model.ImportAsync(subscriptions);
        }, "primary");
        action.Name = "PodcastImportAccept";
        host.Show(new BottomSheet(SettingsLayout.Heading(label), list, action));
    }
}
