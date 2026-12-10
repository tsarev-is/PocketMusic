using PocketMusic.Core.Sources.Bandcamp;

namespace PocketMusic.Core.Metadata.Outbound;

internal static class OutboundRegistry
{
    internal static OutboundProvider? HttpProvider(OutboundOperation? operation, Uri uri, HttpMethod method, bool redirect)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            return null;

        var path = uri.AbsolutePath;
        if (uri.IdnHost == "music.youtube.com" && method == HttpMethod.Post)
        {
            if (operation == OutboundOperation.CoverFromSources && path is "/youtubei/v1/search" or "/youtubei/v1/browse")
                return OutboundProvider.YouTubeMusic;
            if (path == "/youtubei/v1/browse" && operation == OutboundOperation.Download)
                return OutboundProvider.YouTubeMusic;
            if (path == "/youtubei/v1/browse" && operation == OutboundOperation.CopyLookup)
                return OutboundProvider.YouTubeMusic;
            if (path == "/youtubei/v1/search" && operation is OutboundOperation.SourceSearch or OutboundOperation.CopyLookup ||
                path == "/youtubei/v1/browse" && operation == OutboundOperation.ArtistCatalog)
                return OutboundProvider.YouTubeMusic;
        }

        if (uri.IdnHost == "bandcamp.com" && !redirect)
        {
            if (method == HttpMethod.Post && uri.Query.Length == 0 && path == BandcampAddresses.Search &&
                operation is OutboundOperation.SourceSearch or OutboundOperation.ArtistCatalog)
                return OutboundProvider.Bandcamp;
            if (method == HttpMethod.Get && (path == BandcampAddresses.Band && operation == OutboundOperation.ArtistCatalog ||
                path == BandcampAddresses.Release && operation is OutboundOperation.SourceSearch or OutboundOperation.ArtistCatalog or OutboundOperation.Download))
                return OutboundProvider.Bandcamp;
        }

        if (method == HttpMethod.Get &&
            (operation == OutboundOperation.Download && BandcampAddresses.IsMedia(uri) ||
             operation is OutboundOperation.SourceSearch or OutboundOperation.ArtistCatalog && BandcampAddresses.IsArtwork(uri)))
            return OutboundProvider.Bandcamp;

        if (operation == OutboundOperation.Preview && method == HttpMethod.Get)
        {
            if (BandcampAddresses.IsMedia(uri) || !redirect && uri.IdnHost == "bandcamp.com" && path == BandcampAddresses.Release)
                return OutboundProvider.Bandcamp;
            if (uri.IdnHost.EndsWith(".googlevideo.com", StringComparison.Ordinal))
                return OutboundProvider.YouTubeMusic;
        }

        if (method != HttpMethod.Get)
            return null;

        if (operation == OutboundOperation.CoverFromSources && path.Length > 1 && uri.Query.Length == 0 &&
            uri.IdnHost.EndsWith(".googleusercontent.com", StringComparison.Ordinal))
            return OutboundProvider.YouTubeMusic;
        if (!redirect && operation == OutboundOperation.AcoustIdLookup && uri.IdnHost == "api.acoustid.org" && path == "/v2/lookup")
            return OutboundProvider.AcoustID;

        // The stream of a preview, which the extractor resolved for the copy the owner chose: the media servers of YouTube and nothing else.
        if (operation == OutboundOperation.Download && uri.IdnHost.EndsWith(".googlevideo.com", StringComparison.Ordinal))
            return OutboundProvider.YouTubeMusic;

        if (operation == OutboundOperation.ArtistCatalog && !redirect && uri.Query.Length == 0 &&
            (uri.IdnHost == "lh3.googleusercontent.com" && path.Length > 1 ||
             uri.IdnHost == "i.ytimg.com" && path.StartsWith("/vi/", StringComparison.Ordinal)))
            return OutboundProvider.YouTubeMusic;

        if (operation == OutboundOperation.ArtistCatalog && !redirect && uri.Query.Length == 0 &&
            uri.IdnHost is "yt3.googleusercontent.com" or "yt3.ggpht.com" && path.Length > 1)
            return OutboundProvider.YouTubeMusic;

        // The pictures of the results of a search the owner started: the image hosts of YouTube Music and nothing else.
        if (operation == OutboundOperation.SourceSearch && uri.IdnHost is "yt3.googleusercontent.com" or "lh3.googleusercontent.com" or "yt3.ggpht.com" or "i.ytimg.com")
            return OutboundProvider.YouTubeMusic;

        if (operation is OutboundOperation.ArtistCatalog or OutboundOperation.FileEnrichment)
        {
            if (uri.IdnHost == "musicbrainz.org" && path.StartsWith("/ws/2/", StringComparison.Ordinal))
                return OutboundProvider.MusicBrainz;
            if (uri.IdnHost == "coverartarchive.org" &&
                (path.StartsWith("/release/", StringComparison.Ordinal) || path.StartsWith("/release-group/", StringComparison.Ordinal)))
                return OutboundProvider.CoverArtArchive;
            if (redirect && (uri.IdnHost == "archive.org" || uri.IdnHost.EndsWith(".archive.org", StringComparison.Ordinal))
                && path.Contains("/mbid-", StringComparison.Ordinal))
                return OutboundProvider.CoverArtArchive;
        }

        // Lyrics: the lookup by the tags of a track and the search that follows a lookup without an answer; no redirect is followed.
        if (operation == OutboundOperation.FileEnrichment && !redirect && uri.IdnHost == "lrclib.net" && path is "/api/get" or "/api/search")
            return OutboundProvider.Lrclib;

        if (operation == OutboundOperation.ExtractorUpdate && (uri.IdnHost switch
        {
            "api.github.com" => uri.Query.Length == 0 && path is ("/repos/yt-dlp/yt-dlp/releases/latest" or "/repos/yt-dlp/yt-dlp-nightly-builds/releases/latest"),
            "github.com" => uri.Query.Length == 0 && path.Split('/') is
                ["", "yt-dlp", "yt-dlp" or "yt-dlp-nightly-builds", "releases", "download", var tag, "yt-dlp" or "SHA2-256SUMS" or "SHA2-256SUMS.sig"]
                && Extractor.ExtractorVersionStore.IsTag(tag),
            "release-assets.githubusercontent.com" or "objects.githubusercontent.com" => redirect,
            _ => false,
        }))
            return OutboundProvider.GitHub;

        return null;
    }

    internal static bool AllowsProcess(OutboundOperation operation, OutboundProvider provider) => operation switch
    {
        OutboundOperation.SourceSearch or OutboundOperation.CopyLookup => provider == OutboundProvider.YouTubeMusic,
        OutboundOperation.ArtistCatalog =>
            provider is OutboundProvider.YouTube or OutboundProvider.YouTubeMusic,
        OutboundOperation.Preview => provider is OutboundProvider.YouTube or OutboundProvider.YouTubeMusic,
        OutboundOperation.Download => provider is OutboundProvider.YouTube or OutboundProvider.YouTubeMusic
            or OutboundProvider.SoundCloud or OutboundProvider.ExtractorSite,
        _ => false,
    };
}
