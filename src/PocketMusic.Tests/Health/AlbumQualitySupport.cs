using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Search;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The check of the downloaded albums over a library, with the answers of the sources given by the test, or over the real client of YouTube Music
/// on a fake network.
/// </summary>
internal sealed class AlbumQualityRig : IAsyncDisposable
{
    private AlbumQualityRig(DiscographyRig albums)
    {
        Discography = albums;
        var library = Library;
        var swaps = H.Swaps();
        var rejections = new ReplacementRejections(library.Writer, library.Time);
        var replacement = new AlbumReplacement(library.Writer, swaps, H.Store, H.Safety.Directories, rejections, library.Time, library.Log.For<AlbumReplacement>());
        Albums = replacement;
        Swaps = swaps;
        var tracks = new BetterCopySearch(library.Writer, OnlineRig.Create(library, new FakeSource(), H.Network), rejections, swaps, H.Coordinator, library.Time,
            library.Log.For<BetterCopySearch>(), Quality);
        Copies = new AlbumBetterCopy(library.Writer, albums.Downloads, rejections, replacement, tracks, H.Coordinator, library.Log.For<AlbumBetterCopy>());
        Offers = new AlbumQualityOffers(library.Writer, library.Time, Quality);
        var calm = new BackgroundCalm(Presence, Playing, H.Network);
        Calm = calm;
        Check = new AlbumQualityCheck(Offers, Copies, Services, calm, library.Time, library.Log.For<AlbumQualityCheck>(), isWarm: () => Warm)
        {
            Search = async (album, token) =>
            {
                Asked.Add(album.Title);
                Intents.Add(OutboundIntent.CurrentAutomatic?.Intent);
                return await Answer(album, token).ConfigureAwait(false);
            },
            TrackSearch = async (track, token) =>
            {
                AskedTracks.Add(track.Title);
                Intents.Add(OutboundIntent.CurrentAutomatic?.Intent);
                return await TrackAnswer(track, token).ConfigureAwait(false);
            },
        };
        RealCheck = new AlbumQualityCheck(Offers, Copies, Services, calm, library.Time, library.Log.For<AlbumQualityCheck>());
    }

    public DiscographyRig Discography { get; }

    public DownloadHarness H => Discography.Work;

    public TempLibrary Library => H.Library;

    public Microsoft.Extensions.Time.Testing.FakeTimeProvider Time => Library.Time;

    public ExternalServices Services => Discography.Metadata.Services;

    public AppPresence Presence { get; } = new();

    public FakePlaying Playing { get; } = new();

    public bool Warm { get; set; }

    /// <summary>
    /// Whether nobody uses the phone and no music plays.
    /// </summary>
    public BackgroundCalm Calm { get; }

    /// <summary>
    /// «Достаточное качество» of the owner.
    /// </summary>
    public QualitySettings Quality { get; } = new(new MemorySettings());

    public AlbumBetterCopy Copies { get; }

    /// <summary>
    /// The replacement of whole albums the copies go through.
    /// </summary>
    public AlbumReplacement Albums { get; }

    /// <summary>
    /// The journal of the replaced files.
    /// </summary>
    public Core.DataSafety.Publishing.FileSwapService Swaps { get; }

    public AlbumQualityOffers Offers { get; }

    /// <summary>
    /// The check whose sources answer with <see cref="Answer"/>.
    /// </summary>
    public AlbumQualityCheck Check { get; }

    /// <summary>
    /// The check that asks the fake network.
    /// </summary>
    public AlbumQualityCheck RealCheck { get; }

    public List<string> Asked { get; } = [];

    /// <summary>
    /// The single tracks the sources were asked about.
    /// </summary>
    public List<string> AskedTracks { get; } = [];

    /// <summary>
    /// What the sources answer about a single track: nothing better, by default.
    /// </summary>
    public Func<TrackCopyFacts, CancellationToken, Task<BetterCopySnapshot>> TrackAnswer { get; set; } = (_, _) => Task.FromResult(NothingForTrack());

    public List<OutboundIntent?> Intents { get; } = [];

    public Func<AlbumCopyFacts, CancellationToken, Task<AlbumCopyChoices>> Answer { get; set; } = (album, _) => Task.FromResult(Found(album, "mp3", 320));

    public static async Task<AlbumQualityRig> CreateAsync(bool on = true)
    {
        var rig = new AlbumQualityRig(new DiscographyRig(await DownloadHarness.CreateAsync()));
        if (on)
            await rig.Services.AlbumQuality.SetAsync(true);
        return rig;
    }

    public static AlbumCopyChoices Found(AlbumCopyFacts album, string codec, int kbps, bool failed = false, bool partial = false) =>
        new(BetterCopyChoices.Choose(album.Quality, null, [new CopyCandidate(new CandidateRef("Soulseek:" + codec + kbps), "Soulseek",
                new QualityFacts(codec, kbps) { Evidence = QualityEvidence.Declared }) { Coverage = $"{(partial ? 1 : album.Tracks.Count)}/{album.Tracks.Count}", IsPartial = partial }], new HashSet<string>()),
            Prepared(album, failed));

    /// <summary>
    /// The last answer of the sources about a track: the copies they have, or none.
    /// </summary>
    public static BetterCopySnapshot ForTrack(TrackCopyFacts track, bool failed = false, params (string Source, string Codec, int Kbps)[] copies)
    {
        var raws = copies.Select((copy, i) => new RawResult(RawKind.Track, copy.Source, "id" + i, track.Title, track.Artists, track.Album, track.DurationMs, 1)
        {
            Format = new AudioFormat(copy.Codec, copy.Kbps),
        }).ToList();
        var candidates = raws.Select(raw => BetterCopySearch.Candidate(ResultNormalizer.Normalize(raw), track, raw.Source)).ToList();
        return new BetterCopySnapshot(BetterCopyChoices.Choose(track.Quality, track.Version, candidates, new HashSet<string>()), false, false,
            [new SourceState("Soulseek", failed ? SourceStatus.Failed : SourceStatus.Done, null, copies.Length)])
        {
            Copies = candidates.Zip(raws).ToDictionary(pair => pair.First.Ref.Key, pair => ResultNormalizer.Normalize(pair.Second)),
        };
    }

    private static BetterCopySnapshot NothingForTrack() =>
        new(new BetterCopyChoices(BetterCopyState.NoneBetter, [], [], []), false, false, [new SourceState("Soulseek", SourceStatus.Done, null, 0)]);

    /// <summary>
    /// A copy of the whole album that a source really has: the files of a Soulseek peer, or a playlist of YouTube Music.
    /// </summary>
    public static AlbumCopyChoices FoundCopy(AlbumCopyFacts album, string codec, int kbps, string source = SourceIds.Soulseek)
    {
        var edition = album.Edition;
        var peer = new Core.Sources.Soulseek.SoulseekPeer("peer", true, 0, 100_000);
        var soulseek = source == SourceIds.Soulseek;
        var files = edition.Tracks.Select(track =>
        {
            var hit = new Core.Sources.Soulseek.SoulseekHit(peer, new($"Music\\{album.Title}\\{track.Number:00} {track.Title}.{codec}", 5_000_000 + track.Position));
            return soulseek
                ? new AlbumCopyTrack(track.Position, Core.Sources.Soulseek.SoulseekReference.Id(hit), track.Title, track.DurationMs, hit.File.Size,
                    Core.Sources.Soulseek.SoulseekReference.Address(hit))
                : new AlbumCopyTrack(track.Position, "video" + track.Position, track.Title, track.DurationMs);
        }).ToList();
        var copy = new AlbumCandidate(new AlbumCopy(soulseek ? "folder" : "playlist", edition.Title, edition.Artist, files, 1, new AudioFormat(codec, kbps), source,
                IsPlaylist: !soulseek) { Peer = soulseek ? peer : null },
            edition.Tracks.ToDictionary(track => track.Position, track => files[track.Position - 1]), edition.Tracks.Count);
        return new(BetterCopyChoices.Choose(album.Quality, null, AlbumBetterCopy.Candidates(edition, [copy]), new HashSet<string>()),
            new PreparedAlbum(edition, new EditionPresence(new Dictionary<int, OwnedTrack>(), edition.Tracks.Count), [copy]))
        {
            Pairs = edition.Tracks.ToDictionary(track => track.Position, track => album.Tracks[track.Position - 1].TrackId),
        };
    }

    /// <summary>
    /// «Заменить» of the offers, with the answer of a Soulseek peer given by the test.
    /// </summary>
    public OfferReplacement Replacement(bool reachable = true, List<int>? probes = null) =>
        new(Offers, Copies, Library.Log.For<OfferReplacement>())
        {
            Reachable = (hits, _) =>
            {
                probes?.Add(hits.Count);
                return Task.FromResult(reachable);
            },
            SoulseekUsable = () => true,
        };

    /// <summary>
    /// «Заменять автоматически» whose downloads, steps and «Вернуть прежнюю» the test answers for.
    /// </summary>
    /// <param name="ran">
    /// Gets the downloads it runs.
    /// </param>
    /// <param name="stepped">
    /// Whether the phone lets a step start: charging, on a network without a tariff.
    /// </param>
    /// <param name="undone">
    /// Gets the groups «Вернуть прежнюю» brings back; without it the journal answers.
    /// </param>
    public QualityReplacements Automatic(List<long>? ran = null, bool stepped = true, List<long>? undone = null) =>
        new(Offers, Copies, Replacement(), Services, Calm, H.Coordinator, H.Store, Swaps, Library.Writer, Time, Library.Log.For<QualityReplacements>())
        {
            Step = _ => Task.FromResult<ITransferStep?>(stepped ? new FreeStep() : null),
            Run = (id, transfer, _) =>
            {
                ran?.Add(id);
                NUnit.Framework.Assert.That(transfer.Intent.Operation, NUnit.Framework.Is.EqualTo(OutboundOperation.QualityReplacement));
                return Task.FromResult(UpgradeRunEnd.Finished);
            },
            Undo = undone is null ? null : (id, _) =>
            {
                undone.Add(id);
                return Task.FromResult(new Core.DataSafety.Publishing.FileSwapResult(id, "done"));
            },
        };

    /// <summary>
    /// The journal replaced the files of an album an automatic replacement downloaded: the previous ones are kept.
    /// </summary>
    /// <returns>
    /// The group of the journal.
    /// </returns>
    public Task<long> SwappedAsync(long release) => Library.Writer.ExecuteAsync(c =>
    {
        var now = Time.GetUtcNow().ToUnixTimeMilliseconds();
        var group = c.Insert("INSERT INTO file_swap (kind, state, created_at) VALUES ('manual', 'done', @now)", ("@now", now));
        // Each track has the file of the copy now; its previous file waits in the previous copies.
        c.Execute("""
            INSERT INTO file (path, size, mtime, sha256, container, codec, bitrate, duration_ms, tags_read_at)
            SELECT 'replaced/' || t.id || '.mp3', 1, 0, printf('%064d', 900000 + t.id), 'mp3', 'mp3', 320, 200000, 0 FROM track t WHERE t.release_id = @r
            """, ("@r", release));
        c.Execute("""
            INSERT INTO file_swap (parent_id, track_id, position, kind, state, expected_file_id, expected_sha256, new_file_id, new_sha256, trash_path,
                created_at, retired_at)
            SELECT @g, t.id, t.track_no, 'manual', 'done', f.id, f.sha256, n.id, n.sha256, 'trash/' || t.id, @now, @now
            FROM track t JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1 JOIN file f ON f.id = tf.file_id
            JOIN file n ON n.path = 'replaced/' || t.id || '.mp3' WHERE t.release_id = @r
            """, ("@g", group), ("@r", release), ("@now", now));
        c.Execute("""
            UPDATE track_file SET is_primary = 0 WHERE track_id IN (SELECT id FROM track WHERE release_id = @r);
            INSERT INTO track_file (track_id, file_id, is_primary) SELECT t.id, n.id, 1 FROM track t JOIN file n ON n.path = 'replaced/' || t.id || '.mp3'
            WHERE t.release_id = @r;
            """, ("@r", release));
        c.Execute("UPDATE album_replacement SET state = 'replaced', swap_id = @g WHERE release_id = @r", ("@g", group), ("@r", release));
        return group;
    });

    /// <summary>
    /// Gives the files of a release or a track a digest, as the journal of the replacements needs.
    /// </summary>
    public Task HashAsync() => Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = printf('%064d', id) WHERE sha256 IS NULL"));

    /// <summary>
    /// Takes a track out of its album: it is a single track then.
    /// </summary>
    public async Task<long> LooseTrackAsync(string title, string codec = "mp3", int kbps = 128)
    {
        var release = await AlbumAsync(title, codec, kbps, tracks: 1);
        return Library.Read(c => c.Scalar<long>("SELECT id FROM track WHERE release_id = @r", ("@r", release)));
    }

    public static AlbumCopyChoices Nothing(AlbumCopyFacts album, bool failed = false) =>
        new(new BetterCopyChoices(BetterCopyState.NoneBetter, [], [], []), Prepared(album, failed));

    private static PreparedAlbum Prepared(AlbumCopyFacts album, bool failed) =>
        new(album.Edition, new EditionPresence(new Dictionary<int, OwnedTrack>(), album.Tracks.Count), [], SearchFailed: failed);

    /// <summary>
    /// Puts an album of three tracks into the library.
    /// </summary>
    public async Task<long> AlbumAsync(string title, string codec = "mp3", int kbps = 128, bool downloaded = true, int tracks = 3)
    {
        var edition = new DiscographyEdition("yt-" + title, "yt-" + title, title, "Кино", "1988", null, true,
            Enumerable.Range(1, tracks).Select(i => new DiscographyTrack(i, 1, i, title + " " + i, 200_000)).ToList());
        var release = await Discography.SeedAlbumAsync(edition, tracks, tagged: false);
        await Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE file SET codec = @codec, bitrate = @kbps WHERE id IN (SELECT tf.file_id FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE t.release_id = @r)",
                ("@codec", codec), ("@kbps", kbps), ("@r", release));
            // The analysis has measured the files.
            c.Execute("""
                UPDATE file_analysis SET state = 'done', effective_bitrate_kbps = @kbps
                WHERE file_id IN (SELECT tf.file_id FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE t.release_id = @r)
                """, ("@kbps", kbps), ("@r", release));
            c.Execute("""
                INSERT INTO provenance (file_id, source, fetched_at)
                SELECT tf.file_id, @source, 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE t.release_id = @r ORDER BY t.id LIMIT 1
                """, ("@source", downloaded ? "download" : "inbox"), ("@r", release));
        });
        return release;
    }

    /// <summary>
    /// Runs the check; the pauses between the albums pass on the clock of the test.
    /// </summary>
    public async Task<AlbumQualityOutcome> RunAsync(CancellationToken token = default, AlbumQualityCheck? check = null)
    {
        var running = Task.Run(() => (check ?? Check).RunAsync(token), CancellationToken.None);
        for (var i = 0; i < 4000 && !running.IsCompleted; i++)
        {
            await Task.Delay(2, CancellationToken.None);
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        return await running.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
    }

    public Task<AlbumQualityOutcome> RunLaterAsync(int days)
    {
        Time.Advance(TimeSpan.FromDays(days));
        return RunAsync();
    }

    /// <summary>
    /// A replaced file: the first track of the album gets another one.
    /// </summary>
    public Task ReplaceFileAsync(long release) => Library.Writer.ExecuteAsync(c =>
    {
        var track = c.Scalar<long>("SELECT min(id) FROM track WHERE release_id = @r", ("@r", release));
        var file = c.Insert("INSERT INTO file (path, size, mtime, container, codec, bitrate, duration_ms, tags_read_at) VALUES (@p, 1, 0, 'mp3', 'mp3', 128, 200000, 0)",
            ("@p", $"new-{track}-{Guid.NewGuid():N}.mp3"));
        c.Execute("UPDATE track_file SET is_primary = 0 WHERE track_id = @t", ("@t", track));
        c.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, 1)", ("@t", track), ("@f", file));
        c.Execute("INSERT INTO provenance (file_id, source, fetched_at) VALUES (@f, 'download', 1)", ("@f", file));
        c.Execute("UPDATE file_analysis SET state = 'done', effective_bitrate_kbps = 128 WHERE file_id = @f", ("@f", file));
    });

    public ValueTask DisposeAsync() => Discography.DisposeAsync();
}

/// <summary>
/// A step on a charging phone with the whole day left.
/// </summary>
internal sealed class FreeStep : ITransferStep, ITransferBudget
{
    public ITransferBudget Budget => this;

    public CancellationToken Token => CancellationToken.None;

    public long Remaining => long.MaxValue;

    public Task<bool> ObserveAsync() => Task.FromResult(true);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
