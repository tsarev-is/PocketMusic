using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.InternetRadio;

/// <summary>
/// The stations of the phone: the migration, the classes of the tables in a backup, the favourites, the recent ones, the station of the
/// player, and the playlists of «Добавить по ссылке».
/// </summary>
public sealed class RadioDataTests
{
    private static RadioStation Station(int i) => new(RadioSource.RadioBrowser, $"uuid-{i}", $"Station {i}", $"http://s{i}.example:8000/live")
    {
        Tags = "jazz,blues", CountryCode = "RU", Codec = "MP3", Bitrate = 128, FaviconUrl = $"https://s{i}.example/logo.png",
    };

    [Test]
    public async Task TheMigrationClassifiesItsTables_FavouritesOpenRecentPrivateSessionExcluded()
    {
        await using var library = await TempLibrary.CreateAsync();
        Assert.That(library.Read(c => TableClasses.FindUnclassified(c)), Is.Empty);
        Assert.That(library.Read(c => MigrationRunner.GetVersion(c)), Is.EqualTo(new MigrationRunner().LatestVersion));
        Assert.That(TableClasses.Classify("radio_station"), Is.EqualTo(TableClass.Open));
        Assert.That(TableClasses.Classify("radio_recent"), Is.EqualTo(TableClass.Private));
        Assert.That(TableClasses.Classify("radio_session"), Is.EqualTo(TableClass.Excluded));
    }

    [Test]
    public async Task ARestoreOfThisPhone_BringsTheFavouritesBackAndTheConsentOff()
    {
        // The phone and a copy made on it, both while «Интернет-радио» was on.
        await using var phone = await TempLibrary.CreateAsync();
        await using var copy = await TempLibrary.CreateAsync();
        var current = new ExternalServices(new MemorySettings(), phone.Writer);
        await current.InternetRadio.SetAsync(true);
        var old = current.InternetRadio.Start(OutboundOperation.RadioStream)!;
        await new ExternalServices(new MemorySettings(), copy.Writer).InternetRadio.SetAsync(true);
        await new RadioStations(copy.Writer, copy.Time).AddFavoriteAsync(Station(1));

        RestoreBuilder.CarryOverPhoneState(copy.Database.Path, phone.Database.Path);

        var grant = copy.Read(c => c.Query("SELECT grant_epoch, enabled FROM operation_grant WHERE operation = 'InternetRadio'",
            r => (Epoch: r.GetInt64(0), Enabled: r.GetBoolean(1))).Single());
        Assert.That(grant.Enabled, Is.False, "the consent is asked again");
        Assert.That(grant.Epoch, Is.GreaterThan(old.GrantEpoch!.Value), "a stream of the consent before the restore does not go on");
        Assert.That(copy.Read(c => c.Query("SELECT name FROM radio_station", r => r.GetString(0))), Is.EqualTo(new[] { "Station 1" }));

        var restored = new ExternalServices(new MemorySettings(), copy.Writer);
        await restored.InternetRadio.Ready;
        Assert.That(restored.InternetRadio.Enabled, Is.False);
    }

    [Test]
    public async Task AFavouriteIsInTheOpenPartAndARecentOneOnlyInThePrivatePart()
    {
        await using var library = await TempLibrary.CreateAsync();
        var stations = new RadioStations(library.Writer, library.Time);
        await stations.AddFavoriteAsync(Station(1));
        await stations.PlayedAsync(Station(1));
        await stations.PlayedAsync(Station(2));

        var open = Path.Combine(library.Root, "open.db");
        var closed = Path.Combine(library.Root, "private.db");
        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Open, open);
        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Private, closed);

        Assert.That(BackupFixture.Text(open, "SELECT name FROM radio_station"), Is.EqualTo("Station 1"));
        Assert.That(BackupFixture.Count(open, "SELECT count(*) FROM radio_recent"), Is.Zero);
        Assert.That(BackupFixture.Count(open, "SELECT count(*) FROM radio_session"), Is.Zero);
        Assert.That(BackupFixture.Count(closed, "SELECT count(*) FROM radio_recent"), Is.EqualTo(2));
        Assert.That(BackupFixture.Count(closed, "SELECT count(*) FROM radio_station"), Is.Zero);
        Assert.That(BackupFixture.Count(closed, "SELECT count(*) FROM radio_session"), Is.Zero);
    }

    [Test]
    public async Task FavouritesKeepTheirOrder_AndAStationOnlyFoundOrRemovedIsNotKept()
    {
        await using var library = await TempLibrary.CreateAsync();
        var stations = new RadioStations(library.Writer, library.Time);
        var changes = 0;
        stations.Changed += () => changes++;
        Assert.That(await stations.AddFavoriteAsync(Station(2)), Is.True);
        Assert.That(await stations.AddFavoriteAsync(Station(1)), Is.True);
        Assert.That(await stations.AddFavoriteAsync(Station(2) with { Name = "Again" }), Is.False, "a favourite stays where it is");
        var link = new RadioStation(RadioSource.Url, null, "My stream", "http://my.example/stream");
        await stations.AddFavoriteAsync(link);

        var favorites = await stations.FavoritesAsync();
        Assert.That(favorites.Select(s => s.Name), Is.EqualTo(new[] { "Station 2", "Station 1", "My stream" }));
        Assert.That(favorites[0], Is.EqualTo(Station(2)), "everything the catalog told is kept");
        Assert.That(favorites[2].Key, Is.EqualTo("url:http://my.example/stream"));

        await stations.RemoveFavoriteAsync(Station(2).Key);
        await stations.RemoveFavoriteAsync(link.Key);
        Assert.That((await stations.FavoritesAsync()).Select(s => s.Key), Is.EqualTo(new[] { Station(1).Key }));
        Assert.That(library.Count("SELECT count(*) FROM radio_station"), Is.EqualTo(1), "a station that is not a favourite is not kept");
        Assert.That(changes, Is.EqualTo(5));
    }

    [Test]
    public async Task RecentStationsAreTheLastTwentyAndTheSessionIsTheLastStarted()
    {
        await using var library = await TempLibrary.CreateAsync();
        var stations = new RadioStations(library.Writer, library.Time);
        for (var i = 1; i <= 23; i++)
        {
            await stations.PlayedAsync(Station(i));
            library.Time.Advance(TimeSpan.FromMinutes(1));
        }

        await stations.PlayedAsync(Station(5));
        var recent = await stations.RecentAsync();
        Assert.That(recent, Has.Count.EqualTo(RadioStations.RecentLimit));
        Assert.That(recent[0].Key, Is.EqualTo(Station(5).Key), "the station played again goes first");
        Assert.That(recent.Select(s => s.Key), Does.Not.Contain(Station(3).Key).And.Contain(Station(4).Key));
        Assert.That(library.Count("SELECT count(*) FROM radio_recent"), Is.EqualTo(RadioStations.RecentLimit));
        Assert.That((await stations.SessionAsync())?.Key, Is.EqualTo(Station(5).Key));

        await stations.EndSessionAsync();
        Assert.That(await stations.SessionAsync(), Is.Null);
        Assert.That(library.Count("SELECT count(*) FROM play_event"), Is.Zero, "a station is never a listen");
    }

    [Test]
    public void APlsGivesItsFirstStream()
    {
        var pls = """
            [playlist]
            NumberOfEntries=2
            File2=http://backup.example:8000/live
            Title1=Radio
            File1=http://main.example:8000/live
            Length1=-1
            Version=2
            """;
        Assert.That(RadioLinks.FirstOfPls(pls, new Uri("https://site.example/radio.pls"))?.AbsoluteUri, Is.EqualTo("http://main.example:8000/live"));
        Assert.That(RadioLinks.FirstOfPls("[playlist]\nFile1=ftp://nope.example/x", new Uri("https://site.example/radio.pls")), Is.Null);
        Assert.That(RadioLinks.FirstOfPls("[playlist]\nFile1=live.mp3", new Uri("https://site.example/radio/radio.pls"))?.AbsoluteUri,
            Is.EqualTo("https://site.example/radio/live.mp3"));
    }

    [Test]
    public void AnM3uGivesItsFirstStream_AndAnHlsPlaylistIsAStreamItself()
    {
        var m3u = "#EXTM3U\r\n#EXTINF:-1,Radio\r\n\r\nhttps://cdn.example/radio.aac\r\nhttps://cdn.example/other.aac\r\n";
        Assert.That(RadioLinks.FirstOfM3u(m3u, new Uri("http://site.example/a.m3u"))?.AbsoluteUri, Is.EqualTo("https://cdn.example/radio.aac"));
        var hls = "#EXTM3U\n#EXT-X-TARGETDURATION:10\n#EXT-X-MEDIA-SEQUENCE:1\n#EXTINF:10,\nsegment1.aac\n";
        Assert.That(RadioLinks.IsHlsMedia(hls), Is.True);
        Assert.That(RadioLinks.FirstOfM3u(hls, new Uri("https://site.example/live.m3u8")), Is.Null);
        Assert.That(RadioLinks.KindOf(new Uri("https://site.example/Radio.PLS")), Is.EqualTo(RadioLinkKind.Pls));
        Assert.That(RadioLinks.KindOf(new Uri("https://site.example/live.m3u8?token=1")), Is.EqualTo(RadioLinkKind.M3u8));
        Assert.That(RadioLinks.KindOf(new Uri("https://site.example/a.m3u")), Is.EqualTo(RadioLinkKind.M3u));
        Assert.That(RadioLinks.KindOf(new Uri("https://site.example:8000/stream")), Is.EqualTo(RadioLinkKind.Stream));
    }

    [TestCase("http://radio.example:8000/live", true)]
    [TestCase("https://radio.example/live.mp3", true)]
    [TestCase("  https://radio.example/a.pls ", true)]
    [TestCase("radio.example/live", false)]
    [TestCase("ftp://radio.example/live", false)]
    [TestCase("http://user:secret@radio.example/live", false)]
    [TestCase("http://radio.example/a b", false)]
    [TestCase("", false)]
    public void OnlyHttpAddressesAreLinks(string text, bool valid) => Assert.That(RadioLinks.ParseAddress(text) is not null, Is.EqualTo(valid));

    [TestCase("audio/mpeg", false, true)]
    [TestCase("audio/aacp", false, true)]
    [TestCase("application/ogg", false, true)]
    [TestCase("text/html", false, false)]
    [TestCase("text/html", true, false)]
    [TestCase("application/octet-stream", true, true)]
    [TestCase(null, true, true)]
    [TestCase(null, false, false)]
    [TestCase("audio/x-scpls", false, false)]
    public void AnAnswerWithSoundIsAStream(string? type, bool icy, bool audio) => Assert.That(RadioLinks.IsAudio(type, icy), Is.EqualTo(audio));
}
