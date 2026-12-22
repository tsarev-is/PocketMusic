using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Lrclib;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The lyrics of YouTube Music, asked when LRCLIB has no words: by the song the file was downloaded from or by the artist and the title, and
/// the search of the lyrics of the whole collection.
/// </summary>
public sealed class YouTubeLyricsTests
{
    private const string Song = "AAAAAAAAAA1";
    private const string Other = "AAAAAAAAAA2";
    private const string Artist = "Северный ветер";
    private const string Title = "Утренний трамвай";

    private readonly ConcurrentQueue<(string Path, JsonNode Body)> _asked = [];
    private readonly Dictionary<string, string> _pages = [];
    private string _found = Found();
    private MetadataRig _rig = null!;

    [SetUp]
    public async Task SetUp()
    {
        _asked.Clear();
        _pages.Clear();
        _found = Found();
        await StartAsync();
    }

    private async Task StartAsync(MetadataTuning? tuning = null)
    {
        _rig = await MetadataRig.CreateAsync(tuning, withYouTubeLyrics: true);
        _rig.Network.Json(FakeWeb.Path("/api/search"), "[]");
        _rig.Network.Route(u => u.Host == "music.youtube.com", request =>
        {
            var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!;
            var path = request.RequestUri!.AbsolutePath.Split('/')[^1];
            _asked.Enqueue((path, body));
            return FakeWeb.JsonAnswer(path switch
            {
                "search" => _found,
                "next" => _pages.ContainsKey((string)body["videoId"]!) ? $$"""{"tabs":[{"browseId":"UC1"},{"browseId":"MPLY{{body["videoId"]}}"}]}""" : """{"tabs":[{"browseId":"UC1"}]}""",
                _ => _pages[((string)body["browseId"]!)[4..]],
            });
        });
    }

    [TearDown]
    public async Task TearDown()
    {
        await _rig.DisposeAsync();
    }

    private static string Found(params (string Id, string Title, string Artist, string Length)[] songs) => FoundOn("Другой альбом", songs);

    private static string FoundOn(string album, params (string Id, string Title, string Artist, string Length)[] songs) =>
        new JsonObject
        {
            ["tabbedSearchResultsRenderer"] = new JsonArray(songs.Select(song => (JsonNode)new JsonObject
            {
                ["musicResponsiveListItemRenderer"] = new JsonObject
                {
                    ["playlistItemData"] = new JsonObject { ["videoId"] = song.Id },
                    ["flexColumns"] = new JsonArray(
                        new JsonObject { ["runs"] = new JsonArray(new JsonObject { ["text"] = song.Title }) },
                        new JsonObject
                        {
                            ["runs"] = new JsonArray(
                                new JsonObject
                                {
                                    ["text"] = song.Artist,
                                    ["navigationEndpoint"] = new JsonObject { ["browseEndpoint"] = new JsonObject { ["browseId"] = "UC1", ["pageType"] = "MUSIC_PAGE_TYPE_ARTIST" } },
                                },
                                new JsonObject { ["text"] = " • " },
                                new JsonObject
                                {
                                    ["text"] = album,
                                    ["navigationEndpoint"] = new JsonObject { ["browseEndpoint"] = new JsonObject { ["browseId"] = "MPREb1", ["pageType"] = "MUSIC_PAGE_TYPE_ALBUM" } },
                                },
                                new JsonObject { ["text"] = " • " }, new JsonObject { ["text"] = song.Length }),
                        }),
                },
            }).ToArray()),
        }.ToJsonString();

    private static string Page(params (string Text, long? At)[] lines) =>
        new JsonObject
        {
            ["timedLyricsData"] = new JsonArray(lines.Select(line => (JsonNode)(line.At is { } at
                ? new JsonObject { ["lyricLine"] = line.Text, ["cueRange"] = new JsonObject { ["startTimeMilliseconds"] = at.ToString(System.Globalization.CultureInfo.InvariantCulture) } }
                : new JsonObject { ["lyricLine"] = line.Text })).ToArray()),
        }.ToJsonString();

    private async Task<(long FileId, long TrackId, string Path)> ImportAsync(string title = Title, string artist = Artist, string? video = null, ProvenanceSource source = ProvenanceSource.Download)
    {
        var track = await _rig.ImportAsync(title, artist, "Первый снег", 2019, source: source);
        if (video is not null)
        {
            await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE provenance SET source_id = @s WHERE file_id = @f", ("@s", "YouTubeMusic:" + video), ("@f", track.FileId)));
        }

        return track;
    }

    private string Length(string path, int longer = 0) => TimeSpan.FromMilliseconds(_rig.DurationOf(path) + longer * 1000).ToString(@"m\:ss", System.Globalization.CultureInfo.InvariantCulture);

    private string? Stored(string column) => _rig.Library.Read(c => c.Scalar<string?>($"SELECT {column} FROM lyrics"));

    private string? StepOf(long fileId, string column = "lyrics_step") =>
        _rig.Library.Read(c => c.Scalar<string?>($"SELECT {column} FROM enrichment_step WHERE file_id = @f", ("@f", fileId)));

    [Test]
    public async Task ATrackDownloadedFromThere_IsAskedAboutByItsOwnSong_AndGetsTheTimeMarks()
    {
        var (fileId, trackId, _) = await ImportAsync(video: Song);
        _pages[Song] = Page(("Первая строка", 1_250), ("♪", 5_000), ("Вторая строка", 61_990));

        await _rig.RunPortionAsync();

        var state = await _rig.LyricsRepository.GetStateAsync(trackId);
        var journal = await _rig.Journal.ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(state.Outcome, Is.EqualTo(LyricsOutcome.Synced));
            Assert.That(state.Text!.SyncedLrc, Is.EqualTo("[00:01.25]Первая строка\n[00:05.00]\n[01:01.99]Вторая строка"), "a note is a gap, not a line");
            Assert.That(state.Text.Plain, Is.EqualTo("Первая строка\n\nВторая строка"));
            Assert.That(state.Source, Is.EqualTo("youtube"));
            Assert.That(StepOf(fileId), Is.EqualTo("done"));
            Assert.That(_asked.Select(a => a.Path), Is.EqualTo(new[] { "next", "browse" }), "the song is known: nothing is searched for");
            Assert.That((string?)_asked.Last().Body["context"]!["client"]!["clientName"], Is.EqualTo("ANDROID_MUSIC"), "only the page of the phone app has the time marks");
            Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(2), "LRCLIB comes first");
            Assert.That(journal.Any(e => e is { Operation: OutboundOperation.FileEnrichment, Provider: OutboundProvider.YouTubeMusic, Ok: true }), Is.True);
        });
    }

    [Test]
    public async Task WhatLrclibKnows_IsNotAskedForAnywhereElse()
    {
        var (_, _, path) = await ImportAsync(video: Song);
        _rig.Network.Json(FakeWeb.Path("/api/get"), LrclibClientTests.Answer("get-synced.json")
            .Replace("285.0", (_rig.DurationOf(path) / 1000.0).ToString("0.0##", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));

        await _rig.RunPortionAsync();

        Assert.That(Stored("source"), Is.EqualTo("lrclib"));
        Assert.That(_asked, Is.Empty);
    }

    [Test]
    public async Task AnyOtherTrack_IsLookedForByItsArtistAndTitle_AndOnlyTheSameSongIsTaken()
    {
        var (_, trackId, path) = await ImportAsync();
        var others = new[] { "AAAAAAAAAA3", "AAAAAAAAAA4", "AAAAAAAAAA5" };
        _found = Found((others[0], Title, "Южный ветер", Length(path)), (others[1], Title + " (Live)", Artist, Length(path)), (others[2], Title + " 2", Artist, Length(path)),
            (Song, Title, Artist, Length(path)));
        foreach (var other in others)
        {
            _pages[other] = Page(("Чужие слова", 1_000));
        }

        _pages[Song] = Page(("Свои слова", 1_000));

        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.Found));

        Assert.Multiple(() =>
        {
            Assert.That(Stored("synced_lrc"), Is.EqualTo("[00:01.00]Свои слова"));
            Assert.That(_asked.Select(a => a.Path), Is.EqualTo(new[] { "search", "next", "browse" }));
            Assert.That((string?)_asked.First().Body["query"], Is.EqualTo(Artist + " " + Title));
        });
    }

    [Test]
    public async Task AnotherMaster_GivesOnlyThePlainText()
    {
        var (_, trackId, path) = await ImportAsync();
        _found = Found((Song, Title, Artist, Length(path, longer: 4)));
        _pages[Song] = Page(("Свои слова", 1_000));

        await _rig.Lyrics.FindAsync(trackId);

        Assert.That((Stored("outcome"), Stored("plain"), Stored("synced_lrc")), Is.EqualTo(("plain", "Свои слова", (string?)null)));
    }

    [TestCase(Title, 40)]
    [TestCase("Интро", 4)]
    public async Task ASongOfTheSameNameFromAnotherAlbum_IsAnotherSong(string title, int longer)
    {
        var (_, trackId, path) = await ImportAsync(title);
        _found = Found((Song, title, Artist, Length(path, longer)));
        _pages[Song] = Page(("Чужие слова", 1_000));

        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.NotFound));
        Assert.That(_asked.Select(a => a.Path), Has.None.EqualTo("next"));

        // The length of the same album's song may differ: the album tells that it is the one.
        _found = FoundOn("Первый снег", (Song, title, Artist, Length(path, longer: 40)));
        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.Found));
        Assert.That((Stored("outcome"), Stored("synced_lrc")), Is.EqualTo(("plain", (string?)null)));
    }

    [Test]
    public async Task TheSongOfTheSameAlbum_ComesBeforeACloserOneOfAnother()
    {
        var (_, trackId, path) = await ImportAsync("Интро");
        _found = Merge(FoundOn("Другой альбом", (Other, "Интро", Artist, Length(path))), FoundOn("Первый снег", (Song, "Интро", Artist, Length(path, longer: 1))));
        _pages[Other] = Page(("Чужие слова", null));
        _pages[Song] = Page(("Свои слова", null));

        await _rig.Lyrics.FindAsync(trackId);

        Assert.That(Stored("plain"), Is.EqualTo("Свои слова"));
    }

    private static string Merge(string first, string second)
    {
        const string Rows = "tabbedSearchResultsRenderer";
        var all = JsonNode.Parse(first)!;
        foreach (var row in JsonNode.Parse(second)![Rows]!.AsArray())
        {
            all[Rows]!.AsArray().Add(row!.DeepClone());
        }

        return all.ToJsonString();
    }

    [TestCase(Title + " (Remix)", Title, false)]
    [TestCase(Title, Title + " (Remix)", false)]
    [TestCase(Title + " (Зимний Remix)", Title + " (Летний Remix)", false)]
    [TestCase(Title + " (Зимний Remix)", Title + " (Зимний Remix)", true)]
    [TestCase(Title, Title + " (Remastered 2011)", true)]
    public async Task ARemix_HasWordsOfItsOwn(string own, string found, bool isSame)
    {
        var (_, trackId, path) = await ImportAsync(own);
        _found = Found((Song, found, Artist, Length(path)));
        _pages[Song] = Page(("Слова", 1_000));

        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(isSame ? LyricsFindResult.Found : LyricsFindResult.NotFound));
    }

    [Test]
    public async Task ACopyDownloadedLater_IsAskedAboutByItsOwnSong_WhateverWasSaidBefore()
    {
        var (fileId, trackId, _) = await ImportAsync();
        await _rig.RunPortionAsync();
        Assert.That(Stored("outcome"), Is.EqualTo("none"));

        // Another file of the track comes from YouTube Music; the first one still plays.
        await _rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute(
                """
                CREATE TEMP TABLE other AS SELECT * FROM file WHERE id = @f;
                UPDATE other SET id = 900, path = path || '.other', duration_ms = duration_ms + 5000;
                INSERT INTO file SELECT * FROM other;
                INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, 900, 0);
                UPDATE enrichment_step SET lyrics_step = 'pending';
                """, ("@f", fileId), ("@t", trackId));
            return c.Execute("INSERT INTO provenance (file_id, source, source_id, fetched_at) VALUES (900, 'download', @s, 0)", ("@s", "YouTubeMusic:" + Song));
        });
        _pages[Song] = Page(("Свои слова", 1_000));
        _asked.Clear();
        await _rig.RunPortionAsync();

        Assert.That(_asked.Select(a => a.Path), Is.EqualTo(new[] { "next", "browse" }));
        Assert.That((Stored("outcome"), Stored("synced_lrc")), Is.EqualTo(("plain", (string?)null)), "the file that plays is another master");
    }

    [Test]
    public async Task TwoEditionsWithOneFile_BothGetTheirLyrics()
    {
        var (fileId, trackId, path) = await ImportAsync();
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO recording (id, title, duration_ms) SELECT 900, title, duration_ms FROM recording WHERE id = (SELECT recording_id FROM track WHERE id = @t);
            INSERT INTO recording_artist (recording_id, artist_id, role, position, credit_id, credit_norm, credit_lead)
                SELECT 900, artist_id, role, position, credit_id, credit_norm, credit_lead FROM recording_artist WHERE recording_id = (SELECT recording_id FROM track WHERE id = @t);
            INSERT INTO track (id, recording_id, title_norm, added_at) SELECT 900, 900, title_norm, added_at FROM track WHERE id = @t;
            INSERT INTO track_file (track_id, file_id, is_primary) VALUES (900, @f, 1);
            """, ("@t", trackId), ("@f", fileId)));
        _found = Found((Song, Title, Artist, Length(path)));
        _pages[Song] = Page(("Свои слова", 1_000));

        await _rig.RunPortionAsync();
        Assert.That(_rig.Library.Count("SELECT count(*) FROM lyrics WHERE outcome = 'synced'"), Is.EqualTo(2));

        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM lyrics WHERE recording_id = 900"));
        Assert.That(await _rig.Engine.QueueLyricsAsync(), Is.EqualTo(1), "one of the two has none");
    }

    [Test]
    public async Task ALongOutage_IsTriedLessAndLess()
    {
        await _rig.DisposeAsync();
        await StartAsync(new MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [], LyricsRequestInterval = TimeSpan.Zero });
        _rig.Network.Status(u => u.Host == "lrclib.net", HttpStatusCode.ServiceUnavailable);
        List<double> pauses = [];
        var waiting = await ImportAsync("Ждёт");
        for (var i = 0; i < 7; i++)
        {
            var tried = await ImportAsync("Песня " + i);
            await _rig.Lyrics.RunStepAsync(tried.FileId, OutboundIntent.AfterImport, default);
            var left = await _rig.Lyrics.RunStepAsync(waiting.FileId, OutboundIntent.AfterImport, default);
            pauses.Add((left.RetryAt!.Value - _rig.Library.Time.GetUtcNow()).TotalMinutes);
            _rig.Library.Time.Advance(TimeSpan.FromMinutes(pauses[^1]));
        }

        Assert.That(pauses, Is.EqualTo(new double[] { 2, 4, 8, 16, 32, 60, 60 }));

        // A track nobody can be asked about says nothing of the service.
        var nameless = await ImportAsync("Без исполнителя", string.Empty);
        await _rig.Lyrics.RunStepAsync(nameless.FileId, OutboundIntent.AfterImport, default);
        await _rig.Lyrics.RunStepAsync((await ImportAsync("Последняя")).FileId, OutboundIntent.AfterImport, default);
        DateTimeOffset? again = null;
        _rig.Engine.RetryScheduled += (_, at) => again = at;
        Assert.That(await _rig.Engine.QueueLyricsAsync(), Is.Zero, "the files wait for the end of the pause");
        Assert.That(again, Is.EqualTo(_rig.Library.Time.GetUtcNow() + TimeSpan.FromHours(1)), "and are queued then");
        var last = await _rig.Lyrics.RunStepAsync(waiting.FileId, OutboundIntent.AfterImport, default);
        Assert.That((last.RetryAt!.Value - _rig.Library.Time.GetUtcNow()).TotalMinutes, Is.EqualTo(60));
    }

    [TestCase("instrumental")]
    [TestCase("none")]
    [TestCase("plain")]
    public async Task AFileThatWaited_IsQueuedAgain_WhateverItsRecordingHad(string outcome)
    {
        var (fileId, _, _) = await ImportAsync();
        await _rig.RunPortionAsync();
        await _rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE lyrics SET outcome = @o, plain = CASE WHEN @o = 'plain' THEN 'Слова' END", ("@o", outcome));
            return c.Execute("UPDATE enrichment_step SET lyrics_step = 'waiting'");
        });

        Assert.That(await _rig.Engine.QueueLyricsAsync(), Is.EqualTo(1));
        await _rig.RunPortionAsync();
        Assert.That(StepOf(fileId), Is.EqualTo("done"));
        Assert.That(await _rig.Engine.QueueLyricsAsync(), Is.Zero);
    }

    [Test]
    public async Task AFileTheScannerFinds_GoesIntoTheQueueAtOnce()
    {
        var (fileId, _, _) = await ImportAsync(source: ProvenanceSource.LocalScan);

        Assert.That((StepOf(fileId), StepOf(fileId, "credits_step")), Is.EqualTo(("pending", "off")));
    }

    [Test]
    public async Task ASongWithoutWords_LeavesTheTurnToTheNextOne()
    {
        var (_, trackId, path) = await ImportAsync();
        _found = Found((Other, Title, Artist, Length(path)), (Song, Title, Artist, Length(path, longer: 1)));
        _pages[Song] = Page(("Свои слова", null));

        await _rig.Lyrics.FindAsync(trackId);

        Assert.That((Stored("outcome"), Stored("plain")), Is.EqualTo(("plain", "Свои слова")));
    }

    [Test]
    public async Task AnUploadOfAChannel_IsLookedForByTheNamesInItsTitle()
    {
        var (_, trackId, path) = await ImportAsync(Artist + " - " + Title, "Канал друзей");
        _found = Found((Song, Title, Artist, Length(path)));
        _pages[Song] = Page(("Свои слова", null));

        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.Found));
        Assert.That((string?)_asked.Last(a => a.Path == "search").Body["query"], Is.EqualTo(Artist + " " + Title));
    }

    [Test]
    public async Task ATrackNobodyKnows_IsNotAskedAboutAgain_ButOneOnlyLrclibWasAskedAboutIs()
    {
        var (fileId, trackId, _) = await ImportAsync(video: Song);
        _rig.Services.SetEnabled(OutboundProvider.YouTubeMusic, false);
        await _rig.RunPortionAsync();
        Assert.That(_asked, Is.Empty, "switched off");
        Assert.That(await _rig.Engine.QueueLyricsAsync(), Is.Zero);
        Assert.That(Stored("outcome"), Is.EqualTo("none"));

        // «Включить» YouTube Music: the tracks LRCLIB had no words for go into the next portion.
        await _rig.Coordinator.StartAsync();
        _rig.Services.SetEnabled(OutboundProvider.YouTubeMusic, true);
        for (var i = 0; i < 100 && StepOf(fileId) != "pending"; i++)
        {
            await Task.Delay(20);
        }

        await _rig.RunPortionAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_asked, Is.Not.Empty);
            Assert.That(Stored("outcome"), Is.EqualTo("none"));
            Assert.That(StepOf(fileId), Is.EqualTo("done"));
        });

        var asked = _rig.Network.Requests.Count;
        Assert.That(await _rig.Engine.QueueLyricsAsync(), Is.Zero, "both were asked");
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE enrichment_step SET lyrics_step = 'pending'"));
        await _rig.RunPortionAsync();
        Assert.That(_rig.Network.Requests, Has.Count.EqualTo(asked));
        Assert.That(await _rig.Lyrics.ChangedQueriesAsync([trackId]), Is.Empty, "the question is the same");
    }

    [Test]
    public async Task AServiceThatDoesNotAnswer_IsNotNoLyrics_AndTheOtherOneStillHelps()
    {
        var (_, trackId, _) = await ImportAsync(video: Song);
        _rig.Network.Status(u => u.Host == "music.youtube.com", HttpStatusCode.ServiceUnavailable);
        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.Unavailable));
        Assert.That(Stored("outcome"), Is.EqualTo("unavailable"), "it is asked about again soon");

        _rig.Network.Status(u => u.Host == "lrclib.net", HttpStatusCode.ServiceUnavailable);
        _rig.Network.Json(FakeWeb.Path("/youtubei/v1/next"), """{"browseId":"MPLY1"}""");
        _rig.Network.Json(FakeWeb.Path("/youtubei/v1/browse"), Page(("Свои слова", 1_000)));
        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.Found), "LRCLIB is silent, YouTube Music has the words");
    }

    [Test]
    public async Task WhenLrclibAsksToWait_NobodyAsksItBeforeThat_AndTheOwnerStillGetsTheOtherWords()
    {
        await ImportAsync(video: Song);
        var (second, secondTrack, _) = await ImportAsync("Вторая песня", video: Other);
        _pages[Song] = _pages[Other] = Page(("Свои слова", 1_000));
        _rig.Network.Route(FakeWeb.Path("/api/get"), _ =>
        {
            var answer = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            answer.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
            return answer;
        });

        await _rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_rig.Library.Count("SELECT count(*) FROM lyrics WHERE source = 'youtube'"), Is.EqualTo(1), "the first one got its words from the other service");
            Assert.That(StepOf(second), Is.EqualTo("waiting"));
            Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(1));
        });

        Assert.That(await _rig.Lyrics.FindAsync(secondTrack), Is.EqualTo(LyricsFindResult.Found));
        Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(1), "a lookup of the owner keeps the pause too");
    }

    [Test]
    public async Task WhereYouTubeMusicIsOutOfReach_ThePortionGoesOnWithLrclib()
    {
        await _rig.DisposeAsync();
        await StartAsync(new MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [], LyricsRequestInterval = TimeSpan.Zero });
        await ImportAsync();
        await ImportAsync("Вторая песня");
        _rig.Network.Status(u => u.Host == "music.youtube.com", HttpStatusCode.ServiceUnavailable);

        await _rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(4), "both tracks");
            Assert.That(_rig.Network.Requests.Count(r => r.Uri.Host == "music.youtube.com"), Is.EqualTo(1), "one failure is enough for a while");
            Assert.That(_rig.Library.Count("SELECT count(*) FROM lyrics WHERE outcome = 'unavailable'"), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task SwitchedOffInTheMiddle_NothingMoreIsAsked_AndNothingIsDecided()
    {
        var (fileId, trackId, _) = await ImportAsync(video: Song);
        _pages[Song] = Page(("Свои слова", 1_000));
        _rig.Network.Route(FakeWeb.Path("/youtubei/v1/next"), _ =>
        {
            _rig.Services.SetEnabled(OutboundProvider.Lrclib, false);
            return FakeWeb.JsonAnswer($$"""{"browseId":"MPLY{{Song}}"}""");
        });

        await _rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_asked.Select(a => a.Path), Has.None.EqualTo("browse"));
            Assert.That(Stored("outcome"), Is.Null);
            Assert.That(StepOf(fileId), Is.EqualTo("waiting"));
        });

        _rig.Services.SetEnabled(OutboundProvider.Lrclib, true);
        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.Disabled), "the owner switched it off once more while the song was asked about");
    }

    [Test]
    public async Task AnAnswerThatCannotBeRead_EndsTheStep()
    {
        var (fileId, _, _) = await ImportAsync();
        _rig.Network.Json(u => u.Host == "music.youtube.com", """{"another":"form"}""");

        await _rig.RunPortionAsync();

        Assert.That((Stored("outcome"), StepOf(fileId)), Is.EqualTo(("none", "done")), "asking again in an hour would change nothing");
        Assert.That(await _rig.Engine.QueueLyricsAsync(), Is.Zero);
    }

    [Test]
    public async Task MusicThatStartsBetweenTheRequests_KeepsTheRestForLater()
    {
        var (fileId, _, _) = await ImportAsync(video: Song);
        _pages[Song] = Page(("Свои слова", 1_000));
        _rig.Network.Route(FakeWeb.Path("/youtubei/v1/next"), _ =>
        {
            _rig.Playing.Play(1);
            return FakeWeb.JsonAnswer($$"""{"browseId":"MPLY{{Song}}"}""");
        });

        await _rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_asked.Select(a => a.Path), Has.None.EqualTo("browse"));
            Assert.That(Stored("outcome"), Is.Null, "nothing is decided");
            Assert.That(StepOf(fileId), Is.EqualTo("pending"));
        });
    }

    [Test]
    public async Task EveryFileOfTheCollection_GetsItsLyrics_NotOnlyWhatWasImported()
    {
        // Found by the scanner, and imported before the steps were there.
        var scanned = await ImportAsync("Из сканера", source: ProvenanceSource.LocalScan);
        var old = await ImportAsync("Старая", source: ProvenanceSource.FolderCopy);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM enrichment_step"));
        _rig.Network.Json(FakeWeb.Path("/api/get"), LrclibClientTests.Answer("get-plain-only.json"));

        await _rig.Coordinator.StartAsync();
        await _rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_rig.Library.Count("SELECT count(*) FROM lyrics WHERE outcome = 'plain'"), Is.EqualTo(2));
            Assert.That((StepOf(scanned.FileId), StepOf(old.FileId)), Is.EqualTo(("done", "done")));
            Assert.That((StepOf(scanned.FileId, "credits_step"), StepOf(old.FileId, "credits_step")), Is.EqualTo(("off", "off")), "the credits wait for the owner");
            Assert.That(_rig.Network.MusicBrainzCalls, Is.Zero);
        });
    }

    [Test]
    public void ThePageOfTheSite_KeepsItsLinesAndVerses()
    {
        using var page = JsonDocument.Parse("""{"musicDescriptionShelfRenderer":{"description":{"runs":[{"text":"Первая\r\nВторая\r\n\r\nТретья"}]},"footer":{"runs":[{"text":"Source"}]}}}""");
        using var empty = JsonDocument.Parse("""{"contents":{"elementRenderer":{"newElement":{}}}}""");

        var lyrics = YouTubeMusicLyrics.Parse(page.RootElement)!.AsAnswer(isSameMaster: true);

        Assert.That((lyrics.Kind, lyrics.Plain, lyrics.SyncedLrc), Is.EqualTo((LyricsAnswerKind.Plain, "Первая\nВторая\n\nТретья", (string?)null)));
        Assert.That(YouTubeMusicLyrics.Parse(empty.RootElement), Is.Null);
    }

    [Test]
    public void TheRegistry_AdmitsTheLyricsOfYouTubeMusic_ForFileEnrichment()
    {
        static OutboundProvider? Provider(string address, HttpMethod? method = null, bool redirect = false) =>
            OutboundRegistry.HttpProvider(OutboundOperation.FileEnrichment, new Uri(address), method ?? HttpMethod.Post, redirect);
        Assert.Multiple(() =>
        {
            foreach (var endpoint in new[] { "search", "next", "browse" })
            {
                Assert.That(Provider("https://music.youtube.com/youtubei/v1/" + endpoint), Is.EqualTo(OutboundProvider.YouTubeMusic));
            }

            Assert.That(Provider("https://music.youtube.com/youtubei/v1/player"), Is.Null);
            Assert.That(Provider("https://music.youtube.com/youtubei/v1/next", HttpMethod.Get), Is.Null);
            Assert.That(Provider("https://music.youtube.com/youtubei/v1/next", redirect: true), Is.Null);
            Assert.That(Provider("https://www.youtube.com/youtubei/v1/next"), Is.Null);
        });
    }
}
