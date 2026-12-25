using System.IO.Compression;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Import;

/// <summary>
/// Streams by address: a dictionary of bytes, with failures on request.
/// </summary>
internal sealed class FakeImportStreams : IImportStreams
{
    private readonly Dictionary<string, byte[]> _data = new(StringComparer.Ordinal);

    public HashSet<string> Failing { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Addresses the provider refuses to open at all (a revoked grant): nothing is written for them.
    /// </summary>
    public HashSet<string> Refusing { get; } = new(StringComparer.Ordinal);

    public int Opened { get; private set; }

    public string Add(string name, byte[] bytes)
    {
        var address = "content://test/" + Uri.EscapeDataString(name);
        _data[address] = bytes;
        return address;
    }

    public Stream OpenRead(string reference)
    {
        Opened++;
        if (Refusing.Contains(reference))
        {
            throw new IOException("The provider refused the stream.");
        }

        if (Failing.Contains(reference))
        {
            // The sender took the access back after a part of the data: half of it arrives, then the read fails.
            var bytes = _data[reference];
            return new FailingStream(bytes.AsSpan(0, bytes.Length / 2).ToArray());
        }

        return _data.TryGetValue(reference, out var data) ? new MemoryStream(data)
            : new FileStream(reference.StartsWith("file:", StringComparison.Ordinal) ? new Uri(reference).LocalPath : reference, FileMode.Open, FileAccess.Read);
    }

    private sealed class FailingStream(byte[] head) : MemoryStream(head)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            if (read == 0)
            {
                throw new IOException("The sender closed the stream.");
            }

            return read;
        }
    }
}

/// <summary>
/// The publisher without a queue; a hook runs before every publication.
/// </summary>
internal sealed class DirectPublishing : IImportPublishing
{
    private readonly Func<Publisher> _publisher;

    public DirectPublishing(Func<Publisher> publisher)
    {
        _publisher = publisher;
    }

    public Action<PublishRequest>? BeforePublish { get; set; }

    public Func<PublishRequest, PublishRequest>? MarkSource { get; set; }

    public List<PublishRequest> Requests { get; } = [];

    public Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken cancellationToken)
    {
        request = MarkSource?.Invoke(request) ?? request;
        Requests.Add(request);
        BeforePublish?.Invoke(request);
        return KillableAsync(() => _publisher().PublishAsync(request, cancellationToken));
    }

    /// <summary>
    /// A simulated crash of the protocol stands for the process being killed: nothing of the import runs after it.
    /// </summary>
    private static async Task<PublishResult> KillableAsync(Func<Task<PublishResult>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (SimulatedCrash)
        {
            throw new OperationCanceledException("The process was killed.");
        }
    }

    public Task<PublishResult> RetryAsync(long jobId, CancellationToken cancellationToken)
    {
        return KillableAsync(() => _publisher().RetryAsync(jobId, cancellationToken));
    }
}

/// <summary>
/// The import over a temporary library with the publication protocol of data safety.
/// </summary>
internal sealed class ImportFixture : IAsyncDisposable
{
    private readonly IPhoneMusic? _phone;
    private readonly ZipLimits? _limits;

    private ImportFixture(DataSafetyFixture data, ZipLimits? limits, IPhoneMusic? phone)
    {
        _phone = phone;
        Data = data;
        _limits = limits;
        Build();
    }

    public DataSafetyFixture Data { get; }

    public TempLibrary Library => Data.Library;

    public FakeImportStreams Streams { get; private set; } = null!;

    public ImportStore Store { get; private set; } = null!;

    public ImportIntake Intake { get; private set; } = null!;

    public ImportService Service { get; private set; } = null!;

    public ImportProgressService Progress { get; private set; } = null!;

    public DirectPublishing Publishing { get; private set; } = null!;

    public ImportTypeDetector Detector { get; private set; } = null!;

    public List<ImportSummary> Summaries { get; } = [];

    /// <summary>
    /// The journal of the files held as better copies, when the fixture holds them (<see cref="HoldBetterCopies"/>).
    /// </summary>
    public FileSwapService? Swaps { get; private set; }

    /// <summary>
    /// The files held as better copies of tracks of the library («Присланный файл как кандидат замены»).
    /// </summary>
    public Core.Library.Health.ImportHold? Hold { get; private set; }

    /// <summary>
    /// Makes the import hold the files that are better copies of tracks of the library; the service is built again.
    /// </summary>
    /// <param name="crash">
    /// Where the journal of the held files is killed, until the next <see cref="Restart"/>.
    /// </param>
    /// <param name="decoder">
    /// The audio of the copy check of the journal; without it the journal checks nothing.
    /// </param>
    public void HoldBetterCopies(ICrashPoint? crash = null, Analysis.CopyVerificationStorageTests.Decoder? decoder = null)
    {
        _hold = true;
        _swapCrash = crash;
        _decoder = decoder;
        Service.Dispose();
        Progress.Dispose();
        Build();
    }

    private bool _hold;
    private ICrashPoint? _swapCrash;
    private Analysis.CopyVerificationStorageTests.Decoder? _decoder;

    public static async Task<ImportFixture> CreateAsync(ZipLimits? limits = null, IPhoneMusic? phone = null)
    {
        return new ImportFixture(await DataSafetyFixture.CreateAsync(), limits, phone);
    }

    /// <summary>
    /// The process is killed and started again: the publication protocol and the import are built anew over the same disk and database.
    /// </summary>
    public void Restart(Core.Metadata.Enrichment.FileRewriter? rewrites = null)
    {
        Service.Dispose();
        Progress.Dispose();
        _swapCrash = null;
        Data.Restart(rewrites: rewrites);
        Build();
    }

    /// <summary>
    /// A tagged MP3 as bytes.
    /// </summary>
    public byte[] Mp3(string title, string artist = "Кино", string? album = null, int? trackNo = null, byte[]? picture = null, int? year = null, string? comment = null)
    {
        var path = AudioFiles.Tagged(
            Path.Combine(Library.Root, "make", Guid.NewGuid().ToString("N") + ".mp3"), title, artist, album, trackNo: trackNo, picture: picture, year: year, comment: comment);
        return File.ReadAllBytes(path);
    }

    public ImportSource Source(string name, byte[] bytes)
    {
        return new ImportSource(Streams.Add(name, bytes), name, bytes.Length);
    }

    public async Task<long> ShareAsync(params ImportSource[] sources)
    {
        var batch = await Service.ReceiveAsync(ImportOrigin.Share, sources);
        await Service.WaitIdleAsync();
        return batch;
    }

    public async Task<IReadOnlyList<ImportItem>> ItemsAsync()
    {
        return await Store.GetAllItemsAsync();
    }

    public long Tracks()
    {
        return Library.Count("SELECT COUNT(*) FROM track");
    }

    public long Files()
    {
        return Library.Count("SELECT COUNT(*) FROM file");
    }

    public IReadOnlyList<string> StagingFiles()
    {
        return Directory.Exists(Data.Directories.StagingDirectory)
            ? Directory.EnumerateFiles(Data.Directories.StagingDirectory, "*", SearchOption.AllDirectories).Order().ToList()
            : [];
    }

    public ValueTask DisposeAsync()
    {
        Service.Dispose();
        Progress.Dispose();
        return Data.DisposeAsync();
    }

    private void Build()
    {
        Streams = new FakeImportStreams();
        Store = new ImportStore(Library.Writer, Library.Time);
        Intake = new ImportIntake(Store, Streams, new LocalStagingWriter(), Data.Files, Data.Directories, Library.Log.For<ImportIntake>());
        Detector = new ImportTypeDetector(Library.Tags, Library.Log.For<ImportTypeDetector>());
        var zip = new ZipExtractor(Detector, Data.Files, Library.Log.For<ZipExtractor>(), _limits);
        var covers = new AlbumCoverPublisher(Library.Writer, Data.Files, Library.Thumbnails, Library.Events, Library.Log.For<AlbumCoverPublisher>());
        Publishing = new DirectPublishing(() => Data.Publisher);
        Swaps = !_hold ? null : _decoder is null ? Data.Swaps(_swapCrash)
            : Data.Swaps(_swapCrash, verifier: new Core.Analysis.CopyVerifier(_decoder, new Acquisition.ReplacementReviewStateTests.Conditions(), Library.Time,
                Library.Log.For<Core.Analysis.CopyVerifier>()), audio: _decoder);
        Hold = Swaps is null ? null : new Core.Library.Health.ImportHold(Library.Writer, Swaps, Library.Tags, Data.Files, Data.Directories, Library.Time,
            Library.Log.For<Core.Library.Health.ImportHold>(), new Core.Library.Health.ReplacementRejections(Library.Writer, Library.Time));
        Service = new ImportService(
            Store, Intake, Detector, zip, Publishing, covers, Library.Storage, Data.Reconciler, Data.Files, Data.Directories, Library.Log.For<ImportService>(), _phone,
            new DeferredShares(Data.Directories, Streams, new LocalStagingWriter()), Hold);
        Progress = new ImportProgressService(Store, Library.Time, Library.Log.For<ImportProgressService>());
        Service.BatchFinished += (_, summary) =>
        {
            lock (Summaries)
            {
                Summaries.Add(summary);
            }
        };
    }
}

/// <summary>
/// ZIP archives built in memory.
/// </summary>
internal static class ZipBuilder
{
    public static byte[] Create(params (string Name, byte[] Data)[] entries)
    {
        return Create(CompressionLevel.Optimal, entries);
    }

    public static byte[] Create(CompressionLevel level, params (string Name, byte[] Data)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                var entry = archive.CreateEntry(name, level);
                using var output = entry.Open();
                output.Write(data);
            }
        }

        return stream.ToArray();
    }

    /// <summary>
    /// Sets the «encrypted» bit in every local and central header, the way a password-protected archive looks to a reader.
    /// </summary>
    public static byte[] MarkEncrypted(byte[] zip)
    {
        var copy = (byte[])zip.Clone();
        for (var i = 0; i + 10 < copy.Length; i++)
        {
            if (copy[i] == 0x50 && copy[i + 1] == 0x4B && copy[i + 2] == 0x03 && copy[i + 3] == 0x04)
            {
                copy[i + 6] |= 1;
            }
            else if (copy[i] == 0x50 && copy[i + 1] == 0x4B && copy[i + 2] == 0x01 && copy[i + 3] == 0x02)
            {
                copy[i + 8] |= 1;
            }
        }

        return copy;
    }
}
