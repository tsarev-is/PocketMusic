using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.DataSafety;

public sealed class M3u8Tests
{
    [Test]
    public async Task RenamingAFolderRemovesOnlyEmptyManagedDirectories()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var lib = fixture.Data.Library;
        var lists = new PlaylistService(lib.Writer, lib.Time);
        var folder = await lists.CreateFolderAsync("Old");
        await lists.SetFolderAsync(1, folder);
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        var old = Path.Combine(fixture.PlaylistsDirectory, "Old");
        Assert.That(Directory.Exists(old), Is.True);
        await lists.RenameFolderAsync(folder, "New");
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        Assert.That(Directory.Exists(old), Is.False);
        var current = Path.Combine(fixture.PlaylistsDirectory, "New");
        Assert.That(File.Exists(Path.Combine(current, "Дорога.m3u8")), Is.True);
        var other = Path.Combine(current, "notes.txt");
        File.WriteAllText(other, "keep");
        await lists.SetFolderAsync(1, null);
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        Assert.That(Directory.GetFiles(current), Is.EqualTo(new[] { other }));
    }

    [TestCase("plays")]
    [TestCase("last_played")]
    [TestCase("most_played")]
    [TestCase("least_played")]
    [TestCase("least_recent_played")]
    public async Task SmartSnapshotsAreRelativeAndHistoryNeverExports(string dependency)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var lib = fixture.Data.Library;
        var lists = new PlaylistService(lib.Writer, lib.Time);
        var service = new SmartPlaylistService(lib.Writer, lib.Time, lists, lib.Events, new MemoryFavorites());
        var safe = new SmartRules("all", [SmartRule.Number("playlist", "is", 1)], new());
        var id = await service.SaveAsync("Safe", safe);
        await lists.SetFolderAsync(id, await lists.CreateFolderAsync("Work"));
        var path = Path.Combine(fixture.PlaylistsDirectory, "Work", "Safe.m3u8");
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        var tracks = File.ReadAllLines(path).Where(line => !line.StartsWith('#')).ToList();
        Assert.That(tracks, Has.Count.EqualTo(2));
        Assert.That(tracks.All(t => File.Exists(Path.Combine(Path.GetDirectoryName(path)!, t))), Is.True);
        var history = dependency switch
        {
            "plays" => safe with { Rules = [SmartRule.Number("plays", "gte", 0)] },
            "last_played" => safe with { Rules = [new("last_played", "never")] },
            _ => safe with { Limit = new(Order: dependency) },
        };
        await service.SaveAsync("Safe", history, id);
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        Assert.That(File.Exists(path), Is.False);
        Assert.That(Directory.GetFiles(fixture.PlaylistsDirectory, "*.m3u8", SearchOption.AllDirectories), Has.Length.EqualTo(1));
    }

    [TestCase("replace-ready")]
    [TestCase("original-renamed")]
    [TestCase("replace-renamed")]
    [TestCase("replace-verified")]
    [TestCase("backup-deleted")]
    public async Task RestartFinishesAnInterruptedPlaylistExport(string step)
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 3);
        var library = fixture.Data.Library;
        var files = fixture.Data.Files;
        await fixture.Playlists.ExportAsync(library.CollectionRoot);
        var path = Path.Combine(fixture.PlaylistsDirectory, "Дорога.m3u8");
        var expected = File.ReadAllText(path);
        File.WriteAllText(path, "old playlist");
        files.Replacements = new Core.DataSafety.Publishing.ReplacementJournal(library.Root, new ThrowingCrashPoint(step));
        Assert.ThrowsAsync<SimulatedCrash>(() => fixture.Playlists.ExportAsync(library.CollectionRoot));
        files.Replacements = new Core.DataSafety.Publishing.ReplacementJournal(library.Root, new Core.Platform.NoCrashPoint());
        var recovered = files.Replacements.Recover(files);
        await fixture.Playlists.RecoverAsync(library.CollectionRoot, recovered);
        Assert.That(File.ReadAllText(path), Is.EqualTo(expected));
        Assert.That(files.EnumerateFiles(fixture.PlaylistsDirectory).Where(f => Path.GetFileName(f).StartsWith('.')), Is.Empty);
    }

    [Test]
    public async Task Export_WritesOneFilePerOwnerPlaylistInPlaylistOrderWithRelativePathsThatResolve()
    {
        await using var fixture = await BackupFixture.CreateAsync();

        var count = await fixture.Playlists.ExportAsync(fixture.Data.Library.CollectionRoot);

        var file = Path.Combine(fixture.PlaylistsDirectory, "Дорога.m3u8");
        var lines = await File.ReadAllLinesAsync(file);
        Assert.Multiple(() =>
        {
            Assert.That(count, Is.EqualTo(1), "the generated playlist is not written");
            Assert.That(Directory.GetFiles(fixture.PlaylistsDirectory), Has.Length.EqualTo(1));
            Assert.That(lines[0], Is.EqualTo("#EXTM3U"));
            Assert.That(lines, Has.Length.EqualTo(5));
            Assert.That(lines[1], Does.StartWith("#EXTINF:").And.EndWith("Группа - Песня 3"));
            Assert.That(lines[3], Does.StartWith("#EXTINF:").And.EndWith("Группа - Песня 1"));
            Assert.That(lines[2], Does.StartWith("../Library/"));
            Assert.That(lines[2], Does.Not.Contain('\\'));
            Assert.That(File.Exists(Path.GetFullPath(Path.Combine(fixture.PlaylistsDirectory, lines[2]))), Is.True, "resolves from the playlist's folder");
            Assert.That(File.Exists(Path.GetFullPath(Path.Combine(fixture.PlaylistsDirectory, lines[4]))), Is.True);
            Assert.That(lines[2], Does.Contain("Песня 3"));
            Assert.That(lines[4], Does.Contain("Песня 1"));
        });
    }

    [Test]
    public void AFileName_FitsTheDiskInAnyScriptKeepsWholeEmojiAndIsNotHidden()
    {
        var chinese = M3u8Exporter.SafeFileName(new string('音', 100));
        var emoji = M3u8Exporter.SafeFileName(new string('a', 99) + "🎵🎵");
        Assert.Multiple(() =>
        {
            Assert.That(System.Text.Encoding.UTF8.GetByteCount("." + chinese + " (99).m3u8.tmp"), Is.LessThanOrEqualTo(255));
            Assert.That(chinese, Is.EqualTo(new string('音', 76)));
            Assert.That(emoji, Is.EqualTo(new string('a', 99)));
            Assert.That(M3u8Exporter.SafeFileName(new string('a', 98) + "👍🏽"), Is.EqualTo(new string('a', 98)), "a colour of skin is a part of its sign");
            Assert.That(M3u8Exporter.SafeFileName(new string('a', 95) + "👨‍👩‍👧"), Is.EqualTo(new string('a', 95)), "a family is one sign");
            Assert.That(M3u8Exporter.SafeFileName(new string('音', 75) + "👨‍👩‍👧"), Is.EqualTo(new string('音', 75)), "also at the limit of bytes");
            Assert.That(M3u8Exporter.SafeFileName(".hidden"), Is.EqualTo("_hidden"));
            Assert.That(M3u8Exporter.SafeFileName(new string('ж', 100)), Is.EqualTo(new string('ж', 100)), "names that fit stay as they were");
        });
    }

    [Test]
    public async Task Export_NeverTakesTheNameOfTheOwnersFileAndKeepsTheOldFileUntilTheNewOneIsWritten()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var lib = fixture.Data.Library;
        string At(string name) => Path.Combine(fixture.PlaylistsDirectory, name);
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE playlist SET name='.Rock' WHERE id=1"));
        Directory.CreateDirectory(fixture.PlaylistsDirectory);
        // The earlier version exported it under the hidden name, and the owner has a file of the new one.
        File.WriteAllText(At(".Rock.m3u8"), "exported before");
        await lib.AppState.SetAsync("backup.m3u8_names", "1\t.Rock.m3u8");
        File.WriteAllText(At("_Rock.m3u8"), "the owner's own list");

        fixture.Data.Files.BeforeMove = (_, _) => throw new IOException("the storage is busy");
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        Assert.That(File.Exists(At(".Rock.m3u8")), Is.True, "the only export stays");

        fixture.Data.Files.BeforeMove = null;
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(At("_Rock.m3u8")), Is.EqualTo("the owner's own list"));
            Assert.That(File.ReadAllText(At("_Rock (2).m3u8")), Does.StartWith("#EXTM3U"));
            Assert.That(Directory.GetFiles(fixture.PlaylistsDirectory, "*.m3u8", new EnumerationOptions { AttributesToSkip = 0 }), Has.Length.EqualTo(2));
        });
    }

    [Test]
    public async Task Export_AFileOfTheOwnerStaysTheirsWhenItSaysTheSame()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var lib = fixture.Data.Library;
        string At(string name) => Path.Combine(fixture.PlaylistsDirectory, name);
        await lib.Writer.ExecuteAsync(c => c.Execute("INSERT INTO playlist (id, name, kind) VALUES (3, 'Road', 'manual')"));
        Directory.CreateDirectory(fixture.PlaylistsDirectory);
        File.WriteAllText(At("Road.m3u8"), "#EXTM3U\n");

        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        Assert.That(File.Exists(At("Road (2).m3u8")), Is.True);

        await lib.Writer.ExecuteAsync(c => c.Execute("DELETE FROM playlist WHERE id = 3"));
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        Assert.That((File.Exists(At("Road.m3u8")), File.Exists(At("Road (2).m3u8"))), Is.EqualTo((true, false)));
    }

    [Test]
    public async Task Export_AfterAReinstallThePlaylistTakesItsOwnFileAgain()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var lib = fixture.Data.Library;
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        var names = await lib.AppState.GetAsync("backup.m3u8_names");
        Assert.That(File.ReadAllLines(Path.Combine(fixture.PlaylistsDirectory, "Дорога.m3u8")), Has.Length.GreaterThan(1));

        // The restored library knows nothing of the exports of the earlier one.
        await lib.AppState.SetAsync("backup.m3u8_names", "");
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);

        Assert.That(Directory.GetFiles(fixture.PlaylistsDirectory).Select(Path.GetFileName), Is.EqualTo(new[] { "Дорога.m3u8" }));
        Assert.That(await lib.AppState.GetAsync("backup.m3u8_names"), Is.EqualTo(names));
    }

    [Test]
    public async Task Export_AFileThatAppearsAtTheLastMomentIsNotOverwritten()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var target = Path.Combine(fixture.PlaylistsDirectory, "Дорога.m3u8");
        fixture.Data.Files.BeforeMove = (_, to) => { if (to == target) File.WriteAllText(to, "the owner's own list"); };
        await fixture.Playlists.ExportAsync(fixture.Data.Library.CollectionRoot);

        fixture.Data.Files.BeforeMove = null;
        await fixture.Playlists.ExportAsync(fixture.Data.Library.CollectionRoot);

        Assert.That(File.ReadAllText(target), Is.EqualTo("the owner's own list"));
        Assert.That(File.ReadAllText(Path.Combine(fixture.PlaylistsDirectory, "Дорога (2).m3u8")), Does.StartWith("#EXTM3U"));
    }

    [Test]
    public async Task Export_StorageThatDoesNotAnswerEndsItWithTheFilesAndTheirListAsTheyWere()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var lib = fixture.Data.Library;
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        var names = await lib.AppState.GetAsync("backup.m3u8_names");
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE playlist SET name = 'Road' WHERE id = 1"));

        fixture.Data.Files.FolderUnavailable = fixture.PlaylistsDirectory;
        Assert.ThrowsAsync<IOException>(() => fixture.Playlists.ExportAsync(lib.CollectionRoot));

        Assert.That(Directory.GetFiles(fixture.PlaylistsDirectory).Select(Path.GetFileName), Is.EqualTo(new[] { "Дорога.m3u8" }));
        Assert.That(await lib.AppState.GetAsync("backup.m3u8_names"), Is.EqualTo(names));
    }

    [Test]
    public async Task Export_AFileListedWithoutItsPlaylistStaysUntilAnExportSucceedsWhole()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var lib = fixture.Data.Library;
        string At(string name) => Path.Combine(fixture.PlaylistsDirectory, name);
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE playlist SET name = '.Rock' WHERE id = 1; INSERT INTO playlist (id, name, kind) VALUES (3, 'Other', 'manual')"));
        Directory.CreateDirectory(fixture.PlaylistsDirectory);
        File.WriteAllText(At(".Rock.m3u8"), "exported before");
        File.WriteAllText(At("Other.m3u8"), "exported before");
        await lib.AppState.SetAsync("backup.m3u8_names", ".Rock.m3u8\nOther.m3u8");

        fixture.Data.Files.BeforeMove = (_, to) => { if (to == At("_Rock.m3u8")) throw new IOException("the storage is busy"); };
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        Assert.That(File.Exists(At(".Rock.m3u8")), Is.True, "the only export stays");

        fixture.Data.Files.BeforeMove = null;
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        Assert.That((File.Exists(At(".Rock.m3u8")), File.Exists(At("_Rock.m3u8"))), Is.EqualTo((false, true)));
    }

    [Test]
    public async Task Export_ForbiddenCharactersBecomeUnderscoresAndEqualNamesGetASuffix()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO playlist (id, name, kind) VALUES (3, 'AC/DC: live?', 'manual'), (4, 'Дорога', 'manual'), (5, 'дорога', 'manual'), (6, '...', 'manual')"));

        await fixture.Playlists.ExportAsync(fixture.Data.Library.CollectionRoot);

        var names = Directory.GetFiles(fixture.PlaylistsDirectory).Select(Path.GetFileName).Order().ToList();
        Assert.That(names, Is.EqualTo(new[] { "AC_DC_ live_.m3u8", "Playlist.m3u8", "Дорога (2).m3u8", "дорога (3).m3u8", "Дорога.m3u8" }));
    }

    [Test]
    public async Task Export_ADeletedPlaylistTakesItsFileAndNoTemporaryFileStays()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO playlist (id, name, kind) VALUES (3, 'Другой', 'manual')"));
        await fixture.Playlists.ExportAsync(fixture.Data.Library.CollectionRoot);
        Assert.That(Directory.GetFiles(fixture.PlaylistsDirectory), Has.Length.EqualTo(2));

        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM playlist_item WHERE playlist_id = 1; DELETE FROM playlist WHERE id = 1"));
        await fixture.Playlists.ExportAsync(fixture.Data.Library.CollectionRoot);

        Assert.That(Directory.GetFiles(fixture.PlaylistsDirectory).Select(Path.GetFileName), Is.EqualTo(new[] { "Другой.m3u8" }));
    }

    [Test]
    public async Task Export_RewritesTheSingleVersionWhenThePlaylistChanges()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Playlists.ExportAsync(fixture.Data.Library.CollectionRoot);

        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (1, 2, 2)"));
        await fixture.Playlists.ExportAsync(fixture.Data.Library.CollectionRoot);

        var lines = await File.ReadAllLinesAsync(Path.Combine(fixture.PlaylistsDirectory, "Дорога.m3u8"));
        Assert.That(lines, Has.Length.EqualTo(7));
    }

    [Test]
    public async Task Export_TheScannerDoesNotMakeTracksOfThePlaylistFolder()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var before = fixture.Data.TrackCount();
        await fixture.Playlists.ExportAsync(fixture.Data.Library.CollectionRoot);

        await fixture.Data.Library.ScanAsync();

        Assert.That(fixture.Data.TrackCount(), Is.EqualTo(before));
    }

    [Test]
    public async Task Export_WithoutPlaylistTablesOrPlaylistsWritesNothing()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0, password: false);
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM playlist"));

        var count = await fixture.Playlists.ExportAsync(fixture.Data.Library.CollectionRoot);

        Assert.Multiple(() =>
        {
            Assert.That(count, Is.Zero);
            Assert.That(Directory.Exists(fixture.PlaylistsDirectory), Is.False);
        });
    }

    [Test]
    public async Task Snapshot_AlsoWritesThePlaylistFiles()
    {
        await using var fixture = await BackupFixture.CreateAsync();

        await fixture.Service.RunNowAsync();

        Assert.That(File.Exists(Path.Combine(fixture.PlaylistsDirectory, "Дорога.m3u8")), Is.True);
    }

    [Test]
    public async Task Restore_PlaylistTracksWhoseFilesAreStillSoughtKeepTheirLinesAndGetTheNewPathsOnceFound()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 60);
        var lib = fixture.Data.Library;
        await lib.Writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM playlist_item WHERE playlist_id = 1");
            c.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id) SELECT 1, id, id FROM track");
        });
        // A smart playlist whose rules read the files: the tracks of «Дорога» at least a second long.
        var lists = new PlaylistService(lib.Writer, lib.Time);
        var smart = new SmartPlaylistService(lib.Writer, lib.Time, lists, lib.Events, new MemoryFavorites());
        await smart.SaveAsync("Умный", new SmartRules("all",
            [SmartRule.Number("playlist", "is", 1), SmartRule.Number("duration", "gte", 1)], new()));
        await fixture.Service.RunNowAsync();
        var path = Path.Combine(fixture.PlaylistsDirectory, "Дорога.m3u8");
        var smartPath = Path.Combine(fixture.PlaylistsDirectory, "Умный.m3u8");
        var before = await File.ReadAllLinesAsync(path);
        var smartBefore = await File.ReadAllLinesAsync(smartPath);
        Assert.That(before.Count(line => !line.StartsWith('#')), Is.EqualTo(60));
        Assert.That(smartBefore.Count(line => !line.StartsWith('#')), Is.EqualTo(60));

        // A new phone: the library files are not where the copy remembers them while the restore looks for them.
        var away = Path.Combine(lib.Root, "away");
        Directory.Move(lib.LibraryRoot, away);
        Directory.CreateDirectory(lib.LibraryRoot);
        var rig = RestoreRig.For(fixture);
        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), "correct horse", includeHistory: true), Is.EqualTo(RestoreStatus.Ready));
        Assert.That(lib.Count("SELECT COUNT(*) FROM file WHERE publish_state = 'missing'"), Is.EqualTo(60));

        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        Assert.That(await File.ReadAllLinesAsync(path), Is.EqualTo(before), "60 lines with the former paths, not an empty playlist");
        Assert.That(await File.ReadAllLinesAsync(smartPath), Is.EqualTo(smartBefore), "the smart playlist keeps its tracks too");

        Directory.Move(away, Path.Combine(lib.LibraryRoot, "Найдено"));
        await lib.ScanAsync();
        await fixture.Playlists.ExportAsync(lib.CollectionRoot);
        foreach (var file in new[] { path, smartPath })
        {
            var after = (await File.ReadAllLinesAsync(file)).Where(line => !line.StartsWith('#')).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(after, Has.Count.EqualTo(60), file);
                Assert.That(after, Has.All.StartWith("../Library/Найдено/"), file);
                Assert.That(after.All(line => File.Exists(Path.GetFullPath(Path.Combine(fixture.PlaylistsDirectory, line)))), Is.True, file);
            });
        }
    }
}
