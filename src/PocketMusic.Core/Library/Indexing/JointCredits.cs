using System.Globalization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Indexing;

/// <summary>
/// Gives a track with a joint credit («A, B feat. C») to each of its artists. «feat.» always separates a guest; a comma or an ampersand
/// separates only with evidence, because they stand in the names of groups too: the source names the artists, or the collection has one
/// of them alone and nothing says that the whole is one artist. The decision follows from what the library holds, not from the order
/// in which it came, and is taken again when that changes. The credit as written keeps its row in <c>artist</c> (with the albums, pins
/// and reactions it had), so any decision can be taken back.
/// </summary>
internal static class JointCredits
{
    // Each round can only add the artists a decision of the round before has named.
    private const int MaxRounds = 5;

    private const string Marker = "marker";
    private const string Structured = "structured";
    private const string Collection = "collection";

    private sealed record Part(string Name, bool Guest, string Basis, string? Mbid = null)
    {
        internal string Norm => NameNormalizer.Normalize(Name);
    }

    // Publication recovery also exercises the writer on a schema from before this table.
    internal static bool Available(SqliteConnection c) =>
        c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE name = 'credit_part')") != 0;

    /// <summary>
    /// Where the credits of a recording stand as they are written, also in a database that still waits for the upgrade.
    /// </summary>
    /// <param name="c">
    /// A connection.
    /// </param>
    /// <returns>
    /// The name of a table or a view with <c>recording_id</c>, <c>artist_id</c>, <c>role</c> and <c>position</c>.
    /// </returns>
    internal static string WrittenCredits(SqliteConnection c) => Available(c) ? "recording_credit" : "recording_artist";

    /// <summary>
    /// Finds or creates the row of a credit and remembers the artists its source names.
    /// </summary>
    /// <param name="c">
    /// The writer's connection, inside a transaction.
    /// </param>
    /// <param name="credit">
    /// The credit.
    /// </param>
    /// <returns>
    /// <c>artist.id</c> of the credit as it is written.
    /// </returns>
    internal static long Resolve(SqliteConnection c, ArtistRef credit)
    {
        if (ArtistMerge.IsJoined(c, credit.NameNorm))
        {
            return ArtistMerge.Resolve(c, credit);
        }

        if (credit.Parts.Count > 1)
        {
            // «North & South» the owner made one artist, whatever the source of a later track says.
            if (c.Scalar<long?>("SELECT artist_id FROM artist_name WHERE name_norm = @n", ("@n", credit.NameNorm)) is { } whole && ArtistMerge.IsChosen(c, whole))
            {
                return whole;
            }

            var id = Named(c, credit);
            var guests = GuestNames(credit.Name);
            Apply(c, id, [.. credit.Parts.Select((part, i) => new Part(part.Name, i > 0 && guests.Contains(NameNormalizer.Normalize(part.Name)), Structured, part.Mbid))], null);
            return id;
        }

        if (credit.Mbid is { } mbid)
        {
            var (main, guests) = CreditText.SplitGuests(credit.Name);
            if (guests.Count > 0)
            {
                // The one identifier of «A feat. B» is the one of A.
                Resolve(c, credit with { Name = main });
                return ArtistMerge.Resolve(c, credit with { Mbid = null });
            }

            if (IsPartIdentity(c, credit.Name, mbid, null))
            {
                credit = credit with { Mbid = null };
            }
            else
            {
                // A joint credit may have come first with the identifier of one of its artists: here is the artist itself.
                c.Execute(
                    "UPDATE artist SET mbid = NULL WHERE mbid = @m AND name_norm <> @n AND id IN (SELECT credit_id FROM credit_name WHERE name_norm = @n)",
                    ("@m", mbid), ("@n", credit.NameNorm));
            }
        }

        return ArtistMerge.Resolve(c, credit);
    }

    // The row of a credit whose source names the artists. Namesakes may stand behind one and the same text («Nova & B» of two artists called
    // Nova): each has a row of its own, and the recordings of the one known before keep their artists.
    private static long Named(SqliteConnection c, ArtistRef credit)
    {
        var rows = c.Query("SELECT id FROM artist a WHERE name_norm = @n AND kind = 'normal' AND EXISTS (SELECT 1 FROM credit_part WHERE credit_id = a.id) ORDER BY id",
            r => r.GetInt64(0), ("@n", credit.NameNorm)).ConvertAll(id => (Id: id, Parts: PartsOf(id)));
        var identified = credit.Parts.Where(part => part.Mbid is not null).ToList();
        if (identified.Count > 0 && rows.Find(row => !Contradicts(row.Parts)
            && identified.TrueForAll(part => row.Parts.Exists(known => known.Norm == NameNormalizer.Normalize(part.Name) && known.Mbid == part.Mbid))) is { Id: > 0 } same)
        {
            return same.Id;
        }

        var id = ArtistMerge.Resolve(c, credit with { Mbid = null, Parts = [] });
        if (!Contradicts(PartsOf(id)))
        {
            return id;
        }

        return rows.Find(row => row.Id != id && !Contradicts(row.Parts)) is { Id: > 0 } other ? other.Id : ArtistMerge.Create(c, credit.Name, credit.NameNorm, null);

        List<(string Norm, string? Mbid, string Basis)> PartsOf(long id) => c.Query(
            "SELECT p.name_norm, a.mbid, p.basis FROM credit_part p JOIN artist a ON a.id = p.artist_id WHERE p.credit_id = @id",
            r => (r.GetString(0), r.GetStringOrNull(1), r.GetString(2)), ("@id", id));

        // An artist of the name has another identifier, or the names are divided in another way than a source with identifiers did.
        bool Contradicts(List<(string Norm, string? Mbid, string Basis)> known) => known.Exists(part =>
        {
            var named = credit.Parts.Where(p => NameNormalizer.Normalize(p.Name) == part.Norm).ToList();
            return named.Count == 0
                ? known.Exists(p => p.Basis == Structured && p.Mbid is not null)
                : part.Mbid is not null && named.TrueForAll(p => p.Mbid is not null && p.Mbid != part.Mbid);
        });
    }

    /// <summary>
    /// Writes the artists of a recording.
    /// </summary>
    /// <param name="c">
    /// The writer's connection, inside a transaction.
    /// </param>
    /// <param name="recording">
    /// The recording.
    /// </param>
    /// <param name="credits">
    /// The credits as they are written, the first one primary, each with its normalised spelling.
    /// </param>
    internal static void Write(SqliteConnection c, long recording, IReadOnlyList<(long Id, string Norm)> credits)
    {
        c.Execute("DELETE FROM recording_artist WHERE recording_id = @r", ("@r", recording));
        var seen = new HashSet<long>();
        var position = 0;
        void Insert(long artist, string norm, bool guest, long? credit, bool lead) => c.Execute(
            """
            INSERT INTO recording_artist (recording_id, artist_id, role, position, credit_norm, credit_id, credit_lead)
            VALUES (@r, @a, @role, @p, @n, @credit, @lead)
            """,
            ("@r", recording), ("@a", artist), ("@role", guest ? "feat" : "primary"), ("@p", position++), ("@n", norm), ("@credit", credit), ("@lead", lead));
        foreach (var (id, norm) in credits)
        {
            var parts = c.Query("SELECT artist_id, name_norm, guest FROM credit_part WHERE credit_id = @id ORDER BY position",
                r => (Artist: r.GetInt64(0), Norm: r.GetString(1), Guest: r.GetBoolean(2)), ("@id", id));
            if (parts.Count == 0)
            {
                if (seen.Add(id))
                {
                    Insert(id, norm, false, null, true);
                }

                continue;
            }

            var lead = true;
            foreach (var part in parts.Where(part => seen.Add(part.Artist)))
            {
                Insert(part.Artist, part.Norm, part.Guest, id, lead);
                lead = false;
            }
        }
    }

    /// <summary>
    /// Takes the decisions the changes of this transaction call for.
    /// </summary>
    /// <param name="c">
    /// The writer's connection, inside a transaction.
    /// </param>
    /// <param name="changed">
    /// Receives the tracks whose artists changed.
    /// </param>
    /// <returns>
    /// Whether anything was looked at: new artists may have appeared.
    /// </returns>
    internal static bool Flush(SqliteConnection c, HashSet<long> changed)
    {
        var (looked, divided) = (false, 0L);
        for (var round = 0; round < MaxRounds; round++)
        {
            var dirty = c.Query("SELECT id FROM search_dirty WHERE kind = 'artist-credit' ORDER BY id", r => r.GetInt64(0));
            if (dirty.Count == 0)
            {
                break;
            }

            divided = Math.Max(divided, c.Scalar<long>("SELECT count(*) FROM credit_part"));
            looked = true;
            c.Execute("DELETE FROM search_dirty WHERE kind = 'artist-credit'");
            var credits = new SortedSet<long>();
            foreach (var id in dirty)
            {
                if (Remember(c, id))
                {
                    credits.Add(id);
                }

                credits.UnionWith(c.Query(
                    "SELECT credit_id FROM credit_name WHERE name_norm IN (SELECT name_norm FROM artist_spelling WHERE artist_id = @id)", r => r.GetInt64(0), ("@id", id)));
            }

            foreach (var credit in credits)
            {
                Decide(c, credit, changed);
            }
        }

        // A credit that is one artist again may leave artists nobody else names.
        if (looked && c.Scalar<long>("SELECT count(*) FROM credit_part") < divided)
        {
            LibraryIndexer.Cleanup(c, null);
        }

        return looked;
    }

    /// <summary>
    /// A portion of the artists a library has from before joint credits were known.
    /// </summary>
    /// <param name="c">
    /// A connection.
    /// </param>
    /// <param name="after">
    /// The last artist of the portion before.
    /// </param>
    /// <param name="count">
    /// How many artists at most.
    /// </param>
    /// <returns>
    /// The artists with their names, and a file of each whose name may be a joint credit, of a track or of an album of the credit: its tags may
    /// name the artists separately. <c>Away</c>: there is no such file now, but a missing one may come back.
    /// </returns>
    internal static IReadOnlyList<(long Id, string Name, string? Path, bool Away)> Pending(SqliteConnection c, long after, int count) => c.Query(
        "SELECT p.artist_id, coalesce(a.name, '') FROM credit_pending p LEFT JOIN artist a ON a.id = p.artist_id WHERE p.artist_id > @after ORDER BY p.artist_id LIMIT @n",
        r => (Id: r.GetInt64(0), Name: r.GetString(1)), ("@after", after), ("@n", count))
        .ConvertAll(artist =>
        {
            var joint = CreditText.MayBeJoint(artist.Name);
            var path = joint ? c.Scalar<string>(CreditFile("published"), ("@id", artist.Id)) : null;
            return (artist.Id, artist.Name, path, joint && path is null && c.Scalar<string>(CreditFile("missing"), ("@id", artist.Id)) is not null);
        });

    // The joins go from the artist, and «+» keeps the index of the states out: the planner would go through every active track.
    internal static string CreditFile(string state)
    {
        var files = $"CROSS JOIN track_file tf ON tf.track_id = t.id CROSS JOIN file f ON f.id = tf.file_id AND f.publish_state = '{state}'";
        return $"""
            SELECT f.path FROM recording_artist ra CROSS JOIN track t ON t.recording_id = ra.recording_id AND +t.state = 'active' {files}
                WHERE ra.artist_id = @id AND ra.credit_id IS NULL
            UNION ALL SELECT f.path FROM recording_artist ra CROSS JOIN track t ON t.recording_id = ra.recording_id AND +t.state = 'active' {files}
                WHERE ra.credit_id = @id
            UNION ALL SELECT f.path FROM release r CROSS JOIN track t ON t.release_id = r.id AND +t.state = 'active' {files}
                WHERE r.album_artist_id = @id
            LIMIT 1
            """;
    }

    /// <summary>
    /// Hands a portion of <see cref="Pending"/> over to the decisions of this transaction. The order of the portions does not matter: an
    /// artist that a later one names brings the credits of the earlier ones back.
    /// </summary>
    /// <param name="c">
    /// The writer's connection, inside a transaction.
    /// </param>
    /// <param name="portion">
    /// The artists.
    /// </param>
    /// <param name="named">
    /// The credits whose tags name the artists separately.
    /// </param>
    /// <param name="unread">
    /// The artists whose file cannot be read now: the collection has its say about them, and they wait for a later pass.
    /// </param>
    internal static void Take(SqliteConnection c, IEnumerable<long> portion, IEnumerable<ArtistRef> named, IReadOnlySet<long> unread)
    {
        foreach (var credit in named)
        {
            Resolve(c, credit);
        }

        foreach (var id in portion)
        {
            if (!unread.Contains(id))
            {
                c.Execute("DELETE FROM credit_pending WHERE artist_id = @id", ("@id", id));
            }
            else if (c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM credit_name WHERE credit_id = @id)", ("@id", id)) != 0)
            {
                // An earlier pass has handed it over.
                continue;
            }

            c.Execute("INSERT OR IGNORE INTO search_dirty (kind, id) VALUES ('artist-credit', @id)", ("@id", id));
        }
    }

    /// <summary>
    /// Prepares a joint credit whose row is about to become another spelling of an artist: its tracks go back to the credit first.
    /// </summary>
    /// <param name="c">
    /// The writer's connection, inside a transaction.
    /// </param>
    /// <param name="from">
    /// The row that goes.
    /// </param>
    /// <param name="to">
    /// The row that stays.
    /// </param>
    internal static void BeforeMerge(SqliteConnection c, long from, long to)
    {
        if (c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM credit_part WHERE credit_id = @from)", ("@from", from)) != 0)
        {
            c.Execute("DELETE FROM credit_part WHERE credit_id = @from", ("@from", from));
            Rewrite(c, from, null);
        }

        c.Execute("UPDATE credit_part SET artist_id = @to WHERE artist_id = @from", ("@to", to), ("@from", from));
    }

    /// <summary>
    /// Gives the tracks that a merge brought to a joint credit, or to an artist a credit names twice now, to their artists.
    /// </summary>
    /// <param name="c">
    /// The writer's connection, inside a transaction.
    /// </param>
    /// <param name="to">
    /// The row that stayed.
    /// </param>
    internal static void AfterMerge(SqliteConnection c, long to)
    {
        foreach (var credit in c.Query(
            "SELECT DISTINCT credit_id FROM credit_part WHERE credit_id = @to UNION SELECT credit_id FROM credit_part WHERE artist_id = @to GROUP BY credit_id HAVING count(*) > 1",
            r => r.GetInt64(0), ("@to", to)))
        {
            Rewrite(c, credit, null);
        }

        // Where a track named both artists, one row is left: a joint credit must not lose its first row with the other.
        c.Execute(
            """
            UPDATE recording_artist SET credit_lead = 1 WHERE credit_id IS NOT NULL AND credit_lead = 0
                AND recording_id IN (SELECT recording_id FROM recording_artist WHERE artist_id = @to)
                AND NOT EXISTS (SELECT 1 FROM recording_artist o WHERE o.recording_id = recording_artist.recording_id AND o.credit_id = recording_artist.credit_id
                    AND (o.credit_lead = 1 OR o.position < recording_artist.position));
            INSERT OR IGNORE INTO search_dirty (kind, id) VALUES ('artist-credit', @to);
            """, ("@to", to));
    }

    /// <summary>
    /// A joint credit that names the artist by a spelling names the artist this spelling was given to: its tracks go to that one too.
    /// </summary>
    /// <param name="c">
    /// The writer's connection, inside a transaction.
    /// </param>
    /// <param name="from">
    /// The artist that had the spelling.
    /// </param>
    /// <param name="to">
    /// The artist that has it now.
    /// </param>
    /// <param name="norm">
    /// The spelling.
    /// </param>
    internal static void AfterSplit(SqliteConnection c, long from, long to, string norm)
    {
        foreach (var credit in c.Query("SELECT DISTINCT credit_id FROM credit_part WHERE artist_id = @from AND name_norm = @n AND credit_id <> @to", r => r.GetInt64(0), ("@from", from), ("@n", norm), ("@to", to)))
        {
            c.Execute("UPDATE credit_part SET artist_id = @to WHERE credit_id = @credit AND artist_id = @from AND name_norm = @n", ("@to", to), ("@credit", credit), ("@from", from), ("@n", norm));
            Rewrite(c, credit, null);
        }
    }

    // Keeps the names a credit may hold. Before joint credits were known, an identifier of one artist could make the credit a spelling of
    // that artist: such a spelling gets its own row back.
    private static bool Remember(SqliteConnection c, long id)
    {
        // What the owner put together is one artist, whatever names its name and its spellings hold.
        if (ArtistMerge.IsChosen(c, id))
        {
            c.Execute("DELETE FROM credit_name WHERE credit_id = @id", ("@id", id));
            return false;
        }

        var names = c.Query(
            """
            SELECT n.name, n.name_norm FROM artist_name n JOIN artist a ON a.id = n.artist_id WHERE a.id = @id AND a.kind = 'normal'
            UNION SELECT name, name_norm FROM artist WHERE id = @id AND kind = 'normal'
            """, r => (Name: r.GetString(0), Norm: r.GetString(1)), ("@id", id));
        var joint = false;
        foreach (var (name, norm) in names)
        {
            var possible = CreditText.PossibleNames(name).Select(NameNormalizer.Normalize).ToHashSet(StringComparer.Ordinal);
            if (possible.Count == 0)
            {
                continue;
            }

            if (names.FirstOrDefault(other => possible.Contains(other.Norm)) is { Name: not null } part)
            {
                if (CreditText.Numbered(name) is null)
                {
                    SeparatePart(c, id, (name, norm), part);
                }

                continue;
            }

            joint = true;
            foreach (var other in possible)
            {
                c.Execute("INSERT OR IGNORE INTO credit_name (name_norm, credit_id) VALUES (@n, @id)", ("@n", other), ("@id", id));
            }
        }

        return joint;
    }

    private static void SeparatePart(SqliteConnection c, long id, (string Name, string Norm) credit, (string Name, string Norm) part)
    {
        if (c.Scalar<string>("SELECT name_norm FROM artist WHERE id = @id", ("@id", id)) == credit.Norm)
        {
            // The credit came first: the identifier leaves it together with the artist.
            var mbid = c.Scalar<string>("SELECT mbid FROM artist WHERE id = @id", ("@id", id));
            c.Execute("UPDATE artist SET mbid = NULL WHERE id = @id", ("@id", id));
            ArtistMerge.Split(c, id, part.Norm, part.Name, mbid, null);
        }
        else
        {
            ArtistMerge.Split(c, id, credit.Norm, credit.Name, null, null);
        }
    }

    private static void Decide(SqliteConnection c, long id, HashSet<long> changed)
    {
        var artist = c.Query("SELECT name, name_norm, mbid FROM artist WHERE id = @id AND kind = 'normal'",
            r => (Name: r.GetString(0), Norm: r.GetString(1), Mbid: r.GetStringOrNull(2)), ("@id", id)).FirstOrDefault();
        if (artist.Name is null || ArtistMerge.IsChosen(c, id) || c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM credit_part WHERE credit_id = @id AND basis = 'structured')", ("@id", id)) != 0)
        {
            return;
        }

        if (artist.Mbid is null && CreditText.Numbered(artist.Name) is var (number, rest, listed) && Own(c, NameNormalizer.Normalize(rest)) is { } numbered && numbered != id
            && (listed && HasTracks(c, numbered) || IsTrackNumber(c, id, number)))
        {
            // The number of a track or of a list got into the tag: «6. Artist» beside the tracks of «Artist», or the very number of the track. A
            // name with an identifier of its own is a name. The artist is found by this spelling from now on.
            changed.UnionWith(TracksOf(c, id));
            ArtistMerge.Merge(c, id, numbered, "mbid", null);
            return;
        }

        var (main, guests) = CreditText.SplitGuests(artist.Name);
        if (artist.Mbid is { } mbid && (guests.Count > 0 || IsPartIdentity(c, artist.Name, mbid, id)))
        {
            c.Execute("UPDATE artist SET mbid = NULL WHERE id = @id", ("@id", id));
            var owner = guests.Count > 0 ? main : CreditText.PossibleNames(artist.Name).FirstOrDefault(name => IsAlias(c, mbid, NameNormalizer.Normalize(name)));
            if (owner is not null && c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM artist WHERE mbid = @m)", ("@m", mbid)) == 0
                && c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM artist WHERE name_norm = @n AND mbid IS NOT NULL)", ("@n", NameNormalizer.Normalize(owner))) == 0)
            {
                ArtistMerge.Resolve(c, new ArtistRef(owner, ArtistKind.Normal, mbid));
            }
        }

        var names = Segment(c, main);
        var parts = names.Select(name => new Part(name, false, names.Count > 1 ? Collection : Marker)).ToList();
        foreach (var guest in guests)
        {
            names = Segment(c, guest);
            parts.AddRange(names.Select(name => new Part(name, true, names.Count > 1 ? Collection : Marker)));
        }

        Apply(c, id, parts.Count > 1 ? parts : [], changed);
    }

    // The names of a credit without guests: the credit itself, unless there is evidence that it names several artists.
    private static IReadOnlyList<string> Segment(SqliteConnection c, string text)
    {
        var parts = CreditText.Parts(text);
        if (parts.Count < 2 || IsSingle(c, NameNormalizer.Normalize(text)))
        {
            return [text];
        }

        // «Tyler, The Creator & A»: a name with a separator in it stays together when it is known as one artist.
        var names = new List<(string Name, bool Own)>();
        for (var first = 0; first < parts.Count;)
        {
            var length = parts.Count > 8 ? 1 : Math.Min(parts.Count - first, parts.Count - 1);
            while (length > 1 && !IsSingle(c, NameNormalizer.Normalize(Run(first, length))))
            {
                length--;
            }

            var name = Run(first, length);
            names.Add((name, length > 1 || Own(c, NameNormalizer.Normalize(name)) is not null));
            first += length;
        }

        var own = names.Count(name => name.Own);
        var whole = own == 0
            || names.Any(name => !name.Own && CreditText.IsCompany(name.Name))
            || names.Select(name => NameNormalizer.Normalize(name.Name)).Distinct(StringComparer.Ordinal).Count() < 2
            // «Singer & The Group» with albums of its own is a group, also when the singer is in the collection alone.
            || own == 1 && HasAlbum(c, NameNormalizer.Normalize(text));
        return whole ? [text] : names.ConvertAll(name => name.Name);

        string Run(int first, int length) => text[parts[first].Start..parts[first + length - 1].End].Trim();
    }

    // An artist of the collection: credited alone on a track or an album, or named apart from others by the source or by «feat.». The artists
    // of a credit that was divided by the collection itself are no evidence for another one.
    private static long? Own(SqliteConnection c, string norm) => c.Scalar<long?>(
        """
        SELECT a.id FROM artist_spelling n JOIN artist a ON a.id = n.artist_id WHERE n.name_norm = @n AND a.kind = 'normal' AND (
            EXISTS (SELECT 1 FROM recording_artist WHERE artist_id = a.id AND credit_id IS NULL)
            OR EXISTS (SELECT 1 FROM release WHERE album_artist_id = a.id)
            OR EXISTS (SELECT 1 FROM credit_part WHERE artist_id = a.id AND basis <> 'collection'))
        ORDER BY a.id LIMIT 1
        """, ("@n", norm));

    // One artist for sure: it has an identifier, the owner chose its name, or a source that names the artists separately gives this name to one of them.
    private static bool IsSingle(SqliteConnection c, string norm) => c.Scalar<long>(
        $"""
        SELECT EXISTS (SELECT 1 FROM artist_spelling n JOIN artist a ON a.id = n.artist_id WHERE n.name_norm = @n AND a.kind = 'normal' AND
            (a.mbid IS NOT NULL {(ArtistMerge.Joins(c) ? "OR EXISTS (SELECT 1 FROM artist_name j WHERE j.artist_id = a.id AND j.joined_at IS NOT NULL)" : "")} OR EXISTS (SELECT 1 FROM credit_part p WHERE p.artist_id = a.id AND p.name_norm = @n AND p.basis = 'structured')))
        """, ("@n", norm)) != 0;

    private static bool HasAlbum(SqliteConnection c, string norm) => c.Scalar<long>(AlbumTracks, ("@n", norm)) > 1;

    // From the name to the tracks, as in CreditFile.
    internal const string AlbumTracks = """
        SELECT count(*) FROM (SELECT 1 FROM artist_spelling n CROSS JOIN release r ON r.album_artist_id = n.artist_id CROSS JOIN track t ON t.release_id = r.id
            WHERE n.name_norm = @n AND +t.state = 'active' LIMIT 2)
        """;

    // Whether the identifier written beside a joint credit is the one of an artist it names.
    private static bool IsPartIdentity(SqliteConnection c, string credit, string mbid, long? self)
    {
        var names = CreditText.PossibleNames(credit).Select(NameNormalizer.Normalize).ToList();
        if (names.Count == 0 || IsAlias(c, mbid, NameNormalizer.Normalize(credit)))
        {
            return false;
        }

        return names.Any(name => IsAlias(c, mbid, name) || c.Scalar<long>(
            """
            SELECT EXISTS (SELECT 1 FROM artist_spelling n JOIN artist a ON a.id = n.artist_id
                WHERE n.name_norm = @n AND a.mbid = @m AND a.kind = 'normal' AND a.id IS NOT @self)
            """, ("@n", name), ("@m", mbid), ("@self", self)) != 0);
    }

    private static bool IsAlias(SqliteConnection c, string mbid, string norm) =>
        c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM artist_alias WHERE mbid = @m AND name_norm = @n)", ("@m", mbid), ("@n", norm)) != 0;

    private static bool HasTracks(SqliteConnection c, long artist) => c.Scalar<long>(
        "SELECT EXISTS (SELECT 1 FROM recording_artist ra CROSS JOIN track t ON t.recording_id = ra.recording_id WHERE ra.artist_id = @id AND +t.state = 'active')", ("@id", artist)) != 0;

    private static bool IsTrackNumber(SqliteConnection c, long id, int number)
    {
        var tracks = c.Query(
            """
            SELECT t.track_no, (SELECT f.path FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE tf.track_id = t.id ORDER BY tf.is_primary DESC, f.id LIMIT 1)
            FROM recording_artist ra JOIN track t ON t.recording_id = ra.recording_id WHERE ra.artist_id = @id
            """, r => (Number: r.GetInt32OrNull(0), Path: r.GetStringOrNull(1)), ("@id", id));
        return tracks.Count > 0 && tracks.All(t => t.Number == number || t.Path is not null
            && int.TryParse(string.Concat(Path.GetFileName(t.Path).TakeWhile(char.IsAsciiDigit)), NumberStyles.None, CultureInfo.InvariantCulture, out var ofFile) && ofFile == number);
    }

    private static HashSet<string> GuestNames(string credit) =>
        CreditText.SplitGuests(credit).Guests.SelectMany(guest => CreditText.PossibleNames(guest).Append(guest)).Select(NameNormalizer.Normalize).ToHashSet(StringComparer.Ordinal);

    private static void Apply(SqliteConnection c, long credit, IReadOnlyList<Part> parts, HashSet<long>? changed)
    {
        var before = c.Query("SELECT artist_id, name_norm, guest, basis FROM credit_part WHERE credit_id = @id ORDER BY position",
            r => (Artist: r.GetInt64(0), Norm: r.GetString(1), Guest: r.GetBoolean(2), Basis: r.GetString(3)), ("@id", credit));
        if (parts.Count == before.Count && parts.Zip(before).All(p => p.First.Norm == p.Second.Norm && p.First.Guest == p.Second.Guest && p.First.Basis == p.Second.Basis && p.First.Mbid is null))
        {
            return;
        }

        var after = new List<(long Artist, string Norm, bool Guest, string Basis)>();
        foreach (var part in parts)
        {
            var id = Resolve(c, new ArtistRef(part.Name, ArtistKind.Normal, part.Mbid));
            if (id != credit && after.All(p => p.Artist != id))
            {
                after.Add((id, part.Norm, part.Guest, part.Basis));
            }
        }

        if (after.Count < 2)
        {
            after.Clear();
        }

        if (after.SequenceEqual(before))
        {
            return;
        }

        c.Execute("DELETE FROM credit_part WHERE credit_id = @id", ("@id", credit));
        for (var i = 0; i < after.Count; i++)
        {
            c.Execute("INSERT INTO credit_part (credit_id, position, artist_id, name_norm, guest, basis) VALUES (@id, @p, @a, @n, @guest, @basis)",
                ("@id", credit), ("@p", i), ("@a", after[i].Artist), ("@n", after[i].Norm), ("@guest", after[i].Guest), ("@basis", after[i].Basis));
        }

        // An artist that is named apart now is evidence for the other credits with this name, and no longer when the credit is whole again.
        foreach (var artist in after.Where(p => p.Basis != Collection).Select(p => p.Artist).Concat(before.Where(p => p.Basis != Collection).Select(p => p.Artist)).Distinct())
        {
            c.Execute("INSERT OR IGNORE INTO search_dirty (kind, id) VALUES ('artist-credit', @id)", ("@id", artist));
        }

        Rewrite(c, credit, changed);
        c.Execute(
            """
            INSERT INTO graph_stale VALUES (1, 1) ON CONFLICT (id) DO UPDATE SET version = version + 1;
            INSERT OR IGNORE INTO search_dirty (kind, id) VALUES ('artist', @id);
            """, ("@id", credit));
    }

    // Writes the artists of every recording with the credit again, from the credits as they are written.
    private static void Rewrite(SqliteConnection c, long credit, HashSet<long>? changed)
    {
        changed?.UnionWith(TracksOf(c, credit));
        foreach (var recording in c.Query("SELECT DISTINCT recording_id FROM recording_artist WHERE artist_id = @id AND credit_id IS NULL OR credit_id = @id", r => r.GetInt64(0), ("@id", credit)))
        {
            Write(c, recording, c.Query(
                """
                SELECT a.id, coalesce(CASE WHEN ra.credit_id IS NULL THEN ra.credit_norm END, a.name_norm) FROM recording_artist ra
                JOIN artist a ON a.id = coalesce(ra.credit_id, ra.artist_id) WHERE ra.recording_id = @r GROUP BY a.id ORDER BY min(ra.position)
                """, r => (r.GetInt64(0), r.GetString(1)), ("@r", recording)));
        }
    }

    private static List<long> TracksOf(SqliteConnection c, long credit) => c.Query(
        "SELECT DISTINCT t.id FROM recording_artist ra JOIN track t ON t.recording_id = ra.recording_id WHERE ra.artist_id = @id OR ra.credit_id = @id",
        r => r.GetInt64(0), ("@id", credit));
}
