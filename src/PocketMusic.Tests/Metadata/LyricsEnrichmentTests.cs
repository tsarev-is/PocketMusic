using System.Globalization;
using System.Net;
using ATL;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Lrclib;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The lyrics step of the enrichment and «Найти текст»: who is asked about, what is stored, when LRCLIB is asked again.
/// </summary>
public sealed class LyricsEnrichmentTests
{
    private const string Title = "Утренний трамвай";
    private const string Artist = "Северный ветер";
    private const string Album = "Первый снег";

    private MetadataRig _rig = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await MetadataRig.CreateAsync(new MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [], UnavailableBackoff = TimeSpan.Zero });
    }

    [TearDown]
    public async Task TearDown()
    {
        await _rig.DisposeAsync();
    }

    private Task<(long FileId, long TrackId, string Path)> ImportAsync(string title = Title, string album = Album, ProvenanceSource source = ProvenanceSource.Download)
    {
        return _rig.ImportAsync(title, Artist, album, 2019, source: source, subfolder: album);
    }

    private string Lrclib(string name, string path) =>
        LrclibClientTests.Answer(name).Replace("285.0", (_rig.DurationOf(path) / 1000.0).ToString("0.0##", CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private string StepOf(long fileId, string column = "lyrics_step") => _rig.Library.Read(c => c.Scalar<string>($"SELECT {column} FROM enrichment_step WHERE file_id = @f", ("@f", fileId))) ?? "off";

    private static void WriteLyrics(string path, string text)
    {
        var track = new Track(path);
        track.Lyrics = [new LyricsInfo { UnsynchronizedLyrics = text, LanguageCode = "rus" }];
        Assert.That(track.Save(), Is.True);
    }

    // The portion

    [Test]
    public async Task ANewImport_GetsSynchronizedLyricsInItsPortion_AndTheJournalNamesLrclib()
    {
        var (fileId, trackId, path) = await ImportAsync();
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));
        var changed = 0;
        _rig.LyricsRepository.Changed += (_, _) => changed++;

        await _rig.RunPortionAsync();

        var state = await _rig.LyricsRepository.GetStateAsync(trackId);
        var entries = await _rig.Journal.ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(state.Outcome, Is.EqualTo(LyricsOutcome.Synced));
            Assert.That(state.Text!.SyncedLrc, Does.Contain("[00:18.75] В окнах дрожит золотое лицо"));
            Assert.That(state.Source, Is.EqualTo("lrclib"));
            Assert.That(StepOf(fileId), Is.EqualTo("done"));
            Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(1));
            Assert.That(entries.Any(e => e is { Operation: OutboundOperation.FileEnrichment, Provider: OutboundProvider.Lrclib, Ok: true }), Is.True,
                "«Что приложение отправляло» shows «Обогащение файла» to LRCLIB");
            Assert.That(changed, Is.GreaterThan(0), "the screens hear of the new lyrics");
        });
    }

    [Test]
    public async Task MusicThatStartsWhileLrclibAnswersTheLookup_KeepsTheSearchFromLeaving_AndTheStepWaitsForThePortionAfter()
    {
        var (fileId, trackId, path) = await ImportAsync();

        // The owner starts a track while LRCLIB answers the lookup with «not found»: the search that would follow is not sent.
        _rig.Network.Route(FakeWeb.Path("/api/get"), _ =>
        {
            _rig.Playing.Play(trackId);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        _rig.Network.Json(FakeWeb.Path("/api/search"), "[]");

        await _rig.RunPortionAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(_rig.Network.Requests.Count(r => r.Uri.AbsolutePath == "/api/search"), Is.Zero, "no request after the music started");
            Assert.That(StepOf(fileId), Is.EqualTo("pending"), "the step stays queued");
            Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.Not.EqualTo(LyricsOutcome.None), "a half-asked lookup is not «текста нет»");
            Assert.That((await _rig.Journal.ReadAsync()).Count(e => e.Provider == OutboundProvider.Lrclib), Is.EqualTo(1), "the journal lists only the lookup that was sent");
        });

        _rig.Playing.Pause();
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));
        await _rig.RunPortionAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(StepOf(fileId), Is.EqualTo("done"));
            Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Synced));
        });
    }

    [Test]
    public async Task FindLyrics_WhileMusicPlays_IsSentAtOnce()
    {
        var (_, trackId, path) = await ImportAsync();
        _rig.Playing.Play(trackId);
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));

        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.Found), "the owner's request is not held");
        Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task AResumedRun_TakesAStepThatBecameDueBehindItsSavedCursor()
    {
        var (first, firstTrack, firstPath) = await ImportAsync("Первая", "Альбом один");
        var (second, _, _) = await ImportAsync("Вторая", "Альбом два");
        Assert.That(first, Is.LessThan(second));
        _rig.Network.Status(FakeWeb.Path("/api/get"), HttpStatusCode.NotFound).Json(FakeWeb.Path("/api/search"), "[]");
        await _rig.RunPortionAsync();
        Assert.That(StepOf(first), Is.EqualTo("done"));

        // «Текста нет» of the first file is past its recheck, and a run stopped after the second file (a deferral when the phone was
        // warm) saved the cursor there.
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE lyrics SET retry_at = 1 WHERE recording_id = (SELECT recording_id FROM track WHERE id = @t)", ("@t", firstTrack)));
        _rig.Settings.Set("maintenance.cursor." + PocketMusic.Core.Metadata.Enrichment.EnrichmentWork.WorkName, second.ToString(CultureInfo.InvariantCulture));
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", firstPath));

        Assert.That(await _rig.RunPortionAsync(), Is.EqualTo(PocketMusic.Core.Acquisition.MaintenanceOutcome.Done));

        Assert.Multiple(() =>
        {
            Assert.That(StepOf(first), Is.EqualTo("done"));
            Assert.That(_rig.Library.Read(c => c.Scalar<string>(
                "SELECT outcome FROM lyrics WHERE recording_id = (SELECT recording_id FROM track WHERE id = @t)", ("@t", firstTrack))), Is.EqualTo("synced"),
                "the file below the saved cursor is asked again in the resumed run");
            Assert.That(_rig.Library.Count("SELECT count(*) FROM enrichment_step WHERE lyrics_step = 'pending' OR credits_step = 'pending'"), Is.Zero);
        });
    }

    [Test]
    public async Task LyricsInTheTags_Win_AndNoRequestIsMade()
    {
        var (fileId, trackId, path) = await ImportAsync();
        WriteLyrics(path, "[00:01.00]Строка из тега\n[00:05.20]Вторая строка из тега");
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));

        await _rig.RunPortionAsync();

        var state = await _rig.LyricsRepository.GetStateAsync(trackId);
        Assert.Multiple(() =>
        {
            Assert.That(_rig.Network.LrclibCalls, Is.Zero, "the text of the tags is there at once, LRCLIB is not asked");
            Assert.That(state.Outcome, Is.EqualTo(LyricsOutcome.Synced));
            Assert.That(state.Source, Is.EqualTo("tag"));
            Assert.That(state.Text!.SyncedLrc, Does.Contain("Строка из тега"));
            Assert.That(StepOf(fileId), Is.EqualTo("done"));
        });
    }

    [Test]
    public async Task TheTextOfTheTags_ReplacesWhatLrclibGave()
    {
        var (_, trackId, path) = await ImportAsync();
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));
        await _rig.RunPortionAsync();
        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Source, Is.EqualTo("lrclib"));

        WriteLyrics(path, "Слова из тега");
        await _rig.Library.ScanAsync();
        using var indexer = new LyricsIndexer(_rig.Library.Writer, _rig.Library.Events, new LyricsTagReader(_rig.Library.Log.For<LyricsTagReader>(), new PocketMusic.Core.Platform.LocalFileSystem()), _rig.LyricsRepository,
            _rig.Library.Time, _rig.Library.Log.For<LyricsIndexer>());
        await indexer.RunAsync();

        var state = await _rig.LyricsRepository.GetStateAsync(trackId);
        Assert.Multiple(() =>
        {
            Assert.That(state.Source, Is.EqualTo("tag"));
            Assert.That(state.Outcome, Is.EqualTo(LyricsOutcome.Plain));
            Assert.That(state.Text!.Plain, Is.EqualTo("Слова из тега"));
        });
    }

    [Test]
    public async Task ABrokenLrcInTheTags_IsKeptAsPlainText()
    {
        var (_, trackId, path) = await ImportAsync();
        WriteLyrics(path, "[ti:Утренний трамвай]\n[xx:yy.zz]Первая строка\n[aa:bb]\nВторая строка");

        await _rig.RunPortionAsync();

        var state = await _rig.LyricsRepository.GetStateAsync(trackId);
        Assert.Multiple(() =>
        {
            Assert.That(state.Outcome, Is.EqualTo(LyricsOutcome.Plain), "no time mark could be read");
            Assert.That(state.Text!.Plain, Does.Contain("Первая строка").And.Contain("Вторая строка"), "the words are not lost");
            Assert.That(state.Text.SyncedLrc, Is.Null);
            Assert.That(_rig.Network.LrclibCalls, Is.Zero);
        });
    }

    [Test]
    public async Task ADurationThatDoesNotFit_KeepsOnlyThePlainText()
    {
        var (_, trackId, _) = await ImportAsync();
        _rig.Network.Status(FakeWeb.Path("/api/get"), HttpStatusCode.NotFound);
        _rig.Network.Json(FakeWeb.Path("/api/search"), LrclibClientTests.Answer("search-other-master.json"));

        await _rig.RunPortionAsync();

        var state = await _rig.LyricsRepository.GetStateAsync(trackId);
        Assert.Multiple(() =>
        {
            Assert.That(state.Outcome, Is.EqualTo(LyricsOutcome.Plain));
            Assert.That(state.Text!.IsSynced, Is.False, "the timings of another master are not stored");
            Assert.That(state.Text.Plain, Does.StartWith("Концертная версия"));
        });
    }

    // The old collection and the player

    [Test]
    public async Task TheOldCollection_GetsItsLyrics_ButItsTagsAndCreditsAreLeftAlone()
    {
        // Imported by M2, before 0023, and found by the scanner: no steps at all.
        var old = await ImportAsync("Старая");
        await _rig.Library.Writer.ExecuteAsync(c => { c.Execute("UPDATE enrichment_item SET outcome = 'not_found'"); c.Execute("DELETE FROM enrichment_step"); });
        var scanned = await ImportAsync("Из сканера", source: ProvenanceSource.LocalScan);
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", old.Path));
        _rig.Scheduler.Clear();

        await _rig.Coordinator.StartAsync();
        await _rig.RunPortionAsync();
        _rig.Connectivity.Raise();
        await Task.Delay(100);
        await _rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(2), "each is asked about once");
            Assert.That(_rig.Network.Requests, Has.Count.EqualTo(2), "MusicBrainz is not asked: it rewrites tags");
            Assert.That(_rig.Scheduler.Scheduled, Is.Not.Empty);
            Assert.That(StepOf(old.FileId), Is.EqualTo("done"));
            Assert.That(StepOf(scanned.FileId), Is.EqualTo("done"));
            Assert.That(_rig.Library.Count("SELECT count(*) FROM enrichment_item WHERE file_id = " + scanned.FileId.ToString(CultureInfo.InvariantCulture)), Is.Zero);
        });
    }

    [Test]
    public async Task Upgrade_KeepsTheLyricsOfTheTags_AndLeavesEveryEarlierImportOutOfTheSteps()
    {
        var path = Path.Combine(Path.GetTempPath(), "pocketmusic-lyrics-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            connection.Open();
            var all = MigrationRunner.LoadEmbedded();
            await new MigrationRunner(all.Where(m => m.Version < 20)).ApplyAsync(connection, CancellationToken.None);
            connection.Execute(
                """
                INSERT INTO artist (id, name, name_norm, sort_name) VALUES (1, 'A', 'a', 'a');
                INSERT INTO recording (id, title) VALUES (1, 'Plain'), (2, 'Synced');
                INSERT INTO lyrics (recording_id, plain, synced_lrc, source, fetched_at) VALUES (1, 'слова', NULL, 'tag', 5), (2, NULL, '[00:01.00]слова', 'tag', 6);
                INSERT INTO file (id, path, size, mtime, container, codec, tags_read_at) VALUES (7, '/music/a.mp3', 1, 1, 'mp3', 'mp3', 1);
                INSERT INTO enrichment_item (file_id, outcome, created_at, updated_at) VALUES (7, 'found', 1, 1);
                """);

            await new MigrationRunner(all).ApplyAsync(connection, CancellationToken.None);

            var rows = connection.Query("SELECT recording_id, outcome, plain, synced_lrc, source, fetched_at FROM lyrics ORDER BY recording_id",
                r => (r.GetInt64(0), r.GetString(1), r.GetStringOrNull(2), r.GetStringOrNull(3), r.GetString(4), r.GetInt64(5)));
            Assert.Multiple(() =>
            {
                Assert.That(rows, Is.EqualTo(new[] { (1L, "plain", "слова", (string?)null, "tag", 5L), (2L, "synced", null, "[00:01.00]слова", "tag", 6L) }));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM enrichment_step"), Is.Zero,
                    "a track imported before this version gets its lyrics step with the first portion");
                Assert.That(Core.DataSafety.TableClasses.Classify("enrichment_step"), Is.EqualTo(Core.DataSafety.TableClass.Excluded));
                Assert.That(Core.DataSafety.TableClasses.FindUnclassified(connection), Is.Empty);
                Assert.That(() => connection.Execute("INSERT INTO lyrics (recording_id, source, fetched_at, outcome) VALUES (1, 'lrclib', 1, 'maybe')"), Throws.InstanceOf<SqliteException>());
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Test]
    public async Task StartingAndChangingTracks_StartsNoRequest_AndSchedulesNoPortion()
    {
        var (fileId, trackId, path) = await ImportAsync();
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));
        await _rig.Coordinator.StartAsync();
        _rig.Scheduler.Clear();

        // The owner starts the track and goes on to another one: the player tells the enrichment each time.
        _rig.Playing.Play(trackId);
        _rig.Playing.Play(trackId + 1000);
        await Task.Delay(100);

        Assert.Multiple(() =>
        {
            Assert.That(_rig.Network.Requests, Is.Empty, "no request is made at the moment of playback");
            Assert.That(_rig.Scheduler.Scheduled, Is.Empty, "and the player schedules no portion while it plays");
            Assert.That(StepOf(fileId), Is.EqualTo("pending"), "the text comes with the portion after the import, or by «Найти текст»");
        });
    }

    [Test]
    public async Task APortionThatRunsWhileMusicPlays_AsksNothingAboutLyricsAndCredits_AndGoesOnWhenItStops()
    {
        var first = await ImportAsync();
        var second = await ImportAsync("Интерлюдия");
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", first.Path));
        await _rig.Coordinator.StartAsync();

        // The system starts the job of the portion while the imported track is playing.
        _rig.Playing.Play(first.TrackId);
        await _rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_rig.Network.LrclibCalls, Is.Zero, "the time of a request never tells what is being listened to");
            Assert.That(_rig.Network.Requests.Any(r => r.Uri.Query.Contains("artist-rels", StringComparison.Ordinal)), Is.False);
            Assert.That(new[] { StepOf(first.FileId), StepOf(second.FileId) }, Is.All.EqualTo("pending"), "both files stay queued until the music stops");
        });
        Assert.That((await _rig.LyricsRepository.GetStateAsync(first.TrackId)).Outcome, Is.EqualTo(LyricsOutcome.Unchecked));

        // «Найти текст» is the owner's own tap: it asks at once, playing or not.
        Assert.That(await _rig.Lyrics.FindAsync(second.TrackId), Is.EqualTo(LyricsFindResult.Found));
        var explicitCalls = _rig.Network.LrclibCalls;
        Assert.That(explicitCalls, Is.EqualTo(1));

        // Pause: the steps that waited go into the next portion.
        _rig.Scheduler.Clear();
        _rig.Playing.Pause();
        await WaitAsync(() => _rig.Scheduler.Scheduled.Count > 0);
        await _rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(explicitCalls + 1), "the first track is asked about now; the second has its text already");
            Assert.That(new[] { StepOf(first.FileId), StepOf(second.FileId) }, Is.All.EqualTo("done"));
        });
        Assert.That((await _rig.LyricsRepository.GetStateAsync(first.TrackId)).Outcome, Is.EqualTo(LyricsOutcome.Synced));
    }

    // Every import path

    [TestCase(ProvenanceSource.Download)]
    [TestCase(ProvenanceSource.Share)]
    [TestCase(ProvenanceSource.Inbox)]
    [TestCase(ProvenanceSource.Picker)]
    [TestCase(ProvenanceSource.FolderMove)]
    [TestCase(ProvenanceSource.FolderCopy)]
    public async Task EveryImportAfterThisVersion_GetsItsLyrics_WhateverPathBroughtIt(ProvenanceSource source)
    {
        var (fileId, trackId, path) = await ImportAsync(source: source);
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));
        var identified = source is ProvenanceSource.Download or ProvenanceSource.Share or ProvenanceSource.Inbox;

        Assert.That(StepOf(fileId), Is.EqualTo("pending"));
        await _rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(StepOf(fileId), Is.EqualTo("done"));
            Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(1));
            Assert.That(_rig.Library.Count("SELECT count(*) FROM enrichment_item"), Is.EqualTo(identified ? 1 : 0),
                "identification in MusicBrainz, which rewrites tags, stays with downloads, «Поделиться» and Inbox");
            Assert.That(_rig.Network.MusicBrainzCalls, identified ? Is.GreaterThan(0) : Is.Zero);
        });
        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Synced));
    }

    [Test]
    public async Task WhatTheScannerFinds_IsNotAnImport_AndGetsOnlyItsLyrics()
    {
        var (fileId, _, _) = await ImportAsync(source: ProvenanceSource.LocalScan);
        Assert.That((StepOf(fileId), StepOf(fileId, "credits_step")), Is.EqualTo(("pending", "off")));

        await _rig.RunPortionAsync();

        Assert.That(StepOf(fileId), Is.EqualTo("done"));
        Assert.That(_rig.Network.Requests, Is.Not.Empty);
        Assert.That(_rig.Network.Requests.Select(r => r.IsLrclib), Is.All.True);
    }

    // Embedded lyrics at import

    [Test]
    public async Task EmbeddedLyrics_AreThereTheMomentTheImportEnds_BeforeAnyPortionOrBackgroundPass()
    {
        var path = Library.AudioFiles.Tagged(_rig.Library.Lib("Тег", Title + ".mp3"), Title, Artist, Album);
        WriteLyrics(path, "[00:01.00]Строка из тега\n[00:05.20]Вторая строка из тега");

        var (fileId, trackId) = await IndexAsync(path);

        var state = await _rig.LyricsRepository.GetStateAsync(trackId);
        Assert.Multiple(() =>
        {
            Assert.That(state.Outcome, Is.EqualTo(LyricsOutcome.Synced), "no portion ran and no background pass: the indexing stored them");
            Assert.That(state.Source, Is.EqualTo("tag"));
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT file_id FROM lyrics")), Is.EqualTo(fileId), "the file that gave the text is remembered");
            Assert.That(_rig.Network.Requests, Is.Empty);
        });
        Assert.That((await _rig.Library.Search.QueryAsync("вторая строка из тега", Core.Search.SearchChip.Lyrics)).Lyrics.Select(h => h.TimeMs), Is.EqualTo(new long?[] { 5200 }),
            "and the search finds the line at once");
    }

    private async Task<(long FileId, long TrackId)> IndexAsync(string path, ProvenanceSource source = ProvenanceSource.Download)
    {
        var sniff = Core.Library.Tags.ContainerSniffer.Sniff(path);
        var tags = _rig.Library.Tags.Read(path, sniff);
        var facts = new FileFacts(path, new FileInfo(path).Length, new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds(), sniff, null);
        var outcome = await _rig.Library.Writer.ExecuteAsync(c => LibraryIndexer.Index(c, new IndexRequest(facts, tags, null, new Provenance(source, null, null)), _rig.Library.Time.GetUtcNow().ToUnixTimeMilliseconds()));
        LibraryIndexer.RaiseEvents(_rig.Library.Events, [outcome]);
        return (outcome.FileId, outcome.TrackId!.Value);
    }

    // Whose text it is

    [Test]
    public async Task TheSameFileLosingItsTag_TakesTheTextWithIt()
    {
        var path = Library.AudioFiles.Tagged(_rig.Library.Lib("Тег", Title + ".mp3"), Title, Artist, Album);
        WriteLyrics(path, "Слова из тега");
        var (_, trackId) = await IndexAsync(path, ProvenanceSource.LocalScan);
        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Plain));

        // The owner removes the lyrics field of the file; the audio is the same.
        var track = new Track(path);
        track.Lyrics = [LyricsInfo.ForRemoval()];
        Assert.That(track.Save(), Is.True);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(5));
        await IndexAsync(path, ProvenanceSource.LocalScan);

        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Unchecked), "the text came from that tag and goes with it");
    }

    [Test]
    public async Task ABetterCopyWithoutTheTag_TakingThePlaceOfTheFile_KeepsTheText()
    {
        var path = Library.AudioFiles.Tagged(_rig.Library.Lib("Тег", Title + ".mp3"), Title, Artist, Album);
        WriteLyrics(path, "Слова из тега");
        var (fileId, trackId) = await IndexAsync(path, ProvenanceSource.LocalScan);

        // A better copy without lyrics in its tags takes the place of the file: another codec under the same path.
        File.Delete(path);
        var better = Library.AudioFiles.Tagged(Path.ChangeExtension(path, ".flac"), Title, Artist, Album, basis: "plain.flac");
        File.Move(better, path);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(5));
        var replaced = await IndexAsync(path, ProvenanceSource.LocalScan);

        var state = await _rig.LyricsRepository.GetStateAsync(trackId);
        Assert.Multiple(() =>
        {
            Assert.That(replaced.FileId, Is.EqualTo(fileId), "the row of the file is the same, its content is another copy");
            Assert.That(state.Outcome, Is.EqualTo(LyricsOutcome.Plain), "replacing the file with a better copy does not lose the text");
            Assert.That(state.Text!.Plain, Is.EqualTo("Слова из тега"));
            Assert.That(_rig.Library.Read(c => c.Scalar<long?>("SELECT file_id FROM lyrics")), Is.Null, "the text is not tied to the new copy");
        });

        // The probe of the new copy, which has no lyrics, does not remove the text either.
        using var indexer = new LyricsIndexer(_rig.Library.Writer, _rig.Library.Events, new LyricsTagReader(_rig.Library.Log.For<LyricsTagReader>(), new PocketMusic.Core.Platform.LocalFileSystem()), _rig.LyricsRepository,
            _rig.Library.Time, _rig.Library.Log.For<LyricsIndexer>());
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM lyrics_probe"));
        await indexer.RunAsync();
        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Plain));
    }

    [Test]
    public async Task AnotherFileOfTheRecordingThatNeverHadLyrics_DoesNotKeepNorRemoveTheText()
    {
        var withLyrics = Library.AudioFiles.Tagged(_rig.Library.Lib("Тег", Title + ".mp3"), Title, Artist, Album);
        WriteLyrics(withLyrics, "Слова из тега");
        var first = await IndexAsync(withLyrics, ProvenanceSource.LocalScan);

        // A second file of the same recording, without lyrics, is probed.
        var silent = Library.AudioFiles.Tagged(_rig.Library.Lib("Сборник", Title + ".mp3"), Title, Artist, "Сборник");
        var second = await IndexAsync(silent, ProvenanceSource.LocalScan);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET recording_id = (SELECT recording_id FROM track WHERE id = @a) WHERE id = @b", ("@a", first.TrackId), ("@b", second.TrackId)));
        await IndexAsync(silent, ProvenanceSource.LocalScan);
        Assert.That((await _rig.LyricsRepository.GetStateAsync(second.TrackId)).Outcome, Is.EqualTo(LyricsOutcome.Plain), "a file that never had the text does not take it away");

        // The file that gave the text loses its tag: the other file is no reason to keep it.
        var track = new Track(withLyrics);
        track.Lyrics = [LyricsInfo.ForRemoval()];
        Assert.That(track.Save(), Is.True);
        File.SetLastWriteTimeUtc(withLyrics, File.GetLastWriteTimeUtc(withLyrics).AddSeconds(5));
        await IndexAsync(withLyrics, ProvenanceSource.LocalScan);

        Assert.That((await _rig.LyricsRepository.GetStateAsync(first.TrackId)).Outcome, Is.EqualTo(LyricsOutcome.Unchecked));
    }

    // Identification gives the track another recording

    [TestCase(false)]
    [TestCase(true)]
    public async Task LyricsFoundByTheOwner_GoWithTheTrack_WhenIdentificationGivesItItsRecording(bool previousRecordingIsShared)
    {
        var imported = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009);
        _rig.Network.WithKarmaPolice(_rig.DurationOf(imported.Path));
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", imported.Path));
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM enrichment_step"));
        Assert.That(await _rig.Lyrics.FindAsync(imported.TrackId), Is.EqualTo(LyricsFindResult.Found));
        var before = _rig.Library.Read(c => c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", imported.TrackId)));
        long? other = null;
        if (previousRecordingIsShared)
        {
            // Another track of the library is the same recording for now.
            other = (await _rig.ImportAsync("Karma Police", "Radiohead", "Сборник", subfolder: "Сборник", source: ProvenanceSource.LocalScan)).TrackId;
            await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET recording_id = @r WHERE id = @t", ("@r", before), ("@t", other)));
        }

        // The portion identifies the track: it gets the recording of MusicBrainz, and the old one goes when nothing else uses it.
        await _rig.RunPortionAsync();

        var after = _rig.Library.Read(c => c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", imported.TrackId)));
        var state = await _rig.LyricsRepository.GetStateAsync(imported.TrackId);
        Assert.Multiple(() =>
        {
            Assert.That(after, Is.Not.EqualTo(before), "the track has another recording now");
            Assert.That(state.Outcome, Is.EqualTo(LyricsOutcome.Synced), "the text went with the track");
            Assert.That(state.Text!.SyncedLrc, Does.Contain("золотое лицо"));
            Assert.That(_rig.Library.Count("SELECT count(*) FROM recording WHERE id = " + before.ToString(CultureInfo.InvariantCulture)), Is.EqualTo(previousRecordingIsShared ? 1 : 0));
        });
        if (other is { } shared)
        {
            Assert.That((await _rig.LyricsRepository.GetStateAsync(shared)).Outcome, Is.EqualTo(LyricsOutcome.Synced), "the track that stays with the old recording keeps the text too");
        }
    }

    [Test]
    public void CarryingLyrics_ATextOfTheTagsWins_AndAnOutcomeWithoutTextIsNotCarried()
    {
        _rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO recording (id, title) VALUES (901, 'A'), (902, 'B'), (903, 'C'), (904, 'D')");
            c.Execute("""
                INSERT INTO lyrics (recording_id, plain, source, fetched_at, outcome) VALUES
                    (901, 'из LRCLIB', 'lrclib', 1, 'plain'), (902, 'из тега', 'tag', 1, 'plain'), (903, NULL, 'lrclib', 1, 'none')
                """);

            // A text of LRCLIB does not replace a text of the tags; a text of the tags replaces a text of LRCLIB.
            LyricsRepository.Carry(c, 901, 902);
            LyricsRepository.Carry(c, 902, 901);

            // «Текста нет» belongs to the question that was asked, not to the track.
            LyricsRepository.Carry(c, 903, 904);
        }).GetAwaiter().GetResult();

        var rows = _rig.Library.Read(c => c.Query("SELECT recording_id, plain, source FROM lyrics ORDER BY recording_id", r => (r.GetInt64(0), r.GetStringOrNull(1), r.GetString(2))));
        Assert.That(rows, Is.EqualTo(new[] { (901L, "из тега", "tag"), (902L, "из тега", "tag"), (903L, (string?)null, "lrclib") }));
    }

    // Two writers

    [Test]
    public async Task ASearchThatFindsNothing_WhileTheTextArrivesAnotherWay_ReportsTheTextThatIsStored()
    {
        var (_, trackId, _) = await ImportAsync();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _rig.Network.Route(FakeWeb.Path("/api/get"), _ =>
        {
            asked.TrySetResult();
            answer.Task.Wait(TimeSpan.FromSeconds(10));
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        // «Найти текст» is waiting for LRCLIB; a second search of the same recording joins it instead of asking again.
        var find = Task.Run(() => _rig.Lyrics.FindAsync(trackId));
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var joined = Task.Run(() => _rig.Lyrics.FindAsync(trackId));
        await Task.Delay(100);

        // Meanwhile the tags of the file bring the text.
        var recording = _rig.Library.Read(c => c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", trackId)));
        var file = _rig.Library.Read(c => c.Scalar<long>("SELECT file_id FROM track_file WHERE track_id = @t", ("@t", trackId)));
        await _rig.Library.Writer.ExecuteAsync(c => LyricsRepository.SaveFromTags(c, recording, new LyricsText("Слова из тега", null), file, 1));
        answer.SetResult();

        Assert.Multiple(async () =>
        {
            Assert.That(await find.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(LyricsFindResult.Found), "the screen shows the text that is stored, not «Текст не найден»");
            Assert.That(await joined.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(LyricsFindResult.Found));
        });
        var state = await _rig.LyricsRepository.GetStateAsync(trackId);
        Assert.Multiple(() =>
        {
            Assert.That(state.Text!.Plain, Is.EqualTo("Слова из тега"), "the late «не найдено» did not overwrite it");
            Assert.That(_rig.Network.Requests.Count(r => r.Uri.AbsolutePath == "/api/get"), Is.EqualTo(1), "two searches of one recording are one request");
        });
    }

    [Test]
    public async Task AnAnswerForTagsThatChangedMeanwhile_IsDropped_AndTheTrackIsAskedAboutAgain()
    {
        await _rig.Coordinator.StartAsync();
        var (fileId, trackId, path) = await ImportAsync("Утрений трамвай");
        _rig.Network.Route(FakeWeb.Path("/api/get"), request =>
        {
            // While LRCLIB answers the question about the misspelt title, the owner corrects the title.
            if (Uri.UnescapeDataString(request.RequestUri!.Query).Contains("Утрений", StringComparison.Ordinal))
            {
                _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE recording SET title = @t WHERE id = (SELECT recording_id FROM track WHERE id = @id)", ("@t", Title), ("@id", trackId))).Wait();
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return FakeWeb.JsonAnswer(Lrclib("get-synced.json", path));
        });
        _rig.Scheduler.Clear();

        await _rig.RunPortionAsync();

        // The answer about the old title belongs to nobody: nothing is stored, and the file is queued for the next portion.
        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Unchecked));
        await WaitAsync(() => _rig.Scheduler.Scheduled.Count > 0);
        await _rig.RunPortionAsync();

        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Synced),
            "«текста нет» for the old title is not stored for the new one: the portion asks again with the tags as they are");
        Assert.That(StepOf(fileId), Is.EqualTo("done"));
    }

    // What has become due

    [Test]
    public async Task AnOrdinaryImportAfterTheRecheckPeriod_TakesTheDueLyricsIntoItsPortion()
    {
        await _rig.Coordinator.StartAsync();
        var old = await ImportAsync();
        _rig.Network.Json(FakeWeb.Path("/api/search"), "[]");
        await _rig.RunPortionAsync();
        Assert.That(StepOf(old.FileId), Is.EqualTo("done"));
        var asked = _rig.Network.LrclibCalls;

        // A month later the app is still running and online; nothing but a new import starts a portion.
        _rig.Library.Time.Advance(TimeSpan.FromDays(31));
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", old.Path));
        _rig.Scheduler.Clear();
        var fresh = await ImportAsync("Интерлюдия");
        await WaitAsync(() => _rig.Scheduler.Scheduled.Count > 0);
        await _rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(StepOf(fresh.FileId), Is.EqualTo("done"));
            Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(asked + 2), "the new import and the track whose «текста нет» is 31 days old");
        });
        Assert.That((await _rig.LyricsRepository.GetStateAsync(old.TrackId)).Outcome, Is.EqualTo(LyricsOutcome.Synced));
    }

    // The switch

    [Test]
    public async Task SwitchedOff_NothingIsAsked_TheOutcomeIsUnchecked_AndSwitchingOnQueuesWhatWasImportedMeanwhile()
    {
        _rig.Services.SetEnabled(OutboundProvider.Lrclib, false);
        await _rig.Coordinator.StartAsync();
        var (fileId, trackId, path) = await ImportAsync();
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));

        await _rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_rig.Network.LrclibCalls, Is.Zero);
            Assert.That(StepOf(fileId), Is.EqualTo("waiting"));
        });
        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Unchecked), "«не проверено»");
        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.Disabled), "«Найти текст» does not ask either");
        Assert.That(_rig.Network.LrclibCalls, Is.Zero);
        _rig.Scheduler.Clear();

        _rig.Services.SetEnabled(OutboundProvider.Lrclib, true);
        await WaitAsync(() => _rig.Scheduler.Scheduled.Count > 0);

        Assert.That(StepOf(fileId), Is.EqualTo("pending"), "the track goes into the next portion");
        await _rig.RunPortionAsync();
        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Synced));
    }

    [Test]
    public async Task SwitchedOff_TheLyricsOfTheTagsStillWork()
    {
        _rig.Services.SetEnabled(OutboundProvider.Lrclib, false);
        var (fileId, trackId, path) = await ImportAsync();
        WriteLyrics(path, "Слова из тега");

        await _rig.RunPortionAsync();

        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Plain));
        Assert.That(StepOf(fileId), Is.EqualTo("done"));
    }

    // The outcomes

    [Test]
    public async Task Instrumental_IsItsOwnOutcome_AndIsNotAskedAboutAgain()
    {
        var (fileId, trackId, path) = await ImportAsync("Интерлюдия");
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-instrumental.json", path));

        await _rig.RunPortionAsync();
        _rig.Library.Time.Advance(TimeSpan.FromDays(400));
        await _rig.Store.RequeueLyricsAsync();
        await _rig.RunPortionAsync();

        var state = await _rig.LyricsRepository.GetStateAsync(trackId);
        Assert.Multiple(() =>
        {
            Assert.That(state.Outcome, Is.EqualTo(LyricsOutcome.Instrumental));
            Assert.That(state.HasText, Is.False);
            Assert.That(StepOf(fileId), Is.EqualTo("done"));
            Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task NoLyrics_IsRememberedWithItsDate_AndAskedAgainOnlyAfterThirtyDays()
    {
        var (fileId, trackId, path) = await ImportAsync();
        _rig.Network.Json(FakeWeb.Path("/api/search"), "[]");

        await _rig.RunPortionAsync();

        var checkedAt = _rig.Library.Read(c => c.Scalar<long>("SELECT checked_at FROM lyrics"));
        Assert.Multiple(() =>
        {
            Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT outcome FROM lyrics")), Is.EqualTo("none"));
            Assert.That(checkedAt, Is.EqualTo(_rig.Library.Time.GetUtcNow().ToUnixTimeMilliseconds()));
            Assert.That(StepOf(fileId), Is.EqualTo("done"));
        });
        var asked = _rig.Network.LrclibCalls;

        _rig.Library.Time.Advance(TimeSpan.FromDays(29));
        Assert.That(await _rig.Store.RequeueLyricsAsync(), Is.Zero, "the recheck period is 30 days");
        await _rig.RunPortionAsync();
        Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(asked));

        _rig.Library.Time.Advance(TimeSpan.FromDays(1));
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));
        Assert.That(await _rig.Store.RequeueLyricsAsync(), Is.EqualTo(1));
        await _rig.RunPortionAsync();

        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Synced));
    }

    [Test]
    public async Task NoLyrics_ChangedTagsAskAgainAtOnce_AndTheSameTagsDoNot()
    {
        await _rig.Coordinator.StartAsync();
        var (fileId, trackId, path) = await ImportAsync("Утрений трамвай");
        _rig.Network.Json(FakeWeb.Path("/api/search"), "[]");
        await _rig.RunPortionAsync();
        var asked = _rig.Network.LrclibCalls;
        _rig.Scheduler.Clear();

        // A rescan that changes nothing about the track.
        _rig.Library.Events.Raise(new Core.Library.LibraryChange([trackId], Core.Library.LibraryChangeKind.Updated));
        await Task.Delay(150);
        await _rig.RunPortionAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_rig.Scheduler.Scheduled, Is.Empty, "the same tags are the same question: no portion is scheduled for it");
            Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(asked), "«текста нет» stands");
            Assert.That(StepOf(fileId), Is.EqualTo("done"));
        });

        // The owner corrects the title.
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE recording SET title = @t WHERE id = (SELECT recording_id FROM track WHERE id = @id)", ("@t", Title), ("@id", trackId)));
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));
        _rig.Scheduler.Clear();
        _rig.Library.Events.Raise(new Core.Library.LibraryChange([trackId], Core.Library.LibraryChangeKind.Updated));
        await WaitAsync(() => _rig.Scheduler.Scheduled.Count > 0);
        await _rig.RunPortionAsync();

        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Synced), "other tags are asked about before the 30 days are over");
    }

    [Test]
    public async Task Unavailable_IsNotNoLyrics_TheTrackStaysQueued_AndThePauseGrows()
    {
        var (fileId, trackId, path) = await ImportAsync();
        _rig.Network.Status(FakeWeb.Path("/api/get"), HttpStatusCode.ServiceUnavailable);
        var start = _rig.Library.Time.GetUtcNow();

        await _rig.RunPortionAsync();

        long RetryAt() => _rig.Library.Read(c => c.Scalar<long>("SELECT retry_at FROM lyrics"));
        Assert.Multiple(() =>
        {
            Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT outcome FROM lyrics")), Is.EqualTo("unavailable"));
            Assert.That(StepOf(fileId), Is.EqualTo("waiting"), "the track stays in the enrichment");
            Assert.That(DateTimeOffset.FromUnixTimeMilliseconds(RetryAt()) - start, Is.EqualTo(TimeSpan.FromHours(1)));
        });
        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Unavailable));

        // Before the pause is over the next portion does not ask.
        _rig.Library.Time.Advance(TimeSpan.FromMinutes(59));
        Assert.That(await _rig.Store.RequeueLyricsAsync(), Is.Zero);
        Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(1));

        // After it the portion asks again; a second failure doubles the pause.
        _rig.Library.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.That(await _rig.Store.RequeueLyricsAsync(), Is.EqualTo(1));
        var second = _rig.Library.Time.GetUtcNow();
        await _rig.RunPortionAsync();
        Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(2));
        Assert.That(DateTimeOffset.FromUnixTimeMilliseconds(RetryAt()) - second, Is.EqualTo(TimeSpan.FromHours(2)));

        // The service is back.
        _rig.Library.Time.Advance(TimeSpan.FromHours(2));
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));
        await _rig.Store.RequeueLyricsAsync();
        await _rig.RunPortionAsync();
        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Synced));
        Assert.That(StepOf(fileId), Is.EqualTo("done"));
    }

    [Test]
    public async Task Unavailable_ThePauseNeverExceedsADay()
    {
        var (_, _, _) = await ImportAsync();
        _rig.Network.Status(FakeWeb.Path("/api/get"), HttpStatusCode.BadGateway);

        for (var i = 0; i < 8; i++)
        {
            await _rig.RunPortionAsync();
            _rig.Library.Time.Advance(TimeSpan.FromDays(2));
            await _rig.Store.RequeueLyricsAsync();
        }

        var now = _rig.Library.Time.GetUtcNow();
        await _rig.RunPortionAsync();
        var retry = DateTimeOffset.FromUnixTimeMilliseconds(_rig.Library.Read(c => c.Scalar<long>("SELECT retry_at FROM lyrics")));
        Assert.That(retry - now, Is.EqualTo(TimeSpan.FromHours(24)));
    }

    [Test]
    public async Task Unavailable_TheCoordinatorAsksAgainWhenThePauseIsOver()
    {
        await _rig.Coordinator.StartAsync();
        var (fileId, trackId, path) = await ImportAsync();
        _rig.Network.Status(FakeWeb.Path("/api/get"), HttpStatusCode.ServiceUnavailable);
        await _rig.RunPortionAsync();
        Assert.That(StepOf(fileId), Is.EqualTo("waiting"));
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));
        _rig.Scheduler.Clear();

        _rig.Library.Time.Advance(TimeSpan.FromHours(1));
        await WaitAsync(() => _rig.Scheduler.Scheduled.Count > 0);
        await _rig.RunPortionAsync();

        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Synced));
    }

    // By recording

    [Test]
    public async Task ARecordingOnAnAlbumAndOnACollection_ShowsOneText_WithoutANewRequest()
    {
        var album = await ImportAsync();
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", album.Path));
        await _rig.RunPortionAsync();
        var asked = _rig.Network.LrclibCalls;

        // The same recording on a collection: identification gives both tracks the recording of MusicBrainz.
        var collection = await ImportAsync(album: "Лучшее за год");
        await _rig.Library.Writer.ExecuteAsync(c =>
        {
            var recording = c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", album.TrackId));
            c.Execute("UPDATE track SET recording_id = @r WHERE id = @t", ("@r", recording), ("@t", collection.TrackId));
        });
        await _rig.RunPortionAsync();

        Assert.That(collection.TrackId, Is.Not.EqualTo(album.TrackId), "two tracks of one recording");
        var state = await _rig.LyricsRepository.GetStateAsync(collection.TrackId);
        Assert.Multiple(() =>
        {
            Assert.That(state.Outcome, Is.EqualTo(LyricsOutcome.Synced), "the track of the collection shows the same text");
            Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(asked), "and nothing new is asked");
            Assert.That(StepOf(collection.FileId), Is.EqualTo("done"));
            Assert.That(_rig.Library.Count("SELECT count(*) FROM lyrics"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ReplacingTheFileOfATrack_KeepsItsLyrics()
    {
        var (fileId, trackId, path) = await ImportAsync();
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));
        await _rig.RunPortionAsync();

        // A better copy takes the place of the file: the old file row goes, the track and its recording stay.
        await _rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO file (id, path, size, mtime, container, codec, tags_read_at) VALUES (900, '/music/better.flac', 1, 1, 'flac', 'flac', 1)");
            c.Execute("UPDATE track_file SET file_id = 900 WHERE file_id = @f", ("@f", fileId));
            c.Execute("DELETE FROM file WHERE id = @f", ("@f", fileId));
        });

        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Synced), "the text belongs to the recording, not to the file");
    }

    // «Найти текст»

    [Test]
    public async Task FindLyrics_AsksAtOnce_WhileTheTrackPlays_AndIsJournaled()
    {
        var (fileId, trackId, path) = await ImportAsync();
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM enrichment_step"));
        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-synced.json", path));
        _rig.Playing.Tracks.Add(trackId);

        var result = await _rig.Lyrics.FindAsync(trackId);

        var entries = await _rig.Journal.ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(LyricsFindResult.Found));
            Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(1));
            Assert.That(entries.Single(), Is.EqualTo(entries.Single() with { Operation = OutboundOperation.FileEnrichment, Provider = OutboundProvider.Lrclib, Ok = true }));
            Assert.That(StepOf(fileId), Is.EqualTo("off"), "the explicit search does not put the track into the portions");
        });
        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Text!.IsSynced, Is.True, "the screen shows the text at once");
    }

    [Test]
    public async Task FindLyrics_WithoutNetwork_SaysSo_AndSendsNothing()
    {
        var (_, trackId, _) = await ImportAsync();
        _rig.Connectivity.IsConnected = false;

        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.Offline));
        Assert.That(_rig.Network.Requests, Is.Empty);
        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Unchecked));
    }

    [Test]
    public async Task FindLyrics_NotFound_Instrumental_AndUnavailable_AreToldApart()
    {
        var (_, trackId, path) = await ImportAsync();

        _rig.Network.Status(FakeWeb.Path("/api/get"), HttpStatusCode.ServiceUnavailable);
        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.Unavailable));

        _rig.Network.Status(FakeWeb.Path("/api/get"), HttpStatusCode.NotFound);
        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.NotFound), "«Найти текст» asks at once, whatever the pause");

        _rig.Network.Json(FakeWeb.Path("/api/get"), Lrclib("get-instrumental.json", path));
        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.Instrumental));
        Assert.That((await _rig.LyricsRepository.GetStateAsync(trackId)).Outcome, Is.EqualTo(LyricsOutcome.Instrumental));
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.That(condition(), Is.True, "the awaited change did not happen");
    }

    [Test]
    public async Task FindLyrics_AgainBeforeTheEndedLookupIsForgotten_AsksAnew()
    {
        var (_, trackId, _) = await ImportAsync("Утрений трамвай");
        _rig.Lyrics.Forgetting = new NeverScheduler();
        await _rig.Lyrics.FindAsync(trackId);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE recording SET title = @t WHERE id = (SELECT recording_id FROM track WHERE id = @id)", ("@t", Title), ("@id", trackId)));

        await _rig.Lyrics.FindAsync(trackId);

        Assert.That(_rig.Network.Requests.Where(r => r.IsLrclib && r.Uri.AbsolutePath == "/api/get").Select(r => r.Uri.Query).Distinct().Count(), Is.EqualTo(2));
    }

    /// <summary>
    /// Holds every step back for good.
    /// </summary>
    private sealed class NeverScheduler : TaskScheduler
    {
        protected override void QueueTask(Task task)
        {
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => [];
    }

    [Test]
    public async Task FindLyrics_WhileTheTagsChange_AsksOnceMoreAndDoesNotTakeTheOldLookupForTheNewOne()
    {
        var (_, trackId, path) = await ImportAsync("Утрений трамвай");
        _rig.Network.Route(FakeWeb.Path("/api/get"), request =>
        {
            if (Uri.UnescapeDataString(request.RequestUri!.Query).Contains("Утрений", StringComparison.Ordinal))
            {
                _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE recording SET title = @t WHERE id = (SELECT recording_id FROM track WHERE id = @id)", ("@t", Title), ("@id", trackId))).Wait();
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return FakeWeb.JsonAnswer(Lrclib("get-synced.json", path));
        });

        Assert.That(await _rig.Lyrics.FindAsync(trackId), Is.EqualTo(LyricsFindResult.Found));
    }
}
