using PocketMusic.Core.Sources.Links;
using PocketMusic.Core.Sources.Bandcamp;

namespace PocketMusic.Core.Metadata.Outbound;

internal static class OutboundRegistry
{
    /// <summary>
    /// The provider an operation may ask at an address, or <see langword="null"/> when it may not.
    /// </summary>
    /// <param name="operation">
    /// The action of the owner or of the background work.
    /// </param>
    /// <param name="uri">
    /// The address.
    /// </param>
    /// <param name="method">
    /// The method of the request.
    /// </param>
    /// <param name="redirect">
    /// Whether a server sent the request here.
    /// </param>
    /// <param name="models">
    /// The files of the sound models this app pins; without them the download of a model has no address at all.
    /// </param>
    /// <param name="radio">
    /// The addresses «Интернет-радио» may reach now; without them no radio request has an address at all.
    /// </param>
    /// <param name="podcastAddress">
    /// The one address authorized by this action.
    /// </param>
    internal static OutboundProvider? HttpProvider(OutboundOperation? operation, Uri uri, HttpMethod method, bool redirect,
        IReadOnlyList<Analysis.Sound.SoundModelFile>? models = null, RadioAllowlist? radio = null, Uri? podcastAddress = null, bool podcastVideos = false)
    {
        if (podcastVideos)
            return VideoPodcastProvider(operation, uri, method, redirect, podcastAddress);
        // YouTube has a switch of its own: a feed, a redirect of it, a cover or a file on its servers never goes under the consent for podcasts.
        if (operation is OutboundOperation.PodcastFeed or OutboundOperation.PodcastEpisode)
            return method == HttpMethod.Get && Podcasts.PodcastHttp.Valid(uri) && !Podcasts.YouTubeFeed.IsHost(uri) && podcastAddress is not null
                && (redirect || uri.AbsoluteUri == podcastAddress.AbsoluteUri) ? OutboundProvider.PodcastHost : null;
        if (operation == OutboundOperation.PodcastSearch)
            return method == HttpMethod.Get && !redirect && uri.AbsoluteUri == podcastAddress?.AbsoluteUri
                && Podcasts.PodcastSearchClient.IsSearch(uri) ? OutboundProvider.ITunes : null;

        if (operation == OutboundOperation.RadioStream)
            return method == HttpMethod.Get && radio?.IsStream(uri, redirect) == true ? OutboundProvider.RadioStation : null;

        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            return null;

        // «Каталог радиостанций»: the search, the genres and the countries on a server of the DNS list of Radio Browser, and the logos of
        // the shown stations. The catalog never hears which station plays: its click and vote addresses are never reached.
        if (operation == OutboundOperation.RadioCatalog)
            return method == HttpMethod.Get && !redirect && radio is not null &&
                (radio.IsServer(uri) && uri.AbsolutePath is "/json/stations/search" or "/json/tags" or "/json/countries" || radio.IsLogo(uri))
                ? OutboundProvider.RadioBrowser : null;


        var path = uri.AbsolutePath;
        // «Скачать модель»: the pinned addresses and nothing else; Hugging Face hands its files over to its own storage.
        if (operation == OutboundOperation.SoundModelDownload)
            return method != HttpMethod.Get ? null
                : redirect ? uri.IdnHost.EndsWith(".hf.co", StringComparison.Ordinal) ? OutboundProvider.HuggingFace : null
                : models?.FirstOrDefault(file => file.Source == uri)?.Provider;

        if (operation == OutboundOperation.MusicLinkResolve)
            return method == HttpMethod.Get && !redirect && uri.Fragment.Length == 0 ? MusicProvider(uri) : null;

        if (operation == OutboundOperation.CoverFromSources)
            return (method == HttpMethod.Get && IsCoverImage(uri) ||
                    !redirect && method == HttpMethod.Post && uri.IdnHost == "music.youtube.com" &&
                    uri.Query.Length == 0 && uri.Fragment.Length == 0 && path is "/youtubei/v1/search" or "/youtubei/v1/browse")
                ? OutboundProvider.YouTubeMusic : null;

        // «Улучшение копий»: the search by the artist and the title; its streams go through yt-dlp.
        if (operation == OutboundOperation.QualityUpgrade)
            return !redirect && method == HttpMethod.Post && uri.IdnHost == "music.youtube.com" && uri.Query.Length == 0 &&
                path == "/youtubei/v1/search" ? OutboundProvider.YouTubeMusic : null;

        // «Перепроверка желаемого»: what a search of the owner and a download of the chosen copy may reach in the three sources, and nothing
        // else: no catalog of music data and no archive of covers.
        if (operation == OutboundOperation.WishlistRecheck)
            return HttpProvider(OutboundOperation.SourceSearch, uri, method, redirect) ??
                (HttpProvider(OutboundOperation.Download, uri, method, redirect) is
                    (OutboundProvider.YouTubeMusic or OutboundProvider.SoundCloud or OutboundProvider.Bandcamp) and var provider ? provider : null);

        // «Автоматическая замена копий»: the download of the copy the check found, and nothing else: no search, no catalog of music data and no
        // archive of covers.
        if (operation == OutboundOperation.QualityReplacement)
            return HttpProvider(OutboundOperation.Download, uri, method, redirect) is
                (OutboundProvider.YouTubeMusic or OutboundProvider.SoundCloud or OutboundProvider.Bandcamp) and var copy ? copy : null;

        // «Проверка качества альбомов»: the search of an album and the tracklists of what it found, and the edition of the album by its ID. No
        // cover, no stream, no redirect.
        if (operation == OutboundOperation.AlbumQualityCheck)
            return redirect ? null : (uri.IdnHost, method.Method, uri.AbsolutePath) switch
            {
                ("music.youtube.com", "POST", "/youtubei/v1/search" or "/youtubei/v1/browse") when uri.Query.Length == 0 => OutboundProvider.YouTubeMusic,
                ("bandcamp.com", "POST", BandcampAddresses.Search) when uri.Query.Length == 0 => OutboundProvider.Bandcamp,
                ("bandcamp.com", "GET", BandcampAddresses.Release) => OutboundProvider.Bandcamp,
                ("musicbrainz.org", "GET", "/ws/2/release") => OutboundProvider.MusicBrainz,
                _ => null,
            };

        if (operation == OutboundOperation.RestoredSearchArtwork)
            return method == HttpMethod.Get ? SearchArtworkProvider(uri, redirect) : null;
        if (operation == OutboundOperation.SourceSearch && method == HttpMethod.Get &&
            SearchArtworkProvider(uri, redirect) is { } artwork)
            return artwork;

        if (uri.IdnHost == "music.youtube.com" && method == HttpMethod.Post)
        {
            if (path == "/youtubei/v1/browse" && operation == OutboundOperation.Download)
                return OutboundProvider.YouTubeMusic;
            if (path == "/youtubei/v1/browse" && operation == OutboundOperation.CopyLookup)
                return OutboundProvider.YouTubeMusic;
            // The page of an artist: the name of the artist for its other songs, and the ID of a recording of it for the channel that
            // published it.
            if (operation == OutboundOperation.ArtistCatalog && !redirect && uri.Query.Length == 0 && path is "/youtubei/v1/search" or "/youtubei/v1/player")
                return OutboundProvider.YouTubeMusic;
            // A search reads the tracklist of an album it found only for the album a shared link opens by itself.
            if (path == "/youtubei/v1/search" && operation is OutboundOperation.SourceSearch or OutboundOperation.CopyLookup or OutboundOperation.DiscoveryCandidates ||
                path == "/youtubei/v1/browse" && operation is OutboundOperation.ArtistCatalog or OutboundOperation.SourceSearch)
                return OutboundProvider.YouTubeMusic;
            // Lyrics LRCLIB does not have: the ID of the song the file came from, or its artist and title, and the page of its lyrics.
            if (operation == OutboundOperation.FileEnrichment && !redirect && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
                path is "/youtubei/v1/search" or "/youtubei/v1/next" or "/youtubei/v1/browse")
                return OutboundProvider.YouTubeMusic;
            // «Поток трека из сети» and a preview: the ID of the track for the address of its audio, from the client of the search, the request
            // of the kind yt-dlp makes for it. Nothing follows a redirect.
            if (path == "/youtubei/v1/player" && !redirect && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
                operation is OutboundOperation.NetworkTrackStream or OutboundOperation.Preview)
                return OutboundProvider.YouTubeMusic;
        }

        if (uri.IdnHost == "bandcamp.com" && !redirect)
        {
            if (method == HttpMethod.Post && uri.Query.Length == 0 && path == BandcampAddresses.Search &&
                operation is OutboundOperation.SourceSearch or OutboundOperation.ArtistCatalog or OutboundOperation.DiscoveryCandidates)
                return OutboundProvider.Bandcamp;
            // New releases of a style: the name of the style is all that goes out.
            if (method == HttpMethod.Post && uri.Query.Length == 0 && path == BandcampAddresses.Discover && operation == OutboundOperation.DiscoveryCandidates)
                return OutboundProvider.Bandcamp;
            if (method == HttpMethod.Get && (path == BandcampAddresses.Band && operation == OutboundOperation.ArtistCatalog ||
                path == BandcampAddresses.Release && operation is OutboundOperation.SourceSearch or OutboundOperation.ArtistCatalog or OutboundOperation.Download))
                return OutboundProvider.Bandcamp;
        }

        if (method == HttpMethod.Get &&
            (operation == OutboundOperation.Download && BandcampAddresses.IsMedia(uri) ||
             operation == OutboundOperation.ArtistCatalog && BandcampAddresses.IsArtwork(uri)))
            return OutboundProvider.Bandcamp;

        // «Поток трека из сети»: the media servers of YouTube, whose address comes from yt-dlp, and the cover of the track from the same service.
        if (operation == OutboundOperation.NetworkTrackStream)
            return method == HttpMethod.Get && (uri.IdnHost.EndsWith(".googlevideo.com", StringComparison.Ordinal) ||
                SearchArtworkProvider(uri, redirect) == OutboundProvider.YouTubeMusic) ? OutboundProvider.YouTubeMusic : null;

        // The night search hears a fragment of a candidate the way a preview plays one, under its own operation.
        if (operation is OutboundOperation.Preview or OutboundOperation.DiscoveryCandidates && method == HttpMethod.Get)
        {
            if (BandcampAddresses.IsMedia(uri) || !redirect && uri.IdnHost == "bandcamp.com" && path == BandcampAddresses.Release)
                return OutboundProvider.Bandcamp;
            if (uri.IdnHost.EndsWith(".googlevideo.com", StringComparison.Ordinal))
                return OutboundProvider.YouTubeMusic;
        }

        if (method != HttpMethod.Get)
            return null;

        if (operation == OutboundOperation.Download && uri.Query.Length == 0)
        {
            if (BandcampAddresses.IsArtwork(uri))
                return OutboundProvider.Bandcamp;
            if (uri.IdnHost is "lh3.googleusercontent.com" or "yt3.googleusercontent.com" && path.Length > 1)
                return OutboundProvider.YouTubeMusic;
            if (uri.IdnHost is "i.ytimg.com" && DownloadArtworkAddresses.IsYouTubeThumbnail(path))
                return OutboundProvider.YouTubeMusic;
            if (uri.IdnHost.EndsWith(".sndcdn.com", StringComparison.Ordinal) && uri.IdnHost[0] == 'i' &&
                path.StartsWith("/artworks-", StringComparison.Ordinal))
                return OutboundProvider.SoundCloud;
        }
        if (SoundCloudProvider(operation, uri, redirect) is { } soundCloud)
            return soundCloud;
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

        // Similar artists: the MusicBrainz ID of an artist goes out, or the name with one track to learn the ID, and nothing follows a redirect.
        if (operation == OutboundOperation.ArtistSimilarity)
        {
            if (redirect)
                return null;
            if (uri.IdnHost == "labs.api.listenbrainz.org" && (path == ListenBrainz.ListenBrainzClient.Path && ListenBrainz.ListenBrainzClient.IsQuery(uri.Query) ||
                path == ListenBrainz.ListenBrainzClient.LookupPath && ListenBrainz.ListenBrainzClient.IsLookup(uri.Query)))
                return OutboundProvider.ListenBrainz;
            return uri.IdnHost == "musicbrainz.org" && (path == "/ws/2/recording" && MusicBrainz.MusicBrainzClient.IsArtistQuery(uri.Query) ||
                path.Split('/') is ["", "ws", "2", "artist", var artist] && Guid.TryParseExact(artist, "D", out _) &&
                uri.Query == MusicBrainz.MusicBrainzClient.RelationsQuery) ? OutboundProvider.MusicBrainz : null;
        }

        // The common feed of new releases: one fixed address for everybody, filtered on the phone.
        if (operation == OutboundOperation.NewReleases && !redirect && uri.IdnHost == "api.listenbrainz.org" &&
            path == ListenBrainz.ListenBrainzClient.FreshPath && uri.Query == ListenBrainz.ListenBrainzClient.FreshQuery)
            return OutboundProvider.ListenBrainz;

        if (operation is OutboundOperation.ArtistCatalog or OutboundOperation.FileEnrichment or OutboundOperation.NewReleases)
        {
            if (uri.IdnHost == "musicbrainz.org" && path.StartsWith("/ws/2/", StringComparison.Ordinal))
                return OutboundProvider.MusicBrainz;
        }
        if (operation is OutboundOperation.ArtistCatalog or OutboundOperation.FileEnrichment or OutboundOperation.Download)
        {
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

        if (operation == OutboundOperation.AppUpdate && (uri.IdnHost switch
        {
            "api.github.com" => uri.AbsoluteUri == Updates.AppRelease.Latest.AbsoluteUri || Enumerable.Range(1, Updates.AppRelease.ListPages).Any(page => uri.AbsoluteUri == Updates.AppRelease.Page(page).AbsoluteUri),
            "github.com" => uri.Query.Length == 0 && Updates.AppRelease.IsPackagePath(path),
            "release-assets.githubusercontent.com" or "objects.githubusercontent.com" => redirect,
            _ => false,
        }))
            return OutboundProvider.GitHub;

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

    // A channel or a playlist of YouTube among the podcasts: its public feed, the ID of a shared video for the channel that published it, its
    // cover, and the media servers for the audio of an episode. Only the audio may move, and only among the media servers.
    private static OutboundProvider? VideoPodcastProvider(OutboundOperation? operation, Uri uri, HttpMethod method, bool redirect, Uri? address)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            return null;
        if (operation == OutboundOperation.PodcastEpisode)
            return method == HttpMethod.Get && Podcasts.YouTubeFeed.IsMedia(uri) ? OutboundProvider.YouTubeMusic : null;
        if (operation != OutboundOperation.PodcastFeed || redirect || uri.Fragment.Length != 0)
            return null;
        if (method == HttpMethod.Post)
            return uri.IdnHost == "music.youtube.com" && uri.AbsolutePath == "/youtubei/v1/player" && uri.Query.Length == 0 ? OutboundProvider.YouTubeMusic : null;
        return method == HttpMethod.Get && uri.AbsoluteUri == address?.AbsoluteUri &&
            (Podcasts.YouTubeFeed.Is(uri) || Podcasts.YouTubeFeed.IsPicture(uri)) ? OutboundProvider.YouTube : null;
    }

    private static OutboundProvider? MusicProvider(Uri uri)
    {
        if (uri.IdnHost == "api.deezer.com" && uri.Query.Length == 0 &&
            uri.AbsolutePath.Split('/') is ["", "track" or "album" or "artist", var id] && IsNumber(id))
            return OutboundProvider.Deezer;
        if (uri.IdnHost == "itunes.apple.com" && uri.AbsolutePath == "/lookup" &&
            uri.Query.Split('&') is [var item, var country] && item.StartsWith("?id=", StringComparison.Ordinal) &&
            IsNumber(item[4..]) && country.StartsWith("country=", StringComparison.Ordinal) &&
            country.Length == 10 && country[8..].All(char.IsAsciiLetter))
            return OutboundProvider.AppleMusic;
        if (uri.IdnHost == "open.spotify.com" && uri.AbsolutePath == "/oembed" && uri.Query.StartsWith("?url=", StringComparison.Ordinal))
            return SpotifyPage(Uri.UnescapeDataString(uri.Query[5..])) ? OutboundProvider.Spotify : null;
        if (uri.Query.Length != 0 || MusicLinks.Parse(uri.AbsoluteUri) is not { } link || link.Url != uri.AbsoluteUri)
            return null;
        if (link.Kind == MusicLinkKind.Short)
            return link.Service;
        return link.Kind is MusicLinkKind.Track or MusicLinkKind.Album or MusicLinkKind.Artist &&
            link.Service is OutboundProvider.Spotify or OutboundProvider.YandexMusic or OutboundProvider.Shazam
            ? link.Service : null;
    }

    private static bool SpotifyPage(string url) => MusicLinks.Parse(url) is
        { Service: OutboundProvider.Spotify, Kind: MusicLinkKind.Track or MusicLinkKind.Album or MusicLinkKind.Artist } page && page.Url == url;

    // A short link may disclose a page address. The resolver extracts its ID without fetching that address.
    internal static bool MusicDestination(Uri from, Uri to) => IsSecure(to) && (from.IdnHost, to.IdnHost) switch
    {
        ("spotify.link" or "spotify.app.link", "open.spotify.com") => true,
        ("deezer.page.link" or "link.deezer.com", "www.deezer.com") => true,
        _ => false,
    };

    private static OutboundProvider? SearchArtworkProvider(Uri uri, bool redirect)
    {
        if (uri.IdnHost is "yt3.googleusercontent.com" or "lh3.googleusercontent.com" or "yt3.ggpht.com" or "i.ytimg.com")
            return OutboundProvider.YouTubeMusic;
        if (BandcampAddresses.IsArtwork(uri))
            return OutboundProvider.Bandcamp;
        return IsSoundCloudArtwork(uri, redirect) ? OutboundProvider.SoundCloud : null;
    }

    // SoundCloud: the page of the site and the scripts of its web app, for the public key of the web API
    // (nothing of the owner goes with them); the search for the owner's text; the catalog of an account; the stream of a selected copy
    // for its preview; the track and its stream for a download; the pictures of the results.
    private static OutboundProvider? SoundCloudProvider(OutboundOperation? operation, Uri uri, bool redirect)
    {
        var host = uri.IdnHost;
        var path = uri.AbsolutePath;
        var asks = operation is OutboundOperation.SourceSearch or OutboundOperation.ArtistCatalog or OutboundOperation.Preview or OutboundOperation.Download
            or OutboundOperation.DiscoveryCandidates;
        if (asks && !redirect && uri.Query.Length == 0 &&
            (host == "soundcloud.com" && path == "/" ||
             host == "a-v2.sndcdn.com" && path.StartsWith("/assets/", StringComparison.Ordinal) && path.EndsWith(".js", StringComparison.Ordinal)))
            return OutboundProvider.SoundCloud;

        if (host == "api-v2.soundcloud.com" && !redirect)
        {
            var parts = path.Split('/');
            var allowed = operation switch
            {
                OutboundOperation.SourceSearch => parts is ["", "search", "tracks" or "users" or "albums" or "playlists"] ||
                    parts is ["", "playlists", var found] && IsNumber(found) ||
                    parts is ["", "tracks"] && uri.Query.Contains("ids=", StringComparison.Ordinal),
                OutboundOperation.DiscoveryCandidates => parts is ["", "search", "tracks"] || IsPreviewPath(parts),
                OutboundOperation.ArtistCatalog => parts is ["", "users", var user] && IsNumber(user) ||
                    parts is ["", "users", var owner, "tracks" or "albums" or "playlists_without_albums"] && IsNumber(owner) ||
                    parts is ["", "playlists", var release] && IsNumber(release) ||
                    parts is ["", "tracks"] && uri.Query.Contains("ids=", StringComparison.Ordinal) ||
                    parts is ["", "search", "users" or "tracks"],
                // The card of a shared link knows only the page of the track: the preview the owner chose asks SoundCloud for that page.
                OutboundOperation.Preview => IsPreviewPath(parts) || parts is ["", "resolve"] && uri.Query.Contains("url=", StringComparison.Ordinal),
                // A download the owner chose: the track (by its ID or by its shared address), the tracks of a shared set, and the stream
                // of the track; never its original (tracks/{id}/download) and never a preview.
                OutboundOperation.Download => parts is ["", "tracks", var item] && IsNumber(item) ||
                    parts is ["", "resolve"] && uri.Query.Contains("url=", StringComparison.Ordinal) ||
                    parts is ["", "tracks"] && uri.Query.Contains("ids=", StringComparison.Ordinal) ||
                    parts is ["", "media", var media, _, "stream", "hls" or "progressive"] && media.StartsWith("soundcloud:tracks:", StringComparison.Ordinal),
                _ => false,
            };
            return allowed ? OutboundProvider.SoundCloud : null;
        }

        // The stream of a preview the app resolved, for the copy the owner chose or for a candidate: the media servers of SoundCloud and nothing else.
        if (operation is OutboundOperation.Preview or OutboundOperation.DiscoveryCandidates && Playback.PreviewStreamPolicy.IsSoundCloudMedia(host))
            return OutboundProvider.SoundCloud;

        if (operation == OutboundOperation.ArtistCatalog && IsSoundCloudArtwork(uri, redirect))
            return OutboundProvider.SoundCloud;

        return null;
    }

    private static bool IsPreviewPath(string[] parts) => parts is ["", "tracks", var track] && IsNumber(track) ||
        parts is ["", "media", var urn, _, "stream" or "preview", "hls" or "progressive"] && urn.StartsWith("soundcloud:tracks:", StringComparison.Ordinal);

    private static bool IsSoundCloudArtwork(Uri uri, bool redirect) =>
        !redirect && uri.Query.Length == 0 && uri.IdnHost.EndsWith(".sndcdn.com", StringComparison.Ordinal) &&
        uri.IdnHost[0] == 'i' && (uri.AbsolutePath.StartsWith("/artworks-", StringComparison.Ordinal) ||
                                uri.AbsolutePath.StartsWith("/avatars-", StringComparison.Ordinal));

    private static bool IsNumber(string text) => text.Length is > 0 and < 20 && text.All(char.IsAsciiDigit);

    internal static bool IsCoverImage(Uri uri) => IsSecure(uri) &&
        uri.AbsolutePath.Length > 1 && uri.Query.Length == 0 &&
        (uri.IdnHost.EndsWith(".googleusercontent.com", StringComparison.Ordinal) ||
         uri.IdnHost.EndsWith(".ytimg.com", StringComparison.Ordinal));

    internal static bool AllowsProcessResult(OutboundOperation operation, OutboundProvider provider, Uri uri, bool stream,
        IReadOnlySet<string>? selectedSites = null)
    {
        if (!uri.IsAbsoluteUri || uri.UserInfo.Length != 0 || !AllowsProcess(operation, provider))
            return false;
        if (provider == OutboundProvider.ExtractorSite)
            return uri.Scheme is "http" or "https" && selectedSites?.Contains(uri.Authority) == true;
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort)
            return false;

        var host = uri.IdnHost;
        if (operation == OutboundOperation.CoverFromSources)
            return IsCoverImage(uri) || !stream && IsSecure(uri) && host == "music.youtube.com" && uri.Query.Length == 0 &&
                uri.AbsolutePath.Split('/') is ["", "browse", var id] && CoverArt.YouTubeCoverSource.IsAlbumId(id);
        if (provider == OutboundProvider.SoundCloud)
            return Playback.PreviewStreamPolicy.IsSoundCloudMedia(host) || !stream && (host == "soundcloud.com" ||
                host.EndsWith(".soundcloud.com", StringComparison.Ordinal));
        return stream
            ? operation is OutboundOperation.Download or OutboundOperation.Preview or OutboundOperation.ExtractorUpdate or OutboundOperation.CopyLookup
                  or OutboundOperation.QualityUpgrade or OutboundOperation.WishlistRecheck or OutboundOperation.DiscoveryCandidates
                  or OutboundOperation.NetworkTrackStream or OutboundOperation.QualityReplacement or OutboundOperation.PodcastEpisode &&
              host.EndsWith(".googlevideo.com", StringComparison.Ordinal)
            : host is "youtube.com" or "youtu.be" || host.EndsWith(".youtube.com", StringComparison.Ordinal);
    }

    private static bool IsSecure(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        uri.Fragment.Length == 0;

    internal static bool AllowsProcess(OutboundOperation operation, OutboundProvider provider) => operation switch
    {
        OutboundOperation.SourceSearch or OutboundOperation.CopyLookup => provider == OutboundProvider.YouTubeMusic,
        OutboundOperation.CoverFromSources or OutboundOperation.QualityUpgrade => provider == OutboundProvider.YouTubeMusic,
        OutboundOperation.WishlistRecheck or OutboundOperation.QualityReplacement =>
            provider is OutboundProvider.YouTubeMusic or OutboundProvider.YouTube or OutboundProvider.SoundCloud,
        OutboundOperation.ExtractorUpdate => provider == OutboundProvider.YouTubeMusic,
        // A channel or a playlist of YouTube among the podcasts: its lists and the addresses of its audio.
        OutboundOperation.PodcastFeed or OutboundOperation.PodcastEpisode or OutboundOperation.PodcastChannelSearch => provider == OutboundProvider.YouTube,
        OutboundOperation.ArtistCatalog =>
            provider is OutboundProvider.YouTube or OutboundProvider.YouTubeMusic,
        OutboundOperation.Preview or OutboundOperation.DiscoveryCandidates or OutboundOperation.NetworkTrackStream => provider is OutboundProvider.YouTube or OutboundProvider.YouTubeMusic,
        OutboundOperation.Download => provider is OutboundProvider.YouTube or OutboundProvider.YouTubeMusic
            or OutboundProvider.SoundCloud or OutboundProvider.ExtractorSite,
        _ => false,
    };
}
