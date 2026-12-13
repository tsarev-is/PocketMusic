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

    [TestCase("replace-ready", "old")]
    [TestCase("replace-deleted", "verified")]
    [TestCase("original-removed", "verified")]
    [TestCase("replace-renamed", "verified")]
    public void InterruptedReplacementRecoversOnRepeatedStarts(string step, string expected)
    {
        var root = Directory.CreateTempSubdirectory("pm-replace-");
        try
        {
            var files = new LocalFileSystem();
            var target = Path.Combine(root.FullName, "track.mp3");
            var part = Path.Combine(root.FullName, ".track.mp3.pocketmusic.rewrite");
            File.WriteAllText(target, "old");
            File.WriteAllText(part, "verified");
            var journal = new ReplacementJournal(root.FullName, new ThrowingCrashPoint(step));
            Assert.Throws<SimulatedCrash>(() => journal.Replace(files, part, target));
            var restarted = new ReplacementJournal(root.FullName, new NoCrashPoint());
            restarted.Recover(files);
            restarted.Recover(files);
            Assert.That(File.ReadAllText(target), Is.EqualTo(expected));
            Assert.That(root.GetFiles().Select(f => f.Name), Is.EqualTo(new[] { "track.mp3" }));
        }
        finally { root.Delete(true); }
    }

    [Test]
    public void RestartPreservesTheVerifiedReplacementWhenAnotherWriterTookTheTarget()
    {
        var root = Directory.CreateTempSubdirectory("pm-replace-");
        try
        {
            var files = new LocalFileSystem();
            var target = Path.Combine(root.FullName, "track.mp3");
            var part = Path.Combine(root.FullName, ".track.mp3.pocketmusic.rewrite");
            File.WriteAllText(target, "old");
            File.WriteAllText(part, "verified");
            var journal = new ReplacementJournal(root.FullName, new ThrowingCrashPoint("replace-deleted"));
            Assert.Throws<SimulatedCrash>(() => journal.Replace(files, part, target));
            File.WriteAllText(target, "another writer");
            journal.Recover(files);
            Assert.That(File.ReadAllText(Path.Combine(root.FullName, "track (2).mp3")), Is.EqualTo("verified"));
            Assert.That(File.ReadAllText(target), Is.EqualTo("another writer"));
            Assert.That(root.GetFiles(), Has.Length.EqualTo(2));
        }
        finally { root.Delete(true); }
    }

    [Test]
    public void MissingReplacementClosesAndAnUnreadableReplacementIsIsolated()
    {
        var root = Directory.CreateTempSubdirectory("pm-replace-");
        try
        {
            var files = new LocalFileSystem();
            var target = Path.Combine(root.FullName, "track");
            var part = target + ".tmp";
            File.WriteAllText(target, "original");
            File.WriteAllText(part, "verified");
            var interrupted = new ReplacementJournal(root.FullName, new ThrowingCrashPoint("replace-deleted"));
            Assert.Throws<SimulatedCrash>(() => interrupted.Replace(files, part, target));
            File.WriteAllText(part, "damaged");
            var restarted = new ReplacementJournal(root.FullName, new NoCrashPoint());
            restarted.Recover(files);
            Assert.Throws<IOException>(() => restarted.BeforeMutation(files, part));
            var other = Path.Combine(root.FullName, "other");
            File.WriteAllText(other + ".tmp", "unrelated");
            restarted.Replace(files, other + ".tmp", other);
            Assert.That(File.ReadAllText(other), Is.EqualTo("unrelated"));
            File.Delete(part);
            restarted.Recover(files);
            restarted.BeforeMutation(files, target);
            Assert.That(root.GetFiles().Select(f => f.FullName), Is.EqualTo(new[] { other }));
        }
        finally { root.Delete(true); }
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
            "DownloadRunner", "InboxStabilityTracker", "BackupService", "ImportService", "EnrichmentEngine", "PublishJournal", "LibraryScanner"];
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
