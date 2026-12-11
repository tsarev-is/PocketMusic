using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Telegram;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

/// <summary>
/// The feed of a selected channel: audio newest first, with «есть», «новое» and «Скачать»; refreshed on opening and by «Обновить»;
/// rows that arrive while the owner looks wait behind «Новые: N · Показать», so visible rows never move under the finger.
/// </summary>
public sealed class TelegramChannelViewModel : ObservableObject
{
    private readonly TelegramFeed _feed;
    private readonly DownloadCoordinator? _downloads;
    private readonly INetworkStatus _network;
    private readonly TimeProvider _clock;
    private readonly INavigator? _navigator;
    private IReadOnlyList<TelegramFeedEntry> _items = [];
    private IReadOnlyList<TelegramFeedEntry> _pending = [];
    private IReadOnlyList<TelegramFeedEntry>? _results;
    private bool _loading = true;
    private bool _skeleton;
    private bool _searching;
    private string? _note;
    private int _seen;
    private int _search;
    private CancellationTokenSource? _searchStop;

    /// <summary>
    /// Creates the model of a channel.
    /// </summary>
    /// <param name="channel">
    /// The channel.
    /// </param>
    /// <param name="feed">
    /// The feed.
    /// </param>
    /// <param name="network">
    /// Whether the phone has a network.
    /// </param>
    /// <param name="clock">
    /// The time.
    /// </param>
    /// <param name="downloads">
    /// Adds «Скачать» to the downloads.
    /// </param>
    /// <param name="navigator">
    /// Opens the settings of the feed.
    /// </param>
    public TelegramChannelViewModel(TelegramChannel channel, TelegramFeed feed, INetworkStatus network, TimeProvider clock,
        DownloadCoordinator? downloads = null, INavigator? navigator = null)
    {
        Channel = channel;
        _feed = feed;
        _network = network;
        _clock = clock;
        _downloads = downloads;
        _navigator = navigator;
    }

    internal TelegramChannel Channel { get; }

    internal IReadOnlyList<TelegramFeedEntry> Items
    {
        get => _items;
        private set => SetProperty(ref _items, value);
    }

    /// <summary>
    /// The number of rows that came while the owner looked: «Новые: N · Показать».
    /// </summary>
    internal int PendingNew => _pending.Count;

    /// <summary>
    /// The results of the search in the channel, or <see langword="null"/> when the feed shows.
    /// </summary>
    internal IReadOnlyList<TelegramFeedEntry>? Results
    {
        get => _results;
        private set => SetProperty(ref _results, value);
    }

    internal bool Loading
    {
        get => _loading;
        private set => SetProperty(ref _loading, value);
    }

    internal bool ShowSkeleton
    {
        get => _skeleton;
        private set => SetProperty(ref _skeleton, value);
    }

    internal bool Searching
    {
        get => _searching;
        private set => SetProperty(ref _searching, value);
    }

    /// <summary>
    /// «Обновлено 3 ч назад · нет сети», «Обновление ленты отключено» or a failure; <see langword="null"/> when the feed is fresh.
    /// </summary>
    internal string? Note
    {
        get => _note;
        private set => SetProperty(ref _note, value);
    }

    internal bool FeedDisabled => !_feed.Session.FeedAllowed;

    internal HashSet<string> Queued { get; } = new(StringComparer.Ordinal);

    private Action? _feedChanged;

    /// <summary>
    /// Raised (on any thread) when a refresh changed the saved feed of this channel; the screen reads it again.
    /// </summary>
    internal event Action? FeedChanged
    {
        add
        {
            if (_feedChanged is null)
                _feed.Session.FeedChanged += OnFeedChanged;
            _feedChanged += value;
        }
        remove
        {
            _feedChanged -= value;
            if (_feedChanged is null)
                _feed.Session.FeedChanged -= OnFeedChanged;
        }
    }

    private void OnFeedChanged(object? sender, long channelId)
    {
        if (channelId == Channel.Id)
            _feedChanged?.Invoke();
    }

    /// <summary>
    /// Raised with the text of the search when the owner asks «Искать во всех источниках».
    /// </summary>
    internal event Action<string>? SearchEverywhereRequested;

    /// <summary>
    /// Shows the saved feed at once, then refreshes it.
    /// </summary>
    /// <param name="token">
    /// Cancels the work.
    /// </param>
    /// <returns>
    /// A task that completes when the feed is fresh or the refresh failed.
    /// </returns>
    internal async Task OpenAsync(CancellationToken token)
    {
        var state = await _feed.StateAsync(Channel.Id, token);
        _seen = state.SeenId;
        Items = await _feed.ItemsAsync(Channel.Id, _seen, token);
        Loading = Items.Count == 0;
        await RefreshAsync(token);
        Loading = false;
        if (Items.Count > 0)
            await _feed.MarkSeenAsync(Channel.Id, Items.Max(item => item.Audio.MessageId));
    }

    /// <summary>
    /// «Обновить»: asks the channel for new audio. New rows of a feed on screen wait behind «Новые: N · Показать».
    /// </summary>
    /// <param name="token">
    /// Cancels the refresh.
    /// </param>
    /// <returns>
    /// A task that completes when the refresh ended.
    /// </returns>
    internal async Task RefreshAsync(CancellationToken token)
    {
        var state = await _feed.StateAsync(Channel.Id, token);
        if (FeedDisabled)
        {
            Note = TelegramTexts.FeedDisabled;
            return;
        }
        if (!_network.IsConnected)
        {
            Note = TelegramTexts.Offline(state.RefreshedAt, _clock.GetUtcNow());
            return;
        }
        if (!_feed.Session.SignedIn)
        {
            Note = TelegramTexts.NotSignedIn;
            return;
        }

        try
        {
            var shown = Items.Count;
            var refresh = _feed.RefreshAsync(Channel, token);
            await (shown == 0 ? new DelayedLoading(_clock).RunAsync(refresh, show => ShowSkeleton = show, token) : refresh);
            Note = null;
            Merge(await _feed.ItemsAsync(Channel.Id, _seen, token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (TelegramException e)
        {
            Note = e.Problem switch
            {
                TelegramProblem.FloodWait when e.Wait is { } wait => TelegramTexts.Asked(wait),
                TelegramProblem.NotAllowed => TelegramTexts.FeedDisabled,
                TelegramProblem.ChannelUnavailable => TelegramTexts.ChannelUnavailable,
                TelegramProblem.SessionEnded or TelegramProblem.SignedOut => TelegramTexts.NotSignedIn,
                _ => TelegramTexts.Offline(state.RefreshedAt, _clock.GetUtcNow()),
            };
        }
        catch (Core.Metadata.Outbound.OutboundServiceDisabledException)
        {
            Note = TelegramTexts.FeedDisabled;
        }
    }

    /// <summary>
    /// Reads the saved feed again after a refresh the screen did not start (the background refresh): new rows wait behind
    /// «Новые: N · Показать» like the rows of «Обновить».
    /// </summary>
    /// <param name="token">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// A task that completes when the rows are read.
    /// </returns>
    internal async Task ReloadAsync(CancellationToken token)
    {
        try
        {
            Merge(await _feed.ItemsAsync(Channel.Id, _seen, token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    // An empty feed shows the rows at once; a feed on screen keeps its rows, and new ones wait.
    private void Merge(IReadOnlyList<TelegramFeedEntry> all)
    {
        if (Items.Count == 0)
        {
            Items = all;
            return;
        }
        var known = Items.Select(item => item.Audio.MessageId).ToHashSet();
        var pending = all.Where(item => !known.Contains(item.Audio.MessageId)).ToList();
        if (pending.Count == _pending.Count && pending.Select(item => item.Audio.MessageId).SequenceEqual(_pending.Select(item => item.Audio.MessageId)))
            return;
        _pending = pending;
        OnPropertyChanged(nameof(PendingNew));
    }

    /// <summary>
    /// «Показать»: the waiting rows go on top.
    /// </summary>
    internal void ShowNew()
    {
        if (_pending.Count == 0)
            return;
        Items = _pending.Concat(Items).ToList();
        _pending = [];
        OnPropertyChanged(nameof(PendingNew));
        _ = _feed.MarkSeenAsync(Channel.Id, Items.Max(item => item.Audio.MessageId));
    }

    /// <summary>
    /// Searches the channel; an empty text shows the feed again.
    /// </summary>
    /// <param name="query">
    /// The text.
    /// </param>
    /// <param name="token">
    /// Cancels the search.
    /// </param>
    /// <returns>
    /// A task that completes when the results are shown.
    /// </returns>
    internal async Task SearchAsync(string query, CancellationToken token)
    {
        // Only the latest search shows: an earlier one is cancelled, and an answer that comes late is dropped.
        var current = ++_search;
        _searchStop?.Cancel();
        _searchStop?.Dispose();
        var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _searchStop = stop;
        LastQuery = query.Trim();
        if (LastQuery.Length == 0)
        {
            Results = null;
            Searching = false;
            return;
        }
        Searching = true;
        try
        {
            var found = await _feed.SearchAsync(Channel, LastQuery, stop.Token);
            if (current != _search)
                return;
            Results = found;
            Note = null;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (TelegramException e)
        {
            if (current != _search)
                return;
            Results = [];
            Note = e.Problem == TelegramProblem.FloodWait && e.Wait is { } wait ? TelegramTexts.Asked(wait) : TelegramTexts.Unreachable;
        }
        finally
        {
            if (current == _search)
                Searching = false;
        }
    }

    internal string LastQuery { get; private set; } = "";

    internal void SearchEverywhere() => SearchEverywhereRequested?.Invoke(LastQuery);

    internal void OpenFeedSettings() => _navigator?.Open(new SettingsExternalServicesRef());

    /// <summary>
    /// «Скачать»: the file goes to the shared queue of downloads.
    /// </summary>
    /// <param name="entry">
    /// The row.
    /// </param>
    /// <returns>
    /// A task that completes when the job is queued.
    /// </returns>
    internal async Task DownloadAsync(TelegramFeedEntry entry)
    {
        if (!entry.CanDownload || _downloads is null || TelegramResults.Request(entry.Audio) is not { } request ||
            !Queued.Add(entry.Audio.ReferenceId))
            return;
        OnPropertyChanged(nameof(Queued));
        await _downloads.EnqueueAsync(request);
    }
}

/// <summary>
/// The page of a channel: the rows are a virtualized list keyed by the message, so a change of the note or of «Новые: N» never
/// rebuilds them, and a row is rebuilt only when its own state changes.
/// </summary>
public sealed class TelegramChannelView : UserControl
{
    /// <summary>
    /// Builds the page.
    /// </summary>
    /// <param name="model">
    /// The model.
    /// </param>
    public TelegramChannelView(TelegramChannelViewModel model)
    {
        var lifetime = new CancellationTokenSource();
        var search = new TextBox { Name = "TelegramChannelSearch", PlaceholderText = TelegramTexts.SearchInChannel };
        AutomationProperties.SetName(search, TelegramTexts.SearchInChannel);
        var refresh = SettingsLayout.TextAction(TelegramTexts.Refresh, () => _ = model.RefreshAsync(lifetime.Token));
        refresh.Name = "TelegramRefresh";
        var note = SettingsLayout.Text("", "Subhead");
        note.Name = "TelegramFeedNote";
        AutomationProperties.SetLiveSetting(note, AutomationLiveSetting.Polite);
        var settings = SettingsLayout.TextAction(TelegramTexts.FeedSettings, model.OpenFeedSettings);
        settings.Name = "TelegramFeedSettings";
        var showNew = SettingsLayout.Button("", () => model.ShowNew());
        showNew.Name = "TelegramShowNew";
        showNew.HorizontalAlignment = HorizontalAlignment.Stretch;
        var skeleton = new StackPanel { Name = "TelegramFeedLoading", Spacing = 12 };
        for (var i = 0; i < 6; i++)
            skeleton.Children.Add(new Skeleton { Height = 48, HorizontalAlignment = HorizontalAlignment.Stretch });
        AutomationProperties.SetAccessibilityView(skeleton, AccessibilityView.Raw);
        var empty = new EmptyState(Icons.MusicNote, TelegramTexts.NoMusic, TelegramTexts.NoMusicText) { Name = "TelegramFeedEmpty" };
        var nothing = new EmptyState(Icons.Search, TelegramTexts.NothingFound, "", TelegramTexts.SearchEverywhere,
            new RelayCommand(model.SearchEverywhere)) { Name = "TelegramNothingFound" };
        var rows = new AvaloniaList<FeedRow>();
        var list = new ItemsControl
        {
            Name = "TelegramFeedRows",
            ItemsSource = rows,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<FeedRow>((row, _) => row is null ? new Panel() : Row(row), supportsRecycling: false),
        };
        var top = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        top.Place(search, 0);
        top.Place(refresh, 1);
        var banner = new StackPanel { Margin = new Thickness(16, 8, 16, 8), Spacing = 16 };
        banner.Children.AddRange([top, note, settings, showNew, skeleton, empty, nothing]);
        DockPanel.SetDock(banner, Dock.Top);
        var scroll = new ScrollViewer { Content = list, Margin = new Thickness(16, 0, 16, 0) };
        ScrollIndicator.ShowWhileScrolling(scroll);
        Content = SettingsLayout.PageWithContent(model.Channel.Title, new DockPanel { Children = { banner, scroll } });

        search.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter)
                _ = model.SearchAsync(search.Text ?? "", lifetime.Token);
        };
        search.TextChanged += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(search.Text) && model.Results is not null)
                _ = model.SearchAsync("", lifetime.Token);
        };
        model.SearchEverywhereRequested += SearchEverywhere;
        AttachedToVisualTree += (_, _) =>
        {
            if (lifetime.IsCancellationRequested)
            {
                lifetime.Dispose();
                lifetime = new();
            }
            model.PropertyChanged += Changed;
            model.FeedChanged += FeedChanged;
            RenderBanner();
            RenderRows();
            _ = model.OpenAsync(lifetime.Token);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= Changed;
            model.FeedChanged -= FeedChanged;
            lifetime.Cancel();
        };
        RenderBanner();
        RenderRows();

        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Dispatcher.UIThread.Post(() =>
        {
            if (args.PropertyName is nameof(TelegramChannelViewModel.Items) or nameof(TelegramChannelViewModel.Results) or
                nameof(TelegramChannelViewModel.Queued))
                RenderRows();
            RenderBanner();
        });

        // A refresh the screen did not start (the background one) changed the saved feed of this channel.
        void FeedChanged() => Dispatcher.UIThread.Post(() => _ = model.ReloadAsync(lifetime.Token));

        void RenderBanner()
        {
            var results = model.Results;
            note.Text = model.Note ?? "";
            note.IsVisible = model.Note is not null;
            settings.IsVisible = model.Note == TelegramTexts.FeedDisabled;
            showNew.Content = SettingsLayout.Text(TelegramTexts.NewItems(model.PendingNew));
            AutomationProperties.SetName(showNew, TelegramTexts.NewItems(model.PendingNew));
            showNew.IsVisible = results is null && model.PendingNew > 0;
            skeleton.IsVisible = results is null ? model.Loading && model.ShowSkeleton : model.Searching;
            empty.IsVisible = results is null && !model.Loading && model.Items.Count == 0;
            nothing.IsVisible = results is { Count: 0 } && !model.Searching;
        }

        void RenderRows()
        {
            var next = (model.Results ?? model.Items).Select(entry => new FeedRow(entry, model.Queued.Contains(entry.Audio.ReferenceId))).ToList();
            var common = Math.Min(next.Count, rows.Count);
            var prefix = 0;
            while (prefix < common && rows[prefix].Equals(next[prefix]))
                prefix++;
            var suffix = 0;
            while (suffix < common - prefix && rows[^(suffix + 1)].Equals(next[^(suffix + 1)]))
                suffix++;
            // Only the changed middle is replaced: the rows on either side keep their controls, focus and press state.
            if (rows.Count > prefix + suffix)
                rows.RemoveRange(prefix, rows.Count - prefix - suffix);
            if (next.Count > prefix + suffix)
                rows.InsertRange(prefix, next.GetRange(prefix, next.Count - prefix - suffix));
        }

        Control Row(FeedRow item)
        {
            var entry = item.Entry;
            var marks = new List<string>();
            if (entry.New)
                marks.Add(TelegramTexts.New);
            if (entry.Track.Kind != TelegramItemKind.Unsupported && !entry.Track.TagsRecognized)
                marks.Add(TelegramTexts.TagsUnknown);
            var details = TelegramTexts.Details(entry.Track, entry.Audio.File.Size);
            // The whole row is the button «Скачать»; a file the collection has, or one of a format the library does not take, is
            // a row without a press.
            var row = new SettingsRow(entry.Track.Title, activate: entry.CanDownload && !item.Queued ? () => _ = model.DownloadAsync(entry) : null)
            {
                Name = "TelegramItem" + entry.Audio.MessageId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Description = marks.Count == 0 ? details : details + " · " + string.Join(" · ", marks),
                Value = entry.Track.Kind == TelegramItemKind.Unsupported ? TelegramTexts.Unsupported
                    : entry.Owned ? TelegramTexts.Owned : item.Queued ? TelegramTexts.Queued : TelegramTexts.Download,
                Margin = new Thickness(0, 0, 0, 8),
            };
            return row;
        }

        void SearchEverywhere(string text)
        {
            // «Найти и скачать» with the text of the channel search, through the search tab of the shell.
            if (this.FindAncestorOfType<ShellView>()?.DataContext is not ShellViewModel shell)
                return;
            shell.OpenFindAndDownload();
            if (shell.Tabs.First(tab => tab.Id == TabId.Search).Stack.Root.ViewModel is IChannelLookupRoot lookup)
                _ = lookup.FindArtistAsync(text);
        }
    }

    /// <summary>
    /// A row of the list, equal to another while the same message shows the same state.
    /// </summary>
    private sealed record FeedRow(TelegramFeedEntry Entry, bool Queued)
    {
        public bool Equals(FeedRow? other) => other is not null && other.Entry.Audio.MessageId == Entry.Audio.MessageId &&
            other.Entry.Owned == Entry.Owned && other.Entry.New == Entry.New && other.Entry.Track.Kind == Entry.Track.Kind &&
            other.Queued == Queued;

        public override int GetHashCode() => HashCode.Combine(Entry.Audio.MessageId, Entry.Owned, Entry.New, Queued);
    }
}
