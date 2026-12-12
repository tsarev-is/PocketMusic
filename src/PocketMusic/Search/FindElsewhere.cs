using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;

namespace PocketMusic.Search;

internal static class FindElsewhere
{
    internal static MenuAction Action(SearchIntent intent, ShellViewModel? shell, bool online = true) =>
        new(online ? OnlineSearchTexts.FindElsewhere : OnlineSearchTexts.FindInNetworkButton, Icons.Search, () =>
        {
            if (shell is not null)
                _ = shell.OpenFindAndDownloadAsync(intent);
            return null;
        }, shell is not null);

    internal static SearchIntent ForResult(RawResult copy, string? artist = null, string? title = null)
    {
        var origin = new SearchCopyOrigin(copy.Source, copy.Id);
        artist ??= copy.Artists.FirstOrDefault();
        return copy.Kind == RawKind.Album ? SearchIntent.Album(artist, title ?? copy.Title, origin)
            : SearchIntent.Track(artist, title ?? copy.Title, origin);
    }
}
