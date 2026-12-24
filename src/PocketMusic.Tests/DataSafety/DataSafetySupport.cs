using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Playback;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Library;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.DataSafety;

/// <summary>
/// Stands for the process being killed: nothing in the protocol catches it, so the state stays exactly as it was.
/// </summary>
internal sealed class SimulatedCrash : Exception
{
    public SimulatedCrash(string step)
        : base("The process was killed at " + step)
    {
    }
}

/// <summary>
/// Kills the process at the named step of the protocol.
/// </summary>
internal sealed class ThrowingCrashPoint : ICrashPoint
{
    private readonly string _step;

    public ThrowingCrashPoint(string step)
    {
        _step = step;
    }

    public void Reach(string step)
    {
        if (step == _step)
        {
            throw new SimulatedCrash(step);
        }
    }
}

/// <summary>
/// Lets another program act right at a step of a protocol.
/// </summary>
internal sealed class ActingCrashPoint(string step, Action act) : ICrashPoint
{
    public void Reach(string reached)
    {
        if (reached == step)
        {
            act();
        }
    }
}

/// <summary>
/// The journal of a replacement as version 0.20.0 wrote it: that version removed the original before the copy took its name.
/// </summary>
internal static class EarlierReplacement
{
    public const string Ready = "replace-ready";
    public const string Removed = "original-removed";

    public static void Write(string folder, string step, string temporary, string target, string hash, string original)
    {
        Directory.CreateDirectory(folder);
        using var writer = new BinaryWriter(File.Create(Path.Combine(folder, "collection-replace-" + Guid.NewGuid().ToString("N"))));
        foreach (var text in new[] { step, temporary, target, hash, original })
        {
            writer.Write(text);
        }
    }
}

/// <summary>
/// The real file system of a temporary folder with injectable failures.
/// </summary>
internal sealed class FaultyFileSystem : IPublishFileSystem
{
    public Func<string, Exception?>? ReadFailure { get; set; }

    public FileStream OpenRead(string path)
    {
        if (ReadFailure?.Invoke(path) is { } exception) throw exception;
        return ShortReads ? new ShortReadStream(path) : File.OpenRead(path);
    }

    /// <summary>
    /// Every read returns less than it was asked for, as a stream may.
    /// </summary>
    public bool ShortReads { get; set; }

    private sealed class ShortReadStream(string path) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 3));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 3)]);
    }

    public FileStream OpenWrite(string path, bool truncate = true) => new LocalFileSystem().OpenWrite(path, truncate);
    public bool DirectoryExists(string path) => Directory.Exists(path);
    public IReadOnlyList<StorageEntry> List(string path) =>
        FolderUnavailable == path ? throw new IOException("Listing unavailable.") : new LocalFileSystem().List(path);

    private readonly LocalFileSystem _inner = new();

    public long? FreeSpace { get; set; }

    public Func<string, long?>? FreeSpaceFor { get; set; }

    public int CorruptCopies { get; set; }

    public int Copies { get; private set; }

    public Exception? CopyFailure { get; set; }

    public bool CrashMidCopy { get; set; }

    /// <summary>
    /// The process dies when half of a copy to such a path is written.
    /// </summary>
    public Func<string, bool>? CrashCopyTo { get; set; }

    public HashSet<string> Undeletable { get; } = new(StringComparer.Ordinal);

    public Action<string>? BeforeDelete { get; set; }

    public ReplacementJournal? Replacements { get; set; }

    public Action<string, string>? BeforeMove { get; set; }

    public Action? CopyHook { get; set; }

    public Action<string, string>? AfterMove { get; set; }
    public Action<string>? BeforeFileExists { get; set; }
    public Action<string>? BeforeGetStamp { get; set; }

    /// <summary>
    /// Files the document provider of the collection shows and a plain path does not reach.
    /// </summary>
    public HashSet<string> ProviderOnly { get; } = new(StringComparer.Ordinal);

    public bool FileExists(string path)
    {
        BeforeFileExists?.Invoke(path);
        return ProviderOnly.Contains(path) || _inner.FileExists(path);
    }

    public FileStamp? GetStamp(string path)
    {
        BeforeGetStamp?.Invoke(path);
        return _inner.GetStamp(path);
    }

    public long GetFreeSpace(string path)
    {
        return FreeSpaceFor?.Invoke(path) ?? FreeSpace ?? _inner.GetFreeSpace(path);
    }

    public void CreateDirectory(string path)
    {
        _inner.CreateDirectory(path);
    }

    public System.Collections.Concurrent.ConcurrentQueue<string> Hashed { get; } = new();

    public Action<string>? HashHook { get; set; }

    public string ComputeSha256(string path)
    {
        Hashed.Enqueue(path);
        HashHook?.Invoke(path);
        return _inner.ComputeSha256(path);
    }

    /// <summary>
    /// Runs before the file of a copy is made: another program may take its name right then.
    /// </summary>
    public Action<string>? BeforeCopy { get; set; }

    public void Copy(string source, string destination, Action<long>? onChunk, CancellationToken cancellationToken)
    {
        BeforeCopy?.Invoke(destination);
        CopyFile(source, destination, onChunk, cancellationToken);
    }

    private void CopyFile(string source, string destination, Action<long>? onChunk, CancellationToken cancellationToken)
    {
        Copies++;
        if (CopyFailure is not null || CrashMidCopy || CrashCopyTo?.Invoke(destination) == true)
        {
            var bytes = File.ReadAllBytes(source);
            File.WriteAllBytes(destination, bytes.AsSpan(0, bytes.Length / 2).ToArray());
            throw CopyFailure ?? new SimulatedCrash("copy");
        }

        _inner.Copy(source, destination, onChunk, cancellationToken);
        CopyHook?.Invoke();
        if (CorruptCopies > 0)
        {
            CorruptCopies--;
            var bytes = File.ReadAllBytes(destination);
            bytes[bytes.Length / 2] ^= 0xFF;
            File.WriteAllBytes(destination, bytes);
        }
    }

    /// <summary>
    /// Runs before a verified replacement is checked: another writer may come right then.
    /// </summary>
    public Action<string, string>? BeforeReplace { get; set; }

    public FileStream OpenNew(string path) => _inner.OpenNew(path);

    public void CopyNew(string source, string destination, Action created, CancellationToken cancellationToken)
    {
        BeforeCopy?.Invoke(destination);
        _inner.OpenNew(destination).Dispose();
        created();
        // The name was free; the copy below makes the file itself.
        _inner.Delete(destination);
        try
        {
            CopyFile(source, destination, null, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // What this very call wrote, as the storage knows its own document.
            _inner.Delete(destination);
            throw;
        }
    }

    /// <summary>
    /// The shared collection folder. When set, a rename that touches it must stay within one folder, as the document provider
    /// of the Android collection allows.
    /// </summary>
    public string? DocumentTree { get; set; }

    public void Move(string from, string to)
    {
        if (DocumentTree is { } tree && (CollectionPaths.IsInside(from, tree) || CollectionPaths.IsInside(to, tree))
            && Path.GetDirectoryName(from) != Path.GetDirectoryName(to))
            throw new IOException("Collection publication must rename within its destination directory.");
        BeforeMove?.Invoke(from, to);
        _inner.Move(from, to);
        AfterMove?.Invoke(from, to);
    }

    public void Replace(string from, string to)
    {
        BeforeMove?.Invoke(from, to);
        if (Replacements is null) File.Move(from, to, overwrite: true);
        else Replacements.Replace(this, from, to);
        AfterMove?.Invoke(from, to);
    }

    public void Replace(string from, string to, string verifiedHash, string originalHash, Func<Action, bool>? exclusively = null)
    {
        BeforeReplace?.Invoke(from, to);
        if (Replacements is null)
        {
            this.Exchange(from, to, verifiedHash, originalHash, exclusively);
            return;
        }

        BeforeMove?.Invoke(from, to);
        Replacements.Replace(this, from, to, verifiedHash, originalHash, exclusively);
        AfterMove?.Invoke(from, to);
    }

    public void Delete(string path)
    {
        BeforeDelete?.Invoke(path);
        if (Undeletable.Contains(path))
        {
            throw new IOException("Cannot delete " + path);
        }

        _inner.Delete(path);
    }

    public void DeleteDirectoryIfEmpty(string path)
    {
        _inner.DeleteDirectoryIfEmpty(path);
    }

    public bool ListingUnavailable { get; set; }
    public string? FolderUnavailable { get; set; }
    public IEnumerable<string> EnumerateFiles(string folder)
    {
        if (ListingUnavailable) throw new IOException("Listing unavailable.");
        return _inner.EnumerateFiles(folder);
    }
}

/// <summary>
/// A temporary library with the publication protocol wired over it; <see cref="Restart"/> builds the protocol objects anew, as
/// after the process was killed.
/// </summary>
internal sealed class DataSafetyFixture : IAsyncDisposable
{
    private int _sources;

    private DataSafetyFixture(TempLibrary library)
    {
        Library = library;
        Directories = new AppDirectories(Path.Combine(library.Root, "files"), Path.Combine(library.Root, "nobackup"));
        Build(null);
    }

    public TempLibrary Library { get; }

    public AppDirectories Directories { get; }

    public FaultyFileSystem Files { get; private set; } = null!;

    public PublishJournal Journal { get; private set; } = null!;

    public Publisher Publisher { get; private set; } = null!;

    public Reconciler Reconciler { get; private set; } = null!;

    public M3u8Exporter Exporter() => new(Library.Database, Library.AppState, Files, Library.Log.For<M3u8Exporter>());

    public FileSwapService Swaps(ICrashPoint? crash = null, PlaybackFileLeases? leases = null,
        Core.Metadata.Outbound.ExternalServices? grants = null, Core.Analysis.CopyVerifier? verifier = null,
        Core.Analysis.IAudioAnalyzer? audio = null)
    {
        // The journal moves files only as the Android collection allows.
        Files.DocumentTree = Library.CollectionRoot;
        return new(Library.Writer, Files, Library.Storage, Directories, Library.Tags, Library.Events, Library.MediaIndex,
            Exporter(), Publisher, leases ?? new PlaybackFileLeases(), Library.ScanGate, crash ?? new NoCrashPoint(),
            Library.Time, Library.Log.For<FileSwapService>(), grants, verifier, audio);
    }

    public static async Task<DataSafetyFixture> CreateAsync()
    {
        return new DataSafetyFixture(await TempLibrary.CreateAsync());
    }

    /// <summary>
    /// The journal and publisher over a library another harness owns and disposes.
    /// </summary>
    public static DataSafetyFixture Over(TempLibrary library) => new(library);

    /// <summary>
    /// Builds the journal, the publisher and the reconciliation anew over the same database and disk.
    /// </summary>
    public void Restart(ICrashPoint? crash = null, Core.Metadata.Enrichment.FileRewriter? rewrites = null)
    {
        Build(crash, rewrites);
    }

    /// <summary>
    /// A tagged MP3 in the staging folder of a new job, the way an imported <c>content://</c> file would be.
    /// </summary>
    public string Stage(string title, string artist = "Кино", string? album = null, int? trackNo = null)
    {
        var folder = Path.Combine(Directories.StagingDirectory, "job" + (++_sources).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return AudioFiles.Tagged(Path.Combine(folder, title + ".mp3"), title, artist, album, trackNo: trackNo);
    }

    /// <summary>
    /// A tagged MP3 outside the collection, like a file of a folder found on the phone.
    /// </summary>
    public string External(string title, string artist = "Кино")
    {
        return AudioFiles.Tagged(Path.Combine(Library.Root, "Other", title + ".mp3"), title, artist);
    }

    public PublishRequest Share(string path)
    {
        return new PublishRequest(PublishKind.Share, path, Staging: true);
    }

    public IReadOnlyList<string> LibraryFiles()
    {
        return Directory.EnumerateFiles(Library.LibraryRoot, "*", SearchOption.AllDirectories).Order().ToList();
    }

    public long TrackCount()
    {
        return Library.Count("SELECT COUNT(*) FROM track");
    }

    public long JobCount(string state)
    {
        return Library.Count($"SELECT COUNT(*) FROM publish_job WHERE state = '{state}'");
    }

    public ValueTask DisposeAsync()
    {
        return Library.DisposeAsync();
    }

    private void Build(ICrashPoint? crash, Core.Metadata.Enrichment.FileRewriter? rewrites = null)
    {
        Files = new FaultyFileSystem();
        Journal = new PublishJournal(Library.Writer, Files, Library.Time);
        Publisher = new Publisher(
            Journal, Library.Writer, Files, Library.Tags, Library.MediaIndex, Library.Thumbnails, Library.Events, Library.Storage,
            Directories, crash ?? new NoCrashPoint(), Library.Time, Library.Log.For<Publisher>());
        Reconciler = new Reconciler(Journal, Publisher, Files, Library.Storage, Library.Log.For<Reconciler>(), rewrites: rewrites);
    }
}
