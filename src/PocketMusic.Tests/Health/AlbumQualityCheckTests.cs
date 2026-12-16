using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Sources.Soulseek;
using PocketMusic.ViewModels;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The monthly check of the downloaded albums for a better copy: which albums it asks about and when, what it keeps, and what stops it.
/// </summary>
public sealed class AlbumQualityCheckTests
{
    [Test]
    public async Task AFoundCopyIsOfferedAndNothingIsDownloaded()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");

        Assert.That(await rig.RunAsync(), Is.EqualTo(AlbumQualityOutcome.Done));

        var offer = (await rig.Offers.ListAsync()).Single();
        Assert.Multiple(async () =>
        {
            Assert.That((offer.ReleaseId, offer.Title, offer.Artist, offer.Source, offer.Quality, offer.CurrentQuality, offer.Coverage),
                Is.EqualTo((release, "Группа крови", "Кино", "Soulseek", "MP3 320", "MP3 128", "3/3")));
            Assert.That((await rig.Offers.FindAsync(release))?.Quality, Is.EqualTo("MP3 320"));
            Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
            Assert.That(rig.Intents.Single(), Is.Not.Null.And.Property(nameof(OutboundIntent.Operation)).EqualTo(OutboundOperation.AlbumQualityCheck));
            Assert.That((rig.Intents[0]!.WifiOnly, rig.Intents[0]!.TariffFreeOnly, OutboundIntent.CurrentAutomatic), Is.EqualTo((true, true, (AutomaticWork?)null)));
        });
    }

    [Test]
    public async Task ACopyWithoutAllTracksIsNotOfferedByTheCheck()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.Found(album, "mp3", 320, partial: true));
        await rig.AlbumAsync("Группа крови");

        Assert.That(await rig.RunAsync(), Is.EqualTo(AlbumQualityOutcome.Done));

        Assert.That(rig.Asked, Has.Count.EqualTo(1));
        Assert.That(await rig.Offers.ListAsync(), Is.Empty);
    }

    [Test]
    public async Task OnlyVisibleAlbumsThatCanSoundBetterAreAskedAbout_DownloadedOrNot()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Скачан");
        await rig.AlbumAsync("Перенесён", downloaded: false);
        await rig.AlbumAsync("Лучший", kbps: 320);
        await rig.AlbumAsync("Одиночный", tracks: 1);
        var hidden = await rig.AlbumAsync("Скрыт");
        var unmeasured = await rig.AlbumAsync("Не измерен");
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE release SET hidden_at = 1 WHERE id = @r", ("@r", hidden));
            c.Execute("UPDATE file SET bitrate = NULL WHERE id IN (SELECT tf.file_id FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE t.release_id = @r)", ("@r", unmeasured));
        });

        await rig.RunAsync();

        Assert.That(rig.Asked, Is.EqualTo(new[] { "Скачан", "Перенесён" }));
    }

    [Test]
    public async Task ADayHasAFewAlbums_TheOnesNeverCheckedFirst_ThenTheOldest()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.Nothing(album));
        for (var i = 1; i <= 7; i++)
            await rig.AlbumAsync("Альбом " + i);

        await rig.RunAsync();
        Assert.That(rig.Asked, Is.EqualTo(Enumerable.Range(1, AlbumQualityCheck.PerDay).Select(i => "Альбом " + i)));
        await rig.RunAsync();
        Assert.That(rig.Asked, Has.Count.EqualTo(AlbumQualityCheck.PerDay), "a second run of the same day asks nothing");

        rig.Asked.Clear();
        await rig.RunLaterAsync(1);
        Assert.That(rig.Asked, Is.EqualTo(new[] { "Альбом 6", "Альбом 7" }));

        rig.Asked.Clear();
        await rig.RunLaterAsync(28);
        Assert.That(rig.Asked, Is.Empty, "29 days");
        await rig.AlbumAsync("Новый");
        await rig.RunLaterAsync(1);
        Assert.That(rig.Asked, Is.EqualTo(new[] { "Новый", "Альбом 1", "Альбом 2", "Альбом 3", "Альбом 4" }), "30 days");
    }

    [Test]
    public async Task AnAlbumThatChangedIsCheckedAgainAtOnce()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.Nothing(album));
        var release = await rig.AlbumAsync("Альбом");
        await rig.RunAsync();
        await rig.RunLaterAsync(1);
        Assert.That(rig.Asked, Has.Count.EqualTo(1));

        await rig.ReplaceFileAsync(release);
        await rig.RunLaterAsync(1);

        Assert.That(rig.Asked, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ASearchWithoutAnAnswerIsNoCheck_AndLetsTheOthersGoFirst()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Без ответа");
        await rig.AlbumAsync("Ошибка");
        rig.Answer = (album, _) => album.Title == "Ошибка" ? throw new IOException("offline") : Task.FromResult(AlbumQualityRig.Nothing(album, failed: true));

        Assert.That(await rig.RunAsync(), Is.EqualTo(AlbumQualityOutcome.Done));
        Assert.That(rig.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM album_quality_check WHERE checked_at IS NOT NULL")), Is.Zero);

        rig.Asked.Clear();
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.Found(album, "mp3", 320));
        await rig.AlbumAsync("Новый");
        await rig.RunLaterAsync(1);
        Assert.Multiple(async () =>
        {
            Assert.That(rig.Asked, Is.EqualTo(new[] { "Новый", "Без ответа", "Ошибка" }));
            Assert.That(await rig.Offers.ListAsync(), Has.Count.EqualTo(3));
        });
    }

    [Test]
    public async Task WithoutTheConsentOrWithEverySourceOffNothingIsAsked()
    {
        await using var rig = await AlbumQualityRig.CreateAsync(on: false);
        await rig.AlbumAsync("Альбом");
        Assert.That(await rig.RunAsync(), Is.EqualTo(AlbumQualityOutcome.Disabled));

        await rig.Services.AlbumQuality.SetAsync(true);
        rig.Services.SetEnabled(OutboundProvider.YouTubeMusic, false);
        rig.Services.SetEnabled(OutboundProvider.Bandcamp, false);
        Assert.That(await rig.RunAsync(), Is.EqualTo(AlbumQualityOutcome.Disabled));
        Assert.That((rig.Asked.Count, rig.Discography.Metadata.Network.Requests.Count), Is.EqualTo((0, 0)));
    }

    [Test]
    public async Task TheScreenTheMusicTheNetworkAndTheHeatPutItOff()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Альбом");

        rig.Presence.IsVisible = true;
        Assert.That(await rig.RunAsync(), Is.EqualTo(AlbumQualityOutcome.Deferred), "the app is on the screen");
        rig.Presence.IsVisible = false;
        rig.Playing.Play(1);
        Assert.That(await rig.RunAsync(), Is.EqualTo(AlbumQualityOutcome.Deferred), "music plays");
        rig.Playing.Pause();
        rig.H.Network.IsUnmetered = false;
        Assert.That(await rig.RunAsync(), Is.EqualTo(AlbumQualityOutcome.Deferred), "the network costs money");
        rig.H.Network.IsUnmetered = true;
        rig.Warm = true;
        Assert.That(await rig.RunAsync(), Is.EqualTo(AlbumQualityOutcome.Deferred), "the phone is warm");
        Assert.That(rig.Asked, Is.Empty);

        rig.Warm = false;
        Assert.That((await rig.RunAsync(), rig.Asked.Count), Is.EqualTo((AlbumQualityOutcome.Done, 1)));
    }

    [TestCase("system")]
    [TestCase("screen")]
    [TestCase("owner")]
    public async Task AStopIsImmediate_AndTheAlbumKeepsItsTurn(string stop)
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Первый");
        await rig.AlbumAsync("Второй");
        using var system = new CancellationTokenSource();
        rig.Answer = async (album, token) =>
        {
            if (album.Title == "Первый")
                return AlbumQualityRig.Found(album, "mp3", 320);
            switch (stop)
            {
                case "system": await system.CancelAsync(); break;
                case "screen": rig.Presence.IsVisible = true; break;
                default: await rig.Services.AlbumQuality.SetAsync(false); break;
            }

            await Task.Delay(Timeout.Infinite, token);
            return AlbumQualityRig.Nothing(album);
        };

        if (stop == "system")
            Assert.CatchAsync<OperationCanceledException>(() => rig.RunAsync(system.Token));
        else
            Assert.That(await rig.RunAsync(), Is.EqualTo(stop == "screen" ? AlbumQualityOutcome.Deferred : AlbumQualityOutcome.Disabled));

        Assert.That((await rig.Offers.ListAsync()).Select(offer => offer.Title), Is.EqualTo(new[] { "Первый" }), "what was found stays");
        rig.Presence.IsVisible = false;
        await rig.Services.AlbumQuality.SetAsync(true);
        rig.Asked.Clear();
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.Nothing(album));
        await rig.RunAsync();
        Assert.That(rig.Asked, Is.EqualTo(new[] { "Второй" }));
    }

    [Test]
    public async Task AnOfferGoesWithTheFilesItWasComparedWith()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var changed = await rig.AlbumAsync("Изменён");
        var hidden = await rig.AlbumAsync("Скрыт");
        var replacing = await rig.AlbumAsync("Заменяется");
        var undone = await rig.AlbumAsync("Возвращён");
        var gone = await rig.AlbumAsync("Удалён");
        await rig.RunAsync();
        Assert.That(await rig.Offers.ListAsync(), Has.Count.EqualTo(5));

        await rig.ReplaceFileAsync(changed);
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE release SET hidden_at = 1 WHERE id = @r", ("@r", hidden));
            foreach (var (release, state) in new[] { (replacing, "downloading"), (undone, "replaced") })
                c.Execute("INSERT INTO album_replacement (release_id, candidate_key, state, created_at) VALUES (@r, 'x', @s, @now)", ("@r", release), ("@s", state),
                    ("@now", rig.Time.GetUtcNow().ToUnixTimeMilliseconds()));
            c.Execute("UPDATE track SET release_id = NULL WHERE release_id = @r", ("@r", gone));
            c.Execute("DELETE FROM release WHERE id = @r", ("@r", gone));
        });
        Assert.That(await rig.Offers.ListAsync(), Is.Empty);

        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE album_replacement SET state = 'cancelled' WHERE release_id = @r", ("@r", replacing)));
        Assert.That((await rig.Offers.ListAsync()).Select(offer => offer.ReleaseId), Is.EqualTo(new[] { replacing }), "a download given up replaced nothing");
    }

    [Test]
    public async Task ALaterLookThatFindsNothingTakesTheOfferBack()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Альбом");
        await rig.RunAsync();
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.Nothing(album, failed: true));
        await rig.RunLaterAsync(31);
        Assert.That(await rig.Offers.ListAsync(), Has.Count.EqualTo(1), "no answer says nothing about the copy");

        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.Nothing(album));
        await rig.RunLaterAsync(1);
        Assert.That(await rig.Offers.ListAsync(), Is.Empty);
    }

    [Test]
    public async Task ARefusedQualityIsNotOfferedAgain_ABetterOneIs()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Альбом", kbps: 96);
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.Found(album, "mp3", 192));
        await rig.RunAsync();
        Assert.That((await rig.Offers.ListAsync()).Single().Quality, Is.EqualTo("MP3 192"));
        var told = 0;
        rig.Offers.Changed += () => told++;

        await rig.Offers.RefuseAsync(release);
        Assert.That((await rig.Offers.ListAsync(), told), Is.EqualTo((Array.Empty<AlbumQualityOffer>(), 1)));
        await rig.RunLaterAsync(31);
        Assert.That(rig.Asked, Has.Count.EqualTo(2));
        Assert.That(await rig.Offers.ListAsync(), Is.Empty);

        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.Found(album, "mp3", 320));
        await rig.RunLaterAsync(31);
        Assert.That((await rig.Offers.ListAsync()).Single().Quality, Is.EqualTo("MP3 320"));
    }

    // The real search over the client of YouTube Music, and what the journal of the owner says about it.
    [Test]
    public async Task TheRequestsCarryOnlyTheArtistAndTheAlbum_UnderTheirOwnOperation()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Группа крови");
        var queries = new List<string>();
        rig.Discography.Metadata.Network.Route(uri => uri.AbsolutePath == "/youtubei/v1/search", request =>
        {
            using var body = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            queries.Add(body.RootElement.GetProperty("query").GetString()!);
            return FakeWeb.JsonAnswer("{}");
        });

        await rig.RunAsync(check: rig.RealCheck);

        var entries = await rig.Discography.Metadata.Journal.ReadAsync();
        var log = new OutboundLogViewModel(rig.Discography.Metadata.Journal, rig.Time, rig.Library.Log.For<OutboundLogViewModel>());
        await log.RefreshCommand.ExecuteAsync(null);
        Assert.Multiple(() =>
        {
            Assert.That(queries, Is.EqualTo(new[] { "Кино Группа крови" }));
            Assert.That(entries.Select(e => (e.Operation, e.Provider, e.Blocked)), Is.EqualTo(new (OutboundOperation?, OutboundProvider?, bool)[]
                { (OutboundOperation.AlbumQualityCheck, OutboundProvider.YouTubeMusic, false) }));
            Assert.That(log.Rows[1].Text, Is.EqualTo("Проверка качества альбомов и треков"));
        });
    }

    [Test]
    public async Task ALimitOfASourceEndsTheRun()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Первый");
        await rig.AlbumAsync("Второй");
        rig.Discography.Metadata.Network.Route(uri => uri.AbsolutePath == "/youtubei/v1/search", _ => new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests));

        Assert.That(await rig.RunAsync(check: rig.RealCheck), Is.EqualTo(AlbumQualityOutcome.Done));

        Assert.That(rig.Library.Read(c => (c.Scalar<long>("SELECT count(*) FROM album_quality_check"), c.Scalar<long>("SELECT count(checked_at) FROM album_quality_check"))),
            Is.EqualTo((1L, 0L)));
    }

    [Test]
    public void ItReachesTheSearchOfAlbumsAndTheirTracklistsOnly()
    {
        const OutboundOperation op = OutboundOperation.AlbumQualityCheck;
        Assert.Multiple(() =>
        {
            foreach (var path in new[] { "search", "browse" })
                Assert.That(OutboundRegistry.HttpProvider(op, new("https://music.youtube.com/youtubei/v1/" + path), HttpMethod.Post, false), Is.EqualTo(OutboundProvider.YouTubeMusic));
            Assert.That(OutboundRegistry.HttpProvider(op, new("https://musicbrainz.org/ws/2/release?release-group=x"), HttpMethod.Get, false), Is.EqualTo(OutboundProvider.MusicBrainz));
            Assert.That(OutboundRegistry.HttpProvider(op, new("https://musicbrainz.org/ws/2/release?release-group=x"), HttpMethod.Get, true), Is.Null, "a redirect");
            foreach (var foreign in new[] { "https://musicbrainz.org/ws/2/artist", "https://coverartarchive.org/release/x", "https://i.ytimg.com/vi/x/hqdefault.jpg",
                "https://rr1.googlevideo.com/videoplayback", "https://api-v2.soundcloud.com/search/tracks", "https://example.org/" })
                Assert.That(OutboundRegistry.HttpProvider(op, new(foreign), HttpMethod.Get, false), Is.Null, foreign);
            foreach (var provider in Enum.GetValues<OutboundProvider>())
                Assert.That(OutboundRegistry.AllowsProcess(op, provider), Is.False, provider.ToString());
        });
    }

    [Test]
    public void SoulseekMayBeConnectedByAPressAndByThisCheck_NotByTheOtherAutomaticWork()
    {
        Assert.That(OutboundIntent.MayConnectSoulseek, Is.True);
        foreach (var (operation, allowed) in new[] { (OutboundOperation.AlbumQualityCheck, true), (OutboundOperation.WishlistRecheck, false) })
        {
            using var scope = OutboundIntent.BeginAutomatic(new AutomaticWork(() => true) { Intent = new OutboundIntent(operation) });
            Assert.That(OutboundIntent.MayConnectSoulseek, Is.EqualTo(allowed), operation.ToString());
        }
    }

    [Test]
    public async Task TheSignInAndTheSearchOfSoulseekAreToldUnderTheCheck()
    {
        await using var soulseek = await SoulseekFixture.CreateAsync();
        await soulseek.SignInAsync();
        await soulseek.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM outbound_log"));
        soulseek.Wire.Disconnect();
        await soulseek.Services.AlbumQuality.SetAsync(true);
        var intent = (await soulseek.Services.AlbumQuality.StartAsync(wifiOnly: true, default, tariffFree: true))!;

        using (OutboundIntent.BeginAutomatic(new AutomaticWork(() => true) { Intent = intent }))
        {
            var search = Task.Run(() => soulseek.Search.FindAsync(new SoulseekQuery("Кино", "Группа крови", "Группа крови"), default).ToListAsync().AsTask());
            while (!search.IsCompleted)
            {
                await Task.Delay(5);
                soulseek.Library.Time.Advance(TimeSpan.FromSeconds(1));
            }

            await search;
        }

        Assert.That((await soulseek.Journal.ReadAsync()).Select(e => (e.Operation, e.Provider)), Is.EqualTo(new (OutboundOperation?, OutboundProvider?)[]
            { (OutboundOperation.AlbumQualityCheck, OutboundProvider.Soulseek) }));
        Assert.That(soulseek.Wire.Logins, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ADatabaseOfTheVersionBeforeGetsTheTables_WithTheCheckOff()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 55)).ApplyAsync(connection, CancellationToken.None);
        connection.Execute("""
            INSERT INTO artist (id, name, name_norm, sort_name) VALUES (1000, 'Кино', 'кино', 'кино');
            INSERT INTO release (id, title, title_norm, album_artist_id, created_at) VALUES (7, 'Альбом', 'альбом', 1000, 0);
            """);

        await new MigrationRunner().ApplyAsync(connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM release WHERE id = 7"), Is.EqualTo(1));
            Assert.That(connection.Scalar<long>("SELECT (SELECT count(*) FROM album_quality_check) + (SELECT count(*) FROM album_quality_offer)"), Is.Zero);
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM operation_grant WHERE operation = 'AlbumQualityCheck' AND enabled = 1"), Is.Zero);
            Assert.That(new[] { "album_quality_check", "album_quality_offer" }.Select(TableClasses.Classify), Is.All.EqualTo(TableClass.Open));
            Assert.That(TableClasses.FindUnclassified(connection), Is.Empty);
        });
    }

    [Test]
    public async Task ARestoreBringsTheOffersAndTheAnswersBack_AndLeavesTheCheckOff()
    {
        await using var fixture = await BackupFixture.CreateAsync(password: false);
        var library = fixture.Data.Library;
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO album_quality_check (release_id, asked_at, checked_at, files, refused_codec, refused_kbps) SELECT min(id), 1, 1, 'x', 'mp3', 192 FROM release;
            INSERT INTO album_quality_offer (release_id, files, source, codec, kbps, quality, current_quality, found_at) SELECT min(id), 'x', 'Soulseek', 'mp3', 320, 'MP3 320', 'MP3 128', 1 FROM release;
            INSERT INTO operation_grant VALUES ('AlbumQualityCheck', 3, 1);
            """));
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);

        Assert.That((await rig.Builder.BuildAsync(rig.Latest(), null, includeHistory: false)).Status, Is.EqualTo(RestoreStatus.Ready));

        Assert.Multiple(() =>
        {
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT count(*) FROM album_quality_check WHERE refused_kbps = 192"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT count(*) FROM album_quality_offer WHERE quality = 'MP3 320'"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT count(*) FROM operation_grant WHERE operation = 'AlbumQualityCheck' AND enabled = 1"), Is.Zero);
        });
    }
}
