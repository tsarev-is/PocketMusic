using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Acquisition.Follow;

/// <summary>
/// The subscriptions to artists (<c>artist.followed</c> and the <c>follow_*</c> fields, part of the open backup) and the releases the
/// checks found for them (<c>follow_release</c>). Keeps them in memory for the screens, which ask without waiting.
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
/// <param name="musicBrainz">
/// Gives the discography of the artist the phone remembers, to know the releases of a new subscription without the network.
/// </param>
public sealed class ArtistFollows(LibraryDbWriter writer, TimeProvider time, MusicBrainzClient? musicBrainz = null)
{
    private const string Columns = """
        id, name, mbid, follow_auto_download, follow_types, follow_since_date, follow_since_title, followed_at, follow_source,
        follow_source_id, follow_last_check_at, follow_last_check_ok, follow_last_ok_at
        """;

    private const string ReleaseColumns = """
        r.artist_id, a.name, r.release_key, r.title, r.types, r.first_release_date, r.found_at, r.is_new, r.auto_state, r.job_id
        """;

    private readonly object _gate = new();
    private IReadOnlyList<FollowedArtist> _current = [];
    private IReadOnlyDictionary<string, long> _spellings = new Dictionary<string, long>();
    private IReadOnlyDictionary<string, DateTimeOffset> _newKeys = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
    private bool _loaded;
    private long _loads;
    private long _published;

    /// <summary>
    /// Raised when a subscription or the new releases changed.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// The subscriptions as last read, by name.
    /// </summary>
    public IReadOnlyList<FollowedArtist> Current
    {
        get
        {
            lock (_gate)
                return _current;
        }
    }

    /// <summary>
    /// Whether the subscriptions were read once.
    /// </summary>
    public bool Loaded
    {
        get
        {
            lock (_gate)
                return _loaded;
        }
    }

    /// <summary>
    /// Finds the subscription of an artist in what was last read.
    /// </summary>
    /// <param name="localId">
    /// The artist of the library.
    /// </param>
    /// <param name="mbid">
    /// The artist of MusicBrainz.
    /// </param>
    /// <returns>
    /// The subscription, or <see langword="null"/>.
    /// </returns>
    public FollowedArtist? Find(long? localId, string? mbid = null)
    {
        var current = Current;
        return localId is { } id && current.FirstOrDefault(a => a.Id == id) is { } local ? local
            : mbid is not null ? current.FirstOrDefault(a => a.Mbid == mbid) : null;
    }

    /// <summary>
    /// Finds the subscription of an artist of the network in what was last read: by its artist of MusicBrainz, its page on the
    /// source, or a name no other subscription has, when no identifier of the two says they are different artists.
    /// </summary>
    /// <param name="target">
    /// The artist.
    /// </param>
    /// <returns>
    /// The subscription, or <see langword="null"/>.
    /// </returns>
    public FollowedArtist? Find(FollowTarget target)
    {
        if (Find(target.LocalId, target.Mbid) is { } found)
            return found;
        var current = Current;
        if (target.SourceId is { } sourceId && current.Where(a =>
                a.SourceId == sourceId && a.Source == target.Source && !Conflicts(a, target)).Take(2).ToList() is [var page])
            return page;
        var name = NameNormalizer.Normalize(target.Name);
        long? spelling;
        lock (_gate)
            spelling = _spellings.TryGetValue(name, out var id) ? id : null;
        var named = current.Where(a => (a.Id == spelling || NameNormalizer.Normalize(a.Name) == name) && !Conflicts(a, target)).ToList();
        return named.Count == 1 ? named[0] : null;
    }

    /// <summary>
    /// Tells whether a release is marked «новое» in the discography: a check found it as a new release in the last 14 days.
    /// </summary>
    /// <param name="releaseKey">
    /// The release group of MusicBrainz.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a new release.
    /// </returns>
    public bool IsNew(string releaseKey) => NewUntil(releaseKey) is { } until && until > time.GetUtcNow();

    /// <summary>
    /// Tells until when a release stays marked «новое».
    /// </summary>
    /// <param name="releaseKey">
    /// The release group of MusicBrainz.
    /// </param>
    /// <returns>
    /// The end of the mark, or <see langword="null"/> for a release no check found as new.
    /// </returns>
    public DateTimeOffset? NewUntil(string releaseKey)
    {
        lock (_gate)
            return _newKeys.TryGetValue(releaseKey, out var found) ? found + FollowDates.NewWindow : null;
    }

    /// <summary>
    /// Reads the subscriptions and the new releases again and tells the screens. A read that ends after a later one gives way to it.
    /// </summary>
    /// <returns>
    /// The subscriptions, by name.
    /// </returns>
    public async Task<IReadOnlyList<FollowedArtist>> LoadAsync()
    {
        var version = Interlocked.Increment(ref _loads);
        await writer.Ready.ConfigureAwait(false);
        var since = time.GetUtcNow().Subtract(FollowDates.NewWindow).ToUnixTimeMilliseconds();
        var (artists, spellings, keys) = await writer.Database.ReadAsync(c => (
            c.Query($"SELECT {Columns} FROM artist WHERE followed=1 ORDER BY sort_name COLLATE NOCASE, name, id", Read),
            c.Query("SELECT name_norm,artist_id FROM artist_name WHERE artist_id IN (SELECT id FROM artist WHERE followed=1)",
                r => (Name: r.GetString(0), Id: r.GetInt64(1))),
            c.Query("SELECT release_key, max(found_at) FROM follow_release WHERE is_new=1 AND found_at>=@since GROUP BY release_key",
                r => (Key: r.GetString(0), Found: DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1))), ("@since", since))))
            .ConfigureAwait(false);
        lock (_gate)
        {
            // A read started before the last one published may see the subscriptions as they were: it does not replace them.
            if (version < _published)
                return _current;
            _published = version;
            _current = artists;
            _spellings = spellings.ToDictionary(s => s.Name, s => s.Id);
            _newKeys = keys.ToDictionary(k => k.Key, k => k.Found, StringComparer.Ordinal);
            _loaded = true;
        }

        Changed?.Invoke();
        return artists;
    }

    /// <summary>
    /// Reads one subscription as it is now in the library.
    /// </summary>
    /// <param name="artistId">
    /// The artist.
    /// </param>
    /// <returns>
    /// The subscription, or <see langword="null"/> when the artist is not followed.
    /// </returns>
    public async Task<FollowedArtist?> ReadAsync(long artistId)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query($"SELECT {Columns} FROM artist WHERE id=@id AND followed=1", Read, ("@id", artistId))
            .FirstOrDefault()).ConfigureAwait(false);
    }

    /// <summary>
    /// Subscribes to an artist: «Только в радаре», albums and EP. An artist of the network is added to the library (with the artist of
    /// MusicBrainz the owner chose); the releases of its discography the phone remembers are known at once, without the network.
    /// </summary>
    /// <param name="target">
    /// The artist.
    /// </param>
    /// <param name="mode">
    /// The mode of the subscription.
    /// </param>
    /// <returns>
    /// The subscription; an existing one stays as it is.
    /// </returns>
    public async Task<FollowedArtist> FollowAsync(FollowTarget target, FollowMode mode = FollowMode.RadarOnly)
    {
        await writer.Ready.ConfigureAwait(false);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var (id, created) = await writer.ExecuteAsync(c =>
        {
            var local = Resolve(c, target) ?? Insert(c, target);
            var changed = c.Execute("""
                UPDATE artist SET followed=1, follow_auto_download=0, follow_types=@types, follow_since_date=NULL, follow_since_title=NULL,
                    followed_at=@now, follow_last_check_at=NULL, follow_last_check_ok=NULL, follow_last_ok_at=NULL
                WHERE id=@id AND followed=0
                """, ("@id", local), ("@types", (int)FollowedArtist.DefaultTypes), ("@now", now)) > 0;
            Adopt(c, local, target);
            return (local, changed);
        }).ConfigureAwait(false);

        if (created)
            await RememberCachedAsync(id).ConfigureAwait(false);
        if (created && mode == FollowMode.AutoDownload)
            await WriteModeAsync(id, mode).ConfigureAwait(false);
        var all = await LoadAsync().ConfigureAwait(false);
        return all.First(a => a.Id == id);
    }

    /// <summary>
    /// Gives a subscription without an artist of MusicBrainz the one the owner chose: the next check asks MusicBrainz about it.
    /// </summary>
    /// <param name="artistId">
    /// The artist.
    /// </param>
    /// <param name="mbid">
    /// The artist of MusicBrainz.
    /// </param>
    /// <returns>
    /// Whether the subscription took it; one that has an artist of MusicBrainz keeps it.
    /// </returns>
    public async Task<bool> ChooseArtistAsync(long artistId, string mbid)
    {
        await writer.Ready.ConfigureAwait(false);
        var changed = await writer.ExecuteAsync(c => c.Execute("""
            UPDATE artist SET mbid=@mbid, follow_last_check_at=NULL, follow_last_check_ok=NULL WHERE id=@id AND followed=1 AND mbid IS NULL
            """, ("@id", artistId), ("@mbid", mbid)) > 0).ConfigureAwait(false);
        if (!changed)
            return false;
        await RememberCachedAsync(artistId).ConfigureAwait(false);
        await LoadAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Ends a subscription. Downloads it started go on; no new ones start.
    /// </summary>
    /// <param name="artistId">
    /// The artist.
    /// </param>
    /// <returns>
    /// The subscription as it was, for «Отменить»; <see langword="null"/> when there was none.
    /// </returns>
    public async Task<FollowedArtist?> UnfollowAsync(long artistId)
    {
        await writer.Ready.ConfigureAwait(false);
        var previous = await writer.ExecuteAsync(c =>
        {
            var found = c.Query($"SELECT {Columns} FROM artist WHERE id=@id AND followed=1", Read, ("@id", artistId)).FirstOrDefault();
            c.Execute("UPDATE artist SET followed=0, follow_auto_download=0 WHERE id=@id", ("@id", artistId));
            return found;
        }).ConfigureAwait(false);
        await LoadAsync().ConfigureAwait(false);
        return previous;
    }

    /// <summary>
    /// Brings back a subscription with its settings, for «Отменить» after «Отписаться». The artist is checked to be the same one: a
    /// library cleanup may have removed the artist in between (and its ID may now be another artist's), then the artist is found or
    /// added again by its name and identifiers, and the releases it knew are learnt again.
    /// </summary>
    /// <param name="previous">
    /// The subscription as <see cref="UnfollowAsync"/> gave it.
    /// </param>
    /// <returns>
    /// The subscription brought back.
    /// </returns>
    public async Task<FollowedArtist?> RestoreAsync(FollowedArtist previous)
    {
        await writer.Ready.ConfigureAwait(false);
        var (id, same) = await writer.ExecuteAsync(c =>
        {
            var row = c.Query("SELECT name_norm, mbid FROM artist WHERE id=@id", r => (Name: r.GetString(0), Mbid: r.GetStringOrNull(1)),
                ("@id", previous.Id)).FirstOrDefault();
            var same = row.Name == NameNormalizer.Normalize(previous.Name) && (previous.Mbid is null || row.Mbid is null || row.Mbid == previous.Mbid);
            var target = new FollowTarget(previous.Name, null, previous.Mbid, previous.Source, previous.SourceId);
            var id = same ? previous.Id : Resolve(c, target) ?? Insert(c, target);
            c.Execute("""
                UPDATE artist SET followed=1, follow_auto_download=@auto, follow_types=@types, follow_since_date=@since,
                    follow_since_title=@title, followed_at=coalesce(@at,followed_at)
                WHERE id=@id
                """, ("@id", id), ("@auto", previous.Mode == FollowMode.AutoDownload ? 1 : 0), ("@types", (int)previous.Types),
                ("@since", previous.SinceDate), ("@title", previous.SinceTitle), ("@at", previous.FollowedAt?.ToUnixTimeMilliseconds()));
            if (!same)
            {
                // Another artist row: its checks start again from the day of the subscription.
                c.Execute("""
                    UPDATE artist SET follow_last_check_at=NULL, follow_last_check_ok=NULL, follow_last_ok_at=NULL WHERE id=@id
                    """, ("@id", id));
                Adopt(c, id, target);
            }

            return (id, same);
        }).ConfigureAwait(false);
        if (!same)
            await RememberCachedAsync(id).ConfigureAwait(false);
        return (await LoadAsync().ConfigureAwait(false)).FirstOrDefault(a => a.Id == id);
    }

    /// <summary>
    /// Changes the mode. Switching the automatic downloads on remembers the last release known now: only later ones are downloaded.
    /// </summary>
    /// <param name="artistId">
    /// The artist.
    /// </param>
    /// <param name="mode">
    /// The mode.
    /// </param>
    /// <returns>
    /// The subscription, or <see langword="null"/> when there is none.
    /// </returns>
    public async Task<FollowedArtist?> SetModeAsync(long artistId, FollowMode mode)
    {
        await writer.Ready.ConfigureAwait(false);
        await WriteModeAsync(artistId, mode).ConfigureAwait(false);
        return (await LoadAsync().ConfigureAwait(false)).FirstOrDefault(a => a.Id == artistId);
    }

    /// <summary>
    /// Changes the release types the automatic downloads take.
    /// </summary>
    /// <param name="artistId">
    /// The artist.
    /// </param>
    /// <param name="types">
    /// The types.
    /// </param>
    /// <returns>
    /// The subscription, or <see langword="null"/> when there is none.
    /// </returns>
    public async Task<FollowedArtist?> SetTypesAsync(long artistId, ReleaseTypes types)
    {
        await writer.Ready.ConfigureAwait(false);
        await writer.ExecuteAsync(c => c.Execute("UPDATE artist SET follow_types=@types WHERE id=@id AND followed=1",
            ("@id", artistId), ("@types", (int)types))).ConfigureAwait(false);
        return (await LoadAsync().ConfigureAwait(false)).FirstOrDefault(a => a.Id == artistId);
    }

    /// <summary>
    /// Switches one release type of the automatic downloads in the library itself, so two quick switches both count.
    /// </summary>
    /// <param name="artistId">
    /// The artist.
    /// </param>
    /// <param name="type">
    /// The type.
    /// </param>
    /// <returns>
    /// The subscription, or <see langword="null"/> when there is none.
    /// </returns>
    public async Task<FollowedArtist?> ToggleTypeAsync(long artistId, ReleaseTypes type)
    {
        await writer.Ready.ConfigureAwait(false);
        await writer.ExecuteAsync(c => c.Execute("UPDATE artist SET follow_types=(follow_types | @type) - (follow_types & @type) WHERE id=@id AND followed=1",
            ("@id", artistId), ("@type", (int)type))).ConfigureAwait(false);
        return (await LoadAsync().ConfigureAwait(false)).FirstOrDefault(a => a.Id == artistId);
    }

    /// <summary>
    /// Gives the new releases of the followed artists found in the last 14 days, newest first.
    /// </summary>
    /// <returns>
    /// The releases.
    /// </returns>
    public Task<IReadOnlyList<FollowedRelease>> NewReleasesAsync() => NewAsync("");

    /// <summary>
    /// Gives the new releases of the last 14 days the notification has not told yet.
    /// </summary>
    /// <returns>
    /// The releases, newest first.
    /// </returns>
    public Task<IReadOnlyList<FollowedRelease>> UnnotifiedAsync() => NewAsync("AND r.notified=0");

    /// <summary>
    /// Remembers that the notification told the releases.
    /// </summary>
    /// <param name="releases">
    /// The releases.
    /// </param>
    /// <returns>
    /// A task that completes when it is written.
    /// </returns>
    public async Task MarkNotifiedAsync(IReadOnlyList<FollowedRelease> releases)
    {
        await writer.Ready.ConfigureAwait(false);
        await writer.ExecuteAsync(c =>
        {
            foreach (var release in releases)
                c.Execute("UPDATE follow_release SET notified=1 WHERE artist_id=@id AND release_key=@key", ("@id", release.ArtistId), ("@key", release.Key));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Gives the releases a check found for an artist.
    /// </summary>
    /// <param name="artistId">
    /// The artist.
    /// </param>
    /// <returns>
    /// The releases, by first release date.
    /// </returns>
    public async Task<IReadOnlyList<FollowedRelease>> ReleasesAsync(long artistId)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query($"""
            SELECT {ReleaseColumns}
            FROM follow_release r JOIN artist a ON a.id=r.artist_id
            WHERE r.artist_id=@id ORDER BY r.first_release_date, r.title
            """, ReadRelease, ("@id", artistId))).ConfigureAwait(false);
    }

    // The new releases of the last 14 days the automatic downloads have not decided about yet (also those a failure left for later).
    internal Task<IReadOnlyList<FollowedRelease>> PendingAsync() => NewAsync("AND r.auto_state IS NULL");

    // The releases of the discography the phone remembers are the releases the subscription knows from the start.
    internal Task RememberAsync(long artistId, IReadOnlyList<MbReleaseGroup> groups)
    {
        var now = time.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        return writer.ExecuteAsync(c =>
        {
            foreach (var group in groups.Where(g => FollowDates.Earliest(g.FirstReleaseDate) is not { } start || start <= today))
                c.Execute("""
                    INSERT OR IGNORE INTO follow_release(artist_id,release_key,title,types,first_release_date,found_at,is_new)
                    VALUES(@id,@key,@title,@types,@date,@now,0)
                    """, ("@id", artistId), ("@key", group.Id), ("@title", group.Title), ("@types", (int)DiscographyMatching.TypeOf(group)),
                    ("@date", group.FirstReleaseDate), ("@now", now.ToUnixTimeMilliseconds()));
        });
    }

    internal Task MarkAsync(long artistId, string releaseKey, string state, long? jobId = null) =>
        writer.ExecuteAsync(c => Mark(c, artistId, releaseKey, state, jobId));

    internal static void Mark(SqliteConnection c, long artistId, string releaseKey, string state, long? jobId = null) => c.Execute("""
        UPDATE follow_release SET auto_state=@state, job_id=coalesce(@job,job_id) WHERE artist_id=@id AND release_key=@key
        """, ("@id", artistId), ("@key", releaseKey), ("@state", state), ("@job", jobId));

    // Whether a subscription downloads the release now, read in the transaction that queues it: the artist is followed with the
    // automatic downloads, the type is chosen, the release came out after the last one known, and nothing was decided about it yet.
    internal static bool MayDownload(SqliteConnection c, FollowedRelease release)
    {
        var artist = c.Query("""
            SELECT a.follow_auto_download, a.follow_types, a.follow_since_date, r.auto_state
            FROM artist a JOIN follow_release r ON r.artist_id=a.id
            WHERE a.id=@id AND a.followed=1 AND a.mbid IS NOT NULL AND r.release_key=@key
            """, r => (Auto: r.GetInt64(0) == 1, Types: (ReleaseTypes)r.GetInt64(1), Since: r.GetStringOrNull(2), State: r.GetStringOrNull(3)),
            ("@id", release.ArtistId), ("@key", release.Key)).FirstOrDefault();
        return artist.Auto && artist.State is null && (release.Types & artist.Types) != 0 && FollowDates.IsAfter(release.Date, artist.Since);
    }

    internal static long? Resolve(SqliteConnection c, FollowTarget target)
    {
        if (target.LocalId is { } local && c.Scalar<long?>("SELECT id FROM artist WHERE id=@id", ("@id", local)) is { } existing)
            return existing;
        if (target.Mbid is { } mbid && c.Scalar<long?>("SELECT id FROM artist WHERE mbid=@mbid ORDER BY followed DESC, id LIMIT 1",
                ("@mbid", mbid)) is { } byMbid)
            return byMbid;
        if (PageOwners(c, target) is [var page] && (target.LocalId is null || target.LocalId == page.Id)
            && (target.Mbid is null || page.Mbid is null || target.Mbid == page.Mbid))
            return page.Id;
        if (target.LocalId is not null)
            return null;

        // One artist of the name in the library is that artist, unless an identifier says it is another one: another artist of
        // MusicBrainz, another page of a source.
        var named = c.Query("""
            SELECT id FROM artist a WHERE id IN (SELECT artist_id FROM artist_spelling WHERE name_norm=@norm)
                AND kind='normal' AND (@mbid IS NULL OR mbid IS NULL)
                AND (@sid IS NULL OR (follow_source_id IS NULL
                    AND NOT EXISTS (SELECT 1 FROM transfer_follow_channel t WHERE t.artist_id=a.id AND t.channel_id<>@sid)))
            """, r => r.GetInt64(0), ("@norm", NameNormalizer.Normalize(target.Name)), ("@mbid", target.Mbid), ("@sid", target.SourceId));
        return named.Count == 1 ? named[0] : null;
    }

    private static List<(long Id, string? Mbid)> PageOwners(SqliteConnection c, FollowTarget target)
    {
        if (target.SourceId is null)
            return [];
        return c.Query("""
            SELECT id,mbid FROM artist WHERE follow_source=@source AND follow_source_id=@sid
            UNION SELECT a.id,a.mbid FROM transfer_follow_channel t JOIN artist a ON a.id=t.artist_id
                WHERE @source='YouTubeMusic' AND t.channel_id=@sid
            LIMIT 2
            """, r => (r.GetInt64(0), r.GetStringOrNull(1)), ("@source", target.Source), ("@sid", target.SourceId));
    }

    // A known subscription and an artist of the network are different artists when one of their identifiers differs.
    private static bool Conflicts(FollowedArtist artist, FollowTarget target) =>
        target.LocalId is { } local && artist.Id != local ||
        target.Mbid is { } mbid && artist.Mbid is { } known && known != mbid ||
        target.SourceId is { } sourceId && artist.SourceId is { } page && (page != sourceId || artist.Source != target.Source);

    private static long Insert(SqliteConnection c, FollowTarget target)
    {
        var norm = NameNormalizer.Normalize(target.Name);
        var inserted = c.Insert("INSERT INTO artist(name,name_norm,sort_name,mbid) VALUES(@name,@norm,@sort,@mbid)",
            ("@name", target.Name), ("@norm", norm), ("@sort", SortName.Compute(target.Name)), ("@mbid", target.Mbid));

        // A network credit can be a new spelling of a library artist. Settle the ID before writing follow state.
        ArtistMerge.Match(c);
        return c.Scalar<long?>("SELECT id FROM artist WHERE id=@id", ("@id", inserted))
            ?? c.Scalar<long>("SELECT artist_id FROM artist_name WHERE name_norm=@norm", ("@norm", norm));
    }

    // The identifiers of the artist of the network join the artist; those it already has stay.
    private static void Adopt(SqliteConnection c, long id, FollowTarget target)
    {
        // A shared search result is not evidence that the page belongs to a second artist.
        var page = PageOwners(c, target).Any(owner => owner.Id != id) ? null : target.SourceId;
        c.Execute("""
            UPDATE artist SET mbid=coalesce(mbid,@mbid),
                follow_source=CASE WHEN follow_source_id IS NULL AND @sid IS NOT NULL THEN @source ELSE follow_source END,
                follow_source_id=coalesce(follow_source_id,@sid)
            WHERE id=@id
            """, ("@id", id), ("@mbid", target.Mbid), ("@source", target.Source), ("@sid", page));
    }

    private async Task RememberCachedAsync(long artistId)
    {
        var mbid = await writer.Database.ReadAsync(c => c.Scalar<string>("SELECT mbid FROM artist WHERE id=@id", ("@id", artistId))).ConfigureAwait(false);
        if (mbid is not null && musicBrainz is not null &&
            await musicBrainz.RememberedReleaseGroupsAsync(mbid, CancellationToken.None).ConfigureAwait(false) is { } groups)
            await RememberAsync(artistId, groups).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<FollowedRelease>> NewAsync(string filter)
    {
        await writer.Ready.ConfigureAwait(false);
        var since = time.GetUtcNow().Subtract(FollowDates.NewWindow).ToUnixTimeMilliseconds();
        return await writer.Database.ReadAsync(c => c.Query($"""
            SELECT {ReleaseColumns}
            FROM follow_release r JOIN artist a ON a.id=r.artist_id
            WHERE r.is_new=1 AND r.found_at>=@since AND a.followed=1 {filter}
            ORDER BY r.found_at DESC, r.first_release_date DESC, r.title
            """, ReadRelease, ("@since", since))).ConfigureAwait(false);
    }

    private Task WriteModeAsync(long artistId, FollowMode mode)
    {
        var today = FollowDates.Format(DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime));
        return writer.ExecuteAsync(c =>
        {
            if (mode == FollowMode.RadarOnly)
            {
                c.Execute("UPDATE artist SET follow_auto_download=0, follow_since_date=NULL, follow_since_title=NULL WHERE id=@id AND followed=1",
                    ("@id", artistId));
                return;
            }

            if (c.Scalar<long>("SELECT follow_auto_download FROM artist WHERE id=@id AND followed=1", ("@id", artistId)) == 1)
                return;
            // The last release known now (by its first release date, none of the future); the day of the switch when none is known.
            var last = c.Query("""
                SELECT title, first_release_date FROM follow_release
                WHERE artist_id=@id AND first_release_date IS NOT NULL AND first_release_date<=@today
                ORDER BY first_release_date DESC, found_at DESC, title LIMIT 1
                """, r => (Title: r.GetString(0), Date: r.GetString(1)), ("@id", artistId), ("@today", today)).FirstOrDefault();
            c.Execute("""
                UPDATE artist SET follow_auto_download=1, follow_since_date=@date, follow_since_title=@title WHERE id=@id AND followed=1
                """, ("@id", artistId), ("@date", last.Date ?? today), ("@title", last.Title));
        });
    }

    private static FollowedArtist Read(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetStringOrNull(2),
        r.GetInt64(3) == 1 ? FollowMode.AutoDownload : FollowMode.RadarOnly, (ReleaseTypes)r.GetInt64(4), r.GetStringOrNull(5), r.GetStringOrNull(6))
    {
        FollowedAt = Time(r.GetInt64OrNull(7)),
        Source = r.GetStringOrNull(8),
        SourceId = r.GetStringOrNull(9),
        LastCheckAt = Time(r.GetInt64OrNull(10)),
        CheckState = r.GetInt64OrNull(11) switch
        {
            null => FollowCheckState.NotChecked,
            0 => FollowCheckState.Failed,
            2 => FollowCheckState.NeedsChoice,
            _ => FollowCheckState.Checked,
        },
        LastOkAt = Time(r.GetInt64OrNull(12)),
    };

    private static FollowedRelease ReadRelease(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
        (ReleaseTypes)r.GetInt64(4), r.GetStringOrNull(5), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6)), r.GetInt64(7) == 1)
    {
        AutoState = r.GetStringOrNull(8),
        JobId = r.GetInt64OrNull(9),
    };

    private static DateTimeOffset? Time(long? milliseconds) => milliseconds is { } value ? DateTimeOffset.FromUnixTimeMilliseconds(value) : null;
}
