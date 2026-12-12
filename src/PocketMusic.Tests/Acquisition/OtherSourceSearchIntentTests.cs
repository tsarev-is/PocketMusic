using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Search;

namespace PocketMusic.Tests.Acquisition;

public sealed class OtherSourceSearchIntentTests
{
    [Test]
    public void TrackUsesTheArtistAndTrackTitle()
    {
        var intent = SearchIntent.FromDownload(new()
        {
            Kind = DownloadKind.Track, Artist = " Dessar ", Title = " Спартак ", Album = "Другое название",
            Source = "YouTubeMusic", SourceId = "failed",
        });

        Assert.That((intent.Query, intent.Chip, intent.OpenedFrom),
            Is.EqualTo(("Dessar Спартак", SearchChip.Tracks, new SearchCopyOrigin("YouTubeMusic", "failed", SearchCopyReason.DownloadFailed, RawKind.Track))));
    }

    [TestCase("Альбом", "Dessar Альбом")]
    [TestCase(null, "Dessar Запасной заголовок")]
    public void AlbumUsesTheAlbumNameWhenAvailable(string? album, string query)
    {
        var intent = SearchIntent.FromDownload(new()
        {
            Kind = DownloadKind.Album, Artist = "Dessar", Title = "Запасной заголовок", Album = album,
            Source = "YouTubeMusic", SourceId = "release",
        });

        Assert.That((intent.Query, intent.Chip, intent.OpenedFrom),
            Is.EqualTo((query, SearchChip.Albums, new SearchCopyOrigin("YouTubeMusic", "release", SearchCopyReason.DownloadFailed, RawKind.Album))));
    }

    [TestCase("Title from the source", false, LinkType.Unknown, SearchChip.All, null)]
    [TestCase("Track name", true, LinkType.Track, SearchChip.Tracks, RawKind.Track)]
    [TestCase("Airbag", true, LinkType.Unknown, SearchChip.Tracks, RawKind.Track)]
    [TestCase("Title from the source", true, LinkType.Album, SearchChip.Albums, RawKind.Album)]
    public void LinkUsesItsArtistAndResolvedTitle(string title, bool recordedBySource, LinkType type, SearchChip chip, RawKind? kind)
    {
        var intent = SearchIntent.FromDownload(new()
        {
            Kind = DownloadKind.Link, Artist = "Dessar", Title = title,
            Url = "https://soundcloud.com/dessar/track-name", Source = "SoundCloud", SourceId = "42",
            Link = new(type) { TitleResolved = recordedBySource },
        });

        Assert.That((intent.Query, intent.Chip, intent.OpenedFrom),
            Is.EqualTo(($"Dessar {title}", chip, new SearchCopyOrigin("SoundCloud", "42", SearchCopyReason.DownloadFailed, kind))));
    }

    [Test]
    public void YouTubeLinkIdentifiesTheVideoInYouTubeMusic()
    {
        var link = DownloadLinks.Parse("https://www.youtube.com/watch?v=abc123def45")!;
        var intent = SearchIntent.FromDownload(new()
        {
            Kind = DownloadKind.Link, Artist = "Dessar", Title = "Спартак",
            Url = link.Url, Source = link.Source, SourceId = link.Id, Link = new(link.Type) { TitleResolved = true },
        });

        Assert.That((intent.Query, intent.Chip, intent.OpenedFrom),
            Is.EqualTo(("Dessar Спартак", SearchChip.Tracks, new SearchCopyOrigin("YouTubeMusic", "abc123def45", SearchCopyReason.DownloadFailed, RawKind.Track))));
    }

    [Test]
    public void DiscographyUsesTheArtistAndArtistChip()
    {
        var intent = SearchIntent.FromDownload(new()
        {
            Kind = DownloadKind.Discography, Artist = " Dessar ", Title = "Дискография",
            Source = "YouTubeMusic", SourceId = "artist",
        });

        Assert.That((intent.Query, intent.Chip, intent.OpenedFrom),
            Is.EqualTo(("Dessar", SearchChip.Artists, (SearchCopyOrigin?)null)));
    }

    [TestCase("https://music.youtube.com/watch?v=failed", "YouTube Music")]
    [TestCase("https://soundcloud.com/dessar/track-name", "Track name")]
    [TestCase("https://example.test/track", "")]
    public void LinkWithoutNamesHasAnEmptyIntent(string address, string title)
    {
        var link = DownloadLinks.Parse(address)!;
        var intent = SearchIntent.FromDownload(new()
        {
            Kind = DownloadKind.Link, Artist = "Dessar", Source = link.Source, SourceId = link.Id, Title = title, Url = link.Url,
        });

        Assert.Multiple(() =>
        {
            Assert.That(intent.Query, Is.Empty);
            Assert.That(intent.Chip, Is.EqualTo(SearchChip.All));
            Assert.That(intent.OpenedFrom, Is.Null);
        });
    }
}
