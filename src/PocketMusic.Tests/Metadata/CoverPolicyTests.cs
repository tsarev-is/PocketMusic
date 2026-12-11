using System.Net;
using System.Security.Cryptography;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;
using SkiaSharp;

namespace PocketMusic.Tests.Metadata;

public sealed class CoverPolicyTests
{
    internal const string Release = MusicBrainzAnswers.OkComputerRelease;
    internal const string Group = MusicBrainzAnswers.OkComputerGroup;

    internal static void Image(MetadataRig rig, string path, byte[] bytes) =>
        rig.Network.Route(FakeWeb.Path(path), _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });

    internal static async Task<long> AlbumAsync(MetadataRig rig, string title = "Song", string album = "Album",
        string? mbid = Release, string? group = Group, byte[]? picture = null)
    {
        var track = await rig.ImportAsync(title, "Artist", album, subfolder: album, picture: picture);
        var id = (await rig.CoverPolicy.ReleaseOfAsync(track.TrackId, default))!.Value;
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            if (group is not null)
                c.Execute("INSERT OR IGNORE INTO release_group(mbid,title) VALUES (@g,@a)", ("@g", group), ("@a", album));
            c.Execute("UPDATE release SET mbid=@m, release_group_id=(SELECT id FROM release_group WHERE mbid=@g) WHERE id=@id",
                ("@m", mbid), ("@g", group), ("@id", id));
        });
        return id;
    }

    private static CoverAlbum Read(MetadataRig rig, long id) => rig.Library.Read(c => CoverAlbum.Read(c, id))!;

    [Test]
    public async Task NegativeCacheIsPerSizeAndKeepsContentHash()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var id = await AlbumAsync(rig);
        var image = CoverFixtures.Image(500);
        Image(rig, $"/release/{Release}/front-500", image);

        await rig.CoverPolicy.RefreshAsync([id]);

        var album = Read(rig, id);
        Assert.That(rig.Network.Requests.Select(r => r.Uri.AbsolutePath),
            Is.EqualTo(new[] { $"/release/{Release}/front-1200", $"/release/{Release}/front-500" }));
        Assert.That(album, Has.Property(nameof(CoverAlbum.Small)).True);
        Assert.That(album.RequestedSize, Is.EqualTo(500));
        Assert.That(album.Sha256, Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(image))));
        Assert.That((await rig.Cache.TryGetAsync("caa", Release + ":1200"))?.Payload, Is.EqualTo("none"));
        Assert.That((await rig.Cache.TryGetAsync("caa", Release + ":500"))?.Payload, Does.StartWith(album.Sha256 + ":"));
    }

    [Test]
    public async Task ArchiveAloneCanSupply250AndBothSwitchesDetermineAvailability()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        await rig.Services.SetCoverFromSourcesAsync(false);
        var id = await AlbumAsync(rig);
        Image(rig, $"/release/{Release}/front-250", CoverFixtures.Image(250));

        await rig.CoverPolicy.RefreshAsync();
        var album = Read(rig, id);
        Assert.That(album.Small, Is.True);
        Assert.That(album.Side, Is.EqualTo(250));
        Assert.That(rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(
            new[] { $"/release/{Release}/front-1200", $"/release/{Release}/front-500", $"/release/{Release}/front-250" }));
        Assert.That(await rig.CoverPolicy.CountsAsync(), Is.EqualTo(new CoverCounts(0, 1)));
        rig.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);
        Assert.That(rig.CoverPolicy.Enabled, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ReleaseGroupIsAutomaticOnlyWithoutAKnownEdition(bool known)
    {
        await using var rig = await MetadataRig.CreateAsync();
        var id = await AlbumAsync(rig, mbid: known ? Release : null);
        Image(rig, $"/release-group/{Group}/front-1200", CoverFixtures.Image(1200));

        await rig.CoverPolicy.RefreshAsync([id]);
        if (known)
        {
            Assert.That(Read(rig, id).Sha256, Is.Null);
            Assert.That(rig.Network.Requests[^1].Uri.AbsolutePath, Is.EqualTo($"/release-group/{Group}/front-1200"));
            Assert.That((await rig.CoverPolicy.DetailsAsync(id)).CanUseOtherEdition, Is.True);
            Assert.That(await rig.CoverPolicy.UseOtherEditionAsync(id), Is.EqualTo(AlbumCoverActionResult.Applied));
        }

        Assert.That(Read(rig, id).Provider, Is.EqualTo("caa-group"));
        Assert.That((await rig.CoverPolicy.DetailsAsync(id)).OtherEdition, Is.True);
    }

    [Test]
    public async Task EnrichmentPortionReplacesOwnSmallCoverAndPreservesAudioAndOwnerFolderCover()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var id = await AlbumAsync(rig);
        var owned = await AlbumAsync(rig, album: "Owned", mbid: Guid.NewGuid().ToString("D"));
        var ownerPath = Path.Combine(Path.GetDirectoryName(Read(rig, owned).Tracks.Single().Path)!, "folder.jpg");
        File.WriteAllBytes(ownerPath, CoverFixtures.Image(300));
        var ownerHash = rig.Files.ComputeSha256(ownerPath);
        var path = Read(rig, id).Tracks.Single().Path;
        var audioHash = rig.Files.ComputeSha256(path);

        Image(rig, $"/release/{Release}/front-500", CoverFixtures.Image(500));
        await rig.CoverPolicy.RefreshAsync([id]);
        var old = Read(rig, id);
        Assert.That(old.FolderFile, Is.Not.Null);
        Assert.That(rig.Files.ComputeSha256(old.FolderFile!), Is.EqualTo(old.Sha256));

        Image(rig, $"/release/{Release}/front-1200", CoverFixtures.Image(1200));
        rig.Library.Time.Advance(TimeSpan.FromDays(31));
        var work = new CoverRefreshWork(rig.CoverPolicy);
        foreach (var release in await work.NextAsync(null, 50, default))
            await work.ProcessAsync(release, default);

        var upgraded = Read(rig, id);
        Assert.That(upgraded.Side, Is.EqualTo(1200));
        Assert.That(upgraded.Small, Is.False);
        Assert.That(upgraded.FolderFile, Is.EqualTo(old.FolderFile));
        Assert.That(rig.Files.ComputeSha256(upgraded.FolderFile!), Is.EqualTo(upgraded.Sha256));
        Assert.That(File.Exists(old.SourcePath), Is.False);
        Assert.That(rig.Files.ComputeSha256(path), Is.EqualTo(audioHash));
        Assert.That(rig.Files.ComputeSha256(ownerPath), Is.EqualTo(ownerHash));
        Assert.That(rig.Network.CoverArtCalls, Is.EqualTo(3), "two initial sizes, then only 1200");

        var playback = new LibraryPlaybackCatalogue(rig.Library.Database, rig.Library.Storage, rig.Library.Scanner, rig.Files);
        var track = upgraded.Tracks.Single().Id;
        Assert.That(playback.GetTracks([track])[track].ArtworkHash, Is.EqualTo(upgraded.Sha256));
    }

    [Test]
    public async Task KnownEditionEnrichmentUsesCoverOnlyPathAndReplacesItsSmallCover()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var id = await AlbumAsync(rig);
        Image(rig, $"/release/{Release}/front-500", CoverFixtures.Image(500));
        await rig.CoverPolicy.RefreshAsync([id]);
        var old = Read(rig, id);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE enrichment_item SET known_release_mbid=@mbid, cover_pending=1, outcome='pending'", ("@mbid", Release)));
        var file = rig.Library.Read(c => c.Scalar<long>("SELECT id FROM file"));
        var sha = rig.Files.ComputeSha256(old.Tracks.Single().Path);

        rig.Library.Time.Advance(TimeSpan.FromDays(31));
        Image(rig, $"/release/{Release}/front-1200", CoverFixtures.Image(1200));
        await rig.Engine.EnrichAsync(file, default);

        var upgraded = Read(rig, id);
        Assert.That(upgraded.Side, Is.EqualTo(1200));
        Assert.That(rig.Files.ComputeSha256(upgraded.Tracks.Single().Path), Is.EqualTo(sha));
        Assert.That(rig.Network.MusicBrainzCalls, Is.Zero);
    }

    [Test]
    public async Task FolderCopyRecoversAfterRenameAndCanChangeImageFormat()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var id = await AlbumAsync(rig);
        rig.Files.AfterMove = (_, target) =>
        {
            if (Path.GetFileName(target) == "cover.jpg")
                throw new DataSafety.SimulatedCrash("cover-copied");
        };
        Image(rig, $"/release/{Release}/front-500", CoverFixtures.Image(500));
        Assert.ThrowsAsync<DataSafety.SimulatedCrash>(() => rig.CoverPolicy.RefreshAsync([id]));
        var interrupted = Read(rig, id);
        Assert.That(interrupted.CopyTarget, Is.Not.Null);
        Assert.That(interrupted.FolderFile, Is.Null);
        Assert.That(rig.Files.ComputeSha256(interrupted.CopyTarget!), Is.EqualTo(interrupted.Sha256));
        rig.Files.AfterMove = null;

        await rig.CoverPolicy.PrepareRefreshAsync(default);

        var repaired = Read(rig, id);
        Assert.That(repaired.CopyTarget, Is.Null);
        Assert.That(repaired.FolderFile, Is.EqualTo(interrupted.CopyTarget));
        Assert.That(repaired.FolderSha256, Is.EqualTo(repaired.Sha256));

        rig.Library.Time.Advance(TimeSpan.FromDays(31));
        Image(rig, $"/release/{Release}/front-1200", CoverFixtures.Image(1200, format: SKEncodedImageFormat.Png));
        await rig.CoverPolicy.RefreshAsync([id]);

        var upgraded = Read(rig, id);
        Assert.That(File.Exists(repaired.FolderFile!), Is.False);
        Assert.That(Path.GetFileName(upgraded.FolderFile), Is.EqualTo("cover.png"));
        Assert.That(upgraded.FolderSha256, Is.EqualTo(upgraded.Sha256));
    }

    [Test]
    public async Task WebmFolderGetsArtworkWithoutChangingTheContainer()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var folder = Directory.CreateDirectory(rig.Library.Lib("WebM")).FullName;
        var path = Path.Combine(folder, "Song.webm");
        File.Copy(Library.AudioFiles.Fixture("webm-opus.webm"), path);
        var sniff = rig.Library.Tags.Sniff(path);
        var tags = rig.Library.Tags.Read(path, sniff) with { Album = "WebM", Artists = ["Artist"], AlbumArtist = "Artist", ReleaseMbid = Release };
        await rig.Library.Writer.ExecuteAsync(c => LibraryIndexer.Index(c,
            new IndexRequest(new FileFacts(path, new FileInfo(path).Length, 0, sniff), tags, null, Provenance.LocalScan),
            rig.Library.Time.GetUtcNow().ToUnixTimeMilliseconds()));
        var id = rig.Library.Read(c => c.Scalar<long>("SELECT id FROM release WHERE mbid=@id", ("@id", Release)));
        var audio = rig.Files.ComputeSha256(path);

        Image(rig, $"/release/{Release}/front-1200", CoverFixtures.Image(1200));
        await rig.CoverPolicy.RefreshAsync([id]);

        Assert.That(Read(rig, id).Side, Is.EqualTo(1200));
        Assert.That(rig.Files.ComputeSha256(path), Is.EqualTo(audio));
        Assert.That(rig.Library.Tags.Read(path, sniff).ReleaseMbid, Is.Null);
    }

    [Test]
    public async Task ChangedFolderCopyIsDisplayedAsOwnerArtworkEvenBeforeTheScannerSeesIt()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var id = await AlbumAsync(rig);
        Image(rig, $"/release/{Release}/front-500", CoverFixtures.Image(500));
        await rig.CoverPolicy.RefreshAsync([id]);
        var first = Read(rig, id);
        var replacement = CoverFixtures.Image(300, rotated: true);
        File.WriteAllBytes(first.FolderFile!, replacement);

        rig.Library.Time.Advance(TimeSpan.FromDays(31));
        Image(rig, $"/release/{Release}/front-1200", CoverFixtures.Image(1200));
        await rig.CoverPolicy.RefreshAsync([id]);

        Assert.That(rig.Network.CoverArtCalls, Is.EqualTo(2));
        Assert.That(File.ReadAllBytes(first.FolderFile!), Is.EqualTo(replacement));
        var owner = Read(rig, id);
        Assert.That(owner.Managed, Is.False);
        Assert.That(owner.Provider, Is.EqualTo("folder"));
        Assert.That(owner.Sha256, Is.EqualTo(CoverImageFacts.ContentHash(replacement)));
        Assert.That((await rig.CoverPolicy.DetailsAsync(id)).OtherEdition, Is.False);
    }

    [Test]
    public async Task AppFolderCopyDoesNotBecomeOwnerArtworkForAnotherReleaseInTheFolder()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var first = await AlbumAsync(rig, album: "Shared");
        var siblingTrack = await rig.ImportAsync("Sibling", "Artist", "Other release", subfolder: "Shared");
        var sibling = (await rig.CoverPolicy.ReleaseOfAsync(siblingTrack.TrackId, default))!.Value;
        var siblingMbid = Guid.NewGuid().ToString("D");
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE release SET mbid=@mbid WHERE id=@id",
            ("@mbid", siblingMbid), ("@id", sibling)));
        Image(rig, $"/release/{Release}/front-1200", CoverFixtures.Image(1200));

        await rig.CoverPolicy.RefreshAsync([first]);
        var file = Read(rig, first).FolderFile!;
        var hash = rig.Files.ComputeSha256(file);
        Assert.That(Read(rig, sibling).Provider, Is.Null);
        Assert.That(Read(rig, sibling).Sha256, Is.Null);

        Image(rig, $"/release/{siblingMbid}/front-1200", CoverFixtures.Image(1200, rotated: true));
        await rig.CoverPolicy.RefreshAsync([sibling]);

        Assert.That(Read(rig, sibling).Managed, Is.True);
        Assert.That(Read(rig, sibling).FolderFile, Is.Null);
        Assert.That(Read(rig, sibling).Sha256, Is.Not.EqualTo(hash));
        Assert.That(rig.Files.ComputeSha256(file), Is.EqualTo(hash));
    }

    [Test]
    public async Task AutomaticCoverWaitsWhenPlaybackStartsAfterTheBatchSelectedIt()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        var album = await AlbumAsync(rig, mbid: null, group: null);
        var work = new CoverRefreshWork(rig.CoverPolicy, rig.Playing);
        await work.PrepareAsync(default);
        Assert.That(await work.NextAsync(null, 50, default), Does.Contain(album));

        var track = Read(rig, album).Tracks.Single().Id;
        rig.Playing.Play(track);
        await work.ProcessAsync(album, default);

        Assert.That(rig.Network.Requests, Is.Empty);
        Assert.That(await work.NextAsync(null, 50, default), Is.Empty);
        Assert.That(Read(rig, album).Sha256, Is.Null);

        rig.Playing.Pause();
        Assert.That(await work.NextAsync(null, 50, default), Does.Contain(album));
        await work.ProcessAsync(album, default);
        Assert.That(rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(new[] { "/youtubei/v1/search" }));
    }

    [Test]
    public async Task UndersizedFront1200IsMarkedSmallAndCanBeRefreshed()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var album = await AlbumAsync(rig);
        var bytes = CoverFixtures.Image(292);
        rig.Network.Route(FakeWeb.Path($"/release/{Release}/front-1200"), _ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        await rig.CoverPolicy.RefreshAsync([album]);
        Assert.That(await rig.CoverPolicy.CountsAsync(), Is.EqualTo(new CoverCounts(0, 1)));
        Assert.That(Read(rig, album).RequestedSize, Is.EqualTo(1200));

        bytes = CoverFixtures.Image(1200);
        rig.Library.Time.Advance(rig.Tuning.MissingCoverTtl + TimeSpan.FromSeconds(1));
        await rig.CoverPolicy.RefreshAsync([album]);

        Assert.That(Read(rig, album).Side, Is.EqualTo(1200));
        Assert.That(await rig.CoverPolicy.CountsAsync(), Is.EqualTo(new CoverCounts(0, 0)));
    }

    [Test]
    public async Task ExplicitReplacementGetsTheLargestMatchAndKeepsTheOwnerFile()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var album = await AlbumAsync(rig, mbid: null);
        var path = Path.Combine(Path.GetDirectoryName(Read(rig, album).Tracks.Single().Path)!, "folder.jpg");
        var owner = CoverFixtures.Image(200);
        File.WriteAllBytes(path, owner);
        await rig.Library.Writer.ExecuteAsync(c => LibraryIndexer.AttachFolderArtwork(c, Path.GetDirectoryName(path)!,
            new FolderArtwork(path, new ArtworkFacts(CoverImageFacts.ContentHash(owner), "image/jpeg", 200, 200))));
        Image(rig, $"/release-group/{Group}/front-250", CoverFixtures.Image(250));
        await rig.Covers.GetGroupFrontAsync(Group, OutboundIntent.ArtistDiscography, default);
        Image(rig, $"/release-group/{Group}/front-1200", CoverFixtures.Image(1200));

        Assert.That((await rig.CoverPolicy.DetailsAsync(album)).CanReplaceWithLarger, Is.True);
        Assert.That(rig.Network.CoverArtCalls, Is.EqualTo(1));
        Assert.That(await rig.CoverPolicy.ReplaceWithLargerAsync(album), Is.EqualTo(AlbumCoverActionResult.Applied));
        Assert.That(Read(rig, album).Side, Is.EqualTo(1200));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(owner));
        Assert.That(await rig.CoverPolicy.CountsAsync(), Is.EqualTo(new CoverCounts(0, 0)));
    }

    [Test]
    public async Task KnownEditionCanTakeTheCachedGroupCoverOffline()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var album = await AlbumAsync(rig);
        Image(rig, $"/release-group/{Group}/front-250", CoverFixtures.Image(250));
        await rig.Covers.GetGroupFrontAsync(Group, OutboundIntent.ArtistDiscography, default);
        var requests = rig.Network.CoverArtCalls;
        rig.Network.Offline = true;

        Assert.That((await rig.CoverPolicy.DetailsAsync(album)).CanUseOtherEdition, Is.True);
        Assert.That(await rig.CoverPolicy.UseOtherEditionAsync(album), Is.EqualTo(AlbumCoverActionResult.Applied));
        Assert.That((await rig.CoverPolicy.DetailsAsync(album)).OtherEdition, Is.True);
        Assert.That(rig.Network.CoverArtCalls, Is.EqualTo(requests));
    }

    [Test]
    public async Task EqualDimensionsAndPictureWithoutIdentityCannotReplaceArtwork()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var id = await AlbumAsync(rig);
        Image(rig, $"/release/{Release}/front-1200", CoverFixtures.Image(1200));
        await rig.CoverPolicy.RefreshAsync([id]);
        var first = Read(rig, id);
        var path = Path.Combine(rig.Library.Root, "new.jpg");
        File.WriteAllBytes(path, CoverFixtures.Image(1200, rotated: true));
        var publisher = new AlbumCoverPublisher(rig.Library.Writer, rig.Files, rig.Library.Thumbnails, rig.Library.Events,
            rig.Library.Log.For<AlbumCoverPublisher>());
        var candidate = publisher.ReadImage(path, 1)!;
        Assert.That(await publisher.PublishManagedAsync(id, new("caa", Release, 1200, path, candidate), first.Sha256, default), Is.False);
        Assert.That(Read(rig, id).Sha256, Is.EqualTo(first.Sha256));

        var unrelated = await AlbumAsync(rig, album: "Unrelated", mbid: null, group: null);
        Assert.That(await publisher.PublishManagedAsync(unrelated, new("caa", Release, 1200, path, candidate), null, default), Is.False);
        await rig.CoverPolicy.RefreshAsync([unrelated]);
        Assert.That(Read(rig, unrelated).Sha256, Is.Null);
        Assert.That(rig.Network.CoverArtCalls, Is.EqualTo(1));
    }

    [Test]
    public void ImagesAreCheckedByBytesAspectRatioLimitAndMinimumSide()
    {
        Assert.That(CoverImageFacts.Read(CoverFixtures.Image(1280, 720), 600), Is.Null);
        Assert.That(CoverImageFacts.Read(CoverFixtures.Image(300), 600), Is.Null);
        Assert.That(CoverImageFacts.Read(new byte[18 * 1024 * 1024], 1), Is.Null);
        var png = CoverFixtures.Image(600, 615, SKEncodedImageFormat.Png);
        Assert.That(CoverImageFacts.Read(png, 600)?.Mime, Is.EqualTo("image/png"));
        Assert.That(CoverImageFacts.Read(CoverFixtures.Image(650, 625), 600), Is.Null);
        Assert.That(CoverImageFacts.Read(CoverFixtures.Image(600, format: SKEncodedImageFormat.Webp), 600)?.Mime, Is.EqualTo("image/webp"));
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 8000);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 8000);
        Assert.That(CoverImageFacts.Read(png, 1), Is.Null);
    }

    [TestCase(500)]
    [TestCase(447)]
    public async Task CountsRecognizeOnlyLegacyCoverWithMatchingBytesImmediatelyAfterUpgrade(int legacyHeight)
    {
        await using var rig = await MetadataRig.CreateAsync();
        const int legacy = 1, owner = 2, embedded = 3;
        var original = new LibraryDatabase(Path.Combine(rig.Library.Root, "v20.db"));
        var image = CoverFixtures.Image(500, legacyHeight);
        Directory.CreateDirectory(rig.CoversFolder);
        var cached = Path.Combine(rig.CoversFolder, Release + ".jpg");
        File.WriteAllBytes(cached, image);
        using (var seed = original.OpenConnection())
        {
            // Build the schema that shipped immediately before this change and seed it using its own tables.
            var old = new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 20));
            await old.ApplyAsync(seed, CancellationToken.None);
            seed.Execute("INSERT INTO artist (id,name,name_norm,sort_name) VALUES (1,'Artist','artist','artist')");
            foreach (var id in new[] { legacy, owner, embedded })
            {
                var root = Path.Combine(rig.Library.Root, "Album-" + id);
                Directory.CreateDirectory(root);
                var track = Path.Combine(root, "track.mp3");
                var artwork = Path.Combine(root, id == embedded ? "track.mp3" : "cover.jpg");
                var size = id == legacy ? 500 : 300 + id;
                var bytes = id == legacy ? image : CoverFixtures.Image(size);
                File.WriteAllBytes(artwork, bytes);
                seed.Execute("""
                    INSERT INTO artwork (id,sha256,source_kind,source_path,width,height,mime)
                        VALUES (@id,@sha,@kind,@art,@size,@height,'image/jpeg');
                    INSERT INTO release (id,mbid,title,title_norm,album_artist_id,artwork_id,created_at)
                        VALUES (@id,@mbid,@name,@name,1,@id,0);
                    INSERT INTO recording (id,title) VALUES (@id,'Song');
                    INSERT INTO track (id,recording_id,release_id,title_norm,added_at) VALUES (@id,@id,@id,'song',0);
                    INSERT INTO file (id,path,size,mtime,container,codec,tags_read_at,artwork_id,folder_artwork_id)
                        VALUES (@id,@file,100,0,'mp3','mp3',0,@embedded,@folder);
                    INSERT INTO track_file (track_id,file_id,is_primary) VALUES (@id,@id,1);
                    """, ("@id", id), ("@sha", CoverImageFacts.ContentHash(bytes)), ("@kind", id == embedded ? "embedded" : "folder"),
                    ("@art", artwork), ("@size", size), ("@height", id == legacy ? legacyHeight : size), ("@mbid", id == legacy ? Release : Guid.NewGuid().ToString("D")),
                    ("@name", "Album-" + id), ("@file", track), ("@embedded", id == embedded ? id : null),
                    ("@folder", id != embedded ? id : null));
            }
        }

        Assert.That(original.Read(MigrationRunner.GetVersion), Is.EqualTo(20));
        var path = Path.Combine(rig.Library.Root, "v20-copy.db");
        using (var saved = original.OpenConnection())
            saved.Execute("VACUUM INTO @path", ("@path", path));
        var database = new LibraryDatabase(path);
        await using var writer = new LibraryDbWriter(database, rig.Library.Log.For<LibraryDbWriter>());
        var migrations = new MigrationRunner();
        await writer.MigrateAsync(migrations);
        var publisher = new AlbumCoverPublisher(writer, rig.Files, rig.Library.Thumbnails, rig.Library.Events, rig.Library.Log.For<AlbumCoverPublisher>());
        var policy = new CoverPolicy(writer, rig.Covers, publisher, rig.Services, rig.Files, rig.Library.Log.For<CoverPolicy>());

        Assert.That(await policy.CountsAsync(), Is.EqualTo(new CoverCounts(0, 1)));
        File.Delete(cached);
        await policy.ClassifyLegacyAsync(default);

        Assert.Multiple(() =>
        {
            var classified = database.Read(c => CoverAlbum.Read(c, legacy))!;
            Assert.That(database.Read(MigrationRunner.GetVersion), Is.EqualTo(migrations.LatestVersion));
            Assert.That(classified.Managed && classified.Small, Is.True);
            Assert.That(Path.GetDirectoryName(classified.SourcePath), Is.EqualTo(Path.Combine(rig.Library.Root, "cover-assets")));
            Assert.That(File.ReadAllBytes(classified.SourcePath!), Is.EqualTo(image));
            Assert.That(database.Read(c => CoverAlbum.Read(c, owner)), Has.Property(nameof(CoverAlbum.Managed)).False);
            Assert.That(database.Read(c => CoverAlbum.Read(c, owner)), Has.Property(nameof(CoverAlbum.RequestedSize)).EqualTo(0));
            Assert.That(database.Read(c => CoverAlbum.Read(c, embedded)), Has.Property(nameof(CoverAlbum.Provider)).EqualTo("embedded"));
            Assert.That(database.Read(TableClasses.FindUnclassified), Is.Empty);
            Assert.That(TableClasses.Classify("cover_origin"), Is.EqualTo(TableClass.Open));
        });
    }

    [TestCase(400, false)]
    [TestCase(1200, true)]
    public async Task VerifiedSoulseekFolderUsesTheSourceSizeFloor(int size, bool accepted)
    {
        await using var rig = await MetadataRig.CreateAsync();
        var id = await AlbumAsync(rig, mbid: null, group: null);
        var image = CoverFixtures.Image(size);
        var path = Path.Combine(rig.Library.Root, "souls-cover.jpg");
        File.WriteAllBytes(path, image);
        var publisher = new AlbumCoverPublisher(rig.Library.Writer, rig.Files, rig.Library.Thumbnails, rig.Library.Events,
            rig.Library.Log.For<AlbumCoverPublisher>());
        var published = await publisher.PublishFolderAsync([new("cover.jpg", path, image.Length)], Read(rig, id).Tracks.Select(t => t.Id).ToArray());
        Assert.That(published, Is.EqualTo(accepted ? 1 : 0));
        Assert.That(Read(rig, id).Managed, Is.EqualTo(accepted));
    }

    [Test]
    public async Task PreparingRefreshRemovesUnusedAssetsAndAbandonedDownloads()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        var directory = Path.Combine(Path.GetDirectoryName(rig.Library.Database.Path)!, "cover-assets");
        Directory.CreateDirectory(directory);
        var orphan = Path.Combine(directory, new string('a', 64) + ".jpg");
        File.WriteAllBytes(orphan, [1]);
        var downloads = Path.Combine(rig.Library.Root, "no-backup", "work", "cover-downloads");
        Directory.CreateDirectory(downloads);
        var part = Path.Combine(downloads, "abandoned.jpg.part");
        File.WriteAllBytes(part, [1]);
        await rig.CoverPolicy.PrepareRefreshAsync(default);
        Assert.That(File.Exists(orphan), Is.False);
        Assert.That(File.Exists(part), Is.False);
    }

    [Test]
    public async Task EditionPreviewRequestsOnlyTheDisplaySize()
    {
        await using var rig = await MetadataRig.CreateAsync();
        Image(rig, $"/release/{Release}/front-500", CoverFixtures.Image(500));

        Assert.That(await rig.Covers.GetEditionPreviewAsync(Release, OutboundIntent.ArtistDiscography, default), Is.Not.Null);
        Assert.That(rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(new[] { $"/release/{Release}/front-500" }));
    }

    [Test]
    public async Task PrefetchDoesNotRequestAnotherSmallCoverForAnAlbumThatAlreadyHasOne()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var album = await AlbumAsync(rig);
        Image(rig, $"/release/{Release}/front-500", CoverFixtures.Image(500));
        await rig.CoverPolicy.RefreshAsync([album]);
        rig.Library.Time.Advance(TimeSpan.FromDays(31));
        await rig.Cache.DeleteAsync("caa", Release + ":500");
        rig.Network.Requests.Clear();

        await rig.CoverPolicy.PrefetchEditionAsync(album, Release, OutboundIntent.AfterImport, default);

        Assert.That(rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(new[] { $"/release/{Release}/front-1200" }));
    }
}
