using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Indexing;

/// <summary>
/// An artist the owner may give another name.
/// </summary>
/// <param name="Id">
/// <c>artist.id</c>.
/// </param>
/// <param name="Name">
/// The name in the library.
/// </param>
/// <param name="Tracks">
/// How many tracks the library shows of it.
/// </param>
/// <param name="IsAccount">
/// The name is most likely that of an account: every track came from SoundCloud, and their titles do not name several artists.
/// </param>
/// <param name="Hints">
/// Who it may be: the names before the dash in the titles of its tracks, the most frequent first.
/// </param>
public sealed record ArtistForm(long Id, string Name, int Tracks, bool IsAccount, IReadOnlyList<string> Hints);

/// <summary>
/// The artist of one track as the owner may correct it.
/// </summary>
/// <param name="Artist">
/// The artist, when the track has exactly one.
/// </param>
/// <param name="Hints">
/// Who it may be: the name before the dash in the title, and the account the track was downloaded from.
/// </param>
/// <param name="OwnAlbum">
/// The album is of this artist and has no other track, so it goes with the track.
/// </param>
/// <param name="Several">
/// The artists the tags name separately, in more than one field: one text cannot replace them. Empty for one artist and for a joint credit.
/// </param>
public sealed record TrackArtistForm(ArtistForm? Artist, IReadOnlyList<string> Hints, bool OwnAlbum, IReadOnlyList<ArtistForm> Several);

/// <summary>
/// A spelling the owner joined to an artist.
/// </summary>
/// <param name="Key">
/// <c>artist_name.name_norm</c>.
/// </param>
/// <param name="Name">
/// The spelling.
/// </param>
/// <param name="Tracks">
/// How many tracks have it in their tags.
/// </param>
public sealed record JoinedSpelling(string Key, string Name, int Tracks);

/// <summary>
/// What a correction did.
/// </summary>
/// <param name="ArtistId">
/// The artist the tracks belong to now.
/// </param>
/// <param name="Name">
/// Its name.
/// </param>
/// <param name="Former">
/// The name before.
/// </param>
/// <param name="Undo">
/// Takes the correction back. Throws <see cref="InvalidOperationException"/> and changes nothing when something about the artist has changed since:
/// <see cref="ArtistJoins.SeparateAsync"/> is for that.
/// </param>
public sealed record ArtistCorrection(long ArtistId, string Name, string Former, LibraryUndo Undo);

/// <summary>
/// The owner's word about who an artist is: a name of an account or a misspelling gets the right name, and when the library has an artist of that
/// name the two become one. The files keep their tags. The library remembers the former name, so the tracks that come under it later go to
/// the same artist, and the two can be told apart again.
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
public sealed partial class ArtistJoins(LibraryDbWriter writer, TimeProvider time)
{
    /// <summary>
    /// Reads the artist of a track for a correction.
    /// </summary>
    /// <param name="trackId">
    /// <c>track.id</c>.
    /// </param>
    /// <returns>
    /// What is known.
    /// </returns>
    public Task<TrackArtistForm> ReadTrackAsync(long trackId) => writer.Database.ReadAsync(c =>
    {
        var artists = c.Query(
            """
            SELECT a.id, a.name FROM track t JOIN recording_artist ra ON ra.recording_id = t.recording_id JOIN artist a ON a.id = ra.artist_id
            WHERE t.id = @t AND a.kind = 'normal' ORDER BY ra.position
            """, r => (Id: r.GetInt64(0), Name: r.GetString(1)), ("@t", trackId));
        var several = c.Scalar<long>("SELECT count(*) FROM recording_credit rc JOIN track t ON t.recording_id = rc.recording_id WHERE t.id = @t", ("@t", trackId)) > 1;
        var hints = c.Query(
            """
            SELECT coalesce(t.title_override, rec.title), (SELECT CASE WHEN json_valid(p.verification_json) THEN json_extract(p.verification_json, '$.account') END
                FROM track_file tf JOIN provenance p ON p.file_id = tf.file_id WHERE tf.track_id = t.id AND p.source = 'download' ORDER BY p.id DESC LIMIT 1)
            FROM track t JOIN recording rec ON rec.id = t.recording_id WHERE t.id = @t
            """, r => new[] { Named(r.GetString(0)), r.GetStringOrNull(1)?.Trim() }, ("@t", trackId))
            .SelectMany(found => found).OfType<string>().Where(name => name.Length > 0).DistinctBy(NameNormalizer.Normalize)
            .Where(name => artists.Count != 1 || NameNormalizer.Normalize(name) != NameNormalizer.Normalize(artists[0].Name)).ToList();
        var own = c.Scalar<long>(
            """
            SELECT EXISTS (SELECT 1 FROM track t JOIN release r ON r.id = t.release_id
                WHERE t.id = @t AND r.album_artist_id = (SELECT rc.artist_id FROM recording_credit rc WHERE rc.recording_id = t.recording_id ORDER BY rc.position LIMIT 1)
                    AND NOT EXISTS (SELECT 1 FROM track o WHERE o.release_id = r.id AND o.id <> t.id AND o.state <> 'deleted'))
            """, ("@t", trackId)) != 0;
        return new TrackArtistForm(artists.Count == 1 ? Form(c, artists[0].Id) : null, hints, own, several ? [.. artists.Select(artist => Form(c, artist.Id)).OfType<ArtistForm>()] : []);
    });

    /// <summary>
    /// Reads an artist for a correction.
    /// </summary>
    /// <param name="artistId">
    /// <c>artist.id</c>.
    /// </param>
    /// <returns>
    /// The artist, or null when it is gone or has no name of its own.
    /// </returns>
    public Task<ArtistForm?> ReadAsync(long artistId) => writer.Database.ReadAsync(c => Form(c, artistId));

    /// <summary>
    /// The spellings the owner joined to an artist.
    /// </summary>
    /// <param name="artistId">
    /// <c>artist.id</c>.
    /// </param>
    /// <returns>
    /// The spellings, by name.
    /// </returns>
    public Task<IReadOnlyList<JoinedSpelling>> JoinedAsync(long artistId) => writer.Database.ReadAsync<IReadOnlyList<JoinedSpelling>>(c => c.Query(
        """
        SELECT n.name_norm, n.name, (SELECT count(DISTINCT t.id) FROM recording_artist ra JOIN v_track_visible t ON t.recording_id = ra.recording_id
            WHERE ra.artist_id = n.artist_id AND ra.credit_norm = n.name_norm)
        FROM artist_name n WHERE n.artist_id = @id AND n.joined_at IS NOT NULL ORDER BY n.name COLLATE NOCASE, n.name_norm
        """, r => new JoinedSpelling(r.GetString(0), r.GetString(1), r.GetInt32(2)), ("@id", artistId)));

    /// <summary>
    /// Gives every track of an artist to the artist of another name: the one the library has, or this one under the new name.
    /// </summary>
    /// <param name="artistId">
    /// <c>artist.id</c> of the artist as it is now.
    /// </param>
    /// <param name="name">
    /// The right name.
    /// </param>
    /// <param name="former">
    /// The name the owner saw: another artist may have got the ID since then, and it is left alone.
    /// </param>
    /// <returns>
    /// What was done, or null when it cannot be: the name is empty or means nobody («Неизвестный исполнитель»), or it names several artists.
    /// </returns>
    public Task<ArtistCorrection?> CorrectAsync(long artistId, string name, string? former = null)
    {
        name = Spaces().Replace(name, " ").Trim();
        var norm = NameNormalizer.Normalize(name);
        return norm.Length == 0 || norm == NameNormalizer.Normalize(TrackDescriptor.UnknownArtistName) || norm == NameNormalizer.Normalize(TrackDescriptor.VariousArtistsName)
            ? Task.FromResult<ArtistCorrection?>(null)
            : writer.ExecuteAsync(c => Correct(c, artistId, name, norm, former, Now));
    }

    /// <summary>
    /// Makes a joined spelling an artist of its own again, with the tracks that have it in their tags.
    /// </summary>
    /// <param name="artistId">
    /// <c>artist.id</c> the spelling was joined to.
    /// </param>
    /// <param name="key">
    /// <see cref="JoinedSpelling.Key"/>.
    /// </param>
    /// <returns>
    /// <c>artist.id</c> of the artist of this spelling, or null when it was not joined any more.
    /// </returns>
    public Task<long?> SeparateAsync(long artistId, string key) => writer.ExecuteAsync<long?>(c =>
    {
        var spelling = c.Scalar<string>("SELECT name FROM artist_name WHERE artist_id = @id AND name_norm = @n AND joined_at IS NOT NULL", ("@id", artistId), ("@n", key));
        if (spelling is null)
        {
            return null;
        }

        if (c.Scalar<long>(
            """
            SELECT EXISTS (SELECT 1 FROM recording_artist WHERE artist_id = @id AND credit_norm IS NOT @n)
                OR EXISTS (SELECT 1 FROM release WHERE album_artist_id = @id AND album_credit_norm IS NOT @n)
                OR EXISTS (SELECT 1 FROM credit_part WHERE artist_id = @id AND name_norm <> @n)
                OR EXISTS (SELECT 1 FROM artist_name WHERE artist_id = @id AND joined_at IS NOT NULL AND name_norm <> @n)
                OR EXISTS (SELECT 1 FROM artist WHERE id = @id AND followed = 1)
            """, ("@id", artistId), ("@n", key)) != 0)
        {
            var apart = ArtistMerge.Split(c, artistId, key, spelling, null, null);
            c.Execute("UPDATE artist_name SET separated_at = @now WHERE name_norm = @n", ("@now", Now), ("@n", key));
            return apart;
        }

        // Everything the artist has is under this spelling: the other name was only given to it.
        c.Execute("DELETE FROM artist_name WHERE artist_id = @id AND basis = 'own' AND name_norm <> @n", ("@id", artistId), ("@n", key));
        c.Execute("UPDATE artist_name SET basis = 'own', joined_at = NULL, separated_at = @now WHERE name_norm = @n", ("@now", Now), ("@n", key));
        Rename(c, artistId, spelling, key);
        return artistId;
    });

    /// <summary>
    /// The title without the artist an upload has before the dash, when it is the one given.
    /// </summary>
    /// <param name="title">
    /// The title: «Artist - Song».
    /// </param>
    /// <param name="artist">
    /// The artist of the track.
    /// </param>
    /// <returns>
    /// «Song», or the title as it is.
    /// </returns>
    public static string WithoutArtist(string title, string artist) =>
        Split(title) is var (left, song) && NameNormalizer.Normalize(left) == NameNormalizer.Normalize(artist) ? song : title;

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    private static ArtistForm? Form(SqliteConnection c, long id)
    {
        var name = c.Scalar<string>("SELECT name FROM artist WHERE id = @id AND kind = 'normal'", ("@id", id));
        if (name is null)
        {
            return null;
        }

        var tracks = c.Query(
            """
            SELECT DISTINCT t.id, coalesce(t.title_override, rec.title),
                EXISTS (SELECT 1 FROM track_file tf JOIN provenance p ON p.file_id = tf.file_id WHERE tf.track_id = t.id AND p.source_id LIKE 'SoundCloud:%')
            FROM recording_artist ra JOIN v_track_visible t ON t.recording_id = ra.recording_id JOIN recording rec ON rec.id = t.recording_id WHERE ra.artist_id = @id
            """, r => (Title: r.GetString(1), Uploaded: r.GetBoolean(2)), ("@id", id));
        var own = NameNormalizer.Normalize(name);
        var hints = tracks.Select(track => Named(track.Title)).OfType<string>().GroupBy(NameNormalizer.Normalize).Where(group => group.Key != own)
            .OrderByDescending(group => group.Count()).Select(group => group.First()).ToList();
        return new ArtistForm(id, name, tracks.Count, tracks.Count > 0 && tracks.TrueForAll(track => track.Uploaded) && hints.Count < 2, hints);
    }

    private ArtistCorrection? Correct(SqliteConnection c, long id, string name, string norm, string? former, long now)
    {
        var before = c.Query("SELECT name, name_norm FROM artist WHERE id = @id AND kind = 'normal'", r => (Name: r.GetString(0), Norm: r.GetString(1)), ("@id", id)).SingleOrDefault();
        var norms = c.Query("SELECT name_norm FROM artist_name WHERE artist_id = @id", r => r.GetString(0), ("@id", id));

        // A namesake: the spelling belongs to the other one, and nothing would keep the two together.
        if (before.Name is null || (former ?? before.Name) != before.Name || !norms.Contains(before.Norm) || before.Name == name)
        {
            return null;
        }

        var parts = CreditText.PossibleNames(name).Select(NameNormalizer.Normalize).ToHashSet(StringComparer.Ordinal);
        if (norms.Exists(parts.Contains))
        {
            return null;
        }

        var known = c.Scalar<long?>("SELECT artist_id FROM artist_name WHERE name_norm = @n", ("@n", norm));
        var to = known ?? id;
        if (to != id)
        {
            // The tracks of a joint credit belong to its artists, and which of them these are is not said.
            if (c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM credit_part WHERE credit_id = @id)", ("@id", to)) != 0)
            {
                return null;
            }
        }
        else if (norm != before.Norm && (CreditText.SplitGuests(name).Guests.Count > 0
            || parts.Any(part => c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM artist_name WHERE name_norm = @n)", ("@n", part)) != 0)))
        {
            return null;
        }

        var journal = RowJournal.Record(c, () =>
        {
            if (to != id)
            {
                ArtistMerge.Merge(c, id, to, "mbid", c.Scalar<string>("SELECT mbid FROM artist WHERE id = @to", ("@to", to)));
                foreach (var spelling in norms)
                {
                    c.Execute("UPDATE artist_name SET basis = 'mbid', joined_at = @now, separated_at = NULL WHERE name_norm = @n", ("@now", now), ("@n", spelling));
                }
            }
            else
            {
                if (norm == before.Norm)
                {
                    c.Execute("UPDATE artist_name SET name = @name WHERE name_norm = @n", ("@name", name), ("@n", norm));
                }
                else
                {
                    c.Execute(
                        """
                        UPDATE artist_name SET basis = 'mbid', joined_at = @now, separated_at = NULL WHERE artist_id = @id AND name_norm = @former;
                        INSERT INTO artist_name (name_norm, artist_id, name, basis, translit_key) VALUES (@n, @id, @name, 'own', @key)
                            ON CONFLICT (name_norm) DO UPDATE SET name = excluded.name, basis = 'own', joined_at = NULL;
                        """, ("@now", now), ("@id", id), ("@former", before.Norm), ("@n", norm), ("@name", name), ("@key", TranslitKey.Compute(norm)));
                }

                Rename(c, id, name, norm);
            }

            // The decisions about spellings and credits that follow from the correction belong to it.
            Changed(c, to);
            ArtistMerge.Flush(c, null);
        });
        var dirty = c.Query("SELECT kind, id, extra FROM search_dirty", r => (Kind: r.GetString(0), Id: r.GetInt64(1), Extra: r.GetString(2)));
        // The writer tells the lists at the end of the transaction.
        Changed(c, to);
        var after = State(c, id, to);
        return new ArtistCorrection(to, c.Scalar<string>("SELECT name FROM artist WHERE id = @to", ("@to", to))!, before.Name, new LibraryUndo(async () =>
        {
            try
            {
                await writer.ExecuteAsync(w =>
                {
                    // A new track, tags or another correction since then would be lost with it.
                    if (State(w, id, to) != after)
                    {
                        throw new InvalidOperationException("The artist has changed since the correction.");
                    }

                    var lost = Lost(w);
                    journal.Revert(w);
                    if (Lost(w) > lost)
                    {
                        // The new name had divided a credit, and the owner has pinned one of its artists since.
                        throw new InvalidOperationException("An artist or an album of the correction is in use.");
                    }

                    w.Execute("UPDATE release SET analysis_dirty = 1 WHERE album_artist_id IN (@id, @to)", ("@id", id), ("@to", to));
                    foreach (var (kind, changed, extra) in dirty)
                    {
                        w.Execute("INSERT OR IGNORE INTO search_dirty (kind, id, extra) VALUES (@k, @id, @e)", ("@k", kind), ("@id", changed), ("@e", extra));
                    }

                    Changed(w, id);
                    Changed(w, to);
                }).ConfigureAwait(false);
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode == SQLitePCL.raw.SQLITE_CONSTRAINT)
            {
                // Something new stands in the place of what had gone: a pin, or an album with the same number.
                throw new InvalidOperationException("The library has changed since the correction.", exception);
            }
        }));
    }

    // The pins and reactions whose artist or album is not there.
    private static long Lost(SqliteConnection c) => c.Scalar<long>(
        """
        SELECT count(*) FROM (SELECT target_type, target_id FROM pin UNION ALL SELECT target_type, target_id FROM feedback)
        WHERE target_type = 'artist' AND NOT EXISTS (SELECT 1 FROM artist WHERE id = target_id)
            OR target_type = 'release' AND NOT EXISTS (SELECT 1 FROM release WHERE id = target_id)
        """);

    private static string State(SqliteConnection c, long from, long to) => string.Join('\n', new[]
    {
        "SELECT id, name, mbid FROM artist WHERE id IN (@from, @to) ORDER BY id",
        "SELECT * FROM artist_name WHERE artist_id IN (@from, @to) ORDER BY name_norm",
        "SELECT * FROM recording_artist WHERE recording_id IN (SELECT recording_id FROM recording_artist WHERE artist_id IN (@from, @to)) ORDER BY recording_id, position",
        "SELECT * FROM credit_part WHERE artist_id IN (@from, @to) OR credit_id IN (@from, @to) ORDER BY credit_id, position",
        "SELECT id, album_artist_id, album_credit_norm FROM release WHERE album_artist_id IN (@from, @to) ORDER BY id",
    }.SelectMany(sql => c.Query(sql, r => string.Join('|', Enumerable.Range(0, r.FieldCount).Select(r.GetValue)), ("@from", from), ("@to", to))));

    private static void Rename(SqliteConnection c, long id, string name, string norm)
    {
        c.Execute("UPDATE artist SET name = @name, name_norm = @n, sort_name = @sort WHERE id = @id", ("@name", name), ("@n", norm), ("@sort", SortName.Compute(name)), ("@id", id));
        Changed(c, id);
    }

    // The search, the lists and the decisions about credits look at the artist again when the transaction ends.
    private static void Changed(SqliteConnection c, long id) => c.Execute(
        """
        INSERT OR IGNORE INTO search_dirty (kind, id) VALUES ('artist', @id), ('artist-changed', @id), ('artist-match', @id), ('artist-credit', @id);
        INSERT INTO graph_stale VALUES (1, 1) ON CONFLICT (id) DO UPDATE SET version = version + 1;
        """, ("@id", id));

    // The name an upload has before the dash. «Song - live» has none.
    private static string? Named(string title) => Split(title)?.Artist;

    private static (string Artist, string Song)? Split(string title)
    {
        var (artist, song) = UploadTitle.Read(title, text => Dash().Match(text) is { Success: true } match ? (match.Groups["left"].Value.Trim(), match.Groups["right"].Value.Trim()) : null);
        return artist is null || UploadTitle.IsVersion(song) ? null : (artist, song);
    }

    [GeneratedRegex(@"^(?<left>\S.*?)\s+[-–—]\s+(?<right>\S.*)$")]
    private static partial Regex Dash();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
