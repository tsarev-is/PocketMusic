using PocketMusic.Core.Acquisition;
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
    private const string Hint = "Чтобы скачать песню, отправьте это сообщение в Pocket Music или вставьте его в поиск приложения.";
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
        Assert.That(text, Is.EqualTo("will.i.am, Britney Spears - Scream & Shout\n" + page));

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
        Assert.That(lines[2], Does.Match("^pocketmusic://soulseek\\?[A-Za-z0-9%&=.-]+$"), "no character a messenger breaks a link at or takes for markup");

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
