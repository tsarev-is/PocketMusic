using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources.Links;

namespace PocketMusic.Tests.Sources.Links;

public sealed class MusicLinksTests
{
    [TestCase("open.spotify.com/track/4uLU6hMCjMI75M1A2tKUQC?si=abc", OutboundProvider.Spotify, MusicLinkKind.Track, "4uLU6hMCjMI75M1A2tKUQC")]
    [TestCase("open.spotify.com/intl-de/album/xyz?utm_medium=x", OutboundProvider.Spotify, MusicLinkKind.Album, "xyz")]
    [TestCase("spotify.link/abc", OutboundProvider.Spotify, MusicLinkKind.Short, null)]
    [TestCase("spotify.app.link/abc", OutboundProvider.Spotify, MusicLinkKind.Short, null)]
    [TestCase("open.spotify.com/episode/xyz", OutboundProvider.Spotify, MusicLinkKind.Other, null)]
    [TestCase("music.apple.com/ru/album/ok-computer/1097861387?i=1097861697&utm_medium=x", OutboundProvider.AppleMusic, MusicLinkKind.Track, "1097861697")]
    [TestCase("geo.music.apple.com/gb/song/kid-a/123", OutboundProvider.AppleMusic, MusicLinkKind.Track, "123")]
    [TestCase("itunes.apple.com/us/artist/artist/id456", OutboundProvider.AppleMusic, MusicLinkKind.Artist, "456")]
    [TestCase("music.apple.com/fr/playlist/jazz/pl.456", OutboundProvider.AppleMusic, MusicLinkKind.Playlist, "pl.456")]
    [TestCase("m.deezer.com/fr/track/3135556", OutboundProvider.Deezer, MusicLinkKind.Track, "3135556")]
    [TestCase("deezer.page.link/z", OutboundProvider.Deezer, MusicLinkKind.Short, null)]
    [TestCase("link.deezer.com/s/x", OutboundProvider.Deezer, MusicLinkKind.Short, null)]
    [TestCase("music.yandex.kz/album/42/track/123", OutboundProvider.YandexMusic, MusicLinkKind.Track, "123")]
    [TestCase("music.yandex.by/users/user/playlists/32", OutboundProvider.YandexMusic, MusicLinkKind.Playlist, "32")]
    [TestCase("music.yandex.com/artist/42", OutboundProvider.YandexMusic, MusicLinkKind.Artist, "42")]
    [TestCase("www.shazam.com/ru-ru/song/123/blue-monday", OutboundProvider.Shazam, MusicLinkKind.Track, "123")]
    [TestCase("www.shazam.com/en-us/song/123/blue-monday", OutboundProvider.Shazam, MusicLinkKind.Track, "123")]
    [TestCase("www.shazam.com/en-12/song/123/blue-monday", OutboundProvider.Shazam, MusicLinkKind.Other, null)]
    [TestCase("m.shazam.com/track/123/blue-monday", OutboundProvider.Shazam, MusicLinkKind.Track, "123")]
    [TestCase("music.youtube.com/channel/UCabc", OutboundProvider.YouTubeMusic, MusicLinkKind.Artist, "UCabc")]
    [TestCase("music.youtube.com/@artist", OutboundProvider.YouTubeMusic, MusicLinkKind.Artist, null)]
    public void RecognizesSharedAddresses(string address, OutboundProvider service, MusicLinkKind kind, string? id)
    {
        var link = DownloadLinks.Extract($"Listen to https://{address}.").Single();
        Assert.That(link.Type, Is.EqualTo(LinkType.MusicService));
        Assert.That((link.Music!.Service, link.Music.Kind, link.Music.Id), Is.EqualTo((service, kind, id)));
        Assert.That(link.Url, Does.Not.Contain("utm_").And.Not.Contain("si="));
    }

    [TestCase("https://open.spotify.com.example.com/track/123")]
    [TestCase("https://music.yandex.ua/album/12")]
    [TestCase("https://deezer.com@example.com/track/123")]
    [TestCase("https://music.youtube.com/watch?v=abc")]
    [TestCase("https://music.youtube.com/playlist?list=PLabc")]
    public void OtherSitesAndDirectDownloadsKeepTheirRoute(string url) =>
        Assert.That(MusicLinks.Parse(url), Is.Null);

    [Test]
    public void AnExplicitArtistCreditInTheShareCanFillInAMissingSpotifyDescription()
    {
        const string url = "https://open.spotify.com/track/abc";
        Assert.That(MusicLinks.SharedArtist("Listen to Creep by Radiohead on Spotify " + url, MusicLinks.Parse(url)!, "Creep"),
            Is.EqualTo("Radiohead"));
    }

    [TestCase("Listen to New Order on Spotify https://open.spotify.com/track/abc https://youtu.be/other", "New Order")]
    [TestCase("Слушать Кино - Группа крови https://music.yandex.ru/album/42/track/123", "Кино - Группа крови")]
    [TestCase("https://www.shazam.com/song/123/blue-monday", "blue monday")]
    [TestCase("Radiohead https://music.apple.com/ru/album/ok-computer/10", "Radiohead ok computer")]
    [TestCase("https://open.spotify.com/track/abc?si=secret", "")]
    public void FallbackRemovesAddressesAndServiceText(string shared, string expected) =>
        Assert.That(MusicLinks.Fallback(shared, DownloadLinks.Extract(shared).First().Music!), Is.EqualTo(expected));
}
