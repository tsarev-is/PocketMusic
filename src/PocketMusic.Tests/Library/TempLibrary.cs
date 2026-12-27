using PocketMusic.Core.Analysis;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.Core.Worker;

namespace PocketMusic.Tests.Library;

/// <summary>
/// A collection folder and a library database in a temporary directory, with every library service wired to fake ports.
/// </summary>
internal sealed class TempLibrary : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private TempLibrary(string root, ScannerOptions? options, Func<TempLibrary, IFileFacts>? facts = null)
    {
        Root = root;
        CollectionRoot = Path.Combine(root, "Music", "PocketMusic");
        LibraryRoot = CollectionPaths.Library(CollectionRoot);
        InboxRoot = CollectionPaths.Inbox(CollectionRoot);
        Directory.CreateDirectory(LibraryRoot);
        Directory.CreateDirectory(InboxRoot);
        Storage = new FakeStorageAccess(CollectionRoot);
        Database = new LibraryDatabase(Path.Combine(root, "files", "db", "library.db"));
        Writer = new LibraryDbWriter(Database, Log.For<LibraryDbWriter>(), [new AlbumAnalysisRefresh(Log.For<AlbumAnalysisRefresh>()).Flush], Events);
        AppState = new AppStateStore(Writer);
        Events.Changed += (_, change) =>
        {
            lock (Changes)
            {
                Changes.Add(change);
            }
        };
        Progress = new ScanProgressReporter(Time);
        Facts = facts?.Invoke(this);
        Tags = new TagReader(Log.For<TagReader>(), new Core.Platform.LocalFileSystem(), Facts);
        Indexer = new LibraryIndexer(Writer, Storage, Events, Time);
        Thumbnails = new ThumbnailCache(Path.Combine(root, "cache", "thumbnails"), Writer, Renderer, Tags, Log.For<ThumbnailCache>(), new Core.Platform.LocalFileSystem());
        Scanner = new LibraryScanner(
            Writer, Tags, Storage, Reservations, Reconciliation, AppState, Events, Progress, Thumbnails, Time,
            Log.For<LibraryScanner>(), new Core.Platform.LocalFileSystem(), options, ScanGate);
        Purger = new TrashPurger(Writer, Storage, MediaIndex, Events, Time, Log.For<TrashPurger>(), new Core.Platform.LocalFileSystem());
        Commands = new LibraryCommands(Writer, Purger, Scanner, Events, Time);
        Queries = new LibraryQueries(Database);
        SearchIndex = new SearchIndexMaintainer(Writer, Database, Storage, Progress, Log.For<SearchIndexMaintainer>());
        Search = new SearchService(Database, SearchIndex, Log.For<SearchService>());
    }

    public string Root { get; }

    public string CollectionRoot { get; }

    public string LibraryRoot { get; }

    public string InboxRoot { get; }

    public TestLog Log { get; } = new();

    public FakeTimeProvider Time { get; } = new(Start);

    public FakeStorageAccess Storage { get; }

    public FakePathReservations Reservations { get; } = new();

    public FakeReconciliation Reconciliation { get; } = new();

    public FakeMediaIndexNotifier MediaIndex { get; } = new();

    public FakeThumbnailRenderer Renderer { get; } = new();

    public LibraryDatabase Database { get; }

    /// <summary>
    /// Who does the large calculations; nobody but the services themselves, unless a test sets it.
    /// </summary>
    public IHeavyQueries? Heavy { get; set; }

    public LibraryDbWriter Writer { get; }

    public AppStateStore AppState { get; }

    public LibraryEvents Events { get; } = new();

    public List<LibraryChange> Changes { get; } = [];

    public ScanProgressReporter Progress { get; }

    /// <summary>
    /// Reads the files in another process, when the library was made with one.
    /// </summary>
    public IFileFacts? Facts { get; }

    public TagReader Tags { get; }

    public LibraryIndexer Indexer { get; }

    public ThumbnailCache Thumbnails { get; }

    public CollectionScanGate ScanGate { get; } = new();

    public LibraryScanner Scanner { get; }

    public TrashPurger Purger { get; }

    public LibraryCommands Commands { get; }

    public LibraryQueries Queries { get; }

    public SearchIndexMaintainer SearchIndex { get; }

    public SearchService Search { get; }

    internal static TempLibrary CreateUnmigrated(ScannerOptions? options = null, Func<TempLibrary, IFileFacts>? facts = null) =>
        new(Path.Combine(Path.GetTempPath(), "pocketmusic-lib-" + Guid.NewGuid().ToString("N")), options, facts);

    public static async Task<TempLibrary> CreateAsync(bool firstRunDone = true, ScannerOptions? options = null, Func<TempLibrary, IFileFacts>? facts = null)
    {
        var library = CreateUnmigrated(options, facts);
        await library.Writer.MigrateAsync(new MigrationRunner());
        await library.SearchIndex.EnsureAsync();
        if (firstRunDone)
        {
            await library.AppState.SetAsync(AppStateStore.AccessStepDone, "1");
        }

        return library;
    }

    /// <summary>
    /// Absolute path inside <c>Library/</c>.
    /// </summary>
    public string Lib(params string[] parts)
    {
        return Path.Combine([LibraryRoot, .. parts]);
    }

    public Task<ScanResult> ScanAsync()
    {
        return Scanner.ScanAsync(ScanScope.Full);
    }

    public T Read<T>(Func<SqliteConnection, T> read)
    {
        return Database.Read(read);
    }

    public long Count(string sql)
    {
        return Read(c =>
        {
            using var command = c.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        });
    }

    public Task<IndexOutcome> IndexAsync(string path, TagSnapshot tags, string? sha256 = null)
    {
        var info = new FileInfo(path);
        var size = info.Exists ? info.Length : 1000;
        var mtime = info.Exists ? new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds() : 1;
        return Indexer.IndexAsync(
            new FileFacts(path, size, mtime, SniffResult.Ok(ContainerKind.Mp3, "mp3")),
            tags,
            sha256,
            Provenance.LocalScan);
    }

    public async ValueTask DisposeAsync()
    {
        Scanner.Dispose();
        (Facts as IDisposable)?.Dispose();
        SearchIndex.Dispose();
        await Writer.DisposeAsync();
        // Only this library's pool: the fixtures running beside it keep theirs.
        Database.ClearPool();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
