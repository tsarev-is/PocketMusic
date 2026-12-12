using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Library;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Discography;

/// <summary>
/// «Подписки»: the list of the subscriptions, opened from «Библиотека → Исполнители» and from the notification of new releases.
/// </summary>
public sealed record FollowedArtistsRef : NavRef;

/// <summary>
/// The subscriptions by name with their mode, types and last check, and the new releases of the last 14 days with what their download
/// does now. A tap on a subscription opens its settings; ⋮ has «Отписаться». The rows are a virtualized list updated in place.
/// </summary>
internal sealed class FollowedArtistsView : UserControl
{
    private readonly ArtistFollows _follows;
    private readonly ExternalServices? _services;
    private readonly INavigator? _navigator;
    private readonly TimeProvider _time;
    private readonly DownloadJobStore? _jobs;
    private readonly ObservableCollection<FollowItem> _items = [];
    private readonly RowListBox _rows;
    private readonly EmptyState _empty;
    private readonly StackPanel _off;
    private bool _scheduled;
    private int _version;

    internal FollowedArtistsView(ArtistFollows follows, ExternalServices? services, INavigator? navigator, TimeProvider time,
        DownloadJobStore? jobs = null)
    {
        _follows = follows;
        _services = services;
        _navigator = navigator;
        _time = time;
        _jobs = jobs;
        _rows = new RowListBox
        {
            Name = "FollowedArtists",
            ItemsSource = _items,
            ItemTemplate = new FuncDataTemplate<FollowItem>((item, _) => item is null ? null : Row(item)),
        };
        _empty = new EmptyState(Icons.Person, FollowTexts.EmptyTitle, FollowTexts.EmptyText, FollowTexts.EmptyAction,
            new RelayCommand(OpenArtists)) { Name = "FollowedArtistsEmpty", IsVisible = false };
        var off = Ui.Text(FollowTexts.CheckOff, "Subhead", 3);
        off.Name = "FollowCheckOff";
        _off = new StackPanel
        {
            Spacing = 8, IsVisible = false,
            Children = { off, Ui.Button(FollowTexts.TurnOn, () => _services?.SetNewReleasesEnabled(true), "secondary") },
        };
        var panel = new DockPanel { Margin = new Thickness(16, 8, 16, 24) };
        DockPanel.SetDock(_off, Dock.Top);
        panel.Children.Add(_off);
        panel.Children.Add(new Panel { Children = { _rows, _empty } });
        Content = SettingsLayout.PageWithContent(FollowTexts.Title, panel);
        void OnToggled(object? sender, EventArgs args) => Schedule();
        AttachedToVisualTree += (_, _) =>
        {
            follows.Changed += Schedule;
            if (jobs is not null)
                jobs.Changed += Schedule;
            if (services is not null)
                services.OperationToggled += OnToggled;
            // One read: the subscriptions it publishes render the list.
            _ = follows.LoadAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            follows.Changed -= Schedule;
            if (jobs is not null)
                jobs.Changed -= Schedule;
            if (services is not null)
                services.OperationToggled -= OnToggled;
        };
    }

    // Changes that come together (a check, the progress of downloads) render once.
    private void Schedule() => Dispatcher.UIThread.Post(() =>
    {
        if (_scheduled)
            return;
        _scheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scheduled = false;
            _ = RenderAsync();
        }, DispatcherPriority.Background);
    });

    private async Task RenderAsync()
    {
        var version = ++_version;
        var releases = await _follows.NewReleasesAsync();
        var states = new List<(FollowedRelease Release, string Status)>();
        foreach (var release in releases)
        {
            var job = release is { AutoState: "queued", JobId: { } id } && _jobs is not null ? await _jobs.GetAsync(id) : null;
            states.Add((release, FollowTexts.Status(release, job)));
        }

        if (version != _version)
            return;
        var artists = _follows.Current;
        _off.IsVisible = _services?.IsOperationEnabled(OutboundOperation.NewReleases) == false;
        _empty.IsVisible = artists.Count == 0;
        _rows.IsVisible = artists.Count > 0;
        var next = new List<FollowItem>();
        if (artists.Count > 0)
        {
            if (states.Count > 0)
            {
                next.Add(new HeadingItem("releases", FollowTexts.NewReleases));
                next.AddRange(states.Select(s => new ReleaseItem("release." + s.Release.ArtistId + "." + s.Release.Key, s.Release,
                    FollowTexts.Release(s.Release, s.Status))));
            }

            next.Add(new HeadingItem("artists", FollowTexts.Subscriptions(artists.Count)));
            var now = _time.GetUtcNow();
            next.AddRange(artists.Select(a => new ArtistItem("artist." + a.Id, a, FollowTexts.Summary(a) + "\n" + FollowTexts.Check(a, now))));
        }

        Apply(next);
    }

    // The rows that did not change keep their controls: a row is replaced only where its content differs.
    private void Apply(IReadOnlyList<FollowItem> next)
    {
        for (var i = 0; i < next.Count; i++)
        {
            if (i < _items.Count && _items[i].Equals(next[i]))
                continue;
            var existing = FindIndex(next[i].Key, i);
            if (existing > i)
            {
                _items.Move(existing, i);
                if (!_items[i].Equals(next[i]))
                    _items[i] = next[i];
            }
            else if (existing == i)
                _items[i] = next[i];
            else
                _items.Insert(i, next[i]);
        }

        while (_items.Count > next.Count)
            _items.RemoveAt(_items.Count - 1);
    }

    private int FindIndex(string key, int from)
    {
        for (var i = from; i < _items.Count; i++)
            if (_items[i].Key == key)
                return i;
        return -1;
    }

    // «Исполнители» of the empty list: the library at its section of artists, wherever the list was opened from.
    private void OpenArtists()
    {
        if (Ui.Service<ShellViewModel>() is not { } shell)
            return;
        var library = shell.Tabs.First(t => t.Id == TabId.Library);
        library.Stack.PopToRoot();
        (library.Stack.Root.ViewModel as LibraryScreenModel)?.ShowSection(Section.Artists);
        if (shell.SelectedTab != library)
            shell.SelectTab(TabId.Library);
    }

    private Control Row(FollowItem item) => item switch
    {
        HeadingItem heading => SettingsLayout.Heading(heading.Text, "Title2", 2),
        ReleaseItem release => ReleaseRow(release),
        ArtistItem artist => ArtistRow(artist),
        _ => new Panel(),
    };

    private SettingsRow ReleaseRow(ReleaseItem item)
    {
        var release = item.Release;
        return new SettingsRow(release.Title, Strings.SettingsOpen, () => _navigator?.Open(new DiscographyAlbumRef(
            new DiscographyArtist(release.Artist, release.ArtistId), new CatalogRelease(release.Key, release.Title, release.Types, release.Date),
            _follows.Find(release.ArtistId)?.Mbid)))
        {
            Description = item.Description,
            Name = "FollowRelease." + release.Key,
        };
    }

    private SettingsRow ArtistRow(ArtistItem item)
    {
        var artist = item.Artist;
        var row = new SettingsRow(artist.Name, Strings.SettingsOpen, () => ArtistFollowUi.ShowSettings(this, artist.Id))
        {
            Description = item.Description,
            Name = "FollowedArtist." + artist.Id,
        };
        var more = Ui.IconButton(Icons.MoreVert, "Действия · " + artist.Name, () =>
        {
            if (ArtistFollowUi.Host(this) is not { } host)
                return;
            var unfollow = new SettingsRow(FollowTexts.Unfollow, Strings.SettingsOpen, () =>
            {
                host.TryCloseTop();
                _ = ArtistFollowUi.UnfollowAsync(artist.Id);
            });
            host.Show(new BottomSheet(PlayerSheets.Header(artist.Name), unfollow));
        });
        row.SetAction(more);
        return row;
    }

    private abstract record FollowItem(string Key);

    private sealed record HeadingItem(string Key, string Text) : FollowItem(Key);

    private sealed record ReleaseItem(string Key, FollowedRelease Release, string Description) : FollowItem(Key);

    private sealed record ArtistItem(string Key, FollowedArtist Artist, string Description) : FollowItem(Key);
}
