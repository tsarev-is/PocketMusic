using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The fixes of untidy names: the fingerprint first, then the safe rules, then an offer; the tags and the name of the file, what makes a fix wait,
/// and «Вернуть как было».
/// </summary>
public sealed class TidyFixesTests
{
    private MetadataRig _rig = null!;

    [SetUp]
    public async Task SetUp() => _rig = await MetadataRig.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private TidyFixes Fixes(bool analysisOn = true) => new(_rig.Library.Writer, _rig.Rewriter, _rig.Library.Tags, _rig.Services, _rig.Library.Time,
        _rig.Library.Log.For<TidyFixes>(), _rig.Client, new AnalysisStore(_rig.Library.Writer, _rig.Library.Time, _rig.Library.Events), analysisOn: () => analysisOn);

    private static OutboundIntent Intent => OutboundIntent.AutomaticEnrichment(() => true, wifiOnly: true);

    private Task<TidyStep> TidyAsync(long file) => Fixes().TidyAsync(file, Intent, default);

    // A file the scanner found, already analysed: AcoustID has nothing to say about it unless the test says otherwise.
    private async Task<(long File, long Track, string Path)> AddAsync(string fileName, string? title, string? artist, string? album = null, int? track = null,
        int? year = null, string folder = "Music", string? comment = null, ProvenanceSource source = ProvenanceSource.LocalScan, string basis = "plain.mp3",
        bool analysed = true)
    {
        var path = AudioFiles.Tagged(_rig.Library.Lib([.. folder.Split('/'), fileName]), title, artist, album, trackNo: track, year: year, comment: comment, basis: basis);
        var sniff = ContainerSniffer.Sniff(path);
        var tags = _rig.Library.Tags.Read(path, sniff);
        var facts = new FileFacts(path, new FileInfo(path).Length, new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds(), sniff, null);
        var outcome = await _rig.Library.Indexer.IndexAsync(facts, tags, Sha(path), new Provenance(source, null, null));
        if (analysed)
        {
            await SqlAsync("UPDATE file_analysis SET state = 'done', fingerprint = NULL WHERE file_id = @f", outcome.FileId);
        }

        return (outcome.FileId, outcome.TrackId!.Value, path);
    }

    // AcoustID recognized the file as «Karma Police», and the library learned the recording from it alone.
    private async Task RecognizedAsync(long file, string path)
    {
        _rig.Network.WithKarmaPolice(_rig.DurationOf(path));
        await _rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("""
                UPDATE file_analysis SET state = 'done', fingerprint = 'AQAA', acoustid_state = 'confirmed', identity_by_fingerprint = 1,
                    acoustid_recording_mbid = @m WHERE file_id = @f
                """, ("@m", MusicBrainzAnswers.KarmaPoliceRecording), ("@f", file));
            c.Execute("UPDATE recording SET mbid = @m WHERE id = (SELECT t.recording_id FROM track t JOIN track_file tf ON tf.track_id = t.id WHERE tf.file_id = @f)",
                ("@m", MusicBrainzAnswers.KarmaPoliceRecording), ("@f", file));
        });
    }

    private Task SqlAsync(string sql, long file) => _rig.Library.Writer.ExecuteAsync(c => c.Execute(sql, ("@f", file)));

    private string Sha(string path) => _rig.Files.ComputeSha256(path);

    private string PathOf(long file) => _rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", file)))!;

    private string? StateOf(long file) => _rig.Library.Read(c => c.Scalar<string>("SELECT state FROM tidy_name WHERE file_id = @f", ("@f", file)));

    private string? WriteOf(long file) => _rig.Library.Read(c => c.Scalar<string>("SELECT write_state FROM enrichment_item WHERE file_id = @f", ("@f", file)));

    private (string Title, string? Artist, string? Album, int? Number) ShownOf(long track) => _rig.Library.Read(c => c.Query(
        """
        SELECT coalesce(t.title_override, rec.title), (SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id
            WHERE ra.recording_id = rec.id AND ra.role = 'primary' AND a.kind <> 'unknown' ORDER BY ra.position LIMIT 1), r.title, t.track_no
        FROM track t JOIN recording rec ON rec.id = t.recording_id LEFT JOIN release r ON r.id = t.release_id WHERE t.id = @t
        """, r => (r.GetString(0), r.GetStringOrNull(1), r.GetStringOrNull(2), r.GetInt32OrNull(3)), ("@t", track)).Single());

    private IReadOnlyList<HealthItem> Items(HealthCategory category) => _rig.Library.Read(c => HealthQueries.Items(c, category, default));

    // The safe rules

    // A computer makes no fingerprints, and MusicBrainz answers nothing for hours: the names do not wait for them.
    [Test]
    public async Task WithoutTheAnalysisAndWithAServiceThatDoesNotAnswerTheSafeRulesWork()
    {
        var (file, track, _) = await AddAsync("a.mp3", "1.Kla$ x kraenkova - Черный гранит", "1.Kla$, kraenkova", analysed: false);
        await SqlAsync("UPDATE enrichment_item SET outcome = 'unavailable' WHERE file_id = @f", file);

        Assert.That(await Fixes(analysisOn: false).TidyAsync(file, Intent, default), Is.EqualTo(TidyStep.Fixed));
        Assert.That(ShownOf(track).Title, Is.EqualTo("Черный гранит"));
    }

    [Test]
    public async Task TheRulesPutTheCleanNamesIntoTheTagsAndTheNameOfTheFileAndUndoPutsBoth()
    {
        var (file, track, path) = await AddAsync("01_-_kino_-_pachka_sigaret_(zaycev.net).mp3", "01 - Кино - Пачка сигарет (zaycev.net)", "Кино", "Звезда по имени Солнце",
            track: 1, year: 1989);
        var before = _rig.TagsOf(path);

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));

        var tidy = PathOf(file);
        Assert.Multiple(() =>
        {
            Assert.That(ShownOf(track), Is.EqualTo(("Пачка сигарет", "Кино", "Звезда по имени Солнце", 1)));
            Assert.That(_rig.TagsOf(tidy).Title, Is.EqualTo("Пачка сигарет"));
            Assert.That(tidy, Is.EqualTo(_rig.Library.Lib("Music", "01 - Пачка сигарет.mp3")), "the file name of the downloads, in the folder the album is in");
            Assert.That(File.Exists(path), Is.False);
            Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT sha256 FROM file WHERE id = @f", ("@f", file))), Is.EqualTo(Sha(tidy)));
            Assert.That(_rig.Library.Count("SELECT count(*) FROM track"), Is.EqualTo(1));
            Assert.That(Items(HealthCategory.UntidyNames), Is.Empty);
            Assert.That(Items(HealthCategory.AutoFixed).Single(), Has.Property(nameof(HealthItem.BeforeTitle)).EqualTo("01 - Кино - Пачка сигарет (zaycev.net)"));
        });

        Assert.That(await Fixes().UndoAsync(file), Is.EqualTo(TidyUndoResult.Restored));

        Assert.Multiple(() =>
        {
            Assert.That(PathOf(file), Is.EqualTo(path), "the old name of the file");
            Assert.That(File.Exists(tidy), Is.False);
            Assert.That(_rig.TagsOf(path).Digest(), Is.EqualTo(before.Digest()), "every tag as it was");
            Assert.That(ShownOf(track).Title, Is.EqualTo("01 - Кино - Пачка сигарет (zaycev.net)"));
            Assert.That(Items(HealthCategory.AutoFixed), Is.Empty);
            Assert.That(Items(HealthCategory.UntidyNames), Is.Empty, "the owner wants the names as they were");
        });
        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Nothing), "and the next pass leaves them");
    }

    [TestCase("plain.mp3")]
    [TestCase("plain.flac")]
    [TestCase("plain.m4a")]
    [TestCase("plain.ogg")]
    [TestCase("plain.opus")]
    public async Task EveryWritableContainerIsFixedAndPutBack(string basis)
    {
        var (file, _, path) = await AddAsync("rip" + Path.GetExtension(basis), "Song [Official Video]", "Artist", "zaycev.net", comment: "Скачано с zaycev.net", basis: basis);
        var before = _rig.TagsOf(path);

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));

        var tags = _rig.TagsOf(PathOf(file));
        Assert.Multiple(() =>
        {
            Assert.That((tags.Title, tags.Album, tags.Comment), Is.EqualTo(("Song", (string?)null, (string?)null)));
            Assert.That(tags.DurationMs, Is.EqualTo(before.DurationMs), "the sound is whole");
        });

        Assert.That(await Fixes().UndoAsync(file), Is.EqualTo(TidyUndoResult.Restored));
        var back = _rig.TagsOf(path);
        Assert.That((back.Digest(), back.Comment), Is.EqualTo((before.Digest(), before.Comment)));
    }

    [Test]
    public async Task ASiteInTheCommentGoesWithoutTouchingTheNameOfTheFile()
    {
        var (file, _, path) = await AddAsync("my own name.mp3", "Song", "Artist", comment: "Любимая песня, скачано с zaycev.net");

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));

        Assert.Multiple(() =>
        {
            Assert.That(PathOf(file), Is.EqualTo(path));
            Assert.That(TagNoise.HasWatermark(_rig.TagsOf(path).Comment), Is.False);
            Assert.That(_rig.Library.Count("SELECT fact_watermark FROM file"), Is.Zero, "the library knows it");
        });

        Assert.That(await Fixes().UndoAsync(file), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(_rig.TagsOf(path).Comment, Is.EqualTo("Любимая песня, скачано с zaycev.net"));
    }

    [Test]
    public async Task TheNumberTakenOutOfATitleBecomesTheNumberOfTheTrack()
    {
        var (file, track, path) = await AddAsync("03 song.mp3", "03 - Song", "Artist", "Album");

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));

        Assert.Multiple(() =>
        {
            Assert.That(ShownOf(track), Is.EqualTo(("Song", "Artist", "Album", 3)), "the album keeps its order");
            Assert.That(_rig.TagsOf(PathOf(file)).TrackNumber, Is.EqualTo(3));
            Assert.That(Path.GetFileName(PathOf(file)), Is.EqualTo("03 - Song.mp3"));
        });

        Assert.That(await Fixes().UndoAsync(file), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(PathOf(file), Is.EqualTo(path));
        Assert.That(_rig.TagsOf(path).TrackNumber, Is.Null);
    }

    [Test]
    public async Task AWrongArtistMovesTheFileToTheFolderOfTheRightOne()
    {
        var (file, _, path) = await AddAsync("x.mp3", "Кино - Пачка сигарет", "Кино - Пачка сигарет");

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));
        Assert.That(PathOf(file), Is.EqualTo(_rig.Library.Lib("Кино", "Singles", "Пачка сигарет.mp3")));

        await Fixes().UndoAsync(file);
        Assert.That(PathOf(file), Is.EqualTo(path));
    }

    [Test]
    public async Task AJunkAlbumOfADownloadGoesFromTheLibraryToo()
    {
        var (file, track, _) = await AddAsync("x.mp3", "Song", "Artist", "YouTube", source: ProvenanceSource.Download);
        await SqlAsync("DELETE FROM enrichment_item WHERE file_id = @f", file);

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));
        Assert.That(ShownOf(track).Album, Is.EqualTo("Music"), "as any file without an album tag, by its folder");

        await Fixes().UndoAsync(file);
        Assert.That(ShownOf(track).Album, Is.EqualTo("YouTube"));
    }

    // Doubt and the owner

    // An album uploaded to SoundCloud track by track: «01. Change - live» was cut at its dash.
    [Test]
    public async Task ASongOfSoundCloudTakenForItsArtistGetsItsNamesAndItsFolderBackAndUndoPutsTheFormerOnes()
    {
        var (file, track, path) = await AddAsync("live.mp3", "live", "01. Change", album: "live", year: 2012, folder: "01. Change/2012 - live", source: ProvenanceSource.Download);
        await SqlAsync("UPDATE provenance SET source_id = 'SoundCloud:32666857', verification_json = '{\"account\":\"Aparatba\"}' WHERE file_id = @f", file);
        await SqlAsync("UPDATE enrichment_item SET outcome = 'not_found' WHERE file_id = @f", file);

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));

        Assert.That(ShownOf(track), Is.EqualTo(("Change - live", "Aparatba", "Change - live", (int?)null)));
        Assert.That(PathOf(file), Does.Contain("Aparatba").And.Not.Contain("01. Change"));
        Assert.That(File.Exists(path), Is.False);

        Assert.That(await Fixes().UndoAsync(file), Is.EqualTo(TidyUndoResult.Restored));
        var (title, artist, _, _) = ShownOf(track);
        Assert.That((title, artist), Is.EqualTo(("live", "01. Change")));
    }

    // A WebM has no tags: the names of a download are in the library only, and a fix of one of them must not lose the others.
    [TestCase("Leben")]
    [TestCase(null)]
    public async Task ATaglessDownloadKeepsItsOtherNamesInAFixAndGetsAllOfThemBackByItsUndo(string? album)
    {
        var path = AudioFiles.Copy("webm-opus.webm", _rig.Library.Lib(album is null ? "Singles" : "Somebody", "clip.webm"));
        var (file, track) = await DownloadedAsync(path, "Бамберг", "6. Schokk", album);
        await SqlAsync("UPDATE file_analysis SET state = 'done' WHERE file_id = @f", file);
        await SqlAsync("UPDATE provenance SET source_id = 'SoundCloud:1', verification_json = '{\"account\":\"Uploader\"}' WHERE file_id = @f", file);
        await SqlAsync("UPDATE enrichment_item SET outcome = 'not_found' WHERE file_id = @f", file);
        var before = ShownOf(track);
        Assert.That(before, Is.EqualTo(("Бамберг", "6. Schokk", album, (int?)null)));

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));
        Assert.That(ShownOf(track), Is.EqualTo(("Бамберг", "Schokk", album, (int?)null)));
        Assert.That(AlbumArtist(), Is.EqualTo(album is null ? null : "Schokk"));

        // Something touched the file: the scanner reads it again and finds no names in it.
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));
        await _rig.Library.ScanAsync();
        Assert.That(ShownOf(track), Is.EqualTo(("Бамберг", "Schokk", album, (int?)null)));

        Assert.That(await Fixes().UndoAsync(file), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(ShownOf(track), Is.EqualTo(before));
        Assert.That(AlbumArtist(), Is.EqualTo(album is null ? null : "6. Schokk"));

        string? AlbumArtist() => _rig.Library.Read(c => c.Scalar<string>("SELECT a.name FROM track t JOIN release r ON r.id = t.release_id JOIN artist a ON a.id = r.album_artist_id"));
    }

    private async Task<(long File, long Track)> DownloadedAsync(string path, string title, string artist, string? album)
    {
        var sniff = ContainerSniffer.Sniff(path);
        var facts = new FileFacts(path, new FileInfo(path).Length, new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds(), sniff, null);
        var tags = _rig.Library.Tags.Read(path, sniff) with { Title = title, Artists = [artist], Album = album };
        var outcome = await _rig.Library.Indexer.IndexAsync(facts, tags, Sha(path), new Provenance(ProvenanceSource.Download, null, null));
        return (outcome.FileId, outcome.TrackId!.Value);
    }

    [Test]
    public async Task WhatIsNotSureIsOnlyOfferedAndTheOwnerFixesIt()
    {
        var (file, track, path) = await AddAsync("x.mp3", "Someone - Song", null);

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Offered));
        var offer = Items(HealthCategory.UntidyNames).Single();
        Assert.That((offer.FixedTitle, offer.FixedArtist), Is.EqualTo(("Song", "Someone")));
        Assert.That(PathOf(file), Is.EqualTo(path));

        var result = await Fixes().FixAsync([file]);

        Assert.Multiple(() =>
        {
            Assert.That(result.Fixed, Is.EqualTo(1));
            Assert.That((ShownOf(track).Title, ShownOf(track).Artist), Is.EqualTo(("Song", "Someone")));
            Assert.That(Items(HealthCategory.AutoFixed), Is.Empty, "the owner did it, not the app");
        });

        await result.Undo.UndoAsync();
        Assert.That(PathOf(file), Is.EqualTo(path));
        Assert.That(_rig.TagsOf(path).Artists, Is.Empty);
    }

    [Test]
    public async Task AFileTheOwnerEditedOrKeptIsNeverChanged()
    {
        var edited = await AddAsync("a.mp3", "Song (Official Video)", "Artist");
        await SqlAsync("INSERT INTO enrichment_item (file_id, outcome, created_at, updated_at) VALUES (@f, 'kept', 0, 0)", edited.File);
        var kept = await AddAsync("b.mp3", "Other (Official Video)", "Artist");
        var undo = await Fixes().KeepAsync(kept.File);

        Assert.That(await TidyAsync(edited.File), Is.EqualTo(TidyStep.Nothing));
        Assert.That(await TidyAsync(kept.File), Is.EqualTo(TidyStep.Nothing));
        Assert.That(Items(HealthCategory.UntidyNames), Is.Empty);
        Assert.That((await Fixes().FixAsync([edited.File, kept.File])).Failed, Is.EqualTo(2));
        Assert.That((PathOf(edited.File), PathOf(kept.File)), Is.EqualTo((edited.Path, kept.Path)));

        await undo.UndoAsync();
        Assert.That(Items(HealthCategory.UntidyNames).Single().FileId, Is.EqualTo(kept.File));
    }

    [Test]
    public async Task NamesTheOwnerChangedAfterTheFixAreNotPutBack()
    {
        var (file, track, _) = await AddAsync("a.mp3", "Song (Official Video)", "Artist");
        await TidyAsync(file);
        var editor = new OwnerTagEditor(_rig.Library.Writer, _rig.Rewriter, _rig.Library.Tags, _rig.Files, _rig.Library.Storage,
            Path.Combine(_rig.Library.Root, "covers"), _rig.Library.Time, _rig.Library.Log.For<OwnerTagEditor>());
        var form = (await editor.ReadAsync(track))!;
        await editor.SaveTrackAsync(track, form.Tags with { Title = "My Title" }, form.Tags);

        Assert.That(await Fixes().UndoAsync(file), Is.EqualTo(TidyUndoResult.Changed));
        Assert.That(ShownOf(track).Title, Is.EqualTo("My Title"));
        Assert.That(Items(HealthCategory.AutoFixed), Is.Empty);
    }

    [Test]
    public async Task AcceptAllKeepsTheFixesAndEmptiesTheList()
    {
        var (file, track, _) = await AddAsync("a.mp3", "Song (Official Video)", "Artist");
        await TidyAsync(file);
        Assert.That(_rig.Library.Read(c => HealthQueries.Count(c, HealthCategory.AutoFixed, default)), Is.EqualTo(1));

        await Fixes().AcceptAllAsync();

        Assert.That(_rig.Library.Read(c => HealthQueries.Count(c, HealthCategory.AutoFixed, default)), Is.Zero);
        Assert.That(ShownOf(track).Title, Is.EqualTo("Song"));
        Assert.That(await Fixes().UndoAsync(file), Is.EqualTo(TidyUndoResult.Failed));
    }

    // The fingerprint

    [Test]
    public async Task TheFingerprintGivesTheNamesTheAlbumAndTheNumberToTheFileAndUndoTakesOutEverythingItBrought()
    {
        var (file, track, path) = await AddAsync("radiohead_-_karma_police_[HQ].mp3", "radiohead - karma police [HQ]", "Radiohead", "YouTube");
        await RecognizedAsync(file, path);
        var before = _rig.TagsOf(path);

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));

        var tidy = PathOf(file);
        var tags = _rig.TagsOf(tidy);
        Assert.Multiple(() =>
        {
            Assert.That(ShownOf(track), Is.EqualTo(("Karma Police", "Radiohead", "OK Computer", 6)));
            Assert.That((tags.Title, tags.Artists.Single(), tags.Album, tags.TrackNumber), Is.EqualTo(("Karma Police", "Radiohead", "OK Computer", (int?)6)),
                "AcoustID alone knew the recording, and the file has the names all the same");
            Assert.That(tags.RecordingMbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
            Assert.That(tidy, Is.EqualTo(_rig.Library.Lib("Radiohead", "1997 - OK Computer", "06 - Karma Police.mp3")), "the scheme of the downloads");
        });

        Assert.That(await Fixes().UndoAsync(file), Is.EqualTo(TidyUndoResult.Restored));

        Assert.Multiple(() =>
        {
            Assert.That(PathOf(file), Is.EqualTo(path));
            Assert.That(_rig.TagsOf(path).Digest(), Is.EqualTo(before.Digest()), "the identifiers of MusicBrainz are gone too");
            Assert.That(ShownOf(track), Is.EqualTo(("radiohead - karma police [HQ]", "Radiohead", "YouTube", (int?)null)));
            Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT rec.mbid FROM track t JOIN recording rec ON rec.id = t.recording_id WHERE t.id = @t", ("@t", track))),
                Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording), "what AcoustID heard stays known");
            Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT acoustid_state FROM file_analysis WHERE file_id = @f", ("@f", file))), Is.EqualTo("confirmed"),
                "the same sound is not measured again");
        });
    }

    [Test]
    public async Task ATrackOfARealAlbumKeepsItsAlbumAndItsNumber()
    {
        var (file, track, path) = await AddAsync("a.mp3", "Radiohead - Karma Police", "Radiohead", "Лучшее", track: 3);
        await AddAsync("b.mp3", "Creep", "Radiohead", "Лучшее", track: 4);
        await RecognizedAsync(file, path);

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));

        Assert.That(ShownOf(track), Is.EqualTo(("Karma Police", "Radiohead", "Лучшее", 3)));
        Assert.That(PathOf(file), Is.EqualTo(_rig.Library.Lib("Music", "03 - Karma Police.mp3")), "beside the other track of the album");
        Assert.That(_rig.Library.Count("SELECT count(DISTINCT release_id) FROM track"), Is.EqualTo(1));
    }

    [Test]
    public async Task NamesThatContradictTheTagsAreOfferedAndTheOwnerTakesThem()
    {
        var (file, track, path) = await AddAsync("a.mp3", "Совсем другая песня (Official Video)", "Кино");
        await RecognizedAsync(file, path);

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Offered));
        Assert.That(PathOf(file), Is.EqualTo(path));
        var offer = Items(HealthCategory.UntidyNames).Single();
        Assert.That((offer.FixedTitle, offer.FixedArtist), Is.EqualTo(("Karma Police", "Radiohead")));

        Assert.That((await Fixes().FixAsync([file])).Fixed, Is.EqualTo(1));
        Assert.That(ShownOf(track).Title, Is.EqualTo("Karma Police"));
        Assert.That(_rig.TagsOf(PathOf(file)).Artists, Is.EqualTo(new[] { "Radiohead" }));
    }

    // The names were found for other bytes: the library has read the new file since, and nobody listened to it.
    [Test]
    public async Task AnOfferIsNotForAnotherFileThatCameToThePath()
    {
        var (file, _, path) = await AddAsync("a.mp3", "Совсем другая песня (Official Video)", "Кино");
        await RecognizedAsync(file, path);
        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Offered));
        var bytes = File.ReadAllBytes(path);
        bytes[^200] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
        var changed = Sha(path);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = @s, size = @z, mtime = @m",
            ("@s", changed), ("@z", bytes.Length), ("@m", new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds())));

        Assert.That((await Fixes().FixAsync([file])).Fixed, Is.Zero);

        Assert.That((PathOf(file), Sha(path)), Is.EqualTo((path, changed)));
        Assert.That(StateOf(file), Is.Null, "the pass looks at it anew");
    }

    [Test]
    public async Task AcoustIdIsAskedFirstAndTheRulesComeOnlyAfterItDidNotKnow()
    {
        var (file, track, _) = await AddAsync("a.mp3", "Song (Official Video)", "Artist");
        await SqlAsync("UPDATE file_analysis SET fingerprint = 'AQAA', acoustid_state = 'none', lookup_requested = 0 WHERE file_id = @f", file);

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Waiting));
        Assert.Multiple(() =>
        {
            Assert.That(StateOf(file), Is.EqualTo("waiting"));
            Assert.That(_rig.Library.Count("SELECT lookup_requested FROM file_analysis"), Is.EqualTo(1), "AcoustID is asked about it");
            Assert.That(ShownOf(track).Title, Is.EqualTo("Song (Official Video)"));
            Assert.That(Items(HealthCategory.UntidyNames).Single().Note, Is.EqualTo(HealthNote.Recognizing));
        });

        await SqlAsync("UPDATE file_analysis SET acoustid_state = 'unrecognized' WHERE file_id = @f", file);
        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));
        Assert.That(ShownOf(track).Title, Is.EqualTo("Song"));
    }

    [Test]
    public async Task WithoutAnAnswerOfMusicBrainzTheFileWaitsForTheNextPass()
    {
        var (file, track, path) = await AddAsync("a.mp3", "Radiohead - Karma Police", "Radiohead");
        await RecognizedAsync(file, path);
        _rig.Network.Offline = true;

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Nothing));
        Assert.That(ShownOf(track).Title, Is.EqualTo("Radiohead - Karma Police"), "the rules do not go before the fingerprint");
    }

    // What makes a rename wait

    [Test]
    public async Task ATakenNameIsWaitedForWhileTheTagsAreAlreadyRight()
    {
        var other = await AddAsync("Song.mp3", "Song", "Artist");
        var (file, _, path) = await AddAsync("Song (Official Video).mp3", "Song (Official Video)", "Artist");

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));
        await _rig.Rewriter.RunWaitingAsync(default, () => true);

        Assert.Multiple(() =>
        {
            Assert.That(PathOf(file), Is.EqualTo(path), "no «Song (2)»: the file keeps its name");
            Assert.That(_rig.TagsOf(path).Title, Is.EqualTo("Song"));
            Assert.That(WriteOf(file), Is.EqualTo("pending"));
        });

        File.Delete(other.Path);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state = 'missing', missing_since = 1 WHERE id = @f", ("@f", other.File)));
        await _rig.Rewriter.RunWaitingAsync(default, () => true);

        Assert.Multiple(() =>
        {
            Assert.That(PathOf(file), Is.EqualTo(other.Path), "the name is free now");
            Assert.That(File.Exists(path), Is.False);
            Assert.That(WriteOf(file), Is.Null);
            Assert.That(_rig.TagsOf(other.Path).Title, Is.EqualTo("Song"));
        });

        Assert.That(await Fixes().UndoAsync(file), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(PathOf(file), Is.EqualTo(path));
        Assert.That(_rig.TagsOf(path).Title, Is.EqualTo("Song (Official Video)"));
    }

    [Test]
    public async Task UndoWhileTheNameIsWaitedForPutsBackTheTagsAndForgetsTheName()
    {
        await AddAsync("Song.mp3", "Song", "Artist");
        var (file, _, path) = await AddAsync("Song (Official Video).mp3", "Song (Official Video)", "Artist");
        await TidyAsync(file);

        Assert.That(await Fixes().UndoAsync(file), Is.EqualTo(TidyUndoResult.Restored));

        Assert.That((PathOf(file), _rig.TagsOf(path).Title, WriteOf(file)), Is.EqualTo((path, "Song (Official Video)", (string?)null)));
    }

    [Test]
    public async Task AnOwnersTitleWhileTheNameIsWaitedForNamesTheFile()
    {
        await AddAsync("Song.mp3", "Song", "Artist");
        var (file, track, _) = await AddAsync("Song (Official Video).mp3", "Song (Official Video)", "Artist");
        await TidyAsync(file);
        var editor = new OwnerTagEditor(_rig.Library.Writer, _rig.Rewriter, _rig.Library.Tags, _rig.Files, _rig.Library.Storage,
            Path.Combine(_rig.Library.Root, "covers"), _rig.Library.Time, _rig.Library.Log.For<OwnerTagEditor>());
        var form = (await editor.ReadAsync(track))!;

        await editor.SaveTrackAsync(track, form.Tags with { Title = "Other" }, form.Tags);

        Assert.That(PathOf(file), Is.EqualTo(_rig.Library.Lib("Music", "Other.mp3")));
        Assert.That(WriteOf(file), Is.Null);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AFileThatPlaysOrIsSentToAPeerIsLeftUntilThatEnds(bool plays)
    {
        var (file, track, path) = await AddAsync("a.mp3", "Song (Official Video)", "Artist");
        var sha = Sha(path);
        if (plays)
        {
            _rig.Playing.Play(track);
        }
        else
        {
            _rig.Uploads.Paths.Add(path);
        }

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));
        Assert.Multiple(() =>
        {
            Assert.That(ShownOf(track).Title, Is.EqualTo("Song"), "the library has the name at once");
            Assert.That(Sha(path), Is.EqualTo(sha), "the file is neither rewritten nor renamed");
            Assert.That(WriteOf(file), Is.EqualTo("pending"));
        });

        _rig.Playing.Release();
        _rig.Uploads.End();
        await _rig.Rewriter.RunWaitingAsync(default, () => true);
        Assert.That(PathOf(file), Is.EqualTo(_rig.Library.Lib("Music", "Song.mp3")));
        Assert.That(_rig.TagsOf(PathOf(file)).Title, Is.EqualTo("Song"));
    }

    [Test]
    public async Task UndoBeforeTheFileWasWrittenLeavesItsTagsAndItsName()
    {
        var (file, track, path) = await AddAsync("a.mp3", "Radiohead - Karma Police", "Radiohead");
        await RecognizedAsync(file, path);
        var before = _rig.TagsOf(path).Digest();
        _rig.Playing.Play(track);
        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));

        Assert.That(await Fixes().UndoAsync(file), Is.EqualTo(TidyUndoResult.Restored));
        _rig.Playing.Release();
        await _rig.Rewriter.RunWaitingAsync(default, () => true);

        Assert.That((PathOf(file), _rig.TagsOf(path).Digest(), WriteOf(file)), Is.EqualTo((path, before, (string?)null)));
        Assert.That(ShownOf(track).Title, Is.EqualTo("Radiohead - Karma Police"));
    }

    // The records that point to the file

    [Test]
    public async Task ThePlaylistAndItsFileFollowTheNewName()
    {
        var (file, track, path) = await AddAsync("a.mp3", "Song (Official Video)", "Artist");
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO playlist (id, name) VALUES (10, 'Test');
            INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (10, 0, @t);
            """, ("@t", track)));
        await _rig.Playlists.ExportAsync(_rig.Library.CollectionRoot);
        var exported = Path.Combine(_rig.Library.CollectionRoot, M3u8Exporter.FolderName, "Test.m3u8");
        Assert.That(await File.ReadAllTextAsync(exported), Does.Contain(Path.GetFileName(path)));

        await TidyAsync(file);
        Assert.That(await File.ReadAllTextAsync(exported), Does.Contain("/Song.mp3").And.Not.Contain("a.mp3"));
        Assert.That(_rig.Library.Count("SELECT track_id FROM playlist_item WHERE playlist_id = 10"), Is.EqualTo(track));
        Assert.That(_rig.Library.MediaIndex.Paths, Does.Contain(path).And.Contain(PathOf(file)), "the media index of the phone learns both names");

        await Fixes().UndoAsync(file);
        Assert.That(await File.ReadAllTextAsync(exported), Does.Contain("a.mp3"));
    }

    [TestCase("review")]
    [TestCase("pending")]
    public async Task AReplacementOnItsWayKeepsTheFileAsItIs(string state)
    {
        var (file, track, path) = await AddAsync("a.mp3", "Song (Official Video)", "Artist");
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO file_swap (track_id, kind, state, expected_file_id, expected_sha256, created_at) VALUES (@t, 'manual', @s, @f, @sha, 0)
            """, ("@t", track), ("@s", state), ("@f", file), ("@sha", Sha(path))));

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Nothing));
        Assert.That(ShownOf(track).Title, Is.EqualTo("Song (Official Video)"));

        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_swap SET state = 'cancelled'"));
        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed), "the next pass takes it");
    }

    [Test]
    public async Task AFinishedReplacementFollowsTheFileAndItsNewBytes()
    {
        var (file, track, path) = await AddAsync("a.mp3", "Song (Official Video)", "Artist");
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO file_swap (track_id, kind, state, expected_file_id, expected_sha256, new_file_id, new_sha256, previous_path, target_path, created_at)
            VALUES (@t, 'upgrade', 'done', 999, 'old', @f, @sha, '/gone.mp3', @p, 0)
            """, ("@t", track), ("@f", file), ("@sha", Sha(path)), ("@p", path)));

        await TidyAsync(file);

        var swap = _rig.Library.Read(c => c.Query("SELECT target_path, new_sha256 FROM file_swap WHERE displaced = 0", r => (r.GetString(0), r.GetString(1))).Single());
        Assert.That(swap, Is.EqualTo((PathOf(file), Sha(PathOf(file)))), "«Вернуть прежнюю» still knows the file it replaces");
    }

    [Test]
    public async Task ANameAPreviousCopyReservesIsNotTaken()
    {
        var (file, track, path) = await AddAsync("a.mp3", "Song (Official Video)", "Artist");
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO file_swap (track_id, kind, state, expected_file_id, expected_sha256, previous_path, created_at) VALUES (@t, 'upgrade', 'done', 999, 'old', @p, 0)
            """, ("@t", track), ("@p", _rig.Library.Lib("Music", "Song.mp3"))));

        await TidyAsync(file);

        Assert.That((PathOf(file), _rig.TagsOf(path).Title), Is.EqualTo((path, "Song")));
    }

    [TestCase(FileRewriter.CrashPlanned)]
    [TestCase(FileRewriter.CrashCopied)]
    [TestCase(FileRewriter.CrashSwapped)]
    [TestCase(FileRewriter.CrashRenamed)]
    [TestCase(FileRewriter.CrashIndexed)]
    public async Task AKillAtAnyStepOfAFixLeavesOneWholeFileThatCanBePutBack(string step)
    {
        var (file, _, path) = await AddAsync("a.mp3", "Song (Official Video)", "Artist");
        _rig.Build(new ThrowingCrashPoint(step));
        Assert.ThrowsAsync<SimulatedCrash>(() => TidyAsync(file));

        _rig.Build(null);
        await _rig.Rewriter.RecoverAsync(default);
        await _rig.Rewriter.RunWaitingAsync(default, () => true);

        var tidy = _rig.Library.Lib("Music", "Song.mp3");
        Assert.That(Directory.EnumerateFiles(_rig.Library.LibraryRoot, "*", SearchOption.AllDirectories), Is.EqualTo(new[] { tidy }));
        Assert.That((PathOf(file), _rig.TagsOf(tidy).Title), Is.EqualTo((tidy, "Song")));
        Assert.That(await Fixes().UndoAsync(file), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That((PathOf(file), _rig.TagsOf(path).Title), Is.EqualTo((path, "Song (Official Video)")));
    }

    [Test]
    public async Task AContainerWithoutTagsIsFixedInTheLibraryOnly()
    {
        var path = AudioFiles.Copy("webm-opus.webm", _rig.Library.Lib("Music", "Artist_-_Song.webm"));
        await _rig.Library.ScanAsync();
        var (track, file) = _rig.Library.Read(c => c.Query("SELECT track_id, file_id FROM track_file", r => (r.GetInt64(0), r.GetInt64(1))).Single());
        await SqlAsync("UPDATE file_analysis SET state = 'done' WHERE file_id = @f", file);
        var shown = ShownOf(track);
        var sha = Sha(path);

        var result = await Fixes().FixAsync([file]);

        Assert.That((result.Fixed, Sha(path), PathOf(file)), Is.EqualTo((1, sha, path)));
        Assert.That(ShownOf(track), Is.Not.EqualTo(shown));
        await result.Undo.UndoAsync();
        Assert.That(ShownOf(track), Is.EqualTo(shown));
    }
}
