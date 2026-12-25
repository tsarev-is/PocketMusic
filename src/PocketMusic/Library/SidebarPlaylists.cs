using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Editions;
using PocketMusic.Home;
using PocketMusic.Texts;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Library;

/// <summary>
/// The playlists of the owner under the tabs of a wide window: one press away from any page.
/// </summary>
internal sealed class SidebarPlaylists : DockPanel
{
    private const int Most = 100;
    private const double CoverSize = 36;
    private readonly LibraryActions _actions;
    private readonly StackPanel _rows = new() { Name = "SidebarRows", Margin = new Thickness(8, 0, 8, 8) };
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private IReadOnlyList<ListRow> _shown = [];
    private int _generation;
    private bool _names = true;
    private readonly TextBlock _heading = Ui.Text(Strings.LibSectionPlaylists, "Subhead");
    private readonly Grid _top = new() { ColumnDefinitions = new("*,Auto") };

    /// <summary>
    /// Creates the list.
    /// </summary>
    /// <param name="actions">
    /// The library.
    /// </param>
    internal SidebarPlaylists(LibraryActions actions)
    {
        _actions = actions;
        Name = "SidebarPlaylists";
        var line = new Border { Height = 1, Margin = new Thickness(16, 12, 16, 8) };
        line.Role(Border.BackgroundProperty, "Line.Divider");
        _heading.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        AutomationProperties.SetHeadingLevel(_heading, 2);
        var add = Ui.IconButton(Icons.Add, Strings.LibCreate, () => actions.PlaylistSheets.NewPlaylist());
        add.Name = "SidebarNewPlaylist";
        ToolTip.SetTip(add, Strings.LibCreate);
        add.Width = add.Height = add.MinWidth = add.MinHeight = 36;
        _top.Place(_heading, 0);
        _top.Place(add, 1);
        ShowNames(true);
        SetDock(line, Dock.Top);
        SetDock(_top, Dock.Top);
        Children.AddRange([line, _top, new ScrollViewer { Content = _rows }]);
        AutomationProperties.SetName(this, Strings.Sidebar_Name);
        _refresh.Tick += (_, _) =>
        {
            _refresh.Stop();
            Load();
        };
        ViewLifetime.While(this, () =>
        {
            actions.Playlists.Changed += Schedule;
            actions.Changed += Schedule;
            actions.Changes.Changed += OnLibrary;
            Load();
        }, () =>
        {
            _generation++;
            _refresh.Stop();
            actions.Playlists.Changed -= Schedule;
            actions.Changed -= Schedule;
            actions.Changes.Changed -= OnLibrary;
        });
    }

    /// <summary>
    /// Shows the names beside the covers, or the covers alone with the names in their tips.
    /// </summary>
    /// <param name="shown">
    /// Whether there is room for the names.
    /// </param>
    internal void ShowNames(bool shown)
    {
        _names = shown;
        _heading.IsVisible = shown;
        _top.ColumnDefinitions[0].Width = shown ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        _top.HorizontalAlignment = shown ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        _top.Margin = shown ? new Thickness(24, 0, 8, 4) : new Thickness(0, 0, 0, 4);
        foreach (var row in _rows.Children.OfType<Button>())
            Fit(row);
    }

    private void Fit(Button row)
    {
        if (row.Content is not Grid { Children: [_, TextBlock name] } face) return;
        name.IsVisible = _names;
        face.ColumnSpacing = _names ? 12 : 0;
        ToolTip.SetTip(row, _names ? null : name.Text);
        ToolTip.SetPlacement(row, PlacementMode.Right);
    }

    private void OnLibrary(object? sender, Core.Library.LibraryChange e) => Schedule();

    private void Schedule() => Dispatcher.UIThread.Post(() =>
    {
        if (this.IsAttachedToVisualTree() && !_refresh.IsEnabled)
            _refresh.Start();
    });

    private void Load() => _actions.Run(async () =>
    {
        var generation = ++_generation;
        await _actions.Ready;
        var spec = new ListSpec(Section.Playlists, SortCatalog.Default(Section.Playlists), Limit: Most);
        var page = await _actions.Catalogue.List(spec).GetPageAsync(0);
        if (generation != _generation)
            return;
        // The mixes the app makes change by themselves: one row leads to their page, the rest are the lists the owner keeps.
        List<ListRow> rows = [new(0, Strings.LibFavorites, "", Section.Playlists), new(0, EditionTexts.Mixes, "", Section.Playlists, Status: "generated"), .. page.Where(row => row.Status != "generated").Take(Most)];
        if (rows.SequenceEqual(_shown))
            return;
        _shown = rows;
        _rows.SetChildren(rows.Select(Row).ToList());
    });

    private Control Row(ListRow row)
    {
        var mixes = row is { Id: 0, Status: "generated" };
        var liked = row.Id == 0 && !mixes;
        NavRef target = mixes ? new EditionsRef() : liked ? new FavoritesRef() : LibraryScreenModel.TargetOf(row);
        var art = new Artwork(CoverSize, 6);
        if (liked)
        {
            art.Placeholder.Text = Icons.Favorite;
            art.Placeholder.IsFilled = true;
            art.Placeholder.Role(TextBlock.ForegroundProperty, "Accent");
        }
        else if (mixes)
        {
            art.Placeholder.Text = Icons.GraphicEq;
            art.Placeholder.Role(TextBlock.ForegroundProperty, "Accent");
        }
        else if (row is { Id: > 0, Status: not "smart" })
        {
            art.Fallback = PlaceholderArt.Playlist;
            HomeArtwork.Bind(art, () => row.Cover is { } cover ? _actions.Artwork.LoadCoverAsync(cover, 160) : _actions.LoadPlaylistArtAsync(row.Id, 160), image => art.Source = image);
        }
        else
        {
            art.Placeholder.Text = row.Status == "smart" ? Icons.AutoAwesome : Icons.Folder;
        }

        var face = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, VerticalAlignment = VerticalAlignment.Center };
        face.Place(art, 0);
        face.Place(Ui.Text(row.Title, "Subhead"), 1);
        var button = Ui.Row(row.Title, () => _actions.Open(target));
        button.Content = face;
        button.MinHeight = 44;
        button.Padding = new Thickness(8, 4);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(button, row.Title);
        if (liked || row.Id > 0)
            button.MenuRequested += () => _actions.Run(() => _actions.MenuAsync(row, null));
        Fit(button);
        return button;
    }
}
