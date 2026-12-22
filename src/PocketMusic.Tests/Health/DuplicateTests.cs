using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Health;

/// <summary>
/// «Возможные дубликаты»: the fingerprint codec, the groups, their merge with undo, and the refused replacement candidates.
/// </summary>
public sealed class DuplicateTests
{
    private TempLibrary _library = null!;

    [SetUp]
    public async Task Create() => _library = await TempLibrary.CreateAsync();

    [TearDown]
    public async Task Dispose() => await _library.DisposeAsync();

    [Test]
    public async Task HidingAnAlbumRemovesItsCopiesAndStopsAPendingMerge()
    {
        var kept = await _library.TrackAsync("Song", album: "Kept");
        var other = await _library.TrackAsync("Song", album: "Other");
        await _library.AnalysedAsync(kept.File, kbps: 320, fingerprint: HealthSupport.Fingerprint(1));
        await _library.AnalysedAsync(other.File, kbps: 128, fingerprint: HealthSupport.Fingerprint(1));
        var copies = (await _library.Queries().ReadDuplicatesAsync()).Single().Copies;
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE release SET hidden_at = 1 WHERE title = 'Other'"));

        var groups = await _library.Queries().ReadDuplicatesAsync();
        var merger = new DuplicateMerger(_library.Writer, _library.Events, new HealthSignals(), _library.Time);
        var result = await merger.MergeAsync(copies[0], [copies[1]]);

        Assert.Multiple(() =>
        {
            Assert.That(groups, Is.Empty);
            Assert.That(result.Changed, Is.True);
            Assert.That(State(other.Track), Is.EqualTo("active"));
        });
    }

    [Test]
    public void TheCodecReadsWhatItWritesAndComparesByBits()
    {
        var items = new uint[] { 0, 1, 0x80000000, 0xFFFFFFFF, 0x12345678, 0x12345678, 7 };
        var encoded = ChromaprintCodec.Encode(items);
        Assert.That(ChromaprintCodec.Decode(encoded), Is.EqualTo(items));

        var a = ChromaprintCodec.Decode(HealthSupport.Fingerprint(1))!;
        var same = ChromaprintCodec.Decode(HealthSupport.Fingerprint(1, flips: 2))!;
        var other = ChromaprintCodec.Decode(HealthSupport.Fingerprint(2))!;
        var shifted = a.Skip(5).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(ChromaprintCodec.Similarity(a, a), Is.EqualTo(1));
            Assert.That(ChromaprintCodec.Similarity(a, same), Is.GreaterThan(DuplicateFinder.DuplicateSimilarity));
            Assert.That(ChromaprintCodec.Similarity(a, shifted), Is.EqualTo(1), "a copy with a little more silence at the start");
            Assert.That(ChromaprintCodec.Similarity(a, other), Is.LessThan(0.6));
            Assert.That(ChromaprintCodec.Decode("not base64!"), Is.Null);
        });
    }

    [Test]
    public async Task OneRecordingInTwoFoldersIsAGroupButTwoEditionsAndAnalysedLaterAreNot()
    {
        var low = await _library.TrackAsync("Song", album: "Folder A");
        var high = await _library.TrackAsync("Song", album: "Folder B");
        var album = await _library.TrackAsync("Hit", album: "Studio", releaseMbid: "11111111-1111-1111-1111-111111111111");
        var compilation = await _library.TrackAsync("Hit", album: "Best of", releaseMbid: "22222222-2222-2222-2222-222222222222");
        var unanalysed = await _library.TrackAsync("Song", album: "Folder C");
        var different = await _library.TrackAsync("Other", album: "Folder D");
        await _library.AnalysedAsync(low.File, kbps: 128, fingerprint: HealthSupport.Fingerprint(1, flips: 1));
        await _library.AnalysedAsync(high.File, kbps: 320, fingerprint: HealthSupport.Fingerprint(1));
        await _library.AnalysedAsync(album.File, fingerprint: HealthSupport.Fingerprint(5));
        await _library.AnalysedAsync(compilation.File, fingerprint: HealthSupport.Fingerprint(5));
        await _library.AnalysedAsync(different.File, fingerprint: HealthSupport.Fingerprint(9));
        _ = unanalysed;

        var groups = await _library.Queries().ReadDuplicatesAsync();

        Assert.Multiple(() =>
        {
            Assert.That(groups, Has.Count.EqualTo(1));
            Assert.That(groups[0].Copies.Select(c => c.TrackId), Is.EqualTo(new[] { high.Track, low.Track }), "the better copy first");
            Assert.That(groups[0].Copies.Select(c => c.Album), Is.EqualTo(new[] { "Folder B", "Folder A" }));
            Assert.That(groups[0].Copies.All(c => c.Path.EndsWith(".mp3", StringComparison.Ordinal)), Is.True);
        });
    }

    [Test]
    public async Task ACopyWhoseDifferencesFallOnEveryFewItemsIsStillAGroup()
    {
        // About 3 % of the items differ in every bit, evenly spaced: a full comparison sees 0.96, a comparison of every 29th item sees 0.
        var a = ChromaprintCodec.Decode(HealthSupport.Fingerprint(3, length: 950))!;
        var b = a.Select((item, i) => i % 29 == 0 ? ~item : item).ToArray();
        var other = ChromaprintCodec.Decode(HealthSupport.Fingerprint(4, length: 950))!;
        Assert.Multiple(() =>
        {
            Assert.That(ChromaprintCodec.Similarity(a, b), Is.GreaterThan(0.95));
            Assert.That(ChromaprintCodec.Reaches(a, b, DuplicateFinder.DuplicateSimilarity), Is.True, "the early exit never drops a pair above the bar");
            Assert.That(ChromaprintCodec.Reaches(a, other, DuplicateFinder.DuplicateSimilarity), Is.False);
            Assert.That(ChromaprintCodec.Reaches(a, b, ChromaprintCodec.Similarity(a, b)), Is.True, "exactly at the bar");
        });

        var first = await _library.TrackAsync("Song", album: "A");
        var second = await _library.TrackAsync("Song", album: "B");
        await _library.AnalysedAsync(first.File, fingerprint: ChromaprintCodec.Encode(a));
        await _library.AnalysedAsync(second.File, fingerprint: ChromaprintCodec.Encode(b));

        Assert.That(await _library.Queries().ReadDuplicatesAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ACopyOfTheSameBytesInAnotherFolderIsAGroup_UntilItIsMarkedAsDifferent()
    {
        var one = await _library.TrackAsync("Song", album: "Folder A");
        var two = await _library.TrackAsync("Song", album: "Folder B");
        foreach (var track in new[] { one, two })
        {
            // The hash first: another one makes the analysis start over.
            await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = @s WHERE id = @f", ("@s", new string('a', 64)), ("@f", track.File)));
            await _library.AnalysedAsync(track.File, kbps: 320, fingerprint: HealthSupport.Fingerprint(1));
        }

        var groups = await _library.Queries().ReadDuplicatesAsync();
        Assert.That(groups.Single().Copies.Select(copy => copy.TrackId), Is.EquivalentTo(new[] { one.Track, two.Track }));

        await new HealthDismissals(_library.Writer, _library.Time, new HealthSignals()).SeparateAsync(groups[0]);
        Assert.That(await _library.Queries().ReadDuplicatesAsync(), Is.Empty);
    }

    [Test]
    public async Task DurationsFurtherApartThanTheWindowAreNotCompared()
    {
        var a = await _library.TrackAsync("Song", album: "A");
        var b = await _library.TrackAsync("Song", album: "B");
        await _library.AnalysedAsync(a.File, fingerprint: HealthSupport.Fingerprint(1), durationMs: 200_000);
        await _library.AnalysedAsync(b.File, fingerprint: HealthSupport.Fingerprint(1), durationMs: 203_000);

        Assert.That(await _library.Queries().ReadDuplicatesAsync(), Is.Empty);
    }

    [Test]
    public async Task DifferentTracksHidesThePairForGoodEvenAfterAnotherAnalysis()
    {
        var a = await _library.TrackAsync("Intro", album: "A");
        var b = await _library.TrackAsync("Intro", album: "B");
        await _library.AnalysedAsync(a.File, fingerprint: HealthSupport.Fingerprint(3));
        await _library.AnalysedAsync(b.File, fingerprint: HealthSupport.Fingerprint(3));
        var group = (await _library.Queries().ReadDuplicatesAsync()).Single();
        var dismissals = new HealthDismissals(_library.Writer, _library.Time, new HealthSignals());

        var undo = await dismissals.SeparateAsync(group);
        await _library.AnalysedAsync(a.File, fingerprint: HealthSupport.Fingerprint(3));

        Assert.That(await _library.Queries().ReadDuplicatesAsync(), Is.Empty);
        await undo.UndoAsync();
        Assert.That(await _library.Queries().ReadDuplicatesAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task MergeMovesPlaylistsPlaysAndLikesAndUndoPutsThemBack()
    {
        var kept = await _library.TrackAsync("Song", album: "Kept");
        var dropped = await _library.TrackAsync("Song", album: "Dropped");
        var droppedRecording = _library.Read(c => c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", dropped.Track)));
        var keptRecording = _library.Read(c => c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", kept.Track)));
        await _library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO playlist (id, name, kind, created_at) VALUES (1, 'Mix', 'manual', 1)");
            c.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (1, 0, @d), (1, 1, @k)", ("@d", dropped.Track), ("@k", kept.Track));
            c.Execute(
                """
                INSERT INTO play_event (id, track_id, recording_id, session_id, started_at_utc, tz_offset_min, surface_type, initiated_by, route,
                    last_checkpoint_at_utc, counted) VALUES (1, @d, @r, 's', 1, 0, 'album', 'user', 'speaker', 1, 1)
                """, ("@d", dropped.Track), ("@r", droppedRecording));
            c.Execute("INSERT INTO listen_stats VALUES (@d, 3, 50), (@k, 2, 70)", ("@d", dropped.Track), ("@k", kept.Track));
            c.Execute("INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface) VALUES ('recording', @r, 'like', 1, 'album')",
                ("@r", droppedRecording));
        });
        var merger = new DuplicateMerger(_library.Writer, _library.Events, new HealthSignals(), _library.Time);

        var result = await merger.MergeAsync(Copy(kept), [Copy(dropped)]);

        Assert.Multiple(() =>
        {
            Assert.That(result.Trashed, Is.EqualTo(new[] { dropped.Track }));
            Assert.That(State(dropped.Track), Is.EqualTo("trashed"));
            Assert.That(_library.Read(c => c.Query("SELECT track_id FROM playlist_item ORDER BY pos", r => r.GetInt64(0))),
                Is.EqualTo(new[] { kept.Track, kept.Track }));
            Assert.That(_library.Read(c => c.Scalar<long>("SELECT track_id FROM play_event WHERE id = 1")), Is.EqualTo(kept.Track));
            Assert.That(_library.Read(c => c.Scalar<long>("SELECT play_count FROM listen_stats WHERE track_id = @k", ("@k", kept.Track))), Is.EqualTo(5));
            Assert.That(_library.Count($"SELECT count(*) FROM feedback WHERE target_id = {keptRecording} AND kind = 'like'"), Is.EqualTo(1), "the ♥ moved");
            Assert.That(_library.Count("SELECT count(*) FROM track_file"), Is.EqualTo(2), "no file is touched before the trash expires");
        });

        await result.Undo.UndoAsync();

        Assert.Multiple(() =>
        {
            Assert.That(State(dropped.Track), Is.EqualTo("active"));
            Assert.That(_library.Read(c => c.Query("SELECT track_id FROM playlist_item ORDER BY pos", r => r.GetInt64(0))),
                Is.EqualTo(new[] { dropped.Track, kept.Track }));
            Assert.That(_library.Read(c => c.Query("SELECT track_id, recording_id FROM play_event WHERE id = 1", r => (r.GetInt64(0), r.GetInt64(1))).Single()),
                Is.EqualTo((dropped.Track, droppedRecording)));
            Assert.That(_library.Read(c => c.Query("SELECT track_id, play_count, last_played_at_utc FROM listen_stats ORDER BY track_id",
                r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)))), Is.EquivalentTo(new[] { (dropped.Track, 3L, 50L), (kept.Track, 2L, 70L) }));
            Assert.That(_library.Count($"SELECT count(*) FROM feedback WHERE target_id = {keptRecording}"), Is.Zero);
        });
    }

    [Test]
    public async Task AKillInTheMiddleOfTheMergeLeavesNothingApplied()
    {
        var kept = await _library.TrackAsync("Song", album: "Kept");
        var dropped = await _library.TrackAsync("Song", album: "Dropped");
        await _library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO playlist (id, name, kind, created_at) VALUES (1, 'Mix', 'manual', 1)");
            c.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (1, 0, @d)", ("@d", dropped.Track));
        });
        var merger = new DuplicateMerger(_library.Writer, _library.Events, new HealthSignals(), _library.Time, new Crash(DuplicateMerger.CrashMoved));

        Assert.ThrowsAsync<KilledException>(() => merger.MergeAsync(Copy(kept), [Copy(dropped)]));

        Assert.Multiple(() =>
        {
            Assert.That(State(dropped.Track), Is.EqualTo("active"));
            Assert.That(_library.Read(c => c.Scalar<long>("SELECT track_id FROM playlist_item")), Is.EqualTo(dropped.Track));
            Assert.That(_library.Count("SELECT count(*) FROM duplicate_merge"), Is.Zero);
            Assert.That(_library.Count("SELECT count(*) FROM track t WHERE NOT EXISTS (SELECT 1 FROM track_file tf WHERE tf.track_id = t.id)"), Is.Zero,
                "no track without a file");
        });
    }

    [Test]
    public async Task TwoEditionsLinkedThroughAThirdCopyStayInDifferentGroups()
    {
        var studio = await _library.TrackAsync("Hit", album: "Studio", releaseMbid: "11111111-1111-1111-1111-111111111111");
        var folder = await _library.TrackAsync("Hit", album: "Folder");
        var compilation = await _library.TrackAsync("Hit", album: "Best of", releaseMbid: "22222222-2222-2222-2222-222222222222");
        await _library.AnalysedAsync(studio.File, fingerprint: HealthSupport.Fingerprint(5));
        await _library.AnalysedAsync(folder.File, fingerprint: HealthSupport.Fingerprint(5, flips: 1));
        await _library.AnalysedAsync(compilation.File, fingerprint: HealthSupport.Fingerprint(5, flips: 2));

        var groups = await _library.Queries().ReadDuplicatesAsync();

        Assert.Multiple(() =>
        {
            Assert.That(groups, Is.Not.Empty, "the copy without an edition is a duplicate of one of them");
            Assert.That(groups.Any(g => g.Copies.Any(c => c.TrackId == studio.Track) && g.Copies.Any(c => c.TrackId == compilation.Track)), Is.False,
                "the two editions never meet in one group, also not through the third copy");
        });
    }

    [Test]
    public async Task APairMarkedAsDifferentIsNotJoinedThroughAThirdCopy()
    {
        var a = await _library.TrackAsync("Intro", album: "A");
        var b = await _library.TrackAsync("Intro", album: "B");
        var c = await _library.TrackAsync("Intro", album: "C");
        await _library.AnalysedAsync(a.File, fingerprint: HealthSupport.Fingerprint(3));
        await _library.AnalysedAsync(b.File, fingerprint: HealthSupport.Fingerprint(3, flips: 1));
        await _library.AnalysedAsync(c.File, fingerprint: HealthSupport.Fingerprint(3, flips: 2));
        await _library.Writer.ExecuteAsync(x => x.Execute(
            "INSERT INTO health_dismissal (kind, subject_key, created_at) VALUES ('duplicate_pair', @key, 1)",
            ("@key", DuplicateFinder.FilePairKey(Copy(a), Copy(c)))));

        var groups = await _library.Queries().ReadDuplicatesAsync();

        Assert.Multiple(() =>
        {
            Assert.That(groups, Is.Not.Empty);
            Assert.That(groups.Any(g => g.Copies.Any(x => x.TrackId == a.Track) && g.Copies.Any(x => x.TrackId == c.Track)), Is.False);
        });
    }

    [Test]
    public async Task AMergeOfCopiesThatChangedMeanwhileDoesNothingAndSaysSo()
    {
        var kept = await _library.TrackAsync("Song", album: "Kept");
        var dropped = await _library.TrackAsync("Song", album: "Dropped");
        var keptCopy = Copy(kept);
        var droppedCopy = Copy(dropped);
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = 'replaced' WHERE id = @f", ("@f", dropped.File)));
        var merger = new DuplicateMerger(_library.Writer, _library.Events, new HealthSignals(), _library.Time);

        var result = await merger.MergeAsync(keptCopy, [droppedCopy]);

        Assert.Multiple(() =>
        {
            Assert.That(result.Changed, Is.True, "«Копии изменились»");
            Assert.That(result.Trashed, Is.Empty);
            Assert.That(State(dropped.Track), Is.EqualTo("active"));
            Assert.That(_library.Count("SELECT count(*) FROM duplicate_merge"), Is.Zero);
        });

        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state = 'trashed', trashed_at = 1 WHERE id = @t", ("@t", kept.Track)));
        Assert.That((await merger.MergeAsync(keptCopy, [Copy(dropped)])).Changed, Is.True, "the kept copy went to the trash");
    }

    [Test]
    public async Task UndoAfterAReorderAndANewPlayPutsBackOnlyWhatTheMergeMoved()
    {
        var kept = await _library.TrackAsync("Song", album: "Kept");
        var dropped = await _library.TrackAsync("Song", album: "Dropped");
        var keptRecording = _library.Read(c => c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", kept.Track)));
        var droppedRecording = _library.Read(c => c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", dropped.Track)));
        await _library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO playlist (id, name, kind, created_at) VALUES (1, 'Mix', 'manual', 1)");
            c.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (1, 0, @d), (1, 1, @k)", ("@d", dropped.Track), ("@k", kept.Track));
            c.Execute("INSERT INTO listen_stats VALUES (@d, 3, 50), (@k, 2, 70)", ("@d", dropped.Track), ("@k", kept.Track));
        });
        var droppedEntry = _library.Read(c => c.Scalar<long>("SELECT entry_id FROM playlist_item WHERE track_id = @d", ("@d", dropped.Track)));
        var merger = new DuplicateMerger(_library.Writer, _library.Events, new HealthSignals(), _library.Time);
        var result = await merger.MergeAsync(Copy(kept), [Copy(dropped)]);

        // After the merge: the owner moves the merged entry to the end, adds the song once more, and plays it.
        _library.Time.Advance(TimeSpan.FromMinutes(1));
        var later = _library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        await _library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE playlist_item SET pos = 5 WHERE entry_id = @e", ("@e", droppedEntry));
            c.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (1, 6, @k)", ("@k", kept.Track));
            c.Execute(
                """
                INSERT INTO play_event (id, track_id, recording_id, session_id, started_at_utc, tz_offset_min, surface_type, initiated_by, route,
                    last_checkpoint_at_utc, counted) VALUES (9, @k, @r, 's', @at, 0, 'album', 'user', 'speaker', @at, 1)
                """, ("@k", kept.Track), ("@r", keptRecording), ("@at", later));
            c.Execute("UPDATE listen_stats SET play_count = play_count + 1, last_played_at_utc = @at WHERE track_id = @k", ("@k", kept.Track), ("@at", later));
        });

        await result.Undo.UndoAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Read(c => c.Query("SELECT entry_id, track_id FROM playlist_item ORDER BY pos", r => (r.GetInt64(0), r.GetInt64(1))))
                    .Select(row => row.Item2), Is.EqualTo(new[] { kept.Track, dropped.Track, kept.Track }),
                "the merged entry returns to its track wherever it moved; the entry added later stays");
            Assert.That(_library.Read(c => c.Scalar<long>("SELECT track_id FROM playlist_item WHERE entry_id = @e", ("@e", droppedEntry))),
                Is.EqualTo(dropped.Track));
            Assert.That(_library.Read(c => c.Scalar<long>("SELECT track_id FROM play_event WHERE id = 9")), Is.EqualTo(kept.Track),
                "a play after the merge belongs to the kept track");
            Assert.That(_library.Read(c => c.Query("SELECT track_id, play_count, last_played_at_utc FROM listen_stats ORDER BY track_id",
                r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)))), Is.EquivalentTo(new[] { (dropped.Track, 3L, 50L), (kept.Track, 3L, later) }),
                "the kept track keeps its new play");
            Assert.That(droppedRecording, Is.Not.EqualTo(keptRecording));
        });
    }

    [Test]
    public async Task ARefusalHoldsUntilThePrimaryFileTheSourceOrTheVerifierChanges()
    {
        var track = await _library.TrackAsync("Song");
        var rejections = new ReplacementRejections(_library.Writer, _library.Time);
        var peer = CandidateRef.FromPeer("peer", @"Music\Song.mp3", 9_000_000, "MP3 320");
        var video = CandidateRef.FromSource("ytmusic", "abc");
        var check = CandidateRef.FromSource("bandcamp", "t1");
        var expected = Version(track);
        await rejections.RecordAsync(peer, track.Track, expected, RejectionReason.Owner);
        await rejections.RecordAsync(video, track.Track, expected, RejectionReason.Owner);
        await rejections.RecordAsync(check, track.Track, expected, RejectionReason.DifferentRecording, verifierVersion: 3);

        _library.Time.Advance(TimeSpan.FromDays(31));
        Assert.That(await rejections.RejectedAsync(track.Track, [peer, video, check], 3), Is.EquivalentTo(new[] { peer.Key, video.Key, check.Key }),
            "a month and a new press of «Найти копию лучше» lift nothing");

        Assert.That(await rejections.RejectedAsync(track.Track, [peer with { Size = 9_100_000 }], 3), Is.Empty, "another size at the same path");
        Assert.That(await rejections.RejectedAsync(track.Track, [check], 4), Is.Empty, "a newer verifier");
        Assert.That(await rejections.RejectedAsync(track.Track, [video], 4), Is.EquivalentTo(new[] { video.Key }), "the owner's refusal does not follow the verifier");

        var other = _library.Read(c => c.Scalar<long>("SELECT id FROM file WHERE id <> @f LIMIT 1", ("@f", track.File)));
        var second = await _library.TrackAsync("Another");
        await _library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE track_file SET is_primary = 0 WHERE track_id = @t", ("@t", track.Track));
            c.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, 1)", ("@t", track.Track), ("@f", second.File));
        });
        _ = other;
        Assert.That(await rejections.RejectedAsync(track.Track, [video], 4), Is.Empty, "another primary file");
    }

    [Test]
    public async Task ARefusalAnsweredAfterAParallelReplacementBelongsToTheOldVersion()
    {
        var track = await _library.TrackAsync("Song");
        var rejections = new ReplacementRejections(_library.Writer, _library.Time);
        var candidate = CandidateRef.FromSource("ytmusic", "abc");
        var expected = Version(track);

        // While the owner looked at the review, another replacement made a new file primary.
        var other = await _library.TrackAsync("Another");
        await _library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE track_file SET is_primary = 0 WHERE track_id = @t", ("@t", track.Track));
            c.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, 1)", ("@t", track.Track), ("@f", other.File));
        });
        Assert.That(await rejections.RecordAsync(candidate, track.Track, expected, RejectionReason.Owner), Is.True);

        var bound = _library.Read(c => c.Scalar<long>("SELECT expected_file_id FROM replacement_rejection"));
        var rejected = await rejections.RejectedAsync(track.Track, [candidate], 1);
        Assert.Multiple(() =>
        {
            Assert.That(bound, Is.EqualTo(track.File), "bound to the version the candidate was checked against");
            Assert.That(rejected, Is.Empty, "it does not hold for the new primary file");
        });
    }

    private FileSwapVersion Version((long Track, long File) track) =>
        new(track.File, _library.Read(c => c.Scalar<string>("SELECT sha256 FROM file WHERE id = @f", ("@f", track.File)))!);

    private DuplicateCopy Copy((long Track, long File) track) =>
        new(track.Track, track.File, "", "", "", "mp3", null, "", "")
        {
            Sha256 = _library.Read(c => c.Scalar<string>("SELECT sha256 FROM file WHERE id = @f", ("@f", track.File))),
        };

    private string State(long track) => _library.Read(c => c.Scalar<string>("SELECT state FROM track WHERE id = @t", ("@t", track)))!;

    private sealed class KilledException : Exception;

    private sealed class Crash(string step) : ICrashPoint
    {
        public void Reach(string reached)
        {
            if (reached == step)
            {
                throw new KilledException();
            }
        }
    }
}
