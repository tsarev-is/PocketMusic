using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// Safe tag writes through a copy and a journal, the deferred write of a playing file and the move by the folder template.
/// </summary>
public sealed class FileRewriterTests
{
    private MetadataRig _rig = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await MetadataRig.CreateAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _rig.DisposeAsync();
    }

    /// <summary>
    /// Identifiers only: the folder template does not change, so the file stays where it is.
    /// </summary>
    private static readonly TagEdit IdentifiersOnly = new()
    {
        RecordingMbid = MusicBrainzAnswers.KarmaPoliceRecording,
        ReleaseMbid = MusicBrainzAnswers.OkComputerRelease,
        ReleaseGroupMbid = MusicBrainzAnswers.OkComputerGroup,
    };

    /// <summary>
    /// The corrected tags of the edition "OK Computer" (1997): the template puts the file in another folder.
    /// </summary>
    private static readonly TagEdit Edition = new()
    {
        Title = "Karma Police",
        Artist = "Radiohead",
        Album = "OK Computer",
        AlbumArtist = "Radiohead",
        Date = "1997-05-21",
        TrackNumber = 6,
        RecordingMbid = MusicBrainzAnswers.KarmaPoliceRecording,
        ReleaseMbid = MusicBrainzAnswers.OkComputerRelease,
        ReleaseGroupMbid = MusicBrainzAnswers.OkComputerGroup,
    };

    private string PathOf(long fileId) => _rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", fileId))!);

    private string ShaOf(long fileId) => _rig.Library.Read(c => c.Scalar<string>("SELECT sha256 FROM file WHERE id = @f", ("@f", fileId))!);

    private string JournalOf(long fileId) => _rig.Library.Read(c => c.Scalar<string?>("SELECT write_state FROM enrichment_item WHERE file_id = @f", ("@f", fileId)) ?? "none");

    private IReadOnlyList<string> AudioFilesOf(params string[] folders) =>
        folders.SelectMany(f => Directory.Exists(f) ? Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories) : []).Order().ToList();

    private string Sha(string path) => _rig.Files.ComputeSha256(path);

    private async Task<(long FileId, long TrackId, string Path)> ImportAsync() => await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009);

    [Test]
    public async Task FingerprintIdentificationCanEnrichTheCatalogueWithoutAnAutomaticTagWrite()
    {
        var (fileId, trackId, path) = await ImportAsync();
        var originalSha = Sha(path);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file_analysis SET acoustid_state='confirmed',identity_by_fingerprint=1,
                acoustid_recording_mbid=@mbid WHERE file_id=@id
            """, ("@id", fileId), ("@mbid", IdentifiersOnly.RecordingMbid)));
        Assert.That(await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, "OK Computer", default, automatic: true), Is.EqualTo(FileRewriter.ApplyResult.CatalogueOnly));
        Assert.That(JournalOf(fileId), Is.EqualTo("none"));
        Assert.That(Sha(path), Is.EqualTo(originalSha));
        Assert.That(_rig.TagsOf(path).RecordingMbid, Is.Null);
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("""
            SELECT r.mbid FROM track t JOIN recording r ON r.id=t.recording_id WHERE t.id=@track
            """, ("@track", trackId))), Is.EqualTo(IdentifiersOnly.RecordingMbid));
    }

    [Test]
    public async Task SupersededAutomaticIdentityStopsCoverAndTagWorkAndRecordsTheOutcome()
    {
        var (fileId, _, path) = await ImportAsync();
        var before = Sha(path);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file_analysis SET acoustid_state='confirmed',identity_by_fingerprint=1,
                acoustid_recording_mbid='00000000-0000-0000-0000-000000000001' WHERE file_id=@id
            """, ("@id", fileId)));
        Assert.That(await _rig.Rewriter.RejectSupersededAsync(fileId, IdentifiersOnly, default), Is.True);
        Assert.That(await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: true),
            Is.EqualTo(FileRewriter.ApplyResult.Superseded));
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT enrichment_state FROM file WHERE id=@id", ("@id", fileId))),
            Is.EqualTo("partial"));
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT outcome FROM enrichment_item WHERE file_id=@id", ("@id", fileId))),
            Is.EqualTo("needs_review"));
        Assert.That(JournalOf(fileId), Is.EqualTo("none"));
        Assert.That(Sha(path), Is.EqualTo(before));
    }

    // The write

    [Test]
    public async Task Rewrite_SamePlace_TheCopyReplacesTheFile_NothingIsLeftBehind()
    {
        var (fileId, trackId, path) = await ImportAsync();
        var before = Sha(path);

        Assert.That(await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, "OK Computer (1997)", default, automatic: false), Is.EqualTo(FileRewriter.ApplyResult.Write));
        var result = await _rig.Rewriter.RunAsync(fileId, default);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(RewriteResult.Done));
            Assert.That(PathOf(fileId), Is.EqualTo(path));
            Assert.That(Sha(path), Is.Not.EqualTo(before));
            Assert.That(ShaOf(fileId), Is.EqualTo(Sha(path)), "the library knows the new content");
            Assert.That(_rig.TagsOf(path).RecordingMbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
            Assert.That(_rig.TagsOf(path).Title, Is.EqualTo("Karma Police"));
            Assert.That(AudioFilesOf(Path.GetDirectoryName(path)!), Is.EqualTo(new[] { path }), "no part and no old file");
            Assert.That(JournalOf(fileId), Is.EqualTo("none"));
            Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(1));
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = @f", ("@f", fileId))), Is.EqualTo(trackId));
            Assert.That(_rig.Library.MediaIndex.Paths, Does.Contain(path));
        });
    }

    [Test]
    public async Task Rewrite_TheLibraryIsUpdatedBeforeTheFile_AndTheFileFollows()
    {
        var (fileId, trackId, path) = await ImportAsync();

        await _rig.Rewriter.PlanAsync(fileId, Edition, "OK Computer (1997)", default, automatic: false);

        // The database is derived from the tags and shows the new ones at once; the file is rewritten after.
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT title FROM release WHERE id = (SELECT release_id FROM track WHERE id = @t)", ("@t", trackId))), Is.EqualTo("OK Computer"));
        Assert.That(JournalOf(fileId), Is.EqualTo("pending"));
        Assert.That(_rig.TagsOf(path).Album, Is.EqualTo("OK Computer (Remastered)"), "the file is still the old one");

        await _rig.Rewriter.RunWaitingAsync(default);

        Assert.That(_rig.TagsOf(PathOf(fileId)).Album, Is.EqualTo("OK Computer"));
        Assert.That(JournalOf(fileId), Is.EqualTo("none"));
    }

    [Test]
    public async Task Rewrite_TagsAlreadyThere_ChangeNothing()
    {
        var (fileId, _, path) = await ImportAsync();
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        await _rig.Rewriter.RunAsync(fileId, default);
        var sha = Sha(path);

        var again = await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);

        Assert.That(again, Is.EqualTo(FileRewriter.ApplyResult.CatalogueOnly));
        Assert.That(Sha(path), Is.EqualTo(sha));
    }

    // Failure at each step

    [Test]
    public async Task TheOriginalAndItsCopyAreReadOnceMoreWhereTheyStandBeforeTheOriginalGoes()
    {
        var (fileId, _, path) = await ImportAsync();
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        _rig.Files.Hashed.Clear();
        Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.Done));
        Assert.That(_rig.Files.Hashed.Count(p => p == path), Is.EqualTo(4), "before the copy, before the step aside, the copy in its place, and the copy again right before the original goes");
        Assert.That(_rig.Files.Hashed.Count(p => p.EndsWith(".pocketmusic.backup", StringComparison.Ordinal)), Is.GreaterThanOrEqualTo(2), "under its hidden name, and right before it goes");
    }

    [Test]
    public async Task TheTrackGoesWithItsOriginalAndLeavesTheConcurrentFileAlone()
    {
        var (id, track, path) = await ImportAsync();
        var original = Sha(path);
        await _rig.Rewriter.PlanAsync(id, IdentifiersOnly, null, default, automatic: false);
        _rig.Build(new ThrowingCrashPoint(FileRewriter.CrashAside));
        Assert.ThrowsAsync<SimulatedCrash>(() => _rig.Rewriter.RunAsync(id, default));
        File.WriteAllText(path, "concurrent file");
        _rig.Build(null);
        Assert.That(await _rig.Rewriter.RecoverAsync(default), Is.True);
        Assert.That(PathOf(id), Is.Not.EqualTo(path));
        Assert.That(Sha(PathOf(id)), Is.EqualTo(original));
        Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = @f", ("@f", id))), Is.EqualTo(track));
        await _rig.Rewriter.RunWaitingAsync(default);
        Assert.That(_rig.TagsOf(PathOf(id)).RecordingMbid, Is.EqualTo(IdentifiersOnly.RecordingMbid));
        Assert.That(File.ReadAllText(path), Is.EqualTo("concurrent file"));
    }

    [TestCase(FileRewriter.CrashPlanned)]
    [TestCase(FileRewriter.CrashCopied)]
    [TestCase(FileRewriter.CrashAside)]
    [TestCase(FileRewriter.CrashSwapped)]
    [TestCase(FileRewriter.CrashRenamed)]
    [TestCase(FileRewriter.CrashIndexed)]
    public async Task Kill_AtEveryStepOfASamePlaceRewrite_TheFileIsWholeAndTheNextStartFinishes(string step)
    {
        var (fileId, trackId, path) = await ImportAsync();
        var folder = Path.GetDirectoryName(path)!;
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        _rig.Build(new ThrowingCrashPoint(step));

        Assert.ThrowsAsync<SimulatedCrash>(() => _rig.Rewriter.RunAsync(fileId, default));

        _rig.Build(null);
        await _rig.Rewriter.RecoverAsync(default);
        await _rig.Rewriter.RunWaitingAsync(default);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(path), Is.True, "the file is there");
            Assert.That(PathOf(fileId), Is.EqualTo(path));
            var tags = _rig.TagsOf(path);
            Assert.That(tags.ProblemCode, Is.Null, "and playable");
            Assert.That(tags.DurationMs, Is.GreaterThan(0));
            Assert.That(tags.RecordingMbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording), "with the new tags");
            Assert.That(AudioFilesOf(folder), Is.EqualTo(new[] { path }), "no part and no old file");
            Assert.That(JournalOf(fileId), Is.EqualTo("none"));
            Assert.That(ShaOf(fileId), Is.EqualTo(Sha(path)));
            Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(1));
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = @f", ("@f", fileId))), Is.EqualTo(trackId));
        });
    }

    [TestCase(FileRewriter.CrashPlanned)]
    [TestCase(FileRewriter.CrashCopied)]
    [TestCase(FileRewriter.CrashAside)]
    [TestCase(FileRewriter.CrashSwapped)]
    [TestCase(FileRewriter.CrashRenamed)]
    [TestCase(FileRewriter.CrashIndexed)]
    public async Task Kill_AtEveryStepOfARewriteThatMovesTheFile_ThereIsOneFileAndTheLibraryFollowsIt(string step)
    {
        var (fileId, trackId, path) = await ImportAsync();
        var target = _rig.Library.Lib("Radiohead", "1997 - OK Computer", "06 - Karma Police.mp3");
        await _rig.Rewriter.PlanAsync(fileId, Edition, null, default, automatic: false);
        _rig.Build(new ThrowingCrashPoint(step));

        Assert.ThrowsAsync<SimulatedCrash>(() => _rig.Rewriter.RunAsync(fileId, default));

        _rig.Build(null);
        await _rig.Rewriter.RecoverAsync(default);
        await _rig.Rewriter.RunWaitingAsync(default);

        Assert.Multiple(() =>
        {
            Assert.That(AudioFilesOf(_rig.Library.LibraryRoot), Is.EqualTo(new[] { target }), "one file, in its new place, nothing hidden left");
            Assert.That(File.Exists(path), Is.False);
            Assert.That(PathOf(fileId), Is.EqualTo(target));
            Assert.That(_rig.TagsOf(target).Album, Is.EqualTo("OK Computer"));
            Assert.That(JournalOf(fileId), Is.EqualTo("none"));
            Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(1));
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = @f", ("@f", fileId))), Is.EqualTo(trackId));
        });
    }

    [Test]
    public async Task CopyFails_TheOriginalIsUntouchedAndTheWriteIsTriedLater()
    {
        var (fileId, _, path) = await ImportAsync();
        var before = Sha(path);
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        _rig.Files.CopyFailure = new IOException("No space left");

        var result = await _rig.Rewriter.RunAsync(fileId, default);

        Assert.That(result, Is.EqualTo(RewriteResult.Deferred));
        Assert.That(Sha(path), Is.EqualTo(before));
        Assert.That(AudioFilesOf(Path.GetDirectoryName(path)!), Is.EqualTo(new[] { path }));
        Assert.That(JournalOf(fileId), Is.EqualTo("pending"));

        _rig.Files.CopyFailure = null;
        await _rig.Rewriter.RunWaitingAsync(default);
        Assert.That(_rig.TagsOf(path).RecordingMbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
    }

    [Test]
    public async Task CorruptCopy_IsNeverPlacedOverTheFile()
    {
        var (fileId, _, path) = await ImportAsync();
        var before = Sha(path);
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        _rig.Files.CorruptCopies = 1;

        var result = await _rig.Rewriter.RunAsync(fileId, default);

        Assert.That(result, Is.EqualTo(RewriteResult.Deferred));
        Assert.That(Sha(path), Is.EqualTo(before), "the original stays");
        Assert.That(AudioFilesOf(Path.GetDirectoryName(path)!), Is.EqualTo(new[] { path }));
    }

    [Test]
    public async Task SwapFails_TheFileIsPutBack()
    {
        var (fileId, _, path) = await ImportAsync();
        var before = Sha(path);
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        // The copy cannot be put in place: the rename of the part always fails.
        _rig.Files.BeforeMove = (from, _) =>
        {
            if (from.EndsWith(".pocketmusic.rewrite", StringComparison.Ordinal))
            {
                throw new IOException("The rename of the copy fails");
            }
        };

        var result = await _rig.Rewriter.RunAsync(fileId, default);

        Assert.That(result, Is.EqualTo(RewriteResult.Deferred));
        Assert.That(File.Exists(path), Is.True);
        Assert.That(Sha(path), Is.EqualTo(before));
        Assert.That(AudioFilesOf(Path.GetDirectoryName(path)!), Is.EqualTo(new[] { path }));
        Assert.That(JournalOf(fileId), Is.EqualTo("pending"));
    }

    // A file the player holds

    [Test]
    public async Task PlayingFile_IsRewrittenAfterTheTrackChanges_AndPlaybackIsNotInterrupted()
    {
        var (fileId, trackId, path) = await ImportAsync();
        var before = Sha(path);
        _rig.Playing.Tracks.Add(trackId);
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);

        var result = await _rig.Rewriter.RunAsync(fileId, default);

        Assert.That(result, Is.EqualTo(RewriteResult.Deferred));
        Assert.That(Sha(path), Is.EqualTo(before), "the file the player has open is not touched");
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT mbid FROM recording WHERE id = (SELECT recording_id FROM track WHERE id = @t)", ("@t", trackId))), Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording),
            "the library already shows the new data");

        // The listener starts the next track.
        await _rig.Coordinator.StartAsync();
        _rig.Playing.Release();
        await WaitAsync(() => JournalOf(fileId) == "none");

        Assert.That(_rig.TagsOf(path).RecordingMbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
    }

    private async Task<(long FileId, string Path)> IndexFixtureAsync(string fixture, string name)
    {
        var path = Library.AudioFiles.Tagged(_rig.Library.Lib("Imported", name), "Karma Police", "Radiohead", "OK Computer (Remastered)", year: 2009, basis: fixture);
        await _rig.Library.IndexAsync(path, _rig.TagsOf(path), Sha(path));
        var fileId = _rig.Library.Read(c => c.Scalar<long>("SELECT id FROM file WHERE path = @p", ("@p", path)));
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("INSERT OR IGNORE INTO enrichment_item (file_id, outcome, created_at, updated_at) VALUES (@f, 'pending', 0, 0)", ("@f", fileId)));
        return (fileId, path);
    }

    // Other bytes with the same size and time, as a sync client leaves them.
    private static void Replace(string path)
    {
        var time = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        bytes[^200] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, time);
    }

    private long MtimeOf(long fileId) => _rig.Library.Read(c => c.Scalar<long>("SELECT mtime FROM file WHERE id = @f", ("@f", fileId)));

    [TestCase(true)]
    [TestCase(false)]
    public async Task AnEditionGoesOnlyIntoTheFileItWasFoundFor(bool scanned)
    {
        var (fileId, _, path) = await ImportAsync();
        Assert.That(await _rig.Rewriter.PlanAsync(fileId, Edition, null, default, automatic: false), Is.EqualTo(FileRewriter.ApplyResult.Write));
        Replace(path);
        var came = Sha(path);
        if (scanned)
        {
            // The library took the other file for the same track with new bytes.
            await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = @s WHERE id = @f", ("@s", came), ("@f", fileId)));
        }

        await _rig.Rewriter.RunAsync(fileId, default);

        Assert.That((File.Exists(path) ? Sha(path) : null, JournalOf(fileId)), Is.EqualTo((came, "none")), "the write is dropped with its file");
        if (!scanned)
        {
            Assert.That(MtimeOf(fileId), Is.Zero, "the scanner reads the file that came");
        }
    }

    [Test]
    public async Task AnEditionFoundForAnotherFileIsNotPlanned()
    {
        var (fileId, trackId, path) = await ImportAsync();
        var (_, source) = (await _rig.Rewriter.ReadSourceAsync(fileId, default))!.Value;
        Replace(path);

        Assert.That(await _rig.Rewriter.PlanAsync(fileId, Edition, null, default, automatic: false, source), Is.EqualTo(FileRewriter.ApplyResult.Superseded));

        Assert.That((JournalOf(fileId), MtimeOf(fileId)), Is.EqualTo(("none", 0L)));
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT r.title FROM track t JOIN release r ON r.id = t.release_id WHERE t.id = @t", ("@t", trackId))),
            Is.EqualTo("OK Computer (Remastered)"), "the library keeps what it knew");
        Assert.That(await _rig.Rewriter.ReadSourceAsync(fileId, default), Is.Null, "nothing is looked up by the tags of a file the library has not read");
    }

    [TestCase("plain.mp3", "Clip.mp3")]
    [TestCase("plain.flac", "Clip.flac")]
    [TestCase("plain.ogg", "Clip.ogg")]
    [TestCase("plain.opus", "Clip.opus")]
    [TestCase("plain.m4a", "Clip.m4a")]
    public async Task Rewrite_EveryWritableContainer_CarriesTheIdentifiersAfterTheCopyTookItsPlace(string fixture, string name)
    {
        var (fileId, path) = await IndexFixtureAsync(fixture, name);

        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        var result = await _rig.Rewriter.RunAsync(fileId, default);

        var tags = _rig.TagsOf(path);
        Assert.That(result, Is.EqualTo(RewriteResult.Done));
        Assert.That(tags.RecordingMbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
        Assert.That(tags.ReleaseMbid, Is.EqualTo(MusicBrainzAnswers.OkComputerRelease));
        Assert.That(tags.Title, Is.EqualTo("Karma Police"));
        Assert.That(AudioFilesOf(Path.GetDirectoryName(path)!), Is.EqualTo(new[] { path }));
    }

    [Test]
    public async Task ContainerThatCannotBeWritten_StaysInTheLibraryOnly()
    {
        var (fileId, path) = await IndexFixtureAsync("webm-opus.webm", "Clip.webm");
        var before = Sha(path);

        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        var result = await _rig.Rewriter.RunAsync(fileId, default);

        Assert.That(result, Is.EqualTo(RewriteResult.Unwritable));
        Assert.That(Sha(path), Is.EqualTo(before), "the file is not touched");
        Assert.That(JournalOf(fileId), Is.EqualTo("none"));
        Assert.That(AudioFilesOf(Path.GetDirectoryName(path)!), Is.EqualTo(new[] { path }), "no copy is left");
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT mbid FROM recording WHERE id = (SELECT recording_id FROM track WHERE id = (SELECT track_id FROM track_file WHERE file_id = @f))", ("@f", fileId))),
            Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording), "the library still knows the identification");
    }

    // The folder template

    [Test]
    public async Task Move_ByTheFolderTemplate_KeepsTheTrackItsPlaylistsAndHistory()
    {
        var (fileId, trackId, path) = await ImportAsync();
        _rig.Library.Read(c =>
        {
            c.Execute("INSERT INTO playlist (id, name, kind, created_at) VALUES (1, 'Дорога', 'manual', 0)");
            c.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (1, 0, @t)", ("@t", trackId));
            c.Execute("INSERT INTO listen_stats (track_id, play_count, last_played_at_utc) VALUES (@t, 7, 1)", ("@t", trackId));
            return 0;
        });
        var target = _rig.Library.Lib("Radiohead", "1997 - OK Computer", "06 - Karma Police.mp3");

        await _rig.Rewriter.PlanAsync(fileId, Edition, "OK Computer (1997)", default, automatic: false);
        var result = await _rig.Rewriter.RunAsync(fileId, default);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(RewriteResult.Done));
            Assert.That(PathOf(fileId), Is.EqualTo(target), "the file is moved to Radiohead/1997 - OK Computer");
            Assert.That(File.Exists(target), Is.True);
            Assert.That(File.Exists(path), Is.False);
            Assert.That(Directory.Exists(Path.GetDirectoryName(path)), Is.False, "the emptied folder goes");
            Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(1));
            Assert.That(_rig.Library.Count($"SELECT COUNT(*) FROM playlist_item WHERE playlist_id = 1 AND track_id = {trackId}"), Is.EqualTo(1), "the track stays in its playlist");
            Assert.That(_rig.Library.Count($"SELECT play_count FROM listen_stats WHERE track_id = {trackId}"), Is.EqualTo(7), "and keeps its history");
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = @f", ("@f", fileId))), Is.EqualTo(trackId));
            Assert.That(_rig.Library.MediaIndex.Paths, Does.Contain(target).And.Contain(path));
        });
    }

    [Test]
    public async Task Move_ToAnOccupiedName_TakesTheNextFreeOne()
    {
        var (fileId, _, _) = await ImportAsync();
        var target = _rig.Library.Lib("Radiohead", "1997 - OK Computer", "06 - Karma Police.mp3");
        Library.AudioFiles.Tagged(target, "Other song", "Radiohead", "OK Computer", trackNo: 6, year: 1997);
        var occupant = Sha(target);

        await _rig.Rewriter.PlanAsync(fileId, Edition, null, default, automatic: false);
        await _rig.Rewriter.RunAsync(fileId, default);

        Assert.That(Sha(target), Is.EqualTo(occupant), "the other file is not replaced");
        Assert.That(PathOf(fileId), Is.Not.EqualTo(target));
        Assert.That(Path.GetDirectoryName(PathOf(fileId)), Is.EqualTo(Path.GetDirectoryName(target)));
        Assert.That(File.Exists(PathOf(fileId)), Is.True);
    }

    [TestCase("KARMA POLICE", "06 - Karma Police.mp3")]
    [TestCase("Karma Police (Live)", "06 - Karma Police (Live).mp3")]
    public async Task Move_ToTheSameNameInAnotherLetterCase_KeepsTheFileAndTheFolderSpelling(string title, string name)
    {
        // The shared storage of a phone ignores letter case: the tags of MusicBrainz in capitals once made "06 - KARMA POLICE (2).mp3"
        // in the folder as it was spelled, while the library recorded the capitals and lost the file on the next scan.
        var (fileId, _, _) = await ImportAsync();
        await _rig.Rewriter.PlanAsync(fileId, Edition, null, default, automatic: false);
        await _rig.Rewriter.RunAsync(fileId, default);
        var folder = _rig.Library.Lib("Radiohead", "1997 - OK Computer");
        var expected = Path.Combine(folder, name);

        await _rig.Rewriter.PlanAsync(fileId, Edition with { Title = title, Album = "OK COMPUTER" }, null, default, automatic: false);
        var result = await _rig.Rewriter.RunAsync(fileId, default);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(RewriteResult.Done));
            Assert.That(PathOf(fileId), Is.EqualTo(expected));
            Assert.That(AudioFilesOf(_rig.Library.Lib("Radiohead")), Is.EqualTo(new[] { expected }), "one file, no numbered copy, no second folder");
            Assert.That(_rig.Library.Tags.Read(expected, ContainerSniffer.Sniff(expected)).Title, Is.EqualTo(title), "the tags are written");
        });
    }

    // A track that starts while the copy is made

    [Test]
    public async Task TrackStartsDuringTheCopy_TheFileIsNotReplacedUnderIt()
    {
        var (fileId, trackId, path) = await ImportAsync();
        var before = Sha(path);
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        // The player takes the track while the copy and the tags are being written: the check before the copy was long past.
        _rig.Files.CopyHook = () => _rig.Playing.Tracks.Add(trackId);

        var result = await _rig.Rewriter.RunAsync(fileId, default);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(RewriteResult.Deferred));
            Assert.That(Sha(path), Is.EqualTo(before), "the file the player holds is untouched");
            Assert.That(AudioFilesOf(Path.GetDirectoryName(path)!), Is.EqualTo(new[] { path }), "the copy is gone");
            Assert.That(JournalOf(fileId), Is.EqualTo("pending"));
        });

        _rig.Files.CopyHook = null;
        _rig.Playing.Release();
        await _rig.Rewriter.RunWaitingAsync(default);

        Assert.That(_rig.TagsOf(path).RecordingMbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording), "it is written once the player lets the track go");
    }

    [Test]
    public async Task SamePlace_TheOriginalStepsAside_NothingIsEverWrittenOver()
    {
        var (fileId, _, path) = await ImportAsync();
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        var taken = new List<bool>();
        var moves = new List<string>();
        _rig.Files.BeforeMove = (from, to) =>
        {
            taken.Add(File.Exists(to));
            moves.Add(from == path ? "aside" : to == path ? "new" : "?");
        };

        await _rig.Rewriter.RunAsync(fileId, default);

        Assert.That(moves, Is.EqualTo(new[] { "aside", "new" }));
        Assert.That(taken, Has.None.True, "every name a file moves to is free");
    }

    // The old path after a move

    [Test]
    public async Task Move_AnotherFileAtTheOldPath_IsNotDeletedByTheCleanup()
    {
        var (fileId, _, path) = await ImportAsync();
        var target = _rig.Library.Lib("Radiohead", "1997 - OK Computer", "06 - Karma Police.mp3");
        var other = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        await _rig.Rewriter.PlanAsync(fileId, Edition, null, default, automatic: false);
        // A file arrives at the old path between the move and the cleanup (the owner copied one in, another program wrote it).
        _rig.Files.AfterMove = (_, to) =>
        {
            if (to == target)
            {
                File.WriteAllBytes(path, other);
            }
        };

        var result = await _rig.Rewriter.RunAsync(fileId, default);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(RewriteResult.Done));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(other), "the file that is not the one replaced stays");
            Assert.That(File.Exists(target), Is.True);
            Assert.That(PathOf(fileId), Is.EqualTo(target));
            Assert.That(JournalOf(fileId), Is.EqualTo("none"));
        });
    }

    [Test]
    public async Task Move_OfOneCopyOfATrack_KeepsTheCopyOnTheTrack_AndTheHeartFollowsTheRecording()
    {
        var (fileId, trackId, _) = await ImportAsync();
        var second = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009, subfolder: "Backup");
        Assert.That(second.TrackId, Is.EqualTo(trackId), "the two files are two copies of one track");
        var oldRecording = _rig.Library.Read(c => c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", trackId)));
        _rig.Library.Read(c =>
        {
            c.Execute("INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface) VALUES ('recording', @r, 'like', 1, 'test')", ("@r", oldRecording));
            return 0;
        });

        await _rig.Rewriter.PlanAsync(fileId, Edition, "OK Computer (1997)", default, automatic: false);
        await _rig.Rewriter.RunAsync(fileId, default);

        var newRecording = _rig.Library.Read(c => c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", trackId)));
        Assert.Multiple(() =>
        {
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = @f", ("@f", fileId))), Is.EqualTo(trackId), "the moved copy stays on its track");
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM track_file WHERE track_id = @t", ("@t", trackId))), Is.EqualTo(2));
            Assert.That(newRecording, Is.Not.EqualTo(oldRecording), "identification gave the track its recording");
            Assert.That(_rig.Library.Count($"SELECT COUNT(*) FROM feedback WHERE target_type = 'recording' AND target_id = {newRecording} AND kind = 'like'"), Is.EqualTo(1), "the ♥ is on the track's recording now");
            Assert.That(_rig.Library.Count($"SELECT COUNT(*) FROM feedback WHERE target_type = 'recording' AND target_id = {oldRecording}"), Is.Zero, "and not on the one nobody has");
        });
    }

    // A volume that is not there

    [Test]
    public async Task VolumeNotMounted_RecoveryChangesNothing_AndTheJournalStays()
    {
        var (fileId, _, path) = await ImportAsync();
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        _rig.Build(new ThrowingCrashPoint(FileRewriter.CrashCopied));
        Assert.ThrowsAsync<SimulatedCrash>(() => _rig.Rewriter.RunAsync(fileId, default));
        _rig.Build(null);
        _rig.Library.Storage.IsMounted = false;

        var recovered = await _rig.Rewriter.RecoverAsync(default);

        Assert.That(recovered, Is.False, "nothing can be said while the files cannot be seen");
        Assert.That(JournalOf(fileId), Is.EqualTo("copying"), "the journal is kept for the day the volume is back");

        _rig.Library.Storage.IsMounted = true;
        Assert.That(await _rig.Rewriter.RecoverAsync(default), Is.True);
        await _rig.Rewriter.RunWaitingAsync(default);
        Assert.That(_rig.TagsOf(path).RecordingMbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
        Assert.That(AudioFilesOf(Path.GetDirectoryName(path)!), Is.EqualTo(new[] { path }));
    }

    [Test]
    public async Task ThePartOfARewrite_IsNotTakenByTheStartupReconciliation()
    {
        var (fileId, _, path) = await ImportAsync();
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        _rig.Build(new ThrowingCrashPoint(FileRewriter.CrashCopied));
        Assert.ThrowsAsync<SimulatedCrash>(() => _rig.Rewriter.RunAsync(fileId, default));
        var part = AudioFilesOf(Path.GetDirectoryName(path)!).Single(f => f != path);

        Assert.That(System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(part), @"^\..+\.pocketmusic\.part$"), Is.False,
            "the shared sweep of abandoned parts does not recognise the part of a rewrite, whose journal is the table of the enrichment");
    }

    // Tags the library refuses to save

    [Test]
    public async Task CopyKeepsFailing_TheTagsStayQueued_UntilTheTriesRunOut()
    {
        var (fileId, _, path) = await ImportAsync();
        var before = Sha(path);
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        _rig.Files.CopyHook = () => throw new IOException("The volume is read-only");

        for (var i = 1; i < 5; i++)
        {
            Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.Deferred), "try " + i);
            Assert.That(JournalOf(fileId), Is.EqualTo("pending"));
        }

        Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.Unwritable), "the fifth refusal gives the write up");
        Assert.That(Sha(path), Is.EqualTo(before));
        Assert.That(JournalOf(fileId), Is.EqualTo("none"));
    }

    [Test]
    public async Task NormalizedTemporaryNameStopsRewriteWithoutChangingTheOriginal()
    {
        var (fileId, _, path) = await ImportAsync();
        var before = Sha(path);
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        _rig.Files.CopyHook = () => throw new Core.Library.DocumentNameRejectedException("temporary");
        Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.Unwritable));
        Assert.That(Sha(path), Is.EqualTo(before));
        Assert.That(JournalOf(fileId), Is.EqualTo("none"));
    }

    // A write planned over one that is not in order yet

    /// <summary>
    /// The new file is in its new place, and the old one could not go because the player had opened it meanwhile.
    /// </summary>
    private async Task<(long FileId, string Old, string Target)> MovedButHeldAsync()
    {
        var (fileId, _, path) = await ImportAsync();
        var target = _rig.Library.Lib("Radiohead", "1997 - OK Computer", "06 - Karma Police.mp3");
        await _rig.Rewriter.PlanAsync(fileId, Edition, null, default, automatic: false);
        _rig.Files.AfterMove = (_, to) =>
        {
            if (to == target)
            {
                _rig.Leases.Update(path);
            }
        };
        Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.Done));
        _rig.Files.AfterMove = null;
        Assert.That(JournalOf(fileId), Is.EqualTo("swapped"), "the old file still has to go");
        return (fileId, path, target);
    }

    [Test]
    public async Task AnEditOverAnUnfinishedMove_FinishesItFirst_AndTheOldFileDoesNotComeBack()
    {
        var (fileId, old, _) = await MovedButHeldAsync();
        _rig.Leases.Clear();

        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { Genre = "Rock" }, default);
        await _rig.Rewriter.RunAsync(fileId, default);
        await _rig.Library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(old), Is.False, "the file of before the move is gone");
            Assert.That(AudioFilesOf(_rig.Library.LibraryRoot), Is.EqualTo(new[] { PathOf(fileId) }));
            Assert.That(_rig.TagsOf(PathOf(fileId)).Genres, Is.EqualTo(new[] { "Rock" }));
            Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(1), "and is no second track");
        });
    }

    [Test]
    public async Task AnEditOverAMoveThatCannotBeFinishedNow_IsRefused_AndTheJournalStays()
    {
        var (fileId, old, target) = await MovedButHeldAsync();

        Assert.ThrowsAsync<IOException>(() => _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { Genre = "Rock" }, default));
        Assert.ThrowsAsync<IOException>(() => _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false));
        Assert.That(JournalOf(fileId), Is.EqualTo("swapped"));

        _rig.Leases.Clear();
        await _rig.Rewriter.RunWaitingAsync(default);
        Assert.Multiple(() =>
        {
            Assert.That(JournalOf(fileId), Is.EqualTo("none"));
            Assert.That(File.Exists(old), Is.False);
            Assert.That(AudioFilesOf(_rig.Library.LibraryRoot), Is.EqualTo(new[] { target }));
        });
    }

    [Test]
    public async Task AnEditionOverWordsOfTheOwnerThatStillWait_WritesBoth()
    {
        var (fileId, trackId, _) = await ImportAsync();
        _rig.Playing.Tracks.Add(trackId);
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { Genre = "Rock" }, default);

        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track_genre WHERE genre = 'Rock'"), Is.EqualTo(1), "the library keeps what the owner wrote");

        _rig.Playing.Release();
        await _rig.Rewriter.RunAsync(fileId, default);

        var tags = _rig.TagsOf(PathOf(fileId));
        Assert.That((tags.RecordingMbid, tags.Genres.SingleOrDefault()), Is.EqualTo((IdentifiersOnly.RecordingMbid, "Rock")));
    }

    [Test]
    public async Task AnAlbumBoundToItsEdition_KeepsWordsOfTheOwnerThatStillWait()
    {
        var (fileId, trackId, _) = await ImportAsync();
        _rig.Playing.Tracks.Add(trackId);
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { Genre = "Rock" }, default);
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", trackId)));

        Assert.That(await _rig.Rewriter.ApplyAlbumBindingAsync(release, new TagEdit { ReleaseMbid = MusicBrainzAnswers.OkComputerRelease }, null), Is.True);
        _rig.Playing.Release();
        await _rig.Rewriter.RunWaitingAsync(default);

        var tags = _rig.TagsOf(PathOf(fileId));
        Assert.That((tags.ReleaseMbid, tags.Genres.SingleOrDefault()), Is.EqualTo((MusicBrainzAnswers.OkComputerRelease, "Rock")));
    }

    [Test]
    public async Task ManyChangesOfThePlayerDuringAWrite_AskForOneMorePassOnly()
    {
        var (fileId, _, _) = await ImportAsync();
        await _rig.Coordinator.StartAsync();
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        _rig.Files.CopyFailure = new IOException("The volume is read-only");
        using var entered = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        _rig.Files.HashHook = _ =>
        {
            entered.Set();
            goOn.Wait(TimeSpan.FromSeconds(30));
        };

        var first = Task.Run(_rig.Playing.Pause);
        Assert.That(entered.Wait(TimeSpan.FromSeconds(30)), Is.True);
        for (var i = 0; i < 20; i++)
        {
            _rig.Playing.Pause();
        }

        // It shares the pass that all of them asked for, so everything they asked for is over when this ends.
        var last = _rig.Rewriter.WriteWaitingAsync();
        goOn.Set();
        await first;
        await last;

        Assert.That(_rig.Files.Copies, Is.EqualTo(2));
        Assert.That(JournalOf(fileId), Is.EqualTo("pending"), "a quick listener does not use the tries up");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SearchAgain_KeepsWordsOfTheOwnerThatStillWait(bool automatic)
    {
        var (fileId, trackId, _) = await ImportAsync();
        _rig.Playing.Tracks.Add(trackId);
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { Genre = "Rock" }, default);

        await _rig.Store.RequeueFileAsync(fileId);
        Assert.That(await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic), Is.EqualTo(FileRewriter.ApplyResult.Write),
            "the owner asked for other names");
        _rig.Playing.Release();
        await _rig.Rewriter.RunAsync(fileId, default);

        var tags = _rig.TagsOf(PathOf(fileId));
        Assert.That((tags.RecordingMbid, tags.Genres.SingleOrDefault()), Is.EqualTo((IdentifiersOnly.RecordingMbid, "Rock")));
        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM owner_edit"), Is.Zero, "the file has the words, and nothing stands against other names");
    }

    [Test]
    public async Task WhatTheOwnerTypedOrCleared_WinsOverTheEditionThatIsChosenLater()
    {
        var (fileId, trackId, _) = await _rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009, trackNo: 3);
        _rig.Playing.Tracks.Add(trackId);
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { Title = "My title", Clear = ["track"] }, default);

        await _rig.Store.RequeueFileAsync(fileId);
        await _rig.Rewriter.PlanAsync(fileId, Edition, null, default, automatic: false);
        _rig.Playing.Release();
        await _rig.Rewriter.RunAsync(fileId, default);

        var tags = _rig.TagsOf(PathOf(fileId));
        Assert.That((tags.Title, tags.TrackNumber, tags.Album, tags.RecordingMbid), Is.EqualTo(("My title", (int?)null, "OK Computer", Edition.RecordingMbid)));
    }

    [Test]
    public async Task WordsAnEarlierVersionKeptForAFileThatCannotBeWritten_StayWithTheNewOnes()
    {
        AudioFiles.Copy("webm-opus.webm", _rig.Library.Lib("Clip", "song.webm"));
        await _rig.Library.ScanAsync();
        var fileId = _rig.Library.Read(c => c.Scalar<long>("SELECT id FROM file"));
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { Genre = "Rock" }, default);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE owner_edit SET edit_tags = NULL, edit_source = NULL"));

        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { DiscNumber = 2 }, default);
        await _rig.Rewriter.PlanAsync(fileId, Edition with { Genre = "Pop" }, null, default, automatic: false);
        await _rig.Rewriter.RunAsync(fileId, default);

        Assert.That(_rig.Library.Read(c => c.Query("SELECT genre FROM track_genre", r => r.GetString(0))), Is.EqualTo(new[] { "Rock" }));
    }

    [Test]
    public async Task AnotherEditionForAFileThatCannotBeWritten_ReplacesTheFormerOneAndNotTheOwner()
    {
        AudioFiles.Copy("webm-opus.webm", _rig.Library.Lib("Clip", "song.webm"));
        await _rig.Library.ScanAsync();
        var fileId = _rig.Library.Read(c => c.Scalar<long>("SELECT id FROM file"));
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { Title = "My title" }, default);
        await _rig.Rewriter.PlanAsync(fileId, Edition, null, default, automatic: false);
        await _rig.Rewriter.RunAsync(fileId, default);

        await _rig.Rewriter.PlanAsync(fileId, Edition with { Album = "Another edition" }, null, default, automatic: false);
        await _rig.Rewriter.RunAsync(fileId, default);

        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT title FROM recording WHERE id = (SELECT recording_id FROM track)")), Is.EqualTo("My title"));
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT title FROM release WHERE id = (SELECT release_id FROM track)")), Is.EqualTo("Another edition"));
    }

    [Test]
    public async Task WordsOfTheOwnerForAFileOfUnknownBytes_GoAlongWithTheAlbum()
    {
        var (fileId, trackId, _) = await ImportAsync();
        _rig.Playing.Tracks.Add(trackId);
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { Genre = "Rock" }, default);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE owner_edit SET edit_source = NULL"));
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", trackId)));

        await _rig.Rewriter.ApplyAlbumBindingAsync(release, new TagEdit { ReleaseMbid = MusicBrainzAnswers.OkComputerRelease }, null);
        _rig.Playing.Release();
        await _rig.Rewriter.RunWaitingAsync(default);

        var tags = _rig.TagsOf(PathOf(fileId));
        Assert.That((tags.ReleaseMbid, tags.Genres.SingleOrDefault()), Is.EqualTo((MusicBrainzAnswers.OkComputerRelease, "Rock")));
    }

    [Test]
    public async Task AnEditionForAFileThatCannotBeWritten_KeepsWhatTheOwnerWrote()
    {
        AudioFiles.Copy("webm-opus.webm", _rig.Library.Lib("Clip", "song.webm"));
        await _rig.Library.ScanAsync();
        var fileId = _rig.Library.Read(c => c.Scalar<long>("SELECT id FROM file"));
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { Genre = "Rock" }, default);

        await _rig.Rewriter.PlanAsync(fileId, Edition, null, default, automatic: false);
        Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.Unwritable));
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { DiscNumber = 2 }, default);

        Assert.Multiple(() =>
        {
            Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track_genre WHERE genre = 'Rock'"), Is.EqualTo(1));
            Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT title FROM recording")), Is.EqualTo("Karma Police"), "and the edition stays too");
        });
    }

    // Others that work with the same files meanwhile

    /// <summary>
    /// The new file is in its new place, and it could not be read there.
    /// </summary>
    private async Task<(long FileId, long TrackId, string Old, string Target)> MovedButUnreadAsync()
    {
        var (fileId, trackId, path) = await ImportAsync();
        var target = _rig.Library.Lib("Radiohead", "1997 - OK Computer", "06 - Karma Police.mp3");
        var away = Path.Combine(_rig.Library.Root, "away.mp3");
        _rig.Build(new ActingCrashPoint(FileRewriter.CrashRenamed, () => File.Move(target, away)));
        await _rig.Rewriter.PlanAsync(fileId, Edition, null, default, automatic: false);
        Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.Deferred));
        Assert.That(JournalOf(fileId), Is.EqualTo("swapped"));
        File.Move(away, target);
        _rig.Build(null);
        return (fileId, trackId, path, target);
    }

    [Test]
    public async Task AScanDuringAnUnfinishedMove_MakesNoOtherTrackOfTheNewFile()
    {
        var (fileId, trackId, old, target) = await MovedButUnreadAsync();

        await _rig.Library.ScanAsync();
        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM file"), Is.EqualTo(1));
        Assert.That(await _rig.Rewriter.RecoverAsync(default), Is.True);
        await _rig.Library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(PathOf(fileId), Is.EqualTo(target));
            Assert.That(File.Exists(old), Is.False);
            Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(1));
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = @f", ("@f", fileId))), Is.EqualTo(trackId));
        });
    }

    [Test]
    public async Task TheNewPlaceBelongsToAnotherFileOfTheLibrary_TheOriginalStays()
    {
        var (fileId, trackId, old, target) = await MovedButUnreadAsync();
        var (other, otherTrack, otherPath) = await _rig.ImportAsync("Lucky", "Radiohead", "OK Computer", 1997);
        File.Delete(otherPath);
        // As a scan of the version before left it.
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET path = @p WHERE id = @f", ("@p", target), ("@f", other)));

        await _rig.Rewriter.RecoverAsync(default);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(old), Is.True);
            Assert.That(File.Exists(target), Is.True);
            Assert.That(PathOf(fileId), Is.EqualTo(old));
            Assert.That(PathOf(other), Is.EqualTo(target));
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = @f", ("@f", fileId))), Is.EqualTo(trackId));
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = @f", ("@f", other))), Is.EqualTo(otherTrack));
        });
    }

    [Test]
    public async Task ATrackDeletedForGoodDuringAnUnfinishedMove_GoesOnlyWithAllItsFiles()
    {
        var (_, trackId, _, _) = await MovedButUnreadAsync();
        await _rig.Library.Commands.TrashTracksAsync([trackId]);

        await _rig.Library.Purger.PurgeNowAsync([trackId]);
        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track"), Is.EqualTo(1), "the files are not in order yet");
        await _rig.Rewriter.RunWaitingAsync(default);
        await _rig.Library.Purger.PurgeNowAsync([trackId]);
        await _rig.Library.ScanAsync();

        Assert.That(AudioFilesOf(_rig.Library.LibraryRoot), Is.Empty);
        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track WHERE state = 'active'"), Is.Zero);
    }

    [Test]
    public async Task ATrackDeletedForGoodWhileItsCopyIsMade_LeavesNoCopy()
    {
        var (fileId, trackId, _) = await ImportAsync();
        await _rig.Library.Commands.TrashTracksAsync([trackId]);
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        var stage = Path.Combine(_rig.Library.Root, "album-pictures", "copies");
        var hashed = 0;
        _rig.Files.HashHook = path =>
        {
            // The second hash is the one of the copy with its tags.
            if (path.StartsWith(stage, StringComparison.Ordinal) && ++hashed == 2)
            {
                _rig.Library.Purger.PurgeNowAsync([trackId]).Wait();
            }
        };

        Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.NothingToDo));

        Assert.That(hashed, Is.EqualTo(2));
        Assert.That(AudioFilesOf(_rig.Library.CollectionRoot, stage), Is.Empty);
    }

    // A disk that fails

    [Test]
    public async Task AReadOfTheNewFileThatIsCutOff_ChangesNothingInTheLibrary_AndTheWriteIsFinishedLater()
    {
        var (fileId, _, _) = await ImportAsync();
        var target = _rig.Library.Lib("Radiohead", "1997 - OK Computer", "06 - Karma Police.mp3");
        await _rig.Rewriter.PlanAsync(fileId, Edition, null, default, automatic: false);
        var open = _rig.Library.Tags.OpenFile;
        _rig.Library.Tags.OpenFile = path => path == target ? new UntaggedCompilationTests.FailingAfterRewind(open(path)) : open(path);

        Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.Deferred));
        Assert.That(JournalOf(fileId), Is.EqualTo("swapped"));
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT title FROM recording")), Is.EqualTo("Karma Police"));
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT title FROM release WHERE id = (SELECT release_id FROM track)")), Is.EqualTo("OK Computer"));

        _rig.Library.Tags.OpenFile = open;
        await _rig.Rewriter.RunWaitingAsync(default);
        Assert.That(JournalOf(fileId), Is.EqualTo("none"));
        Assert.That(AudioFilesOf(_rig.Library.LibraryRoot), Is.EqualTo(new[] { target }));
    }

    [Test]
    public async Task RoomForOneCopyOnly_IsNotEnough_AndIsNoFailure()
    {
        var (fileId, _, path) = await ImportAsync();
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        _rig.Files.FreeSpace = new FileInfo(path).Length + 3 * 1024 * 1024;

        Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.NoSpace));

        Assert.That(_rig.Files.Copies, Is.Zero);
        Assert.That(_rig.Library.Count("SELECT write_failures FROM enrichment_item"), Is.Zero);
        Assert.That(JournalOf(fileId), Is.EqualTo("pending"));
    }

    [Test]
    public async Task DamagedTagsOfAFinishedMove_AreSettledByTheHashes_AndTheOriginalIsKept()
    {
        var (fileId, _, old, target) = await MovedButUnreadAsync();
        var original = Sha(old);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE enrichment_item SET write_tags = 'not json'"));

        Assert.That(await _rig.Rewriter.RecoverAsync(default), Is.True);

        Assert.That((JournalOf(fileId), PathOf(fileId), ShaOf(fileId)), Is.EqualTo(("none", target, Sha(target))));
        Assert.That(AudioFilesOf(_rig.Library.LibraryRoot), Is.EqualTo(new[] { target }));
        Assert.That(_rig.Library.Read(c => c.Query("SELECT trash_path FROM file_swap WHERE displaced = 1", r => r.GetString(0))).Select(Sha), Is.EqualTo(new[] { original }));
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task AFileWhoseKindCannotBeReadNow_KeepsWhatTheOwnerWrote()
    {
        var (fileId, trackId, path) = await ImportAsync();
        _rig.Playing.Tracks.Add(trackId);
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { Genre = "Rock" }, default);
        _rig.Playing.Release();
        File.SetUnixFileMode(path, UnixFileMode.None);
        var tried = await _rig.Rewriter.RunAsync(fileId, default);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Assert.That((tried, JournalOf(fileId)), Is.EqualTo((RewriteResult.Deferred, "pending")));
        await _rig.Rewriter.RunAsync(fileId, default);
        Assert.That(_rig.TagsOf(PathOf(fileId)).Genres, Is.EqualTo(new[] { "Rock" }));
    }

    [Test]
    public async Task TagsOfTheNewFileThatDoNotParseNow_SettleNothing()
    {
        var (fileId, _, old, target) = await MovedButUnreadAsync();
        var open = _rig.Library.Tags.OpenFile;
        _rig.Library.Tags.OpenFile = path => open(path == target ? AudioFiles.Fixture("broken-tags.mp3") : path);

        await _rig.Rewriter.RecoverAsync(default);

        Assert.That((JournalOf(fileId), File.Exists(old)), Is.EqualTo(("swapped", true)));
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT title FROM recording")), Is.EqualTo("Karma Police"));
        _rig.Library.Tags.OpenFile = open;
        Assert.That(await _rig.Rewriter.RecoverAsync(default), Is.True);
        Assert.That(AudioFilesOf(_rig.Library.LibraryRoot), Is.EqualTo(new[] { target }));
    }

    [Test]
    public async Task ThePictureCountsForTheRoomACopyNeeds()
    {
        var (fileId, _, _) = await ImportAsync();
        var picture = Path.Combine(_rig.Library.Root, "large.jpg");
        File.WriteAllBytes(picture, new byte[8 * 1024 * 1024]);
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { FormerCover = new SavedCover(picture, "Front", null), CoverSha256 = Sha(picture) }, default);
        _rig.Files.FreeSpace = 16 * 1024 * 1024;

        Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.NoSpace));

        Assert.That((_rig.Files.Copies, _rig.Library.Count("SELECT write_failures FROM enrichment_item"), JournalOf(fileId)), Is.EqualTo((0, 0L, "pending")));
    }

    // The first copy fills the disk and is gone when the room is looked at again; or the system itself says what is wrong.
    [TestCase(false)]
    [TestCase(true)]
    public async Task ADiskThatFillsUpDuringTheCopies_IsNoFailureOfTheFile(bool told)
    {
        var (fileId, _, _) = await ImportAsync();
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        var stage = Path.Combine(_rig.Library.Root, "album-pictures", "copies");
        _rig.Files.FreeSpaceFor = _ => told || AudioFilesOf(stage).Count == 0 ? 1L << 30 : 0;
        _rig.Files.CopyHook = () =>
        {
            if (_rig.Files.Copies == 2)
            {
                throw told ? new IOException("No space left on device", 28) : new IOException("The copy failed.");
            }
        };

        Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.NoSpace));

        Assert.That((_rig.Library.Count("SELECT write_failures FROM enrichment_item"), JournalOf(fileId)), Is.EqualTo((0L, "pending")));
    }

    [Test]
    public async Task AKilledRewriteThatCannotBeFinished_DoesNotKeepTheOthersWaitingAtTheStart()
    {
        var (first, _, _, _) = await MovedButUnreadAsync();
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute($"CREATE TRIGGER refuse BEFORE UPDATE OF path ON file WHEN OLD.id = {first} BEGIN SELECT RAISE(ABORT, 'refused'); END"));
        var (second, _, _) = await _rig.ImportAsync("Lucky", "Radiohead", "OK Computer", 1997);
        await _rig.Rewriter.PlanAsync(second, new TagEdit { Genre = "Rock" }, null, default, automatic: false);

        await _rig.Coordinator.StartAsync();
        await WaitAsync(() => JournalOf(second) == "none");

        Assert.That(_rig.TagsOf(PathOf(second)).Genres, Is.EqualTo(new[] { "Rock" }));
        Assert.That(JournalOf(first), Is.EqualTo("swapped"), "its journal stays");
    }

    [Test]
    public async Task TheNewFileCannotBeReadAfterItTookItsPlace_TheWriteIsFinishedLater()
    {
        var (fileId, _, path) = await ImportAsync();
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        var away = Path.Combine(_rig.Library.Root, "away.mp3");
        _rig.Build(new ActingCrashPoint(FileRewriter.CrashRenamed, () => File.Move(path, away)));

        Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.Deferred));
        Assert.That(JournalOf(fileId), Is.EqualTo("swapped"));

        File.Move(away, path);
        _rig.Build(null);
        await _rig.Rewriter.RunWaitingAsync(default);
        Assert.That(JournalOf(fileId), Is.EqualTo("none"));
        Assert.That(AudioFilesOf(Path.GetDirectoryName(path)!), Is.EqualTo(new[] { path }));
        Assert.That(ShaOf(fileId), Is.EqualTo(Sha(path)));
    }

    [Test]
    public async Task OneWaitingFileThatFails_DoesNotKeepTheOthersWaiting()
    {
        var (first, _, _) = await ImportAsync();
        var (second, _, _) = await _rig.ImportAsync("Lucky", "Radiohead", "OK Computer (Remastered)", 2009);
        await _rig.Rewriter.PlanAsync(first, IdentifiersOnly, null, default, automatic: false);
        await _rig.Rewriter.PlanAsync(second, new TagEdit { Genre = "Rock" }, null, default, automatic: false);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE enrichment_item SET write_tags = 'not json' WHERE file_id = @f", ("@f", first)));

        await _rig.Rewriter.RunWaitingAsync(default);

        Assert.That(JournalOf(second), Is.EqualTo("none"));
        Assert.That(_rig.TagsOf(PathOf(second)).Genres, Is.EqualTo(new[] { "Rock" }));
    }

    [Test]
    public async Task AFullDisk_NeverGivesTheTagsUp()
    {
        var (fileId, _, path) = await ImportAsync();
        await _rig.Rewriter.PlanAsync(fileId, IdentifiersOnly, null, default, automatic: false);
        _rig.Files.FreeSpace = 10;

        for (var i = 0; i < 8; i++)
        {
            Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.NoSpace));
        }

        Assert.That(_rig.Files.Copies, Is.Zero, "a copy that cannot fit is not begun");
        _rig.Files.FreeSpace = null;
        Assert.That(await _rig.Rewriter.RunAsync(fileId, default), Is.EqualTo(RewriteResult.Done));
        Assert.That(_rig.TagsOf(path).RecordingMbid, Is.EqualTo(IdentifiersOnly.RecordingMbid));
    }

    [TestCase("06 - Karma Police.mp3")]
    [TestCase("06 - KARMA police.mp3")]
    public async Task Move_ToANameAnotherFileOfTheLibraryHas_LeavesThatFileItsRow(string name)
    {
        var (fileId, trackId, _) = await ImportAsync();
        var target = _rig.Library.Lib("Radiohead", "1997 - OK Computer", name);
        var (other, otherTrack, otherPath) = await _rig.ImportAsync("Lucky", "Radiohead", "OK Computer", 1997);
        // Another program took the other file away, and no scan has seen it yet.
        File.Delete(otherPath);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET path = @p WHERE id = @f", ("@p", target), ("@f", other)));
        await _rig.Rewriter.PlanAsync(fileId, Edition, null, default, automatic: false);

        await _rig.Rewriter.RunAsync(fileId, default);

        Assert.Multiple(() =>
        {
            Assert.That(PathOf(other), Is.EqualTo(target));
            Assert.That(PathOf(fileId), Is.Not.EqualTo(target).IgnoreCase);
            Assert.That(File.Exists(PathOf(fileId)), Is.True);
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = @f", ("@f", fileId))), Is.EqualTo(trackId));
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = @f", ("@f", other))), Is.EqualTo(otherTrack));
        });
    }


    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.That(condition(), Is.True, "the awaited change did not happen");
    }
}
