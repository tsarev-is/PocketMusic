using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Sources.Links;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Search;

/// <summary>
/// The page of an artist found in the network.
/// </summary>
/// <param name="BrowseId">
/// The ID of the artist.
/// </param>
/// <param name="Name">
/// The name.
/// </param>
/// <param name="Thumbnail">
/// The artist image shown by the search result.
/// </param>
/// <param name="Source">
/// The source of the artist.
/// </param>
/// <param name="Mbid">
/// The MBID of one of several artists of MusicBrainz with this name, chosen in the results; <see langword="null"/> otherwise.
/// </param>
public sealed record NetworkArtistRef(string? BrowseId, string Name, string? Thumbnail = null, string Source = "YouTubeMusic", string? Mbid = null) : NavRef
{
    internal PlaceholderArt? ArtistPlaceholder { get; init; }
}

/// <summary>
/// The page of an album found in the network.
/// </summary>
/// <param name="BrowseId">
/// The ID of the album.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="Thumbnail">
/// The album image shown by the search result.
/// </param>
public sealed record NetworkAlbumRef(string BrowseId, string Title, string? Artist, string Source = "YouTubeMusic", string? SourcePageId = null, string? Thumbnail = null) : NavRef
{
    internal Core.Acquisition.Discography.DiscographyEdition? Prepared { get; init; }
    internal MusicLink? SharedLink { get; init; }

    /// <summary>
    /// The search of the shared link that opened the page by itself: the page reads its album as part of that search.
    /// </summary>
    internal Core.Metadata.Outbound.OutboundIntent? LinkSearch { get; init; }
}

/// <summary>
/// Registers the pages of network artists and albums.
/// </summary>
public static class NetworkPages
{
    /// <summary>
    /// Adds the routes.
    /// </summary>
    /// <param name="pages">
    /// The registry of the shell.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    public static void Register(PageRegistry pages, IServiceProvider services)
    {
        services.GetRequiredService<PocketMusic.Discography.DiscographyPages>().Register(pages);
        pages.Register<SoulseekFolderRef>(target => new SoulseekFolderViewModel(target.Hit,
                services.GetRequiredService<Core.Sources.Soulseek.SoulseekSearch>(), services.GetRequiredService<NetworkSearchActions>()),
            model => new SoulseekFolderView((SoulseekFolderViewModel)model));
        pages.Register<SoundCloudAccountRef>(target => new SoundCloudAccountViewModel(target,
                services.GetRequiredService<Core.Sources.SoundCloud.SoundCloudCatalog>(), services.GetService<Core.Search.Online.CollectionMatcher>(),
                services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SoundCloudAccountViewModel>>(), services.GetService<Core.Search.Online.AlbumTotals>()),
            context => new SoundCloudAccountView((SoundCloudAccountViewModel)context, services));
    }
}

internal static class NetworkPageParts
{
    internal static Control Header(string title, ShellViewModel? shell, Action? showMenu = null)
    {
        var header = new Grid { ColumnDefinitions = new("Auto,*,Auto"), MinHeight = 48, Margin = new Thickness(4, 0, 16, 0) };
        header.Place(Ui.IconButton(Icons.ArrowBack, Strings.LibBack, () => shell?.HandleBack()), 0);
        var text = Ui.Text(title, "Title2", 1);
        text.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(text, 1);
        header.Place(text, 1);
        if (showMenu is not null)
            header.Place(Ui.IconButton(Icons.MoreVert, Texts.ShellTexts.More, showMenu), 2);
        return header;
    }

    internal static Control Notice(string name, string glyph, string title, string text, string? action = null, Action? click = null)
    {
        var state = action is null || click is null
            ? new EmptyState(glyph, title, text) { Name = name, Margin = new Thickness(24, 40) }
            : new EmptyState(glyph, title, text, action, new CommunityToolkit.Mvvm.Input.RelayCommand(click)) { Name = name, Margin = new Thickness(24, 40) };
        foreach (var button in state.Children.OfType<Button>())
        {
            button.HorizontalAlignment = HorizontalAlignment.Center;
            if (button.Content is string label)
                AutomationProperties.SetName(button, label);
        }

        return state;
    }
}
