using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Library.SmartPlaylists;

/// <summary>
/// An ordered projection shared by the library, preview, snapshots and export. All values are bound.
/// </summary>
internal sealed record SmartSelection(string Sql, (string, object?)[] Parameters)
{
    internal int Count(SqliteConnection c) => c.Scalar<int>($"SELECT count(*) FROM ({Sql})", Parameters);

    internal ListTotals Totals(SqliteConnection c) => c.Query($"SELECT count(*),coalesce(sum(duration),0) FROM ({Sql})",
        r => new ListTotals(r.GetInt32(0), r.GetInt64(1)), Parameters).Single();

    internal List<long> Tracks(SqliteConnection c) => c.Query(Sql, r => r.GetInt64(0), Parameters);

    internal string Entries => $"(SELECT id track_id, ord pos, id entry_id FROM ({Sql}))";
}

internal static class SmartRuleCompiler
{
    internal static SmartSelection? Load(SqliteConnection c, long id, TimeProvider time, long? trackId = null)
    {
        var json = c.Scalar<string>("SELECT coalesce(rules_json,'') FROM playlist WHERE id=@id AND kind='smart'", ("@id", id));
        if (json is null) return null;
        return SmartRules.Parse(json) is { } rules ? Compile(c, rules, time, trackId)
            : new("SELECT NULL id, 0 duration, 0 ord WHERE 0", []);
    }

    // A playlist file keeps the tracks whose files are not on the phone at the moment (still sought after a restore): with
    // missingFiles the rules see the last known file of such a track as if it were there.
    internal static SmartSelection Compile(SqliteConnection c, SmartRules rules, TimeProvider time, long? trackId = null,
        bool missingFiles = false)
    {
        rules.Validate();
        var now = time.GetLocalNow();
        List<(string, object?)> parameters = [];
        string Bind(object value)
        {
            var key = "@smart" + parameters.Count;
            parameters.Add((key, value));
            return key;
        }

        string Predicate(SmartRule rule)
        {
            var value = rule.Value.GetValueOrDefault();
            var op = rule.Op;
            var negation = op is "is_false" or "is_not" ? "NOT " : "";
            string Number(JsonElement n) => Bind(n.GetInt64() * (rule.Field == "duration" ? 1000 : 1));
            string Numeric(string column) => op switch
            {
                "between" => $"{column} BETWEEN {Number(value[0])} AND {Number(value[1])}",
                "gte" => $"{column} >= {Number(value)}",
                _ => $"{column} <= {Number(value)}",
            };
            string Text(string column)
            {
                var text = Bind(TextNormalizer.Normalize(value.GetString()!));
                return op == "contains" ? $"instr(pm_norm({column}),{text})>0" : $"pm_norm({column})={text}";
            }
            string Date(string column)
            {
                if (op == "never") return $"{column} IS NULL";
                var cutoff = Bind(now.ToUnixTimeMilliseconds() - value.GetInt64() * 86_400_000);
                return op == "within_days" ? $"{column}>={cutoff}" : $"({column} IS NULL OR {column}<{cutoff})";
            }

            return rule.Field switch
            {
                "genre" => $"{negation}EXISTS(SELECT 1 FROM track_genre g WHERE g.track_id=t.id AND {Text("g.genre")})",
                "artist" => $"{negation}EXISTS(SELECT 1 FROM recording_artist ra JOIN artist a ON a.id IN (ra.artist_id,ra.credit_id) WHERE ra.recording_id=t.recording_id AND {Text("a.name")})",
                "album" => negation + Text("r.title"),
                "format" => negation + Text("f.codec"),
                "year" => Numeric("cast(substr(r.date,1,4) AS INTEGER)"),
                "duration" => Numeric("coalesce(rec.duration_ms,f.duration_ms)"),
                "bitrate" => Numeric("f.bitrate"),
                "plays" => Numeric("coalesce(ls.play_count,0)"),
                "added" => Date("t.added_at"),
                "last_played" => Date("ls.last_played_at_utc"),
                "favorite" => $"{negation}EXISTS(SELECT 1 FROM feedback fb WHERE fb.target_type='recording' AND fb.target_id=t.recording_id AND fb.kind='like')",
                "playlist" => $"{negation}EXISTS(SELECT 1 FROM playlist_item i JOIN playlist p ON p.id=i.playlist_id WHERE p.id={Bind(value.GetInt64())} AND p.kind IN ('manual','imported') AND i.track_id=t.id)",
                "bpm" => SmartPlaylistService.HasTempoData(c) ? Numeric($"(SELECT v.bpm FROM track_vec v WHERE v.recording_id=t.recording_id AND v.bpm>0 AND v.model={Analysis.Sound.SoundStore.ActiveModel})") : "0",
                _ => throw new ArgumentException("Unknown field."),
            };
        }

        var filter = string.Join(rules.Match == "all" ? " AND " : " OR ", rules.Rules.Select(Predicate));
        // A limit must apply to the entire selection before testing membership.
        if (trackId is long track && rules.Limit.Kind == "none")
            filter = $"t.id={Bind(track)} AND ({filter})";
        var order = rules.Limit.Order switch
        {
            "most_played" => "coalesce(ls.play_count,0) DESC",
            "least_played" => "coalesce(ls.play_count,0)",
            "least_recent_played" => "ls.last_played_at_utc",
            "random" => RandomOrder(),
            _ => "t.added_at DESC",
        };
        string RandomOrder()
        {
            // Fixed across process restarts. Include the definition so edits reshuffle immediately.
            var date = DateOnly.FromDateTime(now.DateTime.AddHours(-4)).DayNumber;
            var seed = (ulong)date << 32;
            foreach (var ch in rules.ToJson()) seed = unchecked((seed ^ ch) * 1099511628211UL);
            c.CreateFunction("pm_shuffle", (long track, long salt) =>
            {
                // SplitMix64 finalizer.
                var x = unchecked((ulong)(track + salt));
                x = unchecked((x ^ (x >> 30)) * 0xbf58476d1ce4e5b9UL);
                x = unchecked((x ^ (x >> 27)) * 0x94d049bb133111ebUL);
                return unchecked((long)(x ^ (x >> 31)));
            }, isDeterministic: true);
            return $"pm_shuffle(t.id,{Bind(unchecked((long)seed))})";
        }

        var stats = rules.UsesHistory ? "LEFT JOIN listen_stats ls ON ls.track_id=t.id" : "";
        var limit = rules.Limit;
        var budget = limit.Kind is "minutes" or "mb";
        var cost = limit.Kind == "minutes" ? "coalesce(rec.duration_ms,f.duration_ms,0)" : "f.size";
        var sum = budget ? $",sum({cost}) OVER (ORDER BY {order},t.id) spent" : "";
        const string fields = "t.id, coalesce(rec.duration_ms,f.duration_ms,0) duration";
        var files = missingFiles ? "ff.publish_state IN ('published','missing')" : "ff.publish_state='published'";
        var fileOrder = missingFiles ? "ff.publish_state='published' DESC," : "";
        var source = $"""
            FROM track t JOIN recording rec ON rec.id=t.recording_id
            LEFT JOIN release r ON r.id=t.release_id
            JOIN file f ON f.id=(SELECT tf.file_id FROM track_file tf JOIN file ff ON ff.id=tf.file_id
                WHERE tf.track_id=t.id AND {files} ORDER BY {fileOrder}tf.is_primary DESC,tf.file_id LIMIT 1)
            {stats}
            WHERE t.state='active' AND t.hidden_at IS NULL AND r.hidden_at IS NULL
              AND {PlayableFeedback}
              AND ({filter})
            """;
        // Unplayed tracks sort first by ID. Fill that prefix with an ordered scan, then sort listening
        // timestamps only if the prefix did not fill the limit.
        if (limit is { Kind: "tracks", Order: "least_recent_played" })
        {
            var take = Bind(limit.Value);
            return new($"""
                WITH unplayed AS MATERIALIZED (
                    SELECT {fields}, NULL played {source}
                    AND ls.track_id IS NULL ORDER BY t.id LIMIT {take}
                ), played AS (
                    SELECT {fields}, ls.last_played_at_utc played {source}
                    AND ls.track_id IS NOT NULL ORDER BY ls.last_played_at_utc,t.id
                    LIMIT ({take} - (SELECT count(*) FROM unplayed))
                )
                SELECT id,duration,row_number() OVER (ORDER BY played,id) ord
                FROM (SELECT * FROM unplayed UNION ALL SELECT * FROM played)
                ORDER BY played,id
                """, parameters.ToArray());
        }

        var sql = $"""
            SELECT {fields}, row_number() OVER (ORDER BY {order},t.id) ord{sum}
            {source}
            ORDER BY {order},t.id
            """;
        if (budget)
            sql = $"SELECT id,duration,ord FROM ({sql}) WHERE spent<={Bind(limit.Value * (limit.Kind == "minutes" ? 60000L : 1000000L))} ORDER BY ord";
        else if (limit.Kind == "tracks") sql += " LIMIT " + Bind(limit.Value);
        return new(sql, parameters.ToArray());
    }

    internal const string PlayableFeedback = """
        t.recording_id NOT IN (SELECT target_id FROM feedback WHERE kind='never' AND target_type='recording')
        AND t.recording_id NOT IN (SELECT ra.recording_id FROM feedback n JOIN recording_artist ra ON (ra.artist_id=n.target_id OR ra.credit_id=n.target_id)
            WHERE n.target_type='artist' AND n.kind='never')
        AND (NOT EXISTS (SELECT 1 FROM feedback WHERE target_type='style' AND kind='never')
            OR NOT EXISTS (SELECT 1 FROM track nt JOIN track_genre g ON g.track_id=nt.id WHERE nt.recording_id=t.recording_id
                AND pm_norm(g.genre) IN (SELECT s.key FROM feedback n JOIN style s ON s.id=n.target_id WHERE n.target_type='style' AND n.kind='never')))
        """;
}
