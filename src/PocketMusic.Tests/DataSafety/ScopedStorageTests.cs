using Mono.Cecil;
using System.Xml.Linq;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.DataSafety;

public sealed class ScopedStorageTests
{
    [TestCase("content://com.android.externalstorage.documents/tree/primary%3AMusic%2FPocketMusic", true)]
    [TestCase("content://other/tree/primary%3AMusic%2FPocketMusic", false)]
    [TestCase("content://com.android.externalstorage.documents/tree/primary%3ADownload", false)]
    [TestCase("content://com.android.externalstorage.documents/tree/primary%3AMusic%2FPocketMusic%2FLibrary", false)]
    [TestCase("content://com.android.externalstorage.documents/document/primary%3AMusic%2FPocketMusic", false)]
    public void GrantMatchesOnlyTheExactTree(string uri, bool accepted) =>
        Assert.That(DocumentPath.IsCollectionTree(uri), Is.EqualTo(accepted));

    [Test]
    public void FastDocumentIdAndOpaqueIdsReferToTheSamePath()
    {
        const string root = "/volume/Music/PocketMusic";
        var entry = new DocumentEntry("opaque-track", "a.mp3", false, 1, 2);
        var directoryReads = 0;
        var directIds = new List<string>();
        var paths = new DocumentPath(root, id =>
        {
            directIds.Add(id);
            throw new DocumentIdRejectedException();
        }, id =>
        {
            if (id == "opaque-dir") return [entry];
            directoryReads++;
            return [new DocumentEntry("opaque-dir", "Library", true, 0, 0)];
        });
        Assert.That(paths.DocumentId(root + "/Library/a.mp3"), Is.EqualTo("primary:Music/PocketMusic/Library/a.mp3"));
        Assert.That(directIds, Is.Empty);
        Assert.That(directoryReads, Is.Zero);
        Assert.That(paths.Resolve(root + "/Library/a.mp3"), Is.EqualTo(entry));
        Assert.That(paths.Resolve(root + "/Library/b.mp3"), Is.Null);
        Assert.That(directoryReads, Is.EqualTo(1));
        Assert.That(directIds.First(), Is.EqualTo("primary:Music/PocketMusic/Library/a.mp3"));
        Assert.Throws<ArgumentOutOfRangeException>(() => paths.Resolve(root + "/../other"));
    }

    [Test]
    public void MissingDirectIdDoesNotListAnyFolder()
    {
        var lists = 0;
        var paths = new DocumentPath("/volume/Music/PocketMusic", _ => null, _ => { lists++; return []; });
        Assert.That(paths.Resolve("/volume/Music/PocketMusic/Library/artist/album/missing"), Is.Null);
        Assert.That(lists, Is.Zero);
    }

    [Test]
    public void UnrequestedProviderSuffixRestoresPartBeforeReportingConflict()
    {
        bool restored = false;
        Assert.Throws<IOException>(() => DocumentRename.Check("track.mp3", "track (1).mp3", () => restored = true));
        Assert.That(restored, Is.True);
        Assert.DoesNotThrow(() => DocumentRename.Check("track (1).mp3", "track (1).mp3", () => throw new AssertionException("unexpected rollback")));
    }

    [TestCase("document-rename-ready", true)]
    [TestCase("document-renamed", true)]
    [TestCase("document-name-restored", true)]
    [TestCase("document-renamed", false)]
    public void RestartFindsTheSameDocumentAfterAProviderRename(string step, bool collision)
    {
        var root = Directory.CreateTempSubdirectory("pm-rename-");
        try
        {
            var documents = new RenameProvider();
            var part = Path.Combine(root.FullName, ".song.mp3.pocketmusic.part");
            var target = Path.Combine(root.FullName, "song.mp3");
            var published = new DocumentIdentity(1, 10, 123);
            var foreign = new DocumentIdentity(1, 11, 123);
            documents.Files[part] = published;
            if (collision) documents.Files[target] = foreign;
            var journal = new DocumentRenameJournal(root.FullName, new ThrowingCrashPoint(step));
            Assert.Throws<SimulatedCrash>(() => journal.Move(documents, part, target));

            var restarted = new DocumentRenameJournal(root.FullName, new NoCrashPoint());
            restarted.Recover(documents);
            restarted.Recover(documents);
            Assert.That(documents.Files[collision ? part : target], Is.EqualTo(published));
            if (collision) Assert.That(documents.Files[target], Is.EqualTo(foreign));
            Assert.That(documents.Files.Count, Is.EqualTo(collision ? 2 : 1));
            Assert.That(root.GetFiles(), Is.Empty);
        }
        finally { root.Delete(true); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ReoccupiedTemporaryNameLeavesTheIdentifiedSiblingIntact(bool interruptedRollback)
    {
        var root = Directory.CreateTempSubdirectory("pm-rename-");
        try
        {
            var docs = new RenameProvider();
            var part = Path.Combine(root.FullName, ".part");
            var target = Path.Combine(root.FullName, "track.mp3");
            var own = docs.Files[part] = new DocumentIdentity(1, 1, 8);
            var foreign = docs.Files[target] = new DocumentIdentity(1, 2, 8);
            var journal = new DocumentRenameJournal(root.FullName, new ThrowingCrashPoint("document-renamed"));
            Assert.Throws<SimulatedCrash>(() => journal.Move(docs, part, target));
            var other = docs.Files[part] = new DocumentIdentity(1, 3, 8);
            if (interruptedRollback) docs.Rename(Path.Combine(root.FullName, "track (1).mp3"), part);
            var restarted = new DocumentRenameJournal(root.FullName, new NoCrashPoint());
            restarted.BeforeMutation(docs, target);
            Assert.That(docs.Files[target], Is.EqualTo(foreign));
            Assert.That(docs.Files[part], Is.EqualTo(other));
            Assert.That(docs.Files[Path.Combine(root.FullName, "track (2).mp3")], Is.EqualTo(own));
            Assert.That(root.GetFiles(), Is.Empty);
        }
        finally { root.Delete(true); }
    }

    private sealed class RenameProvider : IDocumentRenames
    {
        internal readonly Dictionary<string, DocumentIdentity> Files = [];
        public DocumentIdentity? Identify(string path) => Files.TryGetValue(path, out var identity) ? identity : null;
        public IEnumerable<string> Siblings(string folder) => Files.Keys.ToList();

        public string Rename(string from, string to)
        {
            var actual = Files.ContainsKey(to)
                ? Path.Combine(Path.GetDirectoryName(to)!, Path.GetFileNameWithoutExtension(to) + " (1)" + Path.GetExtension(to))
                : to;
            Files.Add(actual, Files[from]);
            Files.Remove(from);
            return actual;
        }
    }

    // Every step of the journal, in order. Up to the last one the original is somewhere in the folder, whole.
    [TestCase("replace-ready", "old")]
    [TestCase("original-renamed", "old")]
    [TestCase("replace-renamed", "verified")]
    [TestCase("replace-verified", "verified")]
    [TestCase("backup-deleted", "verified")]
    public void InterruptedReplacementRecoversOnRepeatedStarts(string step, string expected)
    {
        using var place = new ReplacedFile();
        Assert.Throws<SimulatedCrash>(() => place.Journal(step).Replace(place.Files, place.Part, place.Target));
        Assert.That(place.Contents(), step == "backup-deleted" ? Does.Not.Contain("old") : Does.Contain("old"));

        var restarted = place.Journal();
        restarted.Recover(place.Files);
        restarted.Recover(place.Files);

        Assert.That(place.Contents(), Is.EqualTo(new[] { expected }));
        Assert.That(File.ReadAllText(place.Target), Is.EqualTo(expected));
        Assert.That(place.Records(), Is.Empty);
    }

    // The process died, and before the next start something happened to the copy, wherever it was then.
    [TestCase("original-renamed", "gone")]
    [TestCase("original-renamed", "damaged")]
    [TestCase("replace-renamed", "gone")]
    [TestCase("replace-renamed", "damaged")]
    [TestCase("replace-verified", "gone")]
    [TestCase("replace-verified", "damaged")]
    public void TheOriginalComesBackWhenItsCopyDoesNotHold(string step, string what)
    {
        using var place = new ReplacedFile();
        Assert.Throws<SimulatedCrash>(() => place.Journal(step).Replace(place.Files, place.Part, place.Target));
        var copy = step == "original-renamed" ? place.Part : place.Target;
        if (what == "gone")
        {
            File.Delete(copy);
        }
        else
        {
            // The same size and time: the storage lost some of its bytes.
            ReplacedFile.Change(copy, "damaged!");
        }

        place.Journal().Recover(place.Files);

        Assert.That(File.ReadAllText(place.Target), Is.EqualTo(copy == place.Target && what == "damaged" ? "damaged!" : "old"), "the original comes back beside what stands in its place");
        Assert.That(place.Contents(), Is.EqualTo(what == "gone" ? ["old"] : new[] { "damaged!", "old" }), "what is not the copy is nobody's to delete");
        Assert.That(place.Records(), Is.Empty);
    }

    // A file of the same size and time came to the target after the hashes were taken, right before the rename: only its own bytes tell.
    [TestCase(false)]
    [TestCase(true)]
    public void AnOriginalThatIsNotTheOneThatWasReadIsNeitherReplacedNorLost(bool killed)
    {
        using var place = new ReplacedFile();
        var (before, copy) = (place.Files.ComputeSha256(place.Target), place.Files.ComputeSha256(place.Part));
        var journal = new ReplacementJournal(place.Folder, new StepCrashPoint(step =>
        {
            if (step == "replace-ready") ReplacedFile.Change(place.Target, "new");
            if (killed && step == "replace-renamed") throw new SimulatedCrash(step);
        }));

        if (killed)
        {
            Assert.Throws<SimulatedCrash>(() => journal.Replace(place.Files, place.Part, place.Target, copy, before));
            place.Journal().Recover(place.Files);
        }
        else
        {
            Assert.Throws<IOException>(() => journal.Replace(place.Files, place.Part, place.Target, copy, before));
        }

        Assert.That(File.ReadAllText(place.Target), Is.EqualTo("new"));
        Assert.That(place.Contents(), Is.EqualTo(new[] { "new", "verified" }), "the copy is all there is of the original");
        Assert.That(place.Records(), Is.Empty);
    }

    // The same, and the former name of the copy is taken too: there is nowhere to take the copy back to.
    [Test]
    public void ACopyWhoseOriginalIsGoneStaysWhereItIs()
    {
        using var place = new ReplacedFile();
        var journal = new ReplacementJournal(place.Folder, new StepCrashPoint(step =>
        {
            if (step == "replace-ready") ReplacedFile.Change(place.Target, "new");
            if (step == "replace-renamed") throw new SimulatedCrash(step);
        }));
        Assert.Throws<SimulatedCrash>(() => journal.Replace(place.Files, place.Part, place.Target));
        File.WriteAllText(place.Part, "stranger");

        place.Journal().Recover(place.Files);

        Assert.That(place.Contents(), Is.EqualTo(new[] { "new", "stranger", "verified" }));
        Assert.That(place.Records(), Is.Empty);
    }

    [Test]
    public void ACopyThatCannotTakeItsPlaceLeavesTheOriginalThere()
    {
        using var place = new ReplacedFile();
        var files = new RefusingFiles { Moves = (from, _) => from == place.Part };

        Assert.Throws<IOException>(() => place.Journal().Replace(files, place.Part, place.Target));

        Assert.That((File.ReadAllText(place.Target), File.ReadAllText(place.Part)), Is.EqualTo(("old", "verified")));
        Assert.That(place.Contents(), Has.Length.EqualTo(2));
        Assert.That(place.Records(), Is.Empty);
    }

    [Test]
    public void ABackupThatCannotBeRemovedNowGoesAtTheNextStart()
    {
        using var place = new ReplacedFile();
        var files = new RefusingFiles { Deletes = path => path.EndsWith(".pocketmusic.backup", StringComparison.Ordinal) };

        place.Journal().Replace(files, place.Part, place.Target);

        Assert.That(File.ReadAllText(place.Target), Is.EqualTo("verified"), "the replacement is done");
        Assert.That(place.Contents(), Is.EqualTo(new[] { "old", "verified" }));
        place.Journal().Recover(place.Files);
        Assert.That(place.Contents(), Is.EqualTo(new[] { "verified" }));
        Assert.That(place.Records(), Is.Empty);
    }

    [TestCase("replace-ready")]
    [TestCase("original-renamed")]
    public void TheSameReplacementBegunAgainUsesItsCopy(string step)
    {
        using var place = new ReplacedFile();
        var (before, copy) = (place.Files.ComputeSha256(place.Target), place.Files.ComputeSha256(place.Part));
        Assert.Throws<SimulatedCrash>(() => place.Journal(step).Replace(place.Files, place.Part, place.Target, copy, before));

        place.Journal().Replace(place.Files, place.Part, place.Target, copy, before);

        Assert.That(place.Contents(), Is.EqualTo(new[] { "verified" }));
        Assert.That(place.Records(), Is.Empty);
    }

    // Version 0.20.0 was killed inside a replacement, and this version starts next.
    [TestCase(EarlierReplacement.Ready, true, "old")]
    [TestCase(EarlierReplacement.Ready, false, "verified")]
    [TestCase(EarlierReplacement.Removed, false, "verified")]
    public void AReplacementAnEarlierVersionLeftIsFinished(string step, bool original, string expected)
    {
        using var place = new ReplacedFile();
        EarlierReplacement.Write(place.Folder, step, place.Part, place.Target, place.Files.ComputeSha256(place.Part), place.Files.ComputeSha256(place.Target));
        if (!original)
        {
            File.Delete(place.Target);
        }

        place.Journal().Recover(place.Files);

        Assert.That(place.Contents(), Is.EqualTo(new[] { expected }));
        Assert.That(File.Exists(place.Target));
        Assert.That(place.Records(), Is.Empty);
    }

    // An original with the bytes "old", its finished copy with the bytes "verified", and the journals in a folder beside them.
    private sealed class ReplacedFile : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pm-replace-");

        public ReplacedFile()
        {
            Directory.CreateDirectory(Folder);
            Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
            File.WriteAllText(Target, "old");
            File.WriteAllText(Part, "verified");
        }

        public LocalFileSystem Files { get; } = new();

        public string Folder => Path.Combine(_root.FullName, "journals");

        public string Target => Path.Combine(_root.FullName, "music", "track.mp3");

        public string Part => Path.Combine(_root.FullName, "music", ".track.mp3.pocketmusic.rewrite");

        public ReplacementJournal Journal(string? crashAt = null) => new(Folder, crashAt is null ? new NoCrashPoint() : new ThrowingCrashPoint(crashAt));

        public string[] Contents() => [.. Directory.GetFiles(Path.GetDirectoryName(Target)!).Select(File.ReadAllText).Order(StringComparer.Ordinal)];

        public string[] Records() => Directory.GetFiles(Folder);

        // Other bytes of the same size and time.
        public static void Change(string path, string text)
        {
            var written = File.GetLastWriteTimeUtc(path);
            Assert.That(text, Has.Length.EqualTo(new FileInfo(path).Length));
            File.WriteAllText(path, text);
            File.SetLastWriteTimeUtc(path, written);
        }

        public void Dispose() => _root.Delete(true);
    }

    private sealed class StepCrashPoint(Action<string> reached) : ICrashPoint
    {
        public void Reach(string step) => reached(step);
    }

    private sealed class RefusingFiles : LocalFileSystem
    {
        public Func<string, string, bool> Moves { get; init; } = (_, _) => false;

        public Func<string, bool> Deletes { get; init; } = _ => false;

        public override void Move(string from, string to)
        {
            if (Moves(from, to)) throw new IOException("Document rename failed.");
            base.Move(from, to);
        }

        public override void Delete(string path)
        {
            if (Deletes(path)) throw new IOException("Document deletion failed.");
            base.Delete(path);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AReplacementWithAnotherDocumentThanTheVerifiedOneTouchesNeither(bool target)
    {
        var root = Directory.CreateTempSubdirectory("pm-replace-");
        try
        {
            var files = new LocalFileSystem();
            var (place, part) = (Path.Combine(root.FullName, "track.mp3"), Path.Combine(root.FullName, "copy.part"));
            File.WriteAllText(place, "old");
            File.WriteAllText(part, "verified");
            var (before, copy) = (files.ComputeSha256(place), files.ComputeSha256(part));
            File.WriteAllText(target ? place : part, "another writer");
            var journal = new ReplacementJournal(root.FullName, new NoCrashPoint());

            Assert.Throws<IOException>(() => journal.Replace(files, part, place, copy, before));

            Assert.That((File.ReadAllText(place), File.ReadAllText(part)), Is.EqualTo(target ? ("another writer", "verified") : ("old", "another writer")));
            Assert.That(root.GetFiles(), Has.Length.EqualTo(2), "no record stays open");
        }
        finally { root.Delete(true); }
    }

    // The copy was verified and the journal written; only then another program (or a cleaner) comes to the copy.
    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public void TheOriginalStaysWhenItsCopyChangesRightBeforeTheRemoval(bool hashesGiven, bool missing)
    {
        var root = Directory.CreateTempSubdirectory("pm-replace-");
        try
        {
            var files = new LocalFileSystem();
            var (place, part) = (Path.Combine(root.FullName, "track.mp3"), Path.Combine(root.FullName, "copy.part"));
            File.WriteAllText(place, "old");
            File.WriteAllText(part, "verified");
            var written = File.GetLastWriteTimeUtc(part);
            var (before, copy) = (files.ComputeSha256(place), files.ComputeSha256(part));
            var journal = new ReplacementJournal(root.FullName, new ActingCrashPoint("replace-ready", () =>
            {
                File.Delete(part);
                if (!missing)
                {
                    // The same size and time: only the bytes tell.
                    File.WriteAllText(part, "damaged!");
                    File.SetLastWriteTimeUtc(part, written);
                }
            }));

            Assert.Catch<IOException>(() =>
            {
                if (hashesGiven) journal.Replace(files, part, place, copy, before);
                else journal.Replace(files, part, place);
            });

            Assert.That(root.GetFiles().Select(f => File.ReadAllText(f.FullName)).Order(), Is.EqualTo(missing ? ["old"] : new[] { "damaged!", "old" }), "no record stays open");
            Assert.That(File.ReadAllText(place), Is.EqualTo(missing ? "old" : "damaged!"), "nothing is moved away on a guess");
        }
        finally { root.Delete(true); }
    }

    // Between the last look at the original and its step aside a file of the same size and time takes its name.
    [Test]
    public void AFileThatCameToThePlaceIsNotWrittenOver()
    {
        using var place = new ReplacedFile();
        var files = new RefusingFiles
        {
            Moves = (from, _) =>
            {
                if (from == place.Target && File.ReadAllText(from) == "old") ReplacedFile.Change(from, "new");
                return false;
            },
        };

        Assert.Catch<IOException>(() => files.Replace(place.Part, place.Target, files.ComputeSha256(place.Part), files.ComputeSha256(place.Target)));

        Assert.That((File.ReadAllText(place.Target), File.ReadAllText(place.Part)), Is.EqualTo(("new", "verified")));
        Assert.That(place.Contents(), Has.Length.EqualTo(2));
    }

    // The process died with the original under its hidden name; a file of the same size and time stands in its place.
    [Test]
    public void TheOriginalComesBackBesideAFileThatOnlyLooksLikeTheCopy()
    {
        using var place = new ReplacedFile();
        Assert.Throws<SimulatedCrash>(() => place.Journal("original-renamed").Replace(place.Files, place.Part, place.Target));
        var written = File.GetLastWriteTimeUtc(place.Part);
        File.Delete(place.Part);
        File.WriteAllText(place.Target, "stranger");
        File.SetLastWriteTimeUtc(place.Target, written);

        place.Journal().Recover(place.Files);

        Assert.That(File.ReadAllText(place.Target), Is.EqualTo("stranger"));
        Assert.That(place.Contents(), Is.EqualTo(new[] { "old", "stranger" }));
        Assert.That(Directory.GetFiles(Path.GetDirectoryName(place.Target)!).Select(Path.GetFileName), Has.None.StartsWith("."), "the owner sees it");
    }

    // A copy that could not be finished goes when it is the very file that was created, and not for its name or for what is in it.
    [TestCase(null)]
    [TestCase("")]
    [TestCase("ver")]
    [TestCase("the same")]
    public void OnlyTheUnfinishedCopyItselfIsRemoved(string? stranger)
    {
        var root = Directory.CreateTempSubdirectory("pm-copy-");
        try
        {
            var (source, copy) = (Path.Combine(root.FullName, "a"), Path.Combine(root.FullName, "b"));
            File.WriteAllBytes(source, new byte[3 * 1024 * 1024]);
            using var stop = new CancellationTokenSource();
            var files = new WatchedReads(source, () =>
            {
                if (stranger == "the same")
                {
                    // Somebody else's file with the very bytes written so far.
                    stranger = new string('\0', 1024 * 1024);
                }

                if (stranger is not null)
                {
                    File.Delete(copy);
                    File.WriteAllText(copy, stranger);
                }

                stop.Cancel();
            });

            Assert.Catch<OperationCanceledException>(() => files.CopyNew(source, copy, static () => { }, stop.Token));

            Assert.That(File.Exists(copy) ? File.ReadAllText(copy) : null, Is.EqualTo(stranger));
        }
        finally { root.Delete(true); }
    }

    // Acts when the second part of a file is read.
    private sealed class WatchedReads(string watched, Action act) : LocalFileSystem
    {
        public override FileStream OpenRead(string path) => path == watched ? new Watched(path, act) : base.OpenRead(path);

        private sealed class Watched(string path, Action act) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
        {
            private int _reads;

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (++_reads == 2) act();
                return base.Read(buffer, offset, count);
            }
        }
    }

    [Test]
    public void ANewDocumentNeverTakesTheNameOfAnother()
    {
        var root = Directory.CreateTempSubdirectory("pm-replace-");
        try
        {
            var files = new LocalFileSystem();
            var (source, taken) = (Path.Combine(root.FullName, "a"), Path.Combine(root.FullName, "b"));
            File.WriteAllText(source, "ours");
            File.WriteAllText(taken, "theirs");
            var created = false;

            Assert.Catch<IOException>(() => files.CopyNew(source, taken, () => created = true, default));

            Assert.That((created, File.ReadAllText(taken)), Is.EqualTo((false, "theirs")));
        }
        finally { root.Delete(true); }
    }

    [TestCase("original-renamed")]
    [TestCase("replace-renamed")]
    public void TheOriginalComesBackBesideAFileOfAnotherWriter(string step)
    {
        using var place = new ReplacedFile();
        Assert.Throws<SimulatedCrash>(() => place.Journal(step).Replace(place.Files, place.Part, place.Target));
        File.WriteAllText(place.Target, "another writer");

        place.Journal().Recover(place.Files);

        Assert.That(File.ReadAllText(place.Target), Is.EqualTo("another writer"));
        Assert.That(File.ReadAllText(Path.Combine(Path.GetDirectoryName(place.Target)!, "track (2).mp3")), Is.EqualTo("old"));
        Assert.That(place.Contents(), Has.Length.EqualTo(2));
        Assert.That(place.Records(), Is.Empty);
    }

    [Test]
    public void AnEarlierVersionsCopyGoesBesideAFileOfAnotherWriter()
    {
        using var place = new ReplacedFile();
        EarlierReplacement.Write(place.Folder, EarlierReplacement.Removed, place.Part, place.Target, place.Files.ComputeSha256(place.Part), place.Files.ComputeSha256(place.Target));
        File.WriteAllText(place.Target, "another writer");

        place.Journal().Recover(place.Files);

        Assert.That(File.ReadAllText(Path.Combine(Path.GetDirectoryName(place.Target)!, "track (2).mp3")), Is.EqualTo("verified"));
        Assert.That(File.ReadAllText(place.Target), Is.EqualTo("another writer"));
        Assert.That(place.Contents(), Has.Length.EqualTo(2));
    }

    [Test]
    public void AMissingCopyOfAnEarlierVersionClosesItsRecordAndADamagedOneStopsNoOther()
    {
        using var place = new ReplacedFile();
        EarlierReplacement.Write(place.Folder, EarlierReplacement.Removed, place.Part, place.Target, place.Files.ComputeSha256(place.Part), place.Files.ComputeSha256(place.Target));
        File.Delete(place.Target);
        File.WriteAllText(place.Part, "damaged");
        var restarted = place.Journal();
        restarted.Recover(place.Files);
        Assert.Throws<IOException>(() => restarted.BeforeMutation(place.Files, place.Part));
        var other = Path.Combine(Path.GetDirectoryName(place.Target)!, "other");
        File.WriteAllText(other + ".tmp", "unrelated");
        restarted.Replace(place.Files, other + ".tmp", other);
        Assert.That(File.ReadAllText(other), Is.EqualTo("unrelated"));
        File.Delete(place.Part);
        restarted.Recover(place.Files);
        restarted.BeforeMutation(place.Files, place.Target);
        Assert.That(place.Contents(), Is.EqualTo(new[] { "unrelated" }));
        Assert.That(place.Records(), Is.Empty);
    }

    [Test]
    public async Task UnchangedListingOpensNoAudioFiles()
    {
        await using var library = await Tests.Library.TempLibrary.CreateAsync();
        var files = new CountingReads();
        var tags = new Core.Library.Tags.TagReader(library.Log.For<Core.Library.Tags.TagReader>(), files);
        using var scanner = new Core.Library.Scanning.LibraryScanner(library.Writer, tags, library.Storage, library.Reservations,
            library.Reconciliation, library.AppState, library.Events, library.Progress, library.Thumbnails, library.Time,
            library.Log.For<Core.Library.Scanning.LibraryScanner>(), files: files);
        Tests.Library.AudioFiles.Tagged(Path.Combine(library.LibraryRoot, "track.mp3"), "Track", "Artist");
        await scanner.ScanAsync(Core.Library.Scanning.ScanScope.Full);
        Assert.That(files.Opened, Is.Positive);
        files.Opened = 0;
        var result = await scanner.ScanAsync(Core.Library.Scanning.ScanScope.Full);
        Assert.That(files.Opened, Is.Zero);
        Assert.That(result.AddedTracks + result.UpdatedFiles + result.MissingFiles, Is.Zero);
    }

    private sealed class CountingReads : LocalFileSystem
    {
        public int Opened;
        public override FileStream OpenRead(string path)
        {
            Interlocked.Increment(ref Opened);
            return base.OpenRead(path);
        }
    }

    [Test]
    public void BuiltManifestRequestsOnlyAudioForPhoneDiscovery()
    {
        var configuration = new DirectoryInfo(TestContext.CurrentContext.TestDirectory).Parent!.Name;
        var path = RepositoryPaths.File("src", "PocketMusic.Android", "obj", configuration, "net10.0-android", "android", "AndroidManifest.xml");
        if (!File.Exists(path)) Assert.Ignore("Build the Android host to check the merged manifest.");
        var permissions = XDocument.Load(path).Descendants().Where(e => e.Name.LocalName.StartsWith("uses-permission"))
            .Select(e => (string?)e.Attribute(XName.Get("name", "http://schemas.android.com/apk/res/android"))).ToList();
        Assert.That(permissions, Does.Contain("android.permission.READ_MEDIA_AUDIO"));
        foreach (var forbidden in new[] { "MANAGE_EXTERNAL_STORAGE", "MANAGE_MEDIA", "READ_MEDIA_IMAGES", "READ_MEDIA_VIDEO" })
            Assert.That(permissions, Does.Not.Contain("android.permission." + forbidden));
    }

    [Test]
    public void AndroidAnalyzerFeedsMediaExtractorFromTheGrantedDocumentDescriptor()
    {
        var configuration = new DirectoryInfo(TestContext.CurrentContext.TestDirectory).Parent!.Name;
        var path = RepositoryPaths.File("src", "PocketMusic.Android", "bin", configuration, "net10.0-android", "PocketMusic.Android.dll");
        if (!File.Exists(path)) Assert.Ignore("Build the Android host to inspect the decoder.");
        using var module = ModuleDefinition.ReadModule(path);
        var calls = module.Types.Single(t => t.Name == "MediaCodecDecoder").Methods.Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions).Select(i => i.Operand).OfType<MethodReference>().ToList();
        Assert.That(calls.Any(m => m.DeclaringType.Name == "AndroidPublishFileSystem" && m.Name == "OpenAudioDocument"), Is.True);
        Assert.That(calls.Where(m => m.DeclaringType.Name == "MediaExtractor" && m.Name == "SetDataSource")
            .Select(m => m.Parameters[0].ParameterType.Name), Is.EqualTo(new[] { "FileDescriptor" }));
        Assert.That(calls.Any(m => m.DeclaringType.FullName == "System.IO.File"), Is.False);
    }

    [Test]
    public void CollectionWritersUseStoragePorts()
    {
        using var module = ModuleDefinition.ReadModule(typeof(Publisher).Assembly.Location);
        string[] writers = ["Publisher", "FileRewriter", "TagWriter", "M3u8Exporter", "AlbumCoverPublisher", "TrashPurger",
            "AlbumRegroups", "DownloadRunner", "InboxStabilityTracker", "BackupService", "ImportService", "ImportStaging", "EnrichmentEngine", "PublishJournal", "LibraryScanner", "ScannedFileReader"];
        foreach (var writer in writers)
        {
            var owner = module.Types.Single(t => t.Name == writer);
            var methods = module.GetTypes().Where(t => t == owner || t.FullName.StartsWith(owner.FullName + "/", StringComparison.Ordinal))
                .SelectMany(t => t.Methods).Where(m => m.HasBody);
            var writes = methods.SelectMany(m => m.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Where(IsPathWrite)
                .Select(call => $"{m.FullName} calls {call.FullName}"));
            Assert.That(writes, Is.Empty, writer);
        }
    }

    [Test]
    public void AndroidContentQueriesCloseTheirJavaCursorEvenIfReadingFails()
    {
        var configuration = Directory.GetParent(TestContext.CurrentContext.TestDirectory)!.Name;
        var path = RepositoryPaths.File("src", "PocketMusic.Android", "bin", configuration, "net10.0-android", "PocketMusic.Android.dll");
        if (!File.Exists(path)) Assert.Ignore("Build the Android host to inspect cursor ownership.");
        using var module = ModuleDefinition.ReadModule(path);
        var owners = module.GetTypes().SelectMany(type => type.Methods).Where(method => method.HasBody &&
            method.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "Query", DeclaringType.FullName: "Android.Content.ContentResolver" }));
        Assert.That(owners, Is.Not.Empty);
        foreach (var owner in owners)
        {
            var closes = owner.Body.Instructions.Where(i => i.Operand is MethodReference { Name: "Close", DeclaringType.FullName: "Android.Database.ICursor" });
            Assert.That(closes.Any(close => owner.Body.ExceptionHandlers.Any(handler =>
                handler.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Finally && close.Offset >= handler.HandlerStart.Offset &&
                close.Offset < (handler.HandlerEnd?.Offset ?? int.MaxValue))), Is.True, owner.FullName);
        }
    }

    [Test]
    public void AndroidPathWritesAreConfinedToPrivateFilesAndFolderBootstrap()
    {
        var configuration = Directory.GetParent(TestContext.CurrentContext.TestDirectory)!.Name;
        var path = RepositoryPaths.File("src", "PocketMusic.Android", "bin", configuration, "net10.0-android", "PocketMusic.Android.dll");
        if (!File.Exists(path)) Assert.Ignore("Build the Android host to inspect storage calls.");
        using var module = ModuleDefinition.ReadModule(path);
        var violations = new List<string>();
        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods.Where(m => m.HasBody))
            {
                foreach (var call in method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Where(IsPathWrite))
                {
                    if (!IsPrivateWrite(method, call)) violations.Add($"{method.FullName} calls {call.FullName}");
                }
            }
        }
        Assert.That(violations, Is.Empty, "Collection writes must use the persisted document tree.");
    }

    private static bool IsPathWrite(MethodReference method) => method.DeclaringType.FullName switch
    {
        "System.IO.File" or "System.IO.FileInfo" => method.Name.StartsWith("Write") || method.Name.StartsWith("Append")
            || method.Name.StartsWith("Set") || method.Name is "Copy" or "CopyTo" or "Create" or "CreateText" or "CreateSymbolicLink"
                or "Delete" or "Move" or "MoveTo" or "Open" or "OpenWrite" or "OpenHandle" or "Replace",
        "System.IO.Directory" or "System.IO.DirectoryInfo" => method.Name.StartsWith("Create") || method.Name.StartsWith("Set")
            || method.Name is "Delete" or "Move" or "MoveTo",
        "System.IO.FileStream" or "System.IO.StreamWriter" => method.Name == ".ctor" && method.Parameters[0].ParameterType.FullName == "System.String",
        _ => false,
    };

    private static bool IsPrivateWrite(MethodDefinition method, MethodReference call)
    {
        var type = method.DeclaringType;
        var owner = type;
        while (owner.DeclaringType is { } parent) owner = parent;
        var site = type.Name + "." + method.Name;
        return owner.Name switch
        {
            "AndroidStorageAccess" => method.Name == "EnsureFolders" && call.Name == "CreateDirectory",
            "AndroidCoverPicker" => method.Name == "Copy",
            "AndroidThumbnailRenderer" => method.Name == "TryRender" && call.Name == "Create",
            "PlaybackService" => method.Name is "MakePlaceholder" or "PreparePlaceholders" && call.Name == "Create",
            // Pictures for Android Auto, inside the thumbnail cache of the app.
            "ArtworkProvider" => method.Name == "Publish" && call.Name is ("Move" or "Delete") || method.Name == "Folder" && call.Name == "CreateDirectory"
                || method.Name.StartsWith("<Placeholder>") && call.Name == "Create",
            "AndroidSettingsDiagnostics" => site.Contains("<ExportAsync>") && call.Name == "Delete",
            "DataSafetyDebug" => method.Name == "RenameProbe" || site.Contains("<StageAsync>") && call.Name == "CreateDirectory",
            // The debug check of an upgrade works in a folder of its own inside the cache of the app.
            "UpgradeTrafficDebug" => site.Contains("<RunAsync>") && (call.Name is "CreateDirectory" or "Delete") && call.DeclaringType.Name == "Directory",
            // The working folders of the extractor processes, in the cache and the no-backup files of the app; the resident one too.
            "AndroidExtractorHost" => type.Name == "PrefixFiles" || (site.Contains("<RunChildAsync>") || method.Name == "Launch") && call.Name == "CreateDirectory",
            _ => false,
        };
    }
}
