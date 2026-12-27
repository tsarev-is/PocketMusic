using System.Net;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Sync;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Sources.Soulseek;

namespace PocketMusic.Tests.Sync;

/// <summary>
/// The system clock of a device that is wrong by a fixed time.
/// </summary>
internal sealed class ShiftedTime : TimeProvider
{
    public TimeSpan Shift { get; set; }

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Shift;
}

/// <summary>
/// A connection that breaks, or runs an action, when a chosen number of bytes has gone through it.
/// </summary>
internal sealed class TornStream(Stream inner, long limit, Action? act = null) : Stream
{
    private long _through;
    private bool _acted;

    /// <summary>
    /// The bytes that went through, both ways.
    /// </summary>
    public long Through => Interlocked.Read(ref _through);

    /// <summary>
    /// Breaks the connection now.
    /// </summary>
    public void Tear() => inner.Dispose();

    private void Count(int bytes)
    {
        if (Interlocked.Add(ref _through, bytes) < limit)
            return;
        if (act is null)
        {
            inner.Dispose();
            throw new IOException("The connection was torn.");
        }

        if (!_acted)
        {
            _acted = true;
            act();
        }
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        Count(read);
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Count(buffer.Length);
        await inner.WriteAsync(buffer, cancellationToken);
    }

    protected override void Dispose(bool disposing) => inner.Dispose();
}

/// <summary>
/// One device: a library with everything a sync needs around it.
/// </summary>
internal sealed class SyncSide : IAsyncDisposable
{
    private readonly PublishQueue _queue;

    private SyncSide(string name, TempLibrary library)
    {
        (Name, Library) = (name, library);
        Safety = DataSafetyFixture.Over(library);
        Safety.Restart(new ActingCrashPoint(CrashSteps.Renamed, () =>
        {
            if (Dies)
                throw new SimulatedCrash(CrashSteps.Renamed);
        }));
        Files = Safety.Files;
        _queue = new(Safety.Publisher, Safety.Reconciler, library.Log.For<PublishQueue>());
        var rewriter = new FileRewriter(library.Writer, Files, library.Tags, new TagWriter(library.Log.For<TagWriter>(), new LocalFileSystem()),
            library.MediaIndex, library.Events, library.Storage, new NoCrashPoint(), new FakePlaying(), library.Time, library.Log.For<FileRewriter>(), library.ScanGate,
            pictureFolder: Path.Combine(library.Root, "album-pictures"));
        Tags = new(library.Writer, rewriter, library.Tags, Files, library.Storage, Path.Combine(library.Root, "owner-covers"), library.Time, library.Log.For<OwnerTagEditor>());
        Favorites = new(library.Writer, new(new(library.Writer), Time), library.Events);
        Reactions = new(library.Writer, Time, Favorites);
        Playlists = new(library.Writer, Time);
        Covers = new(library.Writer, Files, library.Thumbnails, library.Events, library.Log.For<AlbumCoverPublisher>(), tags: library.Tags);
        Synced = new(library.Writer, _queue, library.Commands, Tags, Reactions, Favorites, Playlists, Covers, Files, library.Storage, Safety.Directories, library.Events, Time,
            library.Log.For<SyncLibrary>());
        Editions = new(library.Writer, Time);
        Podcasts = new(library.Writer, Time, Path.Combine(library.Root, "podcasts"));
        Settings = new(library.Writer, Time, library.Log.For<SettingsStore>());
        Moments = new(library.Writer, Editions, Settings, Podcasts, Playing, Time, library.Log.For<SyncMoments>());
        Device = Create();
    }

    public string Name { get; }

    public TempLibrary Library { get; }

    public DataSafetyFixture Safety { get; }

    public FaultyFileSystem Files { get; }

    public ShiftedTime Time { get; } = new();

    public FakeSoulseekSecrets Secrets { get; } = new();

    public OwnerTagEditor Tags { get; }

    public FavoritesService Favorites { get; }

    public TasteReactions Reactions { get; }

    public PlaylistService Playlists { get; }

    public AlbumCoverPublisher Covers { get; }

    public SyncLibrary Synced { get; }

    public FakePlaying Playing { get; } = new();

    public EditionStore Editions { get; }

    public PodcastStore Podcasts { get; }

    public SettingsStore Settings { get; }

    public SyncMoments Moments { get; }

    public DeviceSync Device { get; private set; }

    /// <summary>
    /// What stands between the socket and the protocol.
    /// </summary>
    public Func<Stream, Stream>? Wrap { get; set; }

    /// <summary>
    /// Whether the device is in a network.
    /// </summary>
    public bool IsOnline { get; set; } = true;

    /// <summary>
    /// Whether the app dies when a file has its place in the collection and the library does not know it yet.
    /// </summary>
    public bool Dies { get; set; }

    /// <summary>
    /// The phases the last syncs went through.
    /// </summary>
    public List<SyncStatus> Seen { get; } = [];

    public static async Task<SyncSide> CreateAsync(string name)
    {
        var side = new SyncSide(name, await TempLibrary.CreateAsync());
        await side.Safety.Reconciler.ReconcileAsync(CancellationToken.None);
        return side;
    }

    /// <summary>
    /// Cancelled when the system ends the job around a sync.
    /// </summary>
    public CancellationTokenSource SystemStop { get; set; } = new();

    private sealed class Keeper(SyncSide side) : ISyncKeeper
    {
        public string DeviceName => side.Name;

        public Task RunAsync(Func<CancellationToken, Task> work) => work(side.SystemStop.Token);
    }

    private DeviceSync Create()
    {
        var device = new DeviceSync(Synced, Moments, new(Settings), Secrets, Safety.Directories, new Keeper(this), Time, Library.Log.For<DeviceSync>())
        {
            Ports = [0], SearchTime = TimeSpan.FromSeconds(2), Addresses = () => IsOnline ? [IPAddress.Loopback] : [], Wrap = stream => Wrap?.Invoke(stream) ?? stream,
        };
        device.Changed += () =>
        {
            lock (Seen)
                Seen.Add(device.Status);
        };
        return device;
    }

    /// <summary>
    /// The app is started anew.
    /// </summary>
    public void Restart()
    {
        Device.Dispose();
        Device = Create();
    }

    /// <summary>
    /// Puts a file into the library folder. Each sound is other audio, the same one is the same recording. Two files of one name are the same song
    /// when they last equally long.
    /// </summary>
    public string Put(string title, int sound, string artist = "Artist", string? album = null, int? number = null, string? folder = null, int size = 0, int seconds = 1)
    {
        var path = AudioFiles.Tagged(Library.Lib(folder ?? artist, title + ".mp3"), title, artist, album, trackNo: number, comment: size == 0 ? null : new string('x', size));
        using var file = File.OpenWrite(path);
        file.Position = file.Length;
        for (var i = 1; i < seconds; i++)
            file.Write(File.ReadAllBytes(AudioFiles.Fixture("plain.mp3")));
        file.Position = file.Length - 40;
        file.Write([(byte)sound, (byte)(sound >> 8), 0x55, 0x33]);
        return path;
    }

    public async Task PutAsync(params (string Title, int Sound)[] tracks)
    {
        foreach (var (title, sound) in tracks)
            Put(title, sound);
        await Library.ScanAsync();
    }

    public long Track(string title) => Library.Read(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "SELECT coalesce(max(t.id), 0) FROM track t JOIN recording r ON r.id = t.recording_id WHERE t.state = 'active' AND r.title = $t";
        command.Parameters.AddWithValue("$t", title);
        return (long)command.ExecuteScalar()!;
    });

    /// <summary>
    /// Everything of the library a sync carries, as one text.
    /// </summary>
    public string Content => string.Join('\n', Lines(
        """
        SELECT 'track ' || r.title || ' / ' || coalesce((SELECT a.name FROM recording_credit rc JOIN artist a ON a.id = rc.artist_id WHERE rc.recording_id = r.id
                AND rc.role = 'primary' ORDER BY rc.position LIMIT 1), '') || ' / ' || coalesce(rel.title, '')
            || CASE WHEN EXISTS (SELECT 1 FROM feedback f WHERE f.target_type = 'recording' AND f.target_id = r.id AND f.kind = 'like') THEN ' like' ELSE '' END
        FROM track t JOIN recording r ON r.id = t.recording_id LEFT JOIN release rel ON rel.id = t.release_id WHERE t.state = 'active' ORDER BY 1
        """).Concat(Lines("SELECT 'never ' || a.name FROM feedback f JOIN artist a ON a.id = f.target_id WHERE f.target_type = 'artist' AND f.kind = 'never' ORDER BY 1"))
        .Concat(Lines(
            """
            SELECT 'list ' || p.name || ': ' || coalesce((SELECT group_concat(title, ', ') FROM (SELECT r.title FROM playlist_item i JOIN track t ON t.id = i.track_id
                JOIN recording r ON r.id = t.recording_id WHERE i.playlist_id = p.id AND t.state = 'active' ORDER BY i.pos)), '') FROM playlist p ORDER BY 1
            """)));

    public string[] Lines(string sql) => Library.Read(c =>
    {
        var lines = new List<string>();
        using var command = c.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        while (reader.Read())
            lines.Add(reader.GetString(0));
        return lines.ToArray();
    });

    /// <summary>
    /// Runs a statement in the library.
    /// </summary>
    public Task DoAsync(string sql) => Library.Writer.ExecuteAsync(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    });

    /// <summary>
    /// The clock of the device is wrong: also the times that were written so far.
    /// </summary>
    public async Task SetClockAsync(TimeSpan shift)
    {
        Time.Shift = shift;
        await DoAsync($"UPDATE sync_change SET at = at + {(long)shift.TotalMilliseconds}");
    }

    /// <summary>
    /// The backups of this device and the way back to them, over the same library.
    /// </summary>
    public BackupFixture Backup => field ??= BackupFixture.Over(Safety);

    /// <summary>
    /// Replaces the library by the one of its last backup, as the owner does.
    /// </summary>
    public async Task RestoreAsync()
    {
        var rig = RestoreRig.For(Backup, migrations: [.. Core.Library.Data.MigrationRunner.LoadEmbedded()]);
        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), password: null, includeHistory: false), Is.EqualTo(Core.DataSafety.Restore.RestoreStatus.Ready));
        await Favorites.RefreshAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Device.Dispose();
        _queue.Dispose();
        Favorites.Dispose();
        await Library.DisposeAsync();
    }
}

/// <summary>
/// A computer and a phone in one process, connected over the loopback interface.
/// </summary>
internal sealed class SyncPair : IAsyncDisposable
{
    private SyncPair(SyncSide host, SyncSide guest) => (Host, Guest) = (host, guest);

    public SyncSide Host { get; }

    public SyncSide Guest { get; }

    public static async Task<SyncPair> CreateAsync() => new(await SyncSide.CreateAsync("Computer"), await SyncSide.CreateAsync("Phone"));

    /// <summary>
    /// Two devices of several; they are disposed by whoever made them.
    /// </summary>
    public static SyncPair Of(SyncSide host, SyncSide guest) => new(host, guest);

    /// <summary>
    /// Opens the page of the computer and waits for its code.
    /// </summary>
    public async Task<SyncOffer> OpenAsync()
    {
        Host.Device.Open();
        await UntilAsync(() => Host.Device.Port != 0 || Host.Device.Status.Phase == SyncPhase.Stopped);
        if (Host.Device.Status.Phase == SyncPhase.Done || Host.Device.Port != 0)
            Host.Device.Dismiss();
        await UntilAsync(() => Host.Device.Status.Offer is not null || Host.Device.Status.Phase == SyncPhase.Stopped);
        return Host.Device.Status.Offer ?? throw new AssertionException("No code: " + Host.Device.Status);
    }

    /// <summary>
    /// One whole sync, paired at the first time.
    /// </summary>
    public async Task<(SyncStatus Host, SyncStatus Guest)> SyncAsync()
    {
        foreach (var side in new[] { Host, Guest })
        {
            side.Device.Dismiss();
            lock (side.Seen)
                side.Seen.Clear();
        }

        var offer = await OpenAsync();
        var known = await Guest.Device.DevicesAsync();
        await (known?.FirstOrDefault(d => d.IsComputer && d.Name == Host.Name) is { } computer ? Guest.Device.SyncAsync(computer.Id) : Guest.Device.PairAsync(offer.Picture)).WaitAsync(TimeSpan.FromSeconds(60));
        await UntilAsync(() => !Host.Device.Status.IsRunning);
        return (Host.Device.Status, Guest.Device.Status);
    }

    /// <summary>
    /// A sync that has to succeed.
    /// </summary>
    public async Task<(SyncResult Host, SyncResult Guest)> SyncedAsync()
    {
        var (host, guest) = await SyncAsync();
        Assert.That(guest.Phase, Is.EqualTo(SyncPhase.Done), guest + "\n" + string.Join('\n', Guest.Library.Log.Entries) + "\n" + string.Join('\n', Host.Library.Log.Entries));
        Assert.That(host.Phase, Is.EqualTo(SyncPhase.Done), host.ToString());
        return (host.Result!, guest.Result!);
    }

    public static async Task UntilAsync(Func<bool> done)
    {
        for (var i = 0; !done(); i++)
        {
            if (i > 1000)
                throw new AssertionException("It did not happen in time.");
            await Task.Delay(20);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Guest.DisposeAsync();
        await Host.DisposeAsync();
    }
}
