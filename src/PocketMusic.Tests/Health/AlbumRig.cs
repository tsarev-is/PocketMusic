using System.Text.Json;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library;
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
/// A library with scattered tracks of albums MusicBrainz knows.
/// </summary>
internal sealed class AlbumRig : IAsyncDisposable
{
    public const string Artist = "Brad Sucks";
    private readonly long _length;

    private AlbumRig(MetadataRig rig)
    {
        Rig = rig;
        var sample = AudioFiles.Tagged(Path.Combine(rig.Library.Root, "sample.mp3"), "x");
        _length = rig.DurationOf(sample);
        Build();
    }

    public MetadataRig Rig { get; }

    public TempLibrary Library => Rig.Library;

    public AlbumRegroups Albums { get; private set; } = null!;

    /// <summary>
    /// The album pages of YouTube Music.
    /// </summary>
    public FakeTracklists Pages { get; } = new();

    public static OutboundIntent Intent => OutboundIntent.AutomaticEnrichment(() => true, wifiOnly: true);

    public static async Task<AlbumRig> CreateAsync() => new(await MetadataRig.CreateAsync());

    /// <summary>
    /// Albums over a library another fixture owns.
    /// </summary>
    public static AlbumRig Over(MetadataRig rig) => new(rig);

    /// <summary>
    /// A fact of a file with the recording AcoustID heard in it.
    /// </summary>
    public sealed record Added(long File, long Track, string Path);

    /// <summary>
    /// A track of an edition.
    /// </summary>
    public sealed record Song(string Recording, string Title);

    public static IReadOnlyList<Song> Songs(int count, string prefix = "rec") => [.. Enumerable.Range(1, count).Select(i => new Song($"{prefix}{i}", $"{prefix} song {(char)('A' + i - 1)}"))];

    // As after the process was killed and started again.
    public void Build(string? crashAt = null)
    {
        Rig.Build(crashAt is null ? null : new ThrowingCrashPoint(crashAt));
        Albums = new AlbumRegroups(Library.Writer, Rig.Rewriter, Library.Tags, Rig.Client, Rig.Services, Library.Time, Library.Log.For<AlbumRegroups>(), Rig.Covers,
            tracklists: Pages);
    }

    /// <summary>
    /// Makes MusicBrainz know a release group with its editions.
    /// </summary>
    public void Knows(string group, string title, string artist, params (string Id, string? Date, IReadOnlyList<Song>[] Discs)[] editions)
    {
        var credit = new[] { new { name = artist, joinphrase = "", artist = new { id = "artist-" + artist, name = artist } } };
        var groupNode = new Dictionary<string, object?> { ["id"] = group, ["title"] = title, ["primary-type"] = "Album", ["first-release-date"] = editions[0].Date };
        var releases = editions.Select(e => new Dictionary<string, object?>
        {
            ["id"] = e.Id, ["title"] = title, ["status"] = "Official", ["date"] = e.Date, ["country"] = "US", ["artist-credit"] = credit, ["release-group"] = groupNode,
            ["media"] = e.Discs.Select((disc, d) => new Dictionary<string, object?>
            {
                ["position"] = d + 1, ["track-count"] = disc.Count,
                ["tracks"] = disc.Select((s, i) => new Dictionary<string, object?>
                {
                    ["number"] = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), ["position"] = i + 1, ["title"] = s.Title, ["length"] = _length,
                    ["recording"] = new { id = s.Recording, title = s.Title },
                }).ToList(),
            }).ToList(),
        }).ToList();
        Rig.Network.Json(u => u.AbsolutePath == "/ws/2/release" && u.Query.Contains("release-group=" + group + "&", StringComparison.Ordinal),
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["release-count"] = releases.Count, ["releases"] = releases }));
        foreach (var release in releases)
        {
            Rig.Network.Json(FakeWeb.Path("/ws/2/release/" + release["id"]), JsonSerializer.Serialize(release));
        }

        foreach (var song in editions.SelectMany(e => e.Discs).SelectMany(d => d).DistinctBy(s => s.Recording))
        {
            var on = editions.Where(e => e.Discs.Any(d => d.Any(s => s.Recording == song.Recording))).Select(e => new Dictionary<string, object?>
            {
                ["id"] = e.Id, ["title"] = title, ["status"] = "Official", ["date"] = e.Date, ["release-group"] = groupNode,
            }).ToList();
            Remember(song, on, credit);
        }
    }

    private readonly Dictionary<string, List<Dictionary<string, object?>>> _releases = [];

    // A recording may be on several albums: each call adds its editions.
    private void Remember(Song song, List<Dictionary<string, object?>> releases, object credit)
    {
        var all = _releases.TryGetValue(song.Recording, out var known) ? known : _releases[song.Recording] = [];
        all.AddRange(releases);
        Rig.Network.Json(FakeWeb.Path("/ws/2/recording/" + song.Recording), JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = song.Recording, ["title"] = song.Title, ["length"] = _length, ["artist-credit"] = credit, ["releases"] = all,
        }));
    }

    /// <summary>
    /// Puts a file into the collection, recognized as a recording.
    /// </summary>
    public async Task<Added> AddAsync(string relative, Song song, string? album = null, int? number = null, int? disc = null, int? year = null, bool recognized = true,
        byte[]? picture = null, string basis = "plain.mp3", string? albumArtist = null, string? title = null)
    {
        var path = AudioFiles.Tagged(Library.Lib(relative.Split('/')), title ?? song.Title, Artist, album, albumArtist, number, disc, year, picture: picture, basis: basis);
        var sniff = ContainerSniffer.Sniff(path);
        var facts = new FileFacts(path, new FileInfo(path).Length, new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds(), sniff, null);
        var outcome = await Library.Indexer.IndexAsync(facts, Library.Tags.Read(path, sniff), Rig.Files.ComputeSha256(path), new Provenance(ProvenanceSource.LocalScan, null, null));
        await Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE file_analysis SET state = 'done', fingerprint = 'AQAA' WHERE file_id = @f", ("@f", outcome.FileId));
            if (recognized)
            {
                c.Execute("UPDATE file_analysis SET acoustid_state = 'confirmed', acoustid_recording_mbid = @m WHERE file_id = @f", ("@m", song.Recording), ("@f", outcome.FileId));
            }
        });
        return new Added(outcome.FileId, outcome.TrackId!.Value, path);
    }

    /// <summary>
    /// Makes files one import.
    /// </summary>
    public Task ImportedTogetherAsync(params Added[] files) => Library.Writer.ExecuteAsync(c =>
    {
        var batch = c.Insert("INSERT INTO import_batch (origin, created_at) VALUES ('share', 0)");
        foreach (var file in files)
        {
            c.Execute("INSERT INTO import_item (batch_id, display_name, source_ref, kind, state, track_id, created_at) VALUES (@b, @n, @n, 'audio', 'done', @t, 0)",
                ("@b", batch), ("@n", Path.GetFileName(file.Path)), ("@t", file.Track));
        }
    });

    /// <summary>
    /// One pass over everything that is due.
    /// </summary>
    public async Task<int> PassAsync()
    {
        var gathered = 0;
        foreach (var (id, _) in await Albums.DueAsync(default))
        {
            gathered += await Albums.CheckAsync(id, Intent, null, default);
        }

        return gathered;
    }

    public string PathOf(Added file) => Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", file.File)))!;

    public string Relative(Added file) => Path.GetRelativePath(Library.LibraryRoot, PathOf(file)).Replace(Path.DirectorySeparatorChar, '/');

    public TagSnapshot TagsOf(Added file) => Rig.TagsOf(PathOf(file));

    public long? AlbumOf(Added file) => Library.Read(c => c.Scalar<long?>("SELECT release_id FROM track WHERE id = @t", ("@t", file.Track)));

    public long ChangeId(string state = "done") => Library.Read(c => c.Scalar<long>("SELECT id FROM album_change WHERE state = @s ORDER BY id DESC", ("@s", state)));

    // Every file of the folder of the library, so that nothing is lost and nothing is left over.
    public IReadOnlyList<string> Disk() => [.. Directory.EnumerateFiles(Library.LibraryRoot, "*", SearchOption.AllDirectories)
        .Select(p => Path.GetRelativePath(Library.LibraryRoot, p).Replace(Path.DirectorySeparatorChar, '/')).Order(StringComparer.Ordinal)];

    public async Task<IReadOnlyList<string>> SharedAsync() => [.. (await new SharingIndex(Library.Database).ReadAsync())
        .Select(f => Path.GetRelativePath(Library.LibraryRoot, f.Path).Replace(Path.DirectorySeparatorChar, '/'))];

    public ValueTask DisposeAsync() => Rig.DisposeAsync();
}

/// <summary>
/// The tracklists of YouTube Music, as a test sets them.
/// </summary>
internal sealed class FakeTracklists : IAlbumTracklists
{
    public Dictionary<string, IReadOnlyList<AlbumCopyTrack>> Albums { get; } = [];

    public List<string> Asked { get; } = [];

    public bool Offline { get; set; }

    public Task<IReadOnlyList<AlbumCopyTrack>> ReadAsync(string id, OutboundIntent intent, CancellationToken token)
    {
        Asked.Add(id);
        return Offline ? throw new HttpRequestException("Offline") : Task.FromResult(Albums.GetValueOrDefault(id) ?? []);
    }
}
