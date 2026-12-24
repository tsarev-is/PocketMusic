using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Health;

/// <summary>
/// «Изменить теги»: the library at once, the file through the safe rewrite of the enrichment, the folder template and «Отменить».
/// </summary>
public sealed class OwnerTagEditorTests
{
    private MetadataRig _rig = null!;

    [SetUp]
    public async Task SetUp() => _rig = await MetadataRig.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private OwnerTagEditor Editor() => new(_rig.Library.Writer, _rig.Rewriter, _rig.Library.Tags, _rig.Files, _rig.Library.Storage,
        Path.Combine(_rig.Library.Root, "covers"), _rig.Library.Time, NullLogger<OwnerTagEditor>.Instance);

    [Test]
    public async Task ANewArtistReachesTheFileAndTheLibraryAndUndoPutsBackTheTagsAndThePlace()
    {
        var (fileId, trackId, path) = await _rig.ImportAsync("Song", "Old Artist", album: "Album", year: 2001, trackNo: 1);
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;
        Assert.That(form.Tags, Is.EqualTo(new OwnerTags("Song", "Old Artist", "Album", "Old Artist", 2001, 1, null, null)), "the album artist the library shows");

        var outcome = await editor.SaveTrackAsync(trackId, form.Tags with { Artist = "New Artist" }, form.Tags);

        var moved = PathOf(fileId);
        Assert.Multiple(() =>
        {
            Assert.That(outcome.Result, Is.EqualTo(OwnerTagResult.Saved));
            Assert.That(ArtistOf(trackId), Is.EqualTo("New Artist"));
            Assert.That(_rig.TagsOf(moved).Artists, Is.EqualTo(new[] { "New Artist" }));
            Assert.That(moved, Is.EqualTo(_rig.Library.Lib("New Artist", "2001 - Album", "01 - Song.mp3")), "the folder template places the file");
            Assert.That(File.Exists(path), Is.False);
            Assert.That(_rig.Library.Count("SELECT count(*) FROM track"), Is.EqualTo(1), "the same track, no second one");
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = @f", ("@f", fileId))), Is.EqualTo(trackId));
            Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT sha256 FROM file WHERE id = @f", ("@f", fileId))), Is.EqualTo(Sha(moved)),
                "the hash follows the new bytes");
        });

        await outcome.Undo.UndoAsync();

        Assert.Multiple(() =>
        {
            Assert.That(ArtistOf(trackId), Is.EqualTo("Old Artist"));
            Assert.That(PathOf(fileId), Is.EqualTo(path), "back on the previous path");
            Assert.That(_rig.TagsOf(path).Artists, Is.EqualTo(new[] { "Old Artist" }));
            Assert.That(Directory.Exists(Path.GetDirectoryName(moved)), Is.False, "the emptied folder is gone");
        });
    }

    [Test]
    public async Task ThePlayingTrackShowsTheTagsAtOnceAndItsFileIsRewrittenAfterTheTrackChanges()
    {
        var (fileId, trackId, path) = await _rig.ImportAsync("Song", "Artist", album: "Album");
        var before = File.ReadAllBytes(path);
        _rig.Playing.Play(trackId);
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;

        var outcome = await editor.SaveTrackAsync(trackId, form.Tags with { Title = "Better Title" }, form.Tags);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Result, Is.EqualTo(OwnerTagResult.Saved));
            Assert.That(TitleOf(trackId), Is.EqualTo("Better Title"));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before), "the file under the player is not touched");
        });

        _rig.Playing.Release();
        await _rig.Rewriter.RunWaitingAsync(default);

        Assert.That(_rig.TagsOf(PathOf(fileId)).Title, Is.EqualTo("Better Title"));
    }

    [Test]
    public async Task WithoutAccessTheEditWaitsAndAMissingFileChangesNothing()
    {
        var (fileId, trackId, path) = await _rig.ImportAsync("Song", "Artist");
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;
        _rig.Library.Storage.HasCollectionAccess = false;

        var waiting = await editor.SaveTrackAsync(trackId, form.Tags with { Genre = "Rock" }, form.Tags);
        Assert.That(waiting.Result, Is.EqualTo(OwnerTagResult.WaitingAccess));
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT write_state FROM enrichment_item WHERE file_id = @f", ("@f", fileId))), Is.EqualTo("pending"));

        _rig.Library.Storage.HasCollectionAccess = true;
        await _rig.Rewriter.RunWaitingAsync(default);
        Assert.That(_rig.TagsOf(PathOf(fileId)).Genres, Is.Empty, "the library never took the hash of the file, so it reads it first");

        await _rig.Library.ScanAsync();
        await _rig.Rewriter.RunWaitingAsync(default);
        Assert.That(_rig.TagsOf(PathOf(fileId)).Genres, Is.EqualTo(new[] { "Rock" }));

        File.Delete(PathOf(fileId));
        var missing = await editor.SaveTrackAsync(trackId, form.Tags with { Title = "Gone" }, form.Tags);
        Assert.Multiple(() =>
        {
            Assert.That(missing.Result, Is.EqualTo(OwnerTagResult.FileMissing));
            Assert.That(TitleOf(trackId), Is.EqualTo("Song"), "the library does not change");
        });
        _ = path;
    }

    [TestCase(FileRewriter.CrashPlanned)]
    [TestCase(FileRewriter.CrashCopied)]
    [TestCase(FileRewriter.CrashSwapped)]
    [TestCase(FileRewriter.CrashRenamed)]
    [TestCase(FileRewriter.CrashIndexed)]
    public async Task AKillAtAnyStepLeavesOneWholeFileAndOneTrack(string step)
    {
        var (fileId, trackId, _) = await _rig.ImportAsync("Song", "Artist", album: "Album", year: 1999, trackNo: 2);
        var form = (await Editor().ReadAsync(trackId))!;
        _rig.Build(new ThrowingCrashPoint(step));

        Assert.ThrowsAsync<SimulatedCrash>(() => Editor().SaveTrackAsync(trackId, form.Tags with { AlbumArtist = "Кино" }, form.Tags));

        _rig.Build(null);
        await _rig.Rewriter.RecoverAsync(default);
        await _rig.Rewriter.RunWaitingAsync(default);

        var path = PathOf(fileId);
        var audio = Directory.EnumerateFiles(_rig.Library.LibraryRoot, "*", SearchOption.AllDirectories).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(audio, Is.EqualTo(new[] { path }), "the file exists in exactly one place, no part is left");
            Assert.That(_rig.TagsOf(path).ProblemCode, Is.Null);
            Assert.That(_rig.TagsOf(path).AlbumArtist, Is.EqualTo("Кино"), "the restart finishes the write");
            Assert.That(_rig.Library.Count("SELECT count(*) FROM track"), Is.EqualTo(1));
            Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = @f", ("@f", fileId))), Is.EqualTo(trackId));
        });
    }

    [TestCase("plain.mp3")]
    [TestCase("plain.m4a")]
    [TestCase("plain.flac")]
    [TestCase("plain.ogg")]
    [TestCase("plain.opus")]
    public async Task EveryWritableContainerTakesTheOwnersTags(string fixture)
    {
        var path = AudioFiles.Copy(fixture, _rig.Library.Lib("Loose", "file" + Path.GetExtension(fixture)));
        await _rig.Library.ScanAsync();
        var (trackId, fileId) = _rig.Library.Read(c => c.Query("SELECT track_id, file_id FROM track_file", r => (r.GetInt64(0), r.GetInt64(1))).Single());
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;
        Assert.That(form.Writable, Is.True);

        var outcome = await editor.SaveTrackAsync(trackId, form.Tags with { Title = "Звезда", Artist = "Кино", Genre = "Rock" }, form.Tags);

        var tags = _rig.TagsOf(PathOf(fileId));
        Assert.Multiple(() =>
        {
            Assert.That(outcome.Result, Is.EqualTo(OwnerTagResult.Saved));
            Assert.That((tags.Title, tags.Artists.Single(), tags.Genres.Single()), Is.EqualTo(("Звезда", "Кино", "Rock")));
            Assert.That(tags.DurationMs, Is.GreaterThan(0), "the audio is still there");
            Assert.That(_rig.Library.Count("SELECT count(*) FROM track"), Is.EqualTo(1));
        });
        _ = path;
    }

    [Test]
    public async Task AWebmFileKeepsItsBytesAndTheLibraryTakesTheTags()
    {
        var path = AudioFiles.Copy("webm-opus.webm", _rig.Library.Lib("Clip", "song.webm"));
        await _rig.Library.ScanAsync();
        var (trackId, fileId) = _rig.Library.Read(c => c.Query("SELECT track_id, file_id FROM track_file", r => (r.GetInt64(0), r.GetInt64(1))).Single());
        var before = File.ReadAllBytes(path);
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;
        Assert.That(form.Writable, Is.False, "the editor says so before the edit");

        var outcome = await editor.SaveTrackAsync(trackId, form.Tags with { Title = "Named" }, form.Tags);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Result, Is.EqualTo(OwnerTagResult.LibraryOnly));
            Assert.That(TitleOf(trackId), Is.EqualTo("Named"));
            Assert.That(File.ReadAllBytes(PathOf(fileId)), Is.EqualTo(before));
        });
    }

    [Test]
    public async Task TheAlbumEditorChangesEveryTrackReportsTheFailedOnesAndUndoesAll()
    {
        var first = await _rig.ImportAsync("One", "Unknown", album: "Группа крови", year: 1988, trackNo: 1, subfolder: "Raw");
        var second = await _rig.ImportAsync("Two", "Unknown", album: "Группа крови", year: 1988, trackNo: 2, subfolder: "Raw");
        var third = await _rig.ImportAsync("Three", "Unknown", album: "Группа крови", year: 1988, trackNo: 3, subfolder: "Raw");
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", first.TrackId)));
        File.Delete(third.Path);
        var editor = Editor();
        var form = (await editor.ReadAsync(first.TrackId))!;

        var outcome = await editor.SaveAlbumAsync(release, form.Tags with { AlbumArtist = "Кино" }, form.Tags);

        Assert.Multiple(() =>
        {
            Assert.That((outcome.Changed, outcome.Failed), Is.EqualTo((2, 1)), "«Изменено 2 из 3 · 1 не удалось»");
            Assert.That(PathOf(first.FileId), Is.EqualTo(_rig.Library.Lib("Кино", "1988 - Группа крови", "01 - One.mp3")));
            Assert.That(PathOf(second.FileId), Is.EqualTo(_rig.Library.Lib("Кино", "1988 - Группа крови", "02 - Two.mp3")));
            Assert.That(_rig.TagsOf(PathOf(second.FileId)).AlbumArtist, Is.EqualTo("Кино"));
        });

        await outcome.Undo.UndoAsync();

        Assert.Multiple(() =>
        {
            Assert.That(PathOf(first.FileId), Is.EqualTo(first.Path));
            Assert.That(PathOf(second.FileId), Is.EqualTo(second.Path));
            Assert.That(_rig.TagsOf(first.Path).AlbumArtist, Is.Null);
            Assert.That(Directory.Exists(_rig.Library.Lib("Кино", "1988 - Группа крови")), Is.False, "the emptied album folder is gone");
        });
    }

    [Test]
    public async Task TheChosenPictureIsEmbeddedAsAJpegAndOtherFilesAreRefused()
    {
        var first = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1);
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", first.TrackId)));
        var editor = Editor();
        var form = (await editor.ReadAsync(first.TrackId))!;

        Assert.That(OwnerTagEditor.PrepareCover(File.ReadAllBytes(AudioFiles.Fixture("plain.mp3"))), Is.Null, "not a picture: «Не удалось открыть изображение»");
        var refused = await editor.SaveAlbumAsync(release, form.Tags, form.Tags, File.ReadAllBytes(AudioFiles.Fixture("plain.mp3")));
        Assert.That(refused.Result, Is.EqualTo(OwnerTagResult.NotAnImage));
        var unprepared = await editor.SaveAlbumAsync(release, form.Tags, form.Tags, File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png")));
        Assert.That(unprepared.Result, Is.EqualTo(OwnerTagResult.NotAnImage), "only a prepared JPEG is written into the files");

        var prepared = OwnerTagEditor.PrepareCover(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png")));
        Assert.That(prepared, Is.Not.Null);
        var outcome = await editor.SaveAlbumAsync(release, form.Tags, form.Tags, prepared);

        var artwork = _rig.TagsOf(PathOf(first.FileId)).Artwork;
        Assert.Multiple(() =>
        {
            Assert.That(outcome.Result, Is.EqualTo(OwnerTagResult.Saved));
            Assert.That(artwork, Is.Not.Null);
            Assert.That(artwork!.Mime, Is.EqualTo("image/jpeg"));
            Assert.That(Math.Max(artwork.Width ?? 0, artwork.Height ?? 0), Is.LessThanOrEqualTo(OwnerTagEditor.CoverSide));
        });
    }

    [Test]
    public async Task AChosenCoverLeavesTheBookletAndComesBackWithItsDescription()
    {
        var first = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1);
        TagWriterTests.AddPictures(first.Path);
        await _rig.Library.ScanAsync();
        var before = TagWriterTests.PicturesOf(first.Path);
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", first.TrackId)));
        var editor = Editor();
        var form = (await editor.ReadAsync(first.TrackId))!;

        var cover = await editor.SaveAlbumAsync(release, form.Tags, form.Tags, OwnerTagEditor.PrepareCover(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png"))));

        var after = TagWriterTests.PicturesOf(PathOf(first.FileId));
        var old = TagWriterTests.Sha(CoverFixtures.Image(300));
        Assert.That(after, Has.Count.EqualTo(4));
        Assert.That(after.Select(p => p.Sha), Has.No.Member(old));
        Assert.That(before.Where(p => p.Sha != old), Is.SubsetOf(after));
        await cover.Undo.UndoAsync();
        Assert.That(TagWriterTests.PicturesOf(PathOf(first.FileId)), Is.EqualTo(before));
    }

    [Test]
    public async Task TheCoverIsAmongTheDecisionsOfTheOwner()
    {
        var first = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1);
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", first.TrackId)));
        var prepared = OwnerTagEditor.PrepareCover(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png")));
        long? Chosen() => _rig.Library.Read(c => c.Scalar<long?>("SELECT cover FROM owner_edit"));
        var editor = Editor();
        var form = (await editor.ReadAsync(first.TrackId))!;
        await editor.SaveTrackAsync(first.TrackId, form.Tags with { Title = "Two" }, form.Tags);
        Assert.That(Chosen(), Is.Zero);
        form = (await editor.ReadAsync(first.TrackId))!;

        _rig.Library.Storage.HasCollectionAccess = false;
        var waiting = await editor.SaveAlbumAsync(release, form.Tags, form.Tags, prepared);
        Assert.That(Chosen(), Is.EqualTo(1));
        await waiting.Undo.UndoAsync();
        Assert.That(Chosen(), Is.Zero, "the choice was taken back before it reached the file");

        _rig.Library.Storage.HasCollectionAccess = true;
        await editor.SaveAlbumAsync(release, form.Tags, form.Tags, prepared);
        form = (await editor.ReadAsync(first.TrackId))!;
        await editor.SaveTrackAsync(first.TrackId, form.Tags with { Genre = "Rock" }, form.Tags);
        Assert.That(Chosen(), Is.EqualTo(1), "a later edit of the tags does not forget it");
    }

    [Test]
    public async Task WithoutAccessTheLibraryShowsTheEditAtOnceAndUndoBeforeTheAccessReturnsKeepsTheFile()
    {
        var (fileId, trackId, _) = await _rig.ImportAsync("Song", "Artist");
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;
        _rig.Library.Storage.HasCollectionAccess = false;

        var waiting = await editor.SaveTrackAsync(trackId, form.Tags with { Title = "Named" }, form.Tags);
        Assert.Multiple(() =>
        {
            Assert.That(waiting.Result, Is.EqualTo(OwnerTagResult.WaitingAccess));
            Assert.That(TitleOf(trackId), Is.EqualTo("Named"), "the library takes the edit from the catalogue, without the file");
        });

        await waiting.Undo.UndoAsync();
        Assert.That(TitleOf(trackId), Is.EqualTo("Song"));

        _rig.Library.Storage.HasCollectionAccess = true;
        await _rig.Rewriter.RunWaitingAsync(default);
        Assert.That(_rig.TagsOf(PathOf(fileId)).Title, Is.EqualTo("Song"), "the undone edit never reaches the file");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AnUndoneEditMadeWithoutAccessKeepsTheArtistsOfTheCreditInTheFileAndInTheLibrary(bool written)
    {
        CreditedArtist[] artists = [new("A", "A-ID"), new("B", "B-ID")];
        var (fileId, trackId, path) = await _rig.ImportAsync("Song", "A & B", album: "Album");
        new TagWriter(NullLogger<TagWriter>.Instance, _rig.Files).Write(path,
            new TagEdit { AlbumArtist = "A & B", CreditedArtists = artists, CreditedAlbumArtists = artists });
        await _rig.Library.ScanAsync();
        var bytes = File.ReadAllBytes(PathOf(fileId));
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;
        _rig.Library.Storage.HasCollectionAccess = false;
        await editor.SaveTrackAsync(trackId, form.Tags with { Genre = "Rock" }, form.Tags);
        form = (await editor.ReadAsync(trackId))!;
        var waiting = await editor.SaveTrackAsync(trackId, form.Tags with { Artist = "C", AlbumArtist = "C" }, form.Tags);
        if (written)
        {
            _rig.Library.Storage.HasCollectionAccess = true;
            await _rig.Rewriter.RunWaitingAsync(default);
            Assert.That(_rig.TagsOf(PathOf(fileId)).ArtistMbid, Is.Null);
        }

        await waiting.Undo.UndoAsync();
        Assert.That(_rig.Library.Read(c => c.Query(
            "SELECT a.name, a.mbid FROM track t JOIN recording_artist ra ON ra.recording_id = t.recording_id JOIN artist a ON a.id = ra.artist_id WHERE t.id = @t ORDER BY ra.position",
            r => new CreditedArtist(r.GetString(0), r.GetStringOrNull(1)), ("@t", trackId))), Is.EqualTo(artists));
        if (!written)
        {
            Assert.That(File.ReadAllBytes(PathOf(fileId)), Is.EqualTo(bytes));
            _rig.Library.Storage.HasCollectionAccess = true;
            await _rig.Rewriter.RunWaitingAsync(default);
        }

        var tags = _rig.TagsOf(PathOf(fileId));
        Assert.Multiple(() =>
        {
            Assert.That(tags.Artists, Is.EqualTo(new[] { "A & B" }));
            Assert.That(tags.CreditedArtists, Is.EqualTo(artists));
            Assert.That(tags.CreditedAlbumArtists, Is.EqualTo(artists));
            Assert.That(tags.Genres, Is.EqualTo(new[] { "Rock" }), "the edit before the undone one still reaches the file");
        });
    }

    [Test]
    public async Task TwoEditsOfThePlayingTrackBothReachTheFile()
    {
        var (fileId, trackId, _) = await _rig.ImportAsync("Song", "Artist", album: "Album");
        _rig.Playing.Play(trackId);
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;
        await editor.SaveTrackAsync(trackId, form.Tags with { Title = "Better Title" }, form.Tags);
        var again = (await editor.ReadAsync(trackId))!;
        Assert.That(again.Tags.Title, Is.EqualTo("Better Title"), "the form shows the waiting edit");
        await editor.SaveTrackAsync(trackId, again.Tags with { Genre = "Rock" }, again.Tags);

        _rig.Playing.Release();
        await _rig.Rewriter.RunWaitingAsync(default);

        var tags = _rig.TagsOf(PathOf(fileId));
        Assert.That((tags.Title, tags.Genres.SingleOrDefault()), Is.EqualTo(("Better Title", "Rock")), "the second edit does not drop the first");
    }

    // A song downloaded by itself is an album under its own name in the library, and its file has no album: the name of its folder is not one.
    [Test]
    public async Task ANewTitleOfADownloadWithoutAnAlbumTagLeavesItsAlbumAlone()
    {
        var path = AudioFiles.Tagged(_rig.Library.Lib("Aparatba", "2012 - live", "live.mp3"), "live", "Aparatba");
        var sniff = Core.Library.Tags.ContainerSniffer.Sniff(path);
        var facts = new Core.Library.Indexing.FileFacts(path, new FileInfo(path).Length, new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds(), sniff, null);
        var trackId = (await _rig.Library.Indexer.IndexAsync(facts, _rig.Library.Tags.Read(path, sniff) with { Album = "live" }, Sha(path),
            new(Core.Library.Indexing.ProvenanceSource.Download, null, null))).TrackId!.Value;
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;

        var outcome = await editor.SaveTrackAsync(trackId, form.Tags with { Title = "Change - live" }, form.Tags);
        Assert.That((TitleOf(trackId), AlbumOf()), Is.EqualTo(("Change - live", "live")));
        await _rig.Library.ScanAsync();
        Assert.That((TitleOf(trackId), AlbumOf()), Is.EqualTo(("Change - live", "live")));

        await outcome.Undo.UndoAsync();
        Assert.That((TitleOf(trackId), AlbumOf()), Is.EqualTo(("live", "live")));

        await editor.SaveTrackAsync(trackId, form.Tags with { Artist = "Aparat" }, form.Tags);
        Assert.That((ArtistOf(trackId), AlbumOf()), Is.EqualTo(("Aparat", "live")));
        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT a.name FROM release r JOIN artist a ON a.id = r.album_artist_id")), Is.EqualTo("Aparat"));

        string? AlbumOf() => _rig.Library.Read(c => c.Scalar<string>("SELECT r.title FROM track t JOIN release r ON r.id = t.release_id"));
    }

    // A WebM has no tags: the names of a download are in the library only, and a new title must not lose the others.
    [Test]
    public async Task ATaglessDownloadKeepsItsOtherNamesUnderANewTitleAndAfterItsUndo()
    {
        var path = AudioFiles.Copy("webm-opus.webm", _rig.Library.Lib("Somebody", "clip.webm"));
        var sniff = Core.Library.Tags.ContainerSniffer.Sniff(path);
        var facts = new Core.Library.Indexing.FileFacts(path, new FileInfo(path).Length, new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds(), sniff, null);
        var trackId = (await _rig.Library.Indexer.IndexAsync(facts, _rig.Library.Tags.Read(path, sniff) with { Title = "live", Artists = ["Aparatba"], Album = "Live in Red Hot Chilli", TrackNumber = 1 },
            Sha(path), new(Core.Library.Indexing.ProvenanceSource.Download, null, null))).TrackId!.Value;
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;
        Assert.That((form.Tags.Title, form.Tags.Artist, form.Tags.Album, form.Tags.TrackNumber), Is.EqualTo(("live", "Aparatba", "Live in Red Hot Chilli", 1)));

        var outcome = await editor.SaveTrackAsync(trackId, form.Tags with { Title = "Change - live" }, form.Tags);
        Assert.That((await editor.ReadAsync(trackId))!.Tags, Is.EqualTo(form.Tags with { Title = "Change - live" }));
        await _rig.Library.ScanAsync();
        Assert.That((await editor.ReadAsync(trackId))!.Tags, Is.EqualTo(form.Tags with { Title = "Change - live" }));

        await outcome.Undo.UndoAsync();
        Assert.That((await editor.ReadAsync(trackId))!.Tags, Is.EqualTo(form.Tags));
        await _rig.Library.ScanAsync();
        Assert.That((await editor.ReadAsync(trackId))!.Tags, Is.EqualTo(form.Tags));
    }

    [Test]
    public async Task TwoEditsOfAWebmFileBothStayInTheLibrary()
    {
        AudioFiles.Copy("webm-opus.webm", _rig.Library.Lib("Clip", "song.webm"));
        await _rig.Library.ScanAsync();
        var trackId = _rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM track_file"));
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;
        await editor.SaveTrackAsync(trackId, form.Tags with { Title = "Named" }, form.Tags);
        var again = (await editor.ReadAsync(trackId))!;
        var outcome = await editor.SaveTrackAsync(trackId, again.Tags with { Artist = "Кино" }, again.Tags);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Result, Is.EqualTo(OwnerTagResult.LibraryOnly));
            Assert.That((TitleOf(trackId), ArtistOf(trackId)), Is.EqualTo(("Named", "Кино")));
            Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT write_state FROM enrichment_item")), Is.Null, "nothing waits to be written");
        });
    }

    [Test]
    public async Task UndoOfANewCoverRemovesItAndUndoOfAnArtistBringsBackEveryArtist()
    {
        var first = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1);
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", first.TrackId)));
        Assert.That(_rig.TagsOf(first.Path).Artwork, Is.Null);
        var editor = Editor();
        var form = (await editor.ReadAsync(first.TrackId))!;

        var cover = await editor.SaveAlbumAsync(release, form.Tags, form.Tags, OwnerTagEditor.PrepareCover(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png"))));
        Assert.That(_rig.TagsOf(PathOf(first.FileId)).Artwork, Is.Not.Null);
        await cover.Undo.UndoAsync();
        Assert.That(_rig.TagsOf(PathOf(first.FileId)).Artwork, Is.Null, "a file that had no cover has none again");

        var path = PathOf(first.FileId);
        new ATL.Track(path) { Artist = "Кино" + ATL.Settings.DisplayValueSeparator + "Аквариум" }.Save();
        await _rig.Library.ScanAsync();
        Assert.That(_rig.TagsOf(path).Artists, Is.EqualTo(new[] { "Кино", "Аквариум" }));
        form = (await editor.ReadAsync(first.TrackId))!;

        var artist = await editor.SaveTrackAsync(first.TrackId, form.Tags with { Artist = "ДДТ" }, form.Tags);
        Assert.That(_rig.TagsOf(PathOf(first.FileId)).Artists, Is.EqualTo(new[] { "ДДТ" }));
        await artist.Undo.UndoAsync();
        Assert.That(_rig.TagsOf(PathOf(first.FileId)).Artists, Is.EqualTo(new[] { "Кино", "Аквариум" }), "not only the first of them");
    }

    [Test]
    public async Task AnotherArtistDoesNotBringTheIdentifierOfTheOneBefore()
    {
        var (fileId, trackId, path) = await _rig.ImportAsync("Song", "Artist A", album: "Album");
        new TagWriter(NullLogger<TagWriter>.Instance, _rig.Files).Write(path, new TagEdit { ArtistMbid = "A-ID", AlbumArtistMbid = "A-ID" });
        await _rig.Library.ScanAsync();
        await _rig.ImportAsync("Other", "Artist A", album: "Third");
        var untagged = await _rig.ImportAsync("Another", "Artist B", album: "Second");
        long Artists() => _rig.Library.Count("SELECT count(*) FROM artist WHERE name IN ('Artist A', 'Artist B')");
        string? Mbid(string name) => _rig.Library.Read(c => c.Scalar<string>("SELECT mbid FROM artist WHERE name = @n", ("@n", name)));
        Assert.That(Mbid("Artist A"), Is.EqualTo("A-ID"));
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;

        var outcome = await editor.SaveTrackAsync(trackId, form.Tags with { Artist = "Artist B" }, form.Tags);

        Assert.Multiple(() =>
        {
            Assert.That(_rig.TagsOf(PathOf(fileId)).ArtistMbid, Is.Null);
            Assert.That(ArtistOf(trackId), Is.EqualTo("Artist B"));
            Assert.That(Artists(), Is.EqualTo(2), "two artists, not one under two names");
            Assert.That((Mbid("Artist A"), Mbid("Artist B")), Is.EqualTo(("A-ID", (string?)null)));
            Assert.That(ArtistOf(untagged.TrackId), Is.EqualTo("Artist B"));
        });

        await outcome.Undo.UndoAsync();
        Assert.That(_rig.TagsOf(PathOf(fileId)).ArtistMbid, Is.EqualTo("A-ID"));
        Assert.That((ArtistOf(trackId), Mbid("Artist A"), Mbid("Artist B")), Is.EqualTo(("Artist A", "A-ID", (string?)null)));
    }

    [Test]
    public async Task ACorrectedSpellingKeepsTheIdentifier()
    {
        var (fileId, trackId, path) = await _rig.ImportAsync("Song", "artist a", album: "Album");
        new TagWriter(NullLogger<TagWriter>.Instance, _rig.Files).Write(path, new TagEdit { ArtistMbid = "A-ID" });
        await _rig.Library.ScanAsync();
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;
        await editor.SaveTrackAsync(trackId, form.Tags with { Artist = "Artist A" }, form.Tags);
        Assert.That(_rig.TagsOf(PathOf(fileId)).ArtistMbid, Is.EqualTo("A-ID"));
    }

    [Test]
    public async Task AFileThatRefusesTheWriteIsReportedAndTheLibraryStaysAsItWas()
    {
        var (fileId, trackId, path) = await _rig.ImportAsync("Song", "Artist");
        var before = File.ReadAllBytes(path);
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;
        _rig.Files.CopyFailure = new IOException("read-only");

        var outcome = await editor.SaveTrackAsync(trackId, form.Tags with { Title = "Named" }, form.Tags);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Result, Is.EqualTo(OwnerTagResult.Failed));
            Assert.That(outcome.Changed, Is.Zero);
            Assert.That(TitleOf(trackId), Is.EqualTo("Song"), "the library does not show what the file does not have");
            Assert.That(File.ReadAllBytes(PathOf(fileId)), Is.EqualTo(before));
        });
    }

    [Test]
    public async Task AnAlbumTrackWithoutAPrimaryFileCountsAsNotChanged()
    {
        var first = await _rig.ImportAsync("One", "Unknown", album: "Album", trackNo: 1);
        var second = await _rig.ImportAsync("Two", "Unknown", album: "Album", trackNo: 2);
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", first.TrackId)));
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track_file SET is_primary = 0 WHERE track_id = @t", ("@t", second.TrackId)));
        var editor = Editor();
        var form = (await editor.ReadAsync(first.TrackId))!;

        var outcome = await editor.SaveAlbumAsync(release, form.Tags with { AlbumArtist = "Кино" }, form.Tags);

        Assert.Multiple(() =>
        {
            Assert.That((outcome.Changed, outcome.Failed), Is.EqualTo((1, 1)), "«Изменено 1 из 2 · 1 не удалось»");
            Assert.That(outcome.Files.Single(f => !f.Changed).TrackId, Is.EqualTo(second.TrackId));
            Assert.That(outcome.Files.Single(f => !f.Changed).Title, Is.EqualTo("Two"), "the failed file is named");
        });
    }

    [Test]
    public async Task AScanAndASecondEditBetweenTheMoveAndTheCommitWaitForTheFirstEdit()
    {
        var (fileId, trackId, _) = await _rig.ImportAsync("Song", "Old Artist", album: "Album", year: 2001, trackNo: 1);
        var editor = Editor();
        var form = (await editor.ReadAsync(trackId))!;
        Task? scan = null;
        Task<OwnerTagOutcome>? second = null;
        _rig.Files.AfterMove = (_, _) =>
        {
            if (scan is not null)
            {
                return;
            }

            // The file is on its new path and the library does not know it yet: a scan and another edit come exactly now.
            scan = Task.Run(() => _rig.Library.ScanAsync());
            second = Task.Run(() => editor.SaveTrackAsync(trackId, form.Tags with { Genre = "Rock" }, form.Tags));
            Thread.Sleep(200);
        };

        var first = await editor.SaveTrackAsync(trackId, form.Tags with { Artist = "New Artist" }, form.Tags);
        await scan!;
        await second!;
        _rig.Files.AfterMove = null;

        var path = PathOf(fileId);
        var tags = _rig.TagsOf(path);
        Assert.Multiple(() =>
        {
            Assert.That(first.Result, Is.EqualTo(OwnerTagResult.Saved));
            Assert.That(path, Is.EqualTo(_rig.Library.Lib("New Artist", "2001 - Album", "01 - Song.mp3")));
            Assert.That((tags.Artists.Single(), tags.Genres.SingleOrDefault()), Is.EqualTo(("New Artist", "Rock")), "the second edit kept the first");
            Assert.That(_rig.Library.Count("SELECT count(*) FROM track"), Is.EqualTo(1), "the scan did not see the moved file as a new one");
            Assert.That(_rig.Library.Count("SELECT count(*) FROM file"), Is.EqualTo(1));
            Assert.That(Directory.EnumerateFiles(_rig.Library.LibraryRoot, "*.mp3", SearchOption.AllDirectories).ToList(), Is.EqualTo(new[] { path }));
        });
    }

    [Test]
    public void APictureOtherThanJpegOrPngIsRefusedOnItsOriginalBytes()
    {
        using var bitmap = new SkiaSharp.SKBitmap(40, 40);
        using var webp = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Webp, 90);
        Assert.Multiple(() =>
        {
            Assert.That(OwnerTagEditor.PrepareCover(webp.ToArray()), Is.Null, "a WebP the system picker could open is still not JPEG or PNG");
            Assert.That(OwnerTagEditor.PrepareCover([]), Is.Null);
            Assert.That(OwnerTagEditor.PrepareCover(new byte[OwnerTagEditor.MaxPictureBytes + 1]), Is.Null, "too large to read");
        });
    }

    [Test]
    public void ALargePictureIsScaledDownToTheCoverSide()
    {
        using var bitmap = new SkiaSharp.SKBitmap(2400, 1600);
        using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var cover = OwnerTagEditor.PrepareCover(png.ToArray())!;
        var probe = ImageProbe.TryRead(cover)!;

        Assert.That((probe.Mime, probe.Width, probe.Height), Is.EqualTo(("image/jpeg", 1200, 800)));
    }

    [Test]
    public async Task APictureAKillLeftUnfinishedIsWrittenAgain()
    {
        var (fileId, trackId, _) = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1);
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", trackId)));
        var form = (await Editor().ReadAsync(trackId))!;
        var cover = OwnerTagEditor.PrepareCover(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png")))!;
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(cover));
        var saved = Path.Combine(_rig.Library.Root, "covers", sha + ".jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        File.WriteAllBytes(saved, cover[..(cover.Length / 2)]);

        var outcome = await Editor().SaveAlbumAsync(release, form.Tags, form.Tags, cover);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Result, Is.EqualTo(OwnerTagResult.Saved));
            Assert.That(_rig.TagsOf(PathOf(fileId)).Artwork?.Sha256, Is.EqualTo(sha));
        });
    }

    [Test]
    public async Task APictureThatIsUsedAgainIsNotCleanedAway()
    {
        var (_, trackId, _) = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1);
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", trackId)));
        var form = (await Editor().ReadAsync(trackId))!;
        var cover = OwnerTagEditor.PrepareCover(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png")))!;
        var saved = Path.Combine(_rig.Library.Root, "covers", Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(cover)) + ".jpg");
        var now = _rig.Library.Time.GetUtcNow().UtcDateTime;
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        File.WriteAllBytes(saved, cover);
        File.SetLastWriteTimeUtc(saved, now.AddMinutes(-59));

        await Editor().SaveAlbumAsync(release, form.Tags, form.Tags, cover);

        Assert.That(File.GetLastWriteTimeUtc(saved), Is.EqualTo(now).Within(TimeSpan.FromSeconds(1)));
    }

    [Test]
    public async Task UndoOfAnAlbumGoesOnAfterAFileThatCannotBePutBack()
    {
        var first = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1);
        var second = await _rig.ImportAsync("Two", "Artist", album: "Album", trackNo: 2);
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", first.TrackId)));
        var form = (await Editor().ReadAsync(first.TrackId))!;
        var outcome = await Editor().SaveAlbumAsync(release, form.Tags with { Genre = "Rock" }, form.Tags);
        var broken = PathOf(first.FileId);
        _rig.Files.HashHook = path =>
        {
            if (path == broken)
            {
                throw new IOException("The card does not read the file.");
            }
        };

        Assert.ThrowsAsync<IOException>(outcome.Undo.UndoAsync, "the owner is told that not everything was put back");

        Assert.That(_rig.TagsOf(PathOf(second.FileId)).Genres, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AFullDiskKeepsTheEditAndItIsWrittenOnceThereIsRoom(bool album)
    {
        var (fileId, trackId, _) = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1);
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", trackId)));
        var form = (await Editor().ReadAsync(trackId))!;
        _rig.Files.FreeSpace = 10;

        var edited = form.Tags with { Genre = "Rock" };
        var outcome = album ? await Editor().SaveAlbumAsync(release, edited, form.Tags) : await Editor().SaveTrackAsync(trackId, edited, form.Tags);

        Assert.That((outcome.Result, outcome.Changed, outcome.Failed), Is.EqualTo((OwnerTagResult.Saved, 1, 0)));
        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM track_genre WHERE genre = 'Rock'"), Is.EqualTo(1));
        _rig.Files.FreeSpace = null;
        await _rig.Rewriter.RunWaitingAsync(default);
        Assert.That(_rig.TagsOf(PathOf(fileId)).Genres, Is.EqualTo(new[] { "Rock" }));
    }

    [Test]
    public async Task ACoverOverAnUnfinishedMoveIsUndoneWhereTheFileIsNow()
    {
        var former = File.ReadAllBytes(AudioFiles.Fixture("cover-red.jpg"));
        var (fileId, trackId, path) = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1, picture: former);
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", trackId)));
        var target = string.Empty;
        var away = Path.Combine(_rig.Library.Root, "away.mp3");
        _rig.Build(new ActingCrashPoint(FileRewriter.CrashRenamed, () =>
        {
            target = _rig.Library.Read(c => c.Scalar<string>("SELECT write_target FROM enrichment_item"))!;
            File.Move(target, away);
        }));
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { TrackNumber = 2 }, default);
        await _rig.Rewriter.RunAsync(fileId, default);
        File.Move(away, target);
        _rig.Build(null);
        Assert.That((PathOf(fileId), File.Exists(path)), Is.EqualTo((path, true)), "the library does not know of the new place yet");
        var form = (await Editor().ReadAsync(trackId))!;

        var outcome = await Editor().SaveAlbumAsync(release, form.Tags, form.Tags, OwnerTagEditor.PrepareCover(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png"))));
        Assert.That(outcome.Result, Is.EqualTo(OwnerTagResult.Saved));
        await outcome.Undo.UndoAsync();

        Assert.That(PathOf(fileId), Is.EqualTo(target));
        Assert.That(_rig.TagsOf(target).Artwork?.Sha256, Is.EqualTo(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(former))));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UndoOfACoverPutsBackTheOneThatStillWaited(bool written)
    {
        var (fileId, trackId, _) = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1, picture: File.ReadAllBytes(AudioFiles.Fixture("cover-red.jpg")));
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", trackId)));
        var form = (await Editor().ReadAsync(trackId))!;
        var second = OwnerTagEditor.PrepareCover(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png")))!;
        _rig.Playing.Play(trackId);
        await Editor().SaveAlbumAsync(release, form.Tags, form.Tags, second);
        var third = await Editor().SaveAlbumAsync(release, form.Tags, form.Tags, OwnerTagEditor.PrepareCover(CoverFixtures.Image(700)));
        if (written)
        {
            _rig.Playing.Release();
            await _rig.Rewriter.RunWaitingAsync(default);
        }

        await third.Undo.UndoAsync();
        _rig.Playing.Release();
        await _rig.Rewriter.RunWaitingAsync(default);

        Assert.That(_rig.TagsOf(PathOf(fileId)).Artwork?.Sha256, Is.EqualTo(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(second))));
        Assert.That(_rig.Library.Count("SELECT count(*) FROM enrichment_item WHERE write_state IS NOT NULL OR write_failures > 0"), Is.Zero);
    }

    [Test]
    public async Task AnEditTakenBackWhileItsFileWasHeldLeavesNoWordsOfTheOwner()
    {
        var (_, trackId, path) = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1);
        var before = File.ReadAllBytes(path);
        var form = (await Editor().ReadAsync(trackId))!;
        _rig.Playing.Play(trackId);

        var outcome = await Editor().SaveTrackAsync(trackId, form.Tags with { Title = "Two" }, form.Tags);
        await outcome.Undo.UndoAsync();
        _rig.Playing.Release();
        await _rig.Rewriter.RunWaitingAsync(default);

        Assert.That(TitleOf(trackId), Is.EqualTo("One"));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
        Assert.That(_rig.Library.Count("SELECT count(*) FROM owner_edit"), Is.Zero);
    }

    [Test]
    public async Task DamagedWaitingTagsOfOneFileDoNotStopTheAlbum()
    {
        var first = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1);
        var second = await _rig.ImportAsync("Two", "Artist", album: "Album", trackNo: 2);
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", first.TrackId)));
        var form = (await Editor().ReadAsync(first.TrackId))!;
        _rig.Playing.Play(second.TrackId);
        await _rig.Rewriter.PlanOwnerEditAsync(second.FileId, new TagEdit { DiscNumber = 2 }, default);
        await _rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE enrichment_item SET write_tags = 'not json'");
            c.Execute("UPDATE owner_edit SET edit_tags = 'not json'");
        });
        _rig.Playing.Release();

        var outcome = await Editor().SaveAlbumAsync(release, form.Tags with { Genre = "Rock" }, form.Tags);

        Assert.That((outcome.Changed, outcome.Failed), Is.EqualTo((2, 0)));
        Assert.That(new[] { first, second }.Select(f => _rig.TagsOf(PathOf(f.FileId)).Genres.SingleOrDefault()), Is.All.EqualTo("Rock"));
        await outcome.Undo.UndoAsync();
        Assert.That(new[] { first, second }.Select(f => _rig.TagsOf(PathOf(f.FileId)).Genres.Count), Is.All.Zero);
    }

    [Test]
    public async Task OldPicturesGoUnlessAWaitingEditNamesThem()
    {
        var (_, trackId, _) = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1);
        var release = _rig.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", trackId)));
        var form = (await Editor().ReadAsync(trackId))!;
        _rig.Playing.Play(trackId);
        await Editor().SaveAlbumAsync(release, form.Tags, form.Tags, OwnerTagEditor.PrepareCover(CoverFixtures.Image(700)));
        var folder = Path.Combine(_rig.Library.Root, "covers");
        var needed = Directory.EnumerateFiles(folder).Where(path => path.EndsWith(".jpg", StringComparison.Ordinal)).ToList();
        foreach (var letter in "abc")
        {
            File.WriteAllText(Path.Combine(folder, new string(letter, 64) + ".Front.pic"), "old");
        }

        foreach (var path in Directory.EnumerateFiles(folder))
        {
            File.SetLastWriteTimeUtc(path, _rig.Library.Time.GetUtcNow().UtcDateTime.AddDays(-1));
        }

        await Editor().SaveTrackAsync(trackId, form.Tags with { Genre = "Rock" }, form.Tags);

        Assert.That(needed, Has.Count.EqualTo(1));
        Assert.That(Directory.EnumerateFiles(folder), Is.EquivalentTo(needed));
    }

    [Test]
    public async Task ARefusedWriteWhoseTagsWerePutBackIsNotReportedAsSaved()
    {
        var (fileId, trackId, _) = await _rig.ImportAsync("One", "Artist", album: "Album", trackNo: 1);
        _rig.Playing.Play(trackId);
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { DiscNumber = 2 }, default);
        _rig.Playing.Release();
        var form = (await Editor().ReadAsync(trackId))!;
        _rig.Files.CopyFailure = new IOException("The volume is read-only");
        // The library has the former tags again, and the write of the edit that waited before fails in its own way.
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute(
            """
            CREATE TRIGGER refuse BEFORE UPDATE OF write_failures ON enrichment_item WHEN NEW.write_failures > 0 AND instr(NEW.write_tags, 'Two') = 0
            BEGIN SELECT RAISE(ABORT, 'refused'); END
            """));

        var outcome = await Editor().SaveTrackAsync(trackId, form.Tags with { Title = "Two" }, form.Tags);

        Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT title FROM recording")), Is.EqualTo("One"));
        Assert.That((outcome.Result, outcome.Changed), Is.EqualTo((OwnerTagResult.Failed, 0)));
    }

    [Test]
    public void APictureUsedAgainAfterItWasListedForCleaningStays()
    {
        var folder = Path.Combine(_rig.Library.Root, "covers");
        Directory.CreateDirectory(folder);
        var limit = DateTime.UtcNow.AddHours(-1);
        var (used, old) = (Path.Combine(folder, "used.jpg"), Path.Combine(folder, "old.jpg"));
        foreach (var path in new[] { used, old })
        {
            File.WriteAllBytes(path, [1]);
            File.SetLastWriteTimeUtc(path, limit.AddDays(-1));
        }

        SavedPictures.Store(used, [1], DateTime.UtcNow);
        SavedPictures.DeleteOld(used, limit);
        SavedPictures.DeleteOld(old, limit);

        Assert.That((File.Exists(used), File.Exists(old)), Is.EqualTo((true, false)));
    }

    /// <summary>
    /// A photo of a phone: the sensor stored it lying, and the note in it says to turn it a quarter clockwise.
    /// </summary>
    [Test]
    public void APhotoOfAPhoneBecomesAnUprightCover()
    {
        using var bitmap = new SkiaSharp.SKBitmap(80, 40);
        using (var canvas = new SkiaSharp.SKCanvas(bitmap))
        {
            canvas.Clear(SkiaSharp.SKColors.Blue);
            canvas.DrawRect(0, 0, 40, 40, new SkiaSharp.SKPaint { Color = SkiaSharp.SKColors.Red });
        }

        using var jpeg = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 95);
        byte[] exif = [0xFF, 0xE1, 0, 34, .. "Exif\0\0"u8, .. "MM\0*"u8, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0];
        var bytes = jpeg.ToArray();

        using var cover = SkiaSharp.SKBitmap.Decode(OwnerTagEditor.PrepareCover([.. bytes[..2], .. exif, .. bytes[2..]]));

        Assert.Multiple(() =>
        {
            Assert.That((cover.Width, cover.Height), Is.EqualTo((40, 80)));
            Assert.That(cover.GetPixel(20, 10).Red, Is.GreaterThan(200), "the left of the sensor is the top of the photo");
            Assert.That(cover.GetPixel(20, 70).Blue, Is.GreaterThan(200));
        });
    }


    private string PathOf(long fileId) => _rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", fileId)))!;

    private string? ArtistOf(long trackId) => _rig.Library.Read(c => c.Scalar<string>(
        """
        SELECT a.name FROM track t JOIN recording_artist ra ON ra.recording_id = t.recording_id AND ra.role = 'primary'
        JOIN artist a ON a.id = ra.artist_id WHERE t.id = @t ORDER BY ra.position LIMIT 1
        """, ("@t", trackId)));

    private string? TitleOf(long trackId) => _rig.Library.Read(c => c.Scalar<string>(
        "SELECT coalesce(t.title_override, r.title) FROM track t JOIN recording r ON r.id = t.recording_id WHERE t.id = @t", ("@t", trackId)));

    private static string Sha(string path) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    [Test]
    public async Task AFileInTheOwnersOwnFoldersStaysWhereItIsAndOneInItsPlaceByTheTemplateMoves()
    {
        AudioFiles.Tagged(_rig.Library.Lib("Разное", "track1.mp3"), "First", "Old Artist", "Album", trackNo: 1, year: 2001);
        AudioFiles.Tagged(_rig.Library.Lib("Old Artist", "2001 - Album", "02 - Second.mp3"), "Second", "Old Artist", "Album", trackNo: 2, year: 2001);
        await _rig.Library.ScanAsync();
        var tracks = _rig.Library.Read(c => c.Query("SELECT tf.track_id, f.id FROM track_file tf JOIN file f ON f.id = tf.file_id ORDER BY f.path = @p DESC",
            r => (Track: r.GetInt64(0), File: r.GetInt64(1)), ("@p", _rig.Library.Lib("Разное", "track1.mp3"))));
        var editor = Editor();

        foreach (var (track, _) in tracks)
        {
            var form = (await editor.ReadAsync(track))!;
            await editor.SaveTrackAsync(track, form.Tags with { Artist = "New Artist", AlbumArtist = "New Artist" }, form.Tags);
        }

        Assert.Multiple(() =>
        {
            Assert.That(PathOf(tracks[0].File), Is.EqualTo(_rig.Library.Lib("Разное", "track1.mp3")), "the owner put it there");
            Assert.That(_rig.TagsOf(PathOf(tracks[0].File)).Artists, Is.EqualTo(new[] { "New Artist" }));
            Assert.That(PathOf(tracks[1].File), Is.EqualTo(_rig.Library.Lib("New Artist", "2001 - Album", "02 - Second.mp3")));
        });
    }

    [Test]
    public async Task AFileTheOwnerTookOutOfThePlaceTheAppGaveItStaysWhereItIsNow()
    {
        var data = DataSafetyFixture.Over(_rig.Library);
        var published = await data.Publisher.PublishAsync(data.Share(data.Stage("Song", "Old Artist", "Album", 1)));
        var chosen = _rig.Library.Lib("Дорога", "любимая.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(chosen)!);
        File.Move(published.TargetPath!, chosen);
        await _rig.Library.ScanAsync();
        var editor = Editor();
        var form = (await editor.ReadAsync(published.TrackId!.Value))!;

        await editor.SaveTrackAsync(published.TrackId!.Value, form.Tags with { Title = "Better" }, form.Tags);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(chosen), Is.True);
            Assert.That(_rig.TagsOf(chosen).Title, Is.EqualTo("Better"));
        });
    }

    [Test]
    public async Task AFileOfTheOwnersFolderStaysThereAfterTheSameSongWasDownloaded()
    {
        var path = AudioFiles.Tagged(_rig.Library.Lib("Мои записи", "song.mp3"), "Song", "Old Artist", "Album", trackNo: 1);
        await _rig.Library.ScanAsync();
        var track = _rig.Library.Count("SELECT id FROM track");
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO provenance (file_id, source, fetched_at) SELECT id, 'download', 1 FROM file"));
        var editor = Editor();
        var form = (await editor.ReadAsync(track))!;

        await editor.SaveTrackAsync(track, form.Tags with { Title = "Better" }, form.Tags);

        Assert.That(File.Exists(path), Is.True);
        Assert.That(_rig.TagsOf(path).Title, Is.EqualTo("Better"));
    }

    [Test]
    public async Task ANewNameThatDiffersFromTheOwnOneOnlyInCaseKeepsTheFileWhereItIs()
    {
        AudioFiles.Tagged(_rig.Library.Lib("Artist", "Singles", "song.mp3"), "song", "Artist", comment: "first");
        var second = AudioFiles.Tagged(_rig.Library.Lib("Artist", "Singles", "Song (2).mp3"), "Song (2)", "Artist", comment: "second");
        await _rig.Library.ScanAsync();
        var track = (await _rig.Library.Queries.GetAllTracksAsync()).Single(t => t.PlayablePath == second).Id;
        var editor = Editor();
        var form = (await editor.ReadAsync(track))!;

        await editor.SaveTrackAsync(track, form.Tags with { Title = "song" }, form.Tags);

        Assert.That(File.Exists(second), Is.True, "On the storage of a phone the new name would be the file itself.");
        Assert.That(_rig.TagsOf(second).Title, Is.EqualTo("song"));
    }
}
