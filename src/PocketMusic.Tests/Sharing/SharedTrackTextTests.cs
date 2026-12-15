using System.IO.Compression;
using System.Text;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sharing;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Core.Sources.Links;
using PocketMusic.Core.Sources.Soulseek;

namespace PocketMusic.Tests.Sharing;

/// <summary>
/// The message of «Поделиться», and what the receiving app reads out of it, also out of a message nobody should trust.
/// </summary>
public sealed class SharedTrackTextTests
{
    private const string Hint = "Чтобы скачать трек, отправьте это сообщение в Pocket Music или вставьте его в поиск приложения.";
    private static readonly SoulseekLink File = new("owner", @"Library\Кино\Группа крови\01 Закрой за мной дверь, я ухожу_(live).mp3", 8_123_456,
        "Закрой за мной дверь, я ухожу", "Кино", "Группа крови", 256_000);

    [TestCase("YouTubeMusic", "dQw4w9WgXcQ", "https://rr1.googlevideo.com/videoplayback?expire=1&sig=x", "https://music.youtube.com/watch?v=dQw4w9WgXcQ")]
    [TestCase("YouTube", "dQw4w9WgXcQ", null, "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [TestCase("YouTube", "bad id", "https://www.youtube.com/watch?v=x", null)]
    [TestCase("SoundCloud", "42", "https://soundcloud.com/artist/song?utm_source=x&in=a/sets/b", "https://soundcloud.com/artist/song")]
    [TestCase("SoundCloud", "42", "https://api.soundcloud.com/tracks/42", "https://api.soundcloud.com/tracks/42")]
    [TestCase("SoundCloud", "42", "https://on.soundcloud.com/AbCd", "https://api.soundcloud.com/tracks/42")]
    [TestCase("SoundCloud", "42", "https://soundcloud.com/artist/song/s-Secret1", null)]
    [TestCase("Bandcamp", "101", "https://artist.bandcamp.com/track/song?from=x", "https://artist.bandcamp.com/track/song")]
    [TestCase("Bandcamp", "101", "https://artist.bandcamp.com/album/songs", null)]
    [TestCase("Soulseek", "cGVlcg.cGF0aA", "soulseek:cGVlcg.cGF0aA:100", null)]
    [TestCase("Telegram", "chat/45", "https://t.me/chat/45", null)]
    [TestCase("BandcampArchive", "101", "https://artist.bandcamp.com", null)]
    public void OnlyThePublicPageOfTheCopyIsShared(string source, string id, string? url, string? page)
    {
        Assert.That(SharedPages.Of(source, id, url), Is.EqualTo(page));
    }

    [TestCase("https://music.youtube.com/watch?v=dQw4w9WgXcQ", "YouTubeMusic", "dQw4w9WgXcQ")]
    [TestCase("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "YouTube", "dQw4w9WgXcQ")]
    [TestCase("https://soundcloud.com/artist/song", "SoundCloud", null)]
    public void TheReceiverFindsTheOneCopyOfThePage(string page, string source, string? id)
    {
        var text = SharedTrackText.Build(new("Scream & Shout www.upload-site.com/mp3", "will.i.am, Britney Spears", page, null, TrackShareBlock.None), Hint)!;
        Assert.That(text, Is.EqualTo("will.i.am, Britney Spears - Scream & Shout\n" + ShareLinks.Wrap(page, "Scream & Shout", "will.i.am, Britney Spears")));
        Assert.That(text.Split('\n')[1], Does.Match("^https://tsarev-is\\.github\\.io/PocketMusic/t/#[A-Za-z0-9_./-]{2,80}~[A-Za-z0-9_-]{8,80}$"), "a short link a messenger opens whole");
        Assert.That(ShareLinks.Read(text.Split('\n')[1]), Is.EqualTo(new SharedTrack(page, "Scream & Shout", "will.i.am, Britney Spears")), "the names leave the address out");

        // The system search of web addresses takes the artist for a site: its answer is not used when the text has an address of its own.
        var shared = ShareIntake.LinkText(text, _ => ["https://will.i.am", page]);
        var link = DownloadLinks.Extract(shared).Single();
        Assert.That((link.Url, link.Source, link.Id), Is.EqualTo((page, source, id)));
        Assert.That(link.Request(true).Item.Url, Is.EqualTo(page));
        Assert.That(DownloadLinks.Extract(text.ReplaceLineEndings(" ")).Single(), Is.EqualTo(link), "the search field has one line");
        Assert.That(ShareIntake.LinkText("example.com", _ => ["https://example.com"]), Is.EqualTo("https://example.com"));
    }

    [Test]
    public void ABandcampPageCarriesWhatItsDownloadNeeds()
    {
        var page = SharedPages.Of(SourceIds.Bandcamp, "101", "https://artist.bandcamp.com/track/first-light", "12", "103")!;
        Assert.That(page, Is.EqualTo("https://artist.bandcamp.com/track/first-light#pocketmusic=12.101.103"));
        var text = SharedTrackText.Build(new("First Light", "Artist", page, null, TrackShareBlock.None), Hint);
        var link = DownloadLinks.Extract(text + ".").Single();
        var request = link.Request(true);
        Assert.Multiple(() =>
        {
            Assert.That((link.Url, link.Type), Is.EqualTo((page, LinkType.Track)));
            Assert.That((request.Kind, request.Item.Source, request.Item.SourceId), Is.EqualTo((DownloadKind.Track, "Bandcamp", "101")));
            Assert.That((request.Item.Url, request.Item.Title), Is.EqualTo(("https://artist.bandcamp.com/track/first-light", "First light")));
            Assert.That((request.Item.Link!.BandId, request.Item.Link.ReleaseId), Is.EqualTo(("12", "103")));
            Assert.That(SharedPages.Of(SourceIds.Bandcamp, "101", "https://artist.bandcamp.com/track/single", "12", "101"), Does.EndWith("#pocketmusic=12.101"));
        });
    }

    [TestCase("https://artist.bandcamp.com/track/x#pocketmusic=12.0")]
    [TestCase("https://artist.bandcamp.com/track/x#pocketmusic=12.101.1.5")]
    [TestCase("https://artist.bandcamp.com/track/x#pocketmusic=12")]
    [TestCase("https://artist.bandcamp.com/track/x#pocketmusic=a.b")]
    [TestCase("http://artist.bandcamp.com/track/x#pocketmusic=12.101")]
    public void ADamagedBandcampMarkIsAnOrdinaryLink(string address)
    {
        Assert.That(DownloadLinks.Parse(address)!.Type, Is.EqualTo(LinkType.Bandcamp));
    }

    [Test]
    public void AFileOfTheOtherPhoneSurvivesTheMessage()
    {
        var text = SharedTrackText.Build(new("Закрой за мной дверь, я ухожу", "Кино", null, File, TrackShareBlock.None), Hint)!;
        var lines = text.Split('\n');
        Assert.That(lines[..2], Is.EqualTo(new[] { "Кино - Закрой за мной дверь, я ухожу", Hint }));
        Assert.That(lines[2], Does.Match("^https://tsarev-is\\.github\\.io/PocketMusic/t/#f[A-Za-z0-9_-]+$"), "no character a messenger breaks a link at or takes for markup");
        Assert.That(lines[2].Length, Is.LessThan(File.Address.Length / 2), "the fields are packed");
        Assert.That(ShareLinks.Unwrap(lines[2]), Is.EqualTo(File.Address));

        var link = DownloadLinks.Extract($"[14.12, 10:05] Иван: {text.ReplaceLineEndings(" ")}. ").Single();
        Assert.That(link.Soulseek, Is.EqualTo(File));
        var request = link.Request(false);
        Assert.Multiple(() =>
        {
            Assert.That((link.Source, link.Type, request.Kind, request.Item.Source), Is.EqualTo(("Soulseek", LinkType.Track, DownloadKind.Track, "Soulseek")));
            Assert.That((request.Item.Title, request.Item.Artist, request.Item.Album), Is.EqualTo((File.Title, File.Artist, File.Album)));
            Assert.That((request.Item.ExpectedSize, request.Item.ExpectedDurationMs), Is.EqualTo((8_123_456L, 256_000L)));
            Assert.That(SoulseekReference.Read(request.Item.Url)!.File, Is.EqualTo(new SoulseekFile(File.Path, File.Size)));
            Assert.That(SoulseekReference.Read(request.Item.Url)!.Peer.Name, Is.EqualTo("owner"));
            Assert.That(request.Candidates, Has.Count.EqualTo(1));
            Assert.That(DownloadLinks.Parse(link.Url)!.Soulseek, Is.EqualTo(File), "the card gives its address back to the download");
        });
    }

    [TestCase("https://tsarev-is.github.io/PocketMusic/t/#ydQw4w9WgXc")]
    [TestCase("https://tsarev-is.github.io/PocketMusic/t/#ydQw4w9WgXcQ1")]
    [TestCase("https://tsarev-is.github.io/PocketMusic/t/#s12a")]
    [TestCase("https://tsarev-is.github.io/PocketMusic/t/#Sartist")]
    [TestCase("https://tsarev-is.github.io/PocketMusic/t/#Sa/b/c")]
    [TestCase("https://tsarev-is.github.io/PocketMusic/t/#bArtist/x")]
    [TestCase("https://tsarev-is.github.io/PocketMusic/t/#bartist/x.12")]
    [TestCase("https://tsarev-is.github.io/PocketMusic/t/#f")]
    [TestCase("https://tsarev-is.github.io/PocketMusic/t/#fAAAA")]
    [TestCase("https://tsarev-is.github.io/PocketMusic/t/#f%2F%2F")]
    [TestCase("https://tsarev-is.github.io/PocketMusic/t/#xdQw4w9WgXcQ")]
    [TestCase("https://tsarev-is.github.io/x/#ydQw4w9WgXcQ")]
    [TestCase("https://tsarev-is.github.io/t/#ydQw4w9WgXcQ")]
    [TestCase("https://tsarev-is.github.io.evil.com/t/#ydQw4w9WgXcQ")]
    [TestCase("http://tsarev-is.github.io/PocketMusic/t/#ydQw4w9WgXcQ")]
    public void ALinkOfTheSiteCarriesOnlyAPageOrAFileOfTheApp(string link)
    {
        Assert.That(ShareLinks.Unwrap(link), Is.Null);
    }

    [Test]
    public void ALinkOfTheSiteInAMessageReadsAsTheAddressItCarries()
    {
        const string page = "https://artist.bandcamp.com/track/first-light#pocketmusic=12.101.103";
        var link = ShareLinks.Wrap(page)!;

        Assert.Multiple(() =>
        {
            Assert.That(ShareLinks.Unwrap(link), Is.EqualTo(page));
            Assert.That(ShareLinks.Unwrap(link.Replace("/t/#", "/t#", StringComparison.Ordinal)), Is.EqualTo(page), "without the slash");
            Assert.That(DownloadLinks.Extract($"слушай ({link}).").Single().Url, Is.EqualTo(page));
            Assert.That(link, Is.EqualTo("https://tsarev-is.github.io/PocketMusic/t/#bartist/first-light.12.101.103"));
            Assert.That(ShareLinks.UnwrapAll("a https://tsarev-is.github.io/PocketMusic/t/#q b"), Is.EqualTo("a https://tsarev-is.github.io/PocketMusic/t/#q b"), "nothing to carry");
            Assert.That(ShareLinks.Unwrap(ShareLinks.Wrap("https://music.youtube.com/watch?v=dQw4w9WgXcQ")), Is.EqualTo("https://music.youtube.com/watch?v=dQw4w9WgXcQ"));
            Assert.That(ShareLinks.Wrap("https://music.youtube.com/watch?v=dQw4w9WgXcQ"), Is.EqualTo("https://tsarev-is.github.io/PocketMusic/t/#ydQw4w9WgXcQ"));
            Assert.That(ShareLinks.Unwrap("https://tsarev-is.github.io/PocketMusic/t/?c=ydQw4w9WgXcQ"), Is.EqualTo("https://music.youtube.com/watch?v=dQw4w9WgXcQ"), "from the button of the site");
            Assert.That(ShareLinks.Unwrap(ShareLinks.Wrap("https://soundcloud.com/artist/song")), Is.EqualTo("https://soundcloud.com/artist/song"));
            Assert.That(ShareLinks.Unwrap(ShareLinks.Wrap("https://api.soundcloud.com/tracks/42")), Is.EqualTo("https://api.soundcloud.com/tracks/42"));
            Assert.That(ShareLinks.Unwrap(ShareLinks.Wrap("https://artist.bandcamp.com/track/single")), Is.EqualTo("https://artist.bandcamp.com/track/single"));
        });
    }

    [TestCase("https://music.youtube.com/watch?v=dQw4w9WgXcQ", "Закрой за мной дверь, я ухожу", "Кино")]
    [TestCase("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "Song", null)]
    [TestCase("https://soundcloud.com/artist/song", "Rock & Roll ~ Live", "AC/DC")]
    [TestCase("https://api.soundcloud.com/tracks/42", "Ёлка", "")]
    [TestCase("https://artist.bandcamp.com/track/first-light#pocketmusic=12.101.103", "First Light", "Artist & Friends")]
    public void TheNamesOfATrackRideWithItsLink(string page, string title, string? artist)
    {
        var link = ShareLinks.Wrap(page, title, artist)!;
        var shared = new SharedTrack(page, title, string.IsNullOrEmpty(artist) ? null : artist);
        Assert.Multiple(() =>
        {
            Assert.That(link, Does.Match("^https://tsarev-is\\.github\\.io/PocketMusic/t/#[A-Za-z0-9_./-]+~[A-Za-z0-9_-]+$"));
            Assert.That(ShareLinks.Read(link), Is.EqualTo(shared));
            Assert.That(ShareLinks.Unwrap(link), Is.EqualTo(page));
            Assert.That(ShareLinks.Read(link.Replace("/t/#", "/t/?c=", StringComparison.Ordinal)), Is.EqualTo(shared), "from the button of the site");
            Assert.That(DownloadLinks.Extract($"Кино - {title} {link}.").Single().Url, Is.EqualTo(page), "the full stop and the names are no part of the address");
            Assert.That(ShareLinks.UnwrapAll($"слушай ({link})."), Is.EqualTo($"слушай ({page})."));
        });
    }

    [Test]
    public void ALinkWithoutNamesOrWithOddOnesStillCarriesItsTrack()
    {
        const string page = "https://music.youtube.com/watch?v=dQw4w9WgXcQ";
        var link = ShareLinks.Wrap(page)!;
        Assert.Multiple(() =>
        {
            Assert.That(link, Is.EqualTo("https://tsarev-is.github.io/PocketMusic/t/#ydQw4w9WgXcQ"), "the links sent before keep their form");
            Assert.That(ShareLinks.Read(link), Is.EqualTo(new SharedTrack(page, null, null)));
            Assert.That(ShareLinks.Wrap(page, " ", "Artist"), Is.EqualTo(link), "no title, no names");
            Assert.That(ShareLinks.Read(ShareLinks.Wrap(page, "a\nb\u0001c", "x\u2028y")), Is.EqualTo(new SharedTrack(page, "a b c", "x y")), "one line each");
            Assert.That(ShareLinks.Read(ShareLinks.Wrap(page, new string('a', 400) + "🎵", null))!.Title, Is.EqualTo(new string('a', 300)));
            Assert.That(ShareLinks.Wrap(File.Address, "Other", "Names"), Does.Not.Contain("~"), "the fields of a file name the track");
        });
    }

    [TestCase("")]
    [TestCase("%41AAA")]
    [TestCase("AAAA")]
    [TestCase("~")]
    public void NamesThatCannotBeReadAreLeftOut(string names)
    {
        Assert.That(ShareLinks.Read("https://tsarev-is.github.io/PocketMusic/t/#ydQw4w9WgXcQ~" + names),
            Is.EqualTo(new SharedTrack("https://music.youtube.com/watch?v=dQw4w9WgXcQ", null, null)));
    }

    [TestCase("a\nb\nc")]
    [TestCase("\nArtist")]
    [TestCase("Title")]
    [TestCase(" Title\nArtist")]
    [TestCase("Ti\u0001tle\nArtist")]
    [TestCase("Title\nArt\rist")]
    public void NamesTheAppWouldNotWriteAreLeftOut(string names)
    {
        Assert.That(ShareLinks.Read("https://tsarev-is.github.io/PocketMusic/t/#ydQw4w9WgXcQ~" + Packed(names))!.Title, Is.Null);
        Assert.That(ShareLinks.Read("https://tsarev-is.github.io/PocketMusic/t/#ydQw4w9WgXcQ~" + Packed("Title\nArtist"))!.Title, Is.EqualTo("Title"));
    }

    [Test]
    public void LongNamesAndNamesOfAFileAreRefused()
    {
        var huge = Packed(new string('a', 100_000) + "\nArtist");
        Assert.That(huge.Length, Is.LessThan(4_000), "deflate packs it small");
        Assert.That(ShareLinks.Read("https://tsarev-is.github.io/PocketMusic/t/#ydQw4w9WgXcQ~" + huge)!.Title, Is.Null, "inflated only up to the limit");
        Assert.That(ShareLinks.Read("https://tsarev-is.github.io/PocketMusic/t/#ydQw4w9WgXcQ~" + Packed(new string('a', 301) + "\n"))!.Title, Is.Null);
        var file = ShareLinks.Wrap(File.Address)!;
        Assert.That(ShareLinks.Read(file + "~" + Packed("Title\nArtist")), Is.Null, "the app never writes names after a file");
        Assert.That(ShareLinks.Read("https://tsarev-is.github.io/PocketMusic/t/#~" + Packed("Title\nArtist")), Is.Null);
        Assert.That(ShareLinks.Read("https://tsarev-is.github.io/PocketMusic/t/#xdQw4w9WgXcQ~" + Packed("Title\nArtist")), Is.Null);
    }

    [Test]
    public void TheCardOfALinkIsTheCopyItNames()
    {
        TrackCard Card(string page) => ShareLinks.Read(ShareLinks.Wrap(page, "First Light", "Artist"))!.Card()!;

        var music = Card("https://music.youtube.com/watch?v=dQw4w9WgXcQ");
        var video = Card("https://www.youtube.com/watch?v=dQw4w9WgXcQ");
        var number = Card("https://api.soundcloud.com/tracks/42");
        var soundCloud = Card("https://soundcloud.com/artist/first-light");
        var bandcamp = Card("https://artist.bandcamp.com/track/first-light#pocketmusic=12.101.103");
        Assert.Multiple(() =>
        {
            Assert.That((music.Primary.Title, music.Primary.Artists.Single(), music.Owned), Is.EqualTo(("First Light", "Artist", OwnedMark.None)));
            Assert.That((music.Primary.Ref, music.Primary.Raw.ThumbnailUrl), Is.EqualTo(("YouTubeMusic:dQw4w9WgXcQ", "https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg")));
            Assert.That(NetworkDownloads.Track(music.Primary).Item.Url, Is.EqualTo("https://music.youtube.com/watch?v=dQw4w9WgXcQ"));
            Assert.That((video.Primary.Ref, NetworkDownloads.Track(video.Primary).Item.Url), Is.EqualTo(("YouTubeMusic:dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")));
            Assert.That((number.Primary.Ref, NetworkDownloads.Track(number.Primary).Item.Url), Is.EqualTo(("SoundCloud:42", "https://api.soundcloud.com/tracks/42")));
            Assert.That((soundCloud.Primary.Raw.PageUrl, NetworkDownloads.Track(soundCloud.Primary).Item.Url),
                Is.EqualTo(("https://soundcloud.com/artist/first-light", "https://soundcloud.com/artist/first-light")));
            var request = NetworkDownloads.Track(bandcamp.Primary).Item;
            Assert.That((bandcamp.Primary.Ref, request.Url, request.Link!.BandId, request.Link.ReleaseId),
                Is.EqualTo(("Bandcamp:101", "https://artist.bandcamp.com/track/first-light", "12", "103")));
            Assert.That(new[] { music, video, number, soundCloud, bandcamp }.All(card => PocketMusic.Search.NetworkSearchActions.CanDownload(card.Primary)), Is.True);

            Assert.That(new SharedTrack("https://artist.bandcamp.com/track/first-light", "First Light", null).Card(), Is.Null, "without the IDs Bandcamp gives no download");
            Assert.That(new SharedTrack("https://music.youtube.com/watch?v=dQw4w9WgXcQ", null, null).Card(), Is.Null, "a link without names");
            Assert.That(new SharedTrack(File.Address, File.Title, File.Artist).Card(), Is.Null, "a file of another phone");
            Assert.That(ShareLinks.Read(ShareLinks.Wrap("https://music.youtube.com/watch?v=dQw4w9WgXcQ", "Song (Official Video)", null))!.Card()!.Primary.Title,
                Is.EqualTo(ResultNormalizer.Normalize(new(RawKind.Track, "YouTubeMusic", "x", "Song (Official Video)", [], null, null, 0.2)).Title),
                "the title is cleaned as in the search");
        });
    }

    [Test]
    public void AnAddressOfTheSiteIsNeverADownload()
    {
        var link = ShareLinks.Wrap("https://music.youtube.com/watch?v=dQw4w9WgXcQ", "Song", "Artist")!;
        Assert.Multiple(() =>
        {
            Assert.That(ShareLinks.Read(link + "."), Is.EqualTo(ShareLinks.Read(link)), "the full stop a messenger took into the link");
            Assert.That(ShareLinks.Unwrap(ShareLinks.Wrap(File.Address) + "."), Is.EqualTo(File.Address));
            Assert.That(ShareLinks.IsSiteLink(link), Is.True);
            Assert.That(ShareLinks.IsSiteLink("http://TSAREV-IS.github.io/PocketMusic/t/#xbad"), Is.True);
            Assert.That(ShareLinks.IsSiteLink("https://tsarev-is.github.io.evil.com/PocketMusic/t/#ydQw4w9WgXcQ"), Is.False);
            Assert.That(ShareLinks.IsSiteLink("https://music.youtube.com/watch?v=dQw4w9WgXcQ"), Is.False);
            Assert.That(DownloadLinks.Extract("https://tsarev-is.github.io/PocketMusic/t/#xbad and tsarev-is.github.io/PocketMusic/"), Is.Empty,
                "a damaged link of the site is no page to download");
            Assert.That(DownloadLinks.Extract("слушай " + link + "!").Single().Url, Is.EqualTo("https://music.youtube.com/watch?v=dQw4w9WgXcQ"));
        });
    }

    [Test]
    public void TheLongestFileStillMakesALinkTheAppReads()
    {
        // Two bytes of UTF-8 for every character, picked at random: what deflate packs worst within the limits of a link of a file.
        var random = new Random(7);
        string Text(int length) => new(Enumerable.Range(0, length).Select(_ => (char)random.Next(0x400, 0x800)).ToArray());
        SoulseekLink? file = null;
        for (var length = 1_400; file is null && length > 0; length -= 50)
        {
            var candidate = new SoulseekLink(Text(100), @"Library\" + Text(length) + ".mp3", 4_000_000_000, Text(300), Text(300), Text(300), 86_399_999);
            file = SoulseekLink.Parse(candidate.Address) == candidate ? candidate : null;
        }

        Assert.That(file, Is.Not.Null);
        var link = ShareLinks.Wrap(file!.Address, "Title", "Artist");
        Assert.That(link is null || link.Length <= 4_000 && ShareLinks.Unwrap(link) == file.Address, Is.True, "a link is either readable or not written");
        Assert.That(SharedTrackText.Build(new(file.Title, file.Artist, null, file, TrackShareBlock.None), Hint), Does.EndWith(link ?? file.Address));
    }

    private static string Packed(string text)
    {
        using var packed = new MemoryStream();
        using (var deflate = new DeflateStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
            deflate.Write(Encoding.UTF8.GetBytes(text));
        return Convert.ToBase64String(packed.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    [Test]
    public void NamesThatLookLikeSitesDoNotBecomeLinks()
    {
        var file = File with { Title = "www.site.com/a https://youtu.be/dQw4w9WgXcQ", Path = @"Library\www.site.com.mp3" };
        Assert.That(DownloadLinks.Extract("see " + file.Address + " and https://youtu.be/b").Select(l => l.Source), Is.EqualTo(new[] { "Soulseek", "YouTube" }));
    }

    [TestCase("")]
    [TestCase("user=u&path=Library%5Ca.mp3&title=t")]
    [TestCase("user=u&path=Library%5Ca.mp3&title=t&size=0")]
    [TestCase("user=u&path=Library%5Ca.mp3&title=t&size=-5")]
    [TestCase("user=u&path=Library%5Ca.mp3&title=t&size=99999999999999999999")]
    [TestCase("user=u&path=Library%5Ca.mp3&title=t&size=9999999999999")]
    [TestCase("path=Library%5Ca.mp3&title=t&size=5")]
    [TestCase("user=u&title=t&size=5")]
    [TestCase("user=u&path=Library%5Ca.exe&title=t&size=5")]
    [TestCase("user=u&path=a.mp3&title=t&size=5")]
    [TestCase("user=u&path=Library%5C..%5C..%5Cdatabases%5Ca.mp3&title=t&size=5")]
    [TestCase("user=u&path=%2Fdata%2Fuser%2F0%2Fa.mp3&title=t&size=5")]
    [TestCase("user=u&path=Library%5C%5Ca.mp3&title=t&size=5")]
    [TestCase("user=u%0D%0Ax&path=Library%5Ca.mp3&title=t&size=5")]
    [TestCase("user=u&path=Library%5Ca%00.mp3&title=t&size=5")]
    [TestCase("user=u&path=Library%5Ca.mp3&title=a%E2%80%A8b&size=5")]
    [TestCase("user=u&user=v&path=Library%5Ca.mp3&title=t&size=5")]
    [TestCase("user=u&path=Library%5Ca.mp3&title=t&size=5&")]
    public void AnythingTheAppDoesNotWriteIsNoLink(string query)
    {
        Assert.That(SoulseekLink.Parse("pocketmusic://soulseek?" + query), Is.Null);
        Assert.That(DownloadLinks.Extract("pocketmusic://soulseek?" + query), Is.Empty);
    }

    [Test]
    public void LongValuesAreRefusedAndTheOwnOnesAreCut()
    {
        var limit = new string('a', 301);
        Assert.That(SoulseekLink.Parse("pocketmusic://soulseek?user=u&path=Library%5Ca.mp3&size=5&title=" + limit), Is.Null);
        Assert.That(SoulseekLink.Parse($"pocketmusic://soulseek?user={limit}&path=Library%5Ca.mp3&size=5"), Is.Null);
        Assert.That(SoulseekLink.Parse($"pocketmusic://soulseek?user=u&path=Library%5C{new string('a', 1500)}.mp3&size=5"), Is.Null);
        Assert.That(SoulseekLink.Parse("pocketmusic://soulseek?user=u&path=Library%5Ca.mp3&size=5&x=" + new string('a', 12_000)), Is.Null);
        Assert.That(SoulseekLink.Parse("pocketmusic://soulseek?user=u&path=Library%5Ca.mp3&size=5&ms=999999999999")!.DurationMs, Is.Null);
        Assert.That(SoulseekLink.Parse("pocketmusic://other?user=u&path=Library%5Ca.mp3&size=5"), Is.Null);
        Assert.That(SoulseekLink.Parse("pocketmusic://soulseek?user=u&path=Library%5Ca.mp3&size=5")!.Title, Is.EqualTo("a"));

        var cut = SoulseekLink.Parse((File with { Title = new string('a', 299) + "🎵🎵", Artist = "a\nb" }).Address)!;
        Assert.That((cut.Title, cut.Artist), Is.EqualTo((new string('a', 299), "ab")));
    }
}
