using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Scenarios «Несколько копий трека», «Стабильный ID при возвращении файла», «Дата добавления» and tag edits.
/// </summary>
[Category("Smoke")]
public sealed class LibraryIndexerTests
{
    private TempLibrary _library = null!;

    [SetUp]
    public async Task Create()
    {
        _library = await TempLibrary.CreateAsync();
    }

    [TearDown]
    public async Task Dispose()
    {
        await _library.DisposeAsync();
    }

    [Test]
    public async Task Mp3AndFlacOfOneTrack_AreTwoCopiesWithFirstIndexedPrimary()
    {
        var mp3 = await _library.IndexAsync(_library.Lib("A", "01 - Song.mp3"), Song());
        var flac = await _library.IndexAsync(_library.Lib("A", "01 - Song.flac"), Song());

        var track = await _library.Queries.GetTrackAsync(mp3.TrackId!.Value);
        Assert.Multiple(() =>
        {
            Assert.That(flac.TrackId, Is.EqualTo(mp3.TrackId));
            Assert.That(flac.Kind, Is.EqualTo(IndexOutcomeKind.Copy));
            Assert.That(track!.FileCount, Is.EqualTo(2));
            Assert.That(track.PlayablePath, Is.EqualTo(_library.Lib("A", "01 - Song.mp3")));
        });
    }

    [Test]
    public async Task PrimaryCopyMissing_TrackPlaysFromSecondCopy()
    {
        var mp3 = await _library.IndexAsync(_library.Lib("A", "01 - Song.mp3"), Song());
        await _library.IndexAsync(_library.Lib("A", "01 - Song.flac"), Song());
        await _library.Writer.ExecuteAsync(c => c.CreateCommand().Apply(
            "UPDATE file SET publish_state = 'missing' WHERE id = " + mp3.FileId));

        var track = await _library.Queries.GetTrackAsync(mp3.TrackId!.Value);
        Assert.Multiple(() =>
        {
            Assert.That(track!.Status, Is.EqualTo("visible"));
            Assert.That(track.PlayablePath, Is.EqualTo(_library.Lib("A", "01 - Song.flac")));
        });
    }

    [Test]
    public async Task AllCopiesMissing_TrackIsMissing()
    {
        var mp3 = await _library.IndexAsync(_library.Lib("A", "01 - Song.mp3"), Song());
        await _library.IndexAsync(_library.Lib("A", "01 - Song.flac"), Song());
        await _library.Writer.ExecuteAsync(c => c.CreateCommand().Apply("UPDATE file SET publish_state = 'missing'"));

        var track = await _library.Queries.GetTrackAsync(mp3.TrackId!.Value);
        Assert.Multiple(() =>
        {
            Assert.That(track!.Status, Is.EqualTo("missing"));
            Assert.That(track.PlayablePath, Is.Null);
        });
    }

    [Test]
    public async Task ByteEqualFileOfMissingTrack_ReturnsToTheSameTrack()
    {
        var first = await _library.IndexAsync(_library.Lib("A", "01 - Song.mp3"), Song(), sha256: "abc");
        await _library.Writer.ExecuteAsync(c => c.CreateCommand().Apply("UPDATE file SET publish_state = 'missing', missing_since = 1"));

        var back = await _library.IndexAsync(_library.Lib("Elsewhere", "song.mp3"), Song(), sha256: "abc");

        Assert.Multiple(async () =>
        {
            Assert.That(back.TrackId, Is.EqualTo(first.TrackId));
            Assert.That(back.FileId, Is.EqualTo(first.FileId));
            Assert.That(back.Kind, Is.EqualTo(IndexOutcomeKind.Redirected));
            Assert.That((await _library.Queries.GetTrackAsync(first.TrackId!.Value))!.Status, Is.EqualTo("visible"));
            Assert.That(_library.Count("SELECT count(*) FROM track"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AddedDate_SurvivesTagEditAndMove()
    {
        var path = _library.Lib("A", "01 - Song.mp3");
        var added = await _library.IndexAsync(path, Song(), sha256: "abc");
        var addedAt = (await _library.Queries.GetTrackAsync(added.TrackId!.Value))!.AddedAt;

        _library.Time.Advance(TimeSpan.FromDays(9));
        var edited = await _library.Indexer.IndexAsync(
            new FileFacts(path, 2000, 99, SniffResult.Ok(ContainerKind.Mp3, "mp3")), Song() with { Title = "Song (fixed)" }, "def", Provenance.LocalScan);
        await _library.Writer.ExecuteAsync(c => c.CreateCommand().Apply("UPDATE file SET publish_state = 'missing'"));
        var moved = await _library.IndexAsync(_library.Lib("B", "moved.mp3"), Song() with { Title = "Song (fixed)" }, sha256: "def");

        var track = await _library.Queries.GetTrackAsync(added.TrackId.Value);
        Assert.Multiple(() =>
        {
            Assert.That(edited.TrackId, Is.EqualTo(added.TrackId));
            Assert.That(moved.TrackId, Is.EqualTo(added.TrackId));
            Assert.That(track!.Title, Is.EqualTo("Song (fixed)"));
            Assert.That(track.AddedAt, Is.EqualTo(addedAt));
            Assert.That(addedAt, Is.EqualTo(TempLibrary.Start.ToUnixTimeMilliseconds()));
        });
    }

    [Test]
    public async Task TagEditOfOnlyCopy_MovesTrackToAnotherAlbumKeepingId()
    {
        var path = _library.Lib("A", "01 - Song.mp3");
        var first = await _library.IndexAsync(path, Song());

        var edited = await _library.Indexer.IndexAsync(
            new FileFacts(path, 2000, 99, SniffResult.Ok(ContainerKind.Mp3, "mp3")), Song() with { Album = "Другой альбом" }, null, Provenance.LocalScan);

        var releases = await _library.Queries.GetReleasesAsync();
        Assert.Multiple(async () =>
        {
            Assert.That(edited.TrackId, Is.EqualTo(first.TrackId));
            Assert.That((await _library.Queries.GetTrackAsync(first.TrackId!.Value))!.Album, Is.EqualTo("Другой альбом"));
            Assert.That(releases.Select(r => r.Title), Is.EqualTo(new[] { "Другой альбом" }), "The empty album is removed.");
        });
    }

    [Test]
    public async Task TagEditOfOneOfSeveralCopies_DetachesThatFile()
    {
        var mp3 = await _library.IndexAsync(_library.Lib("A", "01 - Song.mp3"), Song());
        var flacPath = _library.Lib("A", "01 - Song.flac");
        await _library.IndexAsync(flacPath, Song());

        var edited = await _library.Indexer.IndexAsync(
            new FileFacts(flacPath, 2000, 99, SniffResult.Ok(ContainerKind.Flac, "flac")), Song() with { Title = "Live" }, null, Provenance.LocalScan);

        Assert.Multiple(async () =>
        {
            Assert.That(edited.TrackId, Is.Not.EqualTo(mp3.TrackId));
            Assert.That((await _library.Queries.GetTrackAsync(mp3.TrackId!.Value))!.FileCount, Is.EqualTo(1));
            Assert.That((await _library.Queries.GetTrackAsync(edited.TrackId!.Value))!.Title, Is.EqualTo("Live"));
        });
    }

    [Test]
    public async Task MusicBrainzIds_AreStoredOnRecordingReleaseAndGroup()
    {
        var tags = Song() with { RecordingMbid = "rec-1", ReleaseMbid = "rel-1", ReleaseGroupMbid = "rg-1", ReleaseType = "EP", Label = "Label One", Isrc = "ISRC1" };
        var outcome = await _library.IndexAsync(_library.Lib("A", "01.mp3"), tags);

        var release = (await _library.Queries.GetReleasesAsync()).Single();
        var recordingMbid = _library.Read(c => PocketMusic.Core.Library.Data.Sql.Scalar<string>(c, "SELECT mbid FROM recording"));
        Assert.Multiple(() =>
        {
            Assert.That(recordingMbid, Is.EqualTo("rec-1"));
            Assert.That(release.Mbid, Is.EqualTo("rel-1"));
            Assert.That(release.ReleaseGroupMbid, Is.EqualTo("rg-1"));
            Assert.That(_library.Read(c => PocketMusic.Core.Library.Data.Sql.Scalar<string>(c,"SELECT primary_type FROM release_group")), Is.EqualTo("EP"));
            Assert.That(_library.Read(c => PocketMusic.Core.Library.Data.Sql.Scalar<string>(c,"SELECT label FROM release")), Is.EqualTo("Label One"));
            Assert.That(outcome.Kind, Is.EqualTo(IndexOutcomeKind.NewTrack));
        });
    }

    [Test]
    public async Task SameRecordingMbidInTwoEditions_SharesTheRecordingButNotTheTrack()
    {
        var a = await _library.IndexAsync(_library.Lib("a.mp3"), Song() with { RecordingMbid = "rec-1", ReleaseMbid = "rel-a" });
        var b = await _library.IndexAsync(_library.Lib("b.mp3"), Song() with { RecordingMbid = "rec-1", ReleaseMbid = "rel-b" });

        var ta = await _library.Queries.GetTrackAsync(a.TrackId!.Value);
        var tb = await _library.Queries.GetTrackAsync(b.TrackId!.Value);
        Assert.Multiple(() =>
        {
            Assert.That(ta!.Id, Is.Not.EqualTo(tb!.Id));
            Assert.That(ta.RecordingId, Is.EqualTo(tb.RecordingId));
        });
    }

    [Test]
    public async Task Indexing_RaisesAddedEvent()
    {
        var outcome = await _library.IndexAsync(_library.Lib("a.mp3"), Song());

        Assert.That(_library.Changes, Has.One.Matches<PocketMusic.Core.Library.LibraryChange>(
            c => c.Kind == PocketMusic.Core.Library.LibraryChangeKind.Added && c.TrackIds.Contains(outcome.TrackId!.Value)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MarksAndListensFollowTheTrackToItsRecording(bool known)
    {
        var path = _library.Lib("A", "01 - Song.mp3");
        var song = await _library.IndexAsync(path, Song());
        if (known)
        {
            await _library.IndexAsync(_library.Lib("B", "other.mp3"), new TagSnapshot { Title = "Other", Artists = ["B"], RecordingMbid = "R" });
        }

        var old = _library.Count($"SELECT recording_id FROM track WHERE id = {song.TrackId}");
        await _library.Writer.ExecuteAsync(c => c.Execute(
            $"""
            INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface) VALUES ('recording', {old}, 'like', 5, 'x'), ('recording', {old}, 'never', 6, 'x');
            INSERT INTO play_event (track_id, recording_id, session_id, started_at_utc, tz_offset_min, surface_type, initiated_by, route, last_checkpoint_at_utc)
                VALUES ({song.TrackId}, {old}, 's', 1, 0, 'album', 'user', 'speaker', 1);
            """));

        await _library.IndexAsync(path, Song() with { RecordingMbid = "R" });

        var recording = _library.Count($"SELECT recording_id FROM track WHERE id = {song.TrackId}");
        Assert.Multiple(() =>
        {
            Assert.That(recording, Is.Not.EqualTo(old));
            Assert.That(_library.Count($"SELECT count(*) FROM feedback WHERE target_id = {recording}"), Is.EqualTo(2));
            Assert.That(_library.Count($"SELECT count(*) FROM play_event WHERE recording_id = {recording}"), Is.EqualTo(1));
            Assert.That(_library.Count($"SELECT count(*) FROM recording WHERE id = {old}"), Is.Zero, "the mark does not keep a recording nobody has");
        });
    }

    [Test]
    public async Task ListensLeaveARecordingBeforeItsIdGoesToAnotherOne()
    {
        TagSnapshot Of(string title, string recording, string album) => new() { Title = title, Artists = ["Artist"], Album = album, RecordingMbid = recording };
        await _library.IndexAsync(_library.Lib("y.mp3"), Of("Y", "Y", "Third"));
        var first = await _library.IndexAsync(_library.Lib("1.mp3"), Of("X", "X", "One"));
        var second = await _library.IndexAsync(_library.Lib("2.mp3"), Of("X", "X", "Two"));
        var old = _library.Count("SELECT id FROM recording WHERE mbid = 'X'");
        await _library.Writer.ExecuteAsync(c => c.Execute(
            $"""
            INSERT INTO play_event (track_id, recording_id, session_id, started_at_utc, tz_offset_min, surface_type, initiated_by, route, last_checkpoint_at_utc)
                VALUES ({first.TrackId}, {old}, 's', 1, 0, 'album', 'user', 'speaker', 1), ({second.TrackId}, {old}, 's', 2, 0, 'album', 'user', 'speaker', 2);
            """));

        await _library.IndexAsync(_library.Lib("1.mp3"), Of("Y", "Y", "One"));
        await _library.IndexAsync(_library.Lib("2.mp3"), Of("Y", "Y", "Two"));
        await _library.IndexAsync(_library.Lib("z.mp3"), Of("Z", "Z", "Four"));

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT id FROM recording WHERE mbid = 'Z'"), Is.EqualTo(old), "the ID is used again");
            Assert.That(_library.Count($"SELECT count(*) FROM play_event WHERE recording_id = {old}"), Is.Zero);
            Assert.That(_library.Count("SELECT count(*) FROM play_event WHERE recording_id = (SELECT id FROM recording WHERE mbid = 'Y')"), Is.EqualTo(2));
        });
    }

    // Marks stay with the file in doubt: other tags over the same audio, a better copy, a longer version of the song.
    [TestCase("Other", "Band", "R2", 250_000, true)]
    [TestCase("Other", "Band", null, 250_000, true)]
    [TestCase("Song", "Artist", "R2", 250_000, true)]
    [TestCase("Other", "Band", "R2", 200_000, false)]
    [TestCase("Other", "Band", null, 201_000, false)]
    [TestCase("Song (Live)", "Artist", null, 250_000, false)]
    [TestCase("Other", "Band", "R1", 250_000, false)]
    public async Task AnotherSongUnderTheNameOfAFileIsATrackOfItsOwn(string title, string artist, string? mbid, int duration, bool own)
    {
        var path = _library.Lib("A", "01.mp3");
        var old = Song() with { RecordingMbid = "R1", DurationMs = 200_000, Bitrate = 320 };
        var song = await _library.IndexAsync(path, old, sha256: "old");
        var recording = _library.Count($"SELECT recording_id FROM track WHERE id = {song.TrackId}");
        await _library.Writer.ExecuteAsync(c => c.Execute(
            $"""
            INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface) VALUES ('recording', {recording}, 'like', 5, 'x'), ('recording', {recording}, 'never', 6, 'x');
            INSERT INTO play_event (track_id, recording_id, session_id, started_at_utc, tz_offset_min, surface_type, initiated_by, route, last_checkpoint_at_utc)
                VALUES ({song.TrackId}, {recording}, 's', 1, 0, 'album', 'user', 'speaker', 1);
            """));

        var now = await _library.IndexAsync(path, old with { Title = title, Artists = [artist], RecordingMbid = mbid, DurationMs = duration }, sha256: null);

        var current = _library.Count($"SELECT recording_id FROM track WHERE id = {now.TrackId}");
        Assert.Multiple(() =>
        {
            Assert.That(now.TrackId != song.TrackId, Is.EqualTo(own));
            Assert.That(_library.Count($"SELECT count(*) FROM feedback WHERE target_type = 'recording' AND target_id = {current}"), Is.EqualTo(own ? 0 : 2));
            Assert.That(_library.Count($"SELECT count(*) FROM play_event p JOIN track t ON t.id = p.track_id AND t.recording_id = p.recording_id WHERE t.id = {song.TrackId}"), Is.EqualTo(1));
            Assert.That(_library.Changes.Any(c => c.Kind == PocketMusic.Core.Library.LibraryChangeKind.Missing && c.TrackIds.Contains(song.TrackId!.Value)), Is.EqualTo(own));
        });
        if (own)
        {
            var back = await _library.IndexAsync(_library.Lib("A", "02.mp3"), old, sha256: "old");
            Assert.That(back.TrackId, Is.EqualTo(song.TrackId), "the file of before finds its track again");
            Assert.That(_library.Count($"SELECT count(*) FROM feedback WHERE target_type = 'recording' AND target_id = {recording}"), Is.EqualTo(2));
        }
    }

    [TestCase(null)]
    [TestCase("Mix")]
    public async Task ASongOfANamesakeIsNotACopy(string? album)
    {
        TagSnapshot Of(string? artist, string? recording) =>
            new() { Title = "Song", Artists = ["Aria"], ArtistMbid = artist, RecordingMbid = recording, Album = album };
        var first = await _library.IndexAsync(_library.Lib("1.mp3"), Of("A", "R1"));
        var namesake = await _library.IndexAsync(_library.Lib("2.mp3"), Of("B", "R2"));
        var copy = await _library.IndexAsync(_library.Lib("3.mp3"), Of("B", null));
        var unknown = await _library.IndexAsync(_library.Lib("4.mp3"), Of(null, null));
        Assert.Multiple(() =>
        {
            Assert.That(namesake.TrackId, Is.Not.EqualTo(first.TrackId));
            Assert.That(copy.TrackId, Is.EqualTo(namesake.TrackId));
            Assert.That(unknown.TrackId, album is null ? Is.Not.EqualTo(first.TrackId).And.Not.EqualTo(namesake.TrackId) : Is.EqualTo(first.TrackId),
                "without an identifier only the album can tell whose song it is");
        });
    }

    private static TagSnapshot Song()
    {
        return new TagSnapshot { Title = "Song", Artists = ["Artist"], Album = "Album", TrackNumber = 1 };
    }
}

internal static class CommandExtensions
{
    public static int Apply(this Microsoft.Data.Sqlite.SqliteCommand command, string sql)
    {
        using (command)
        {
            command.CommandText = sql;
            return command.ExecuteNonQuery();
        }
    }
}
