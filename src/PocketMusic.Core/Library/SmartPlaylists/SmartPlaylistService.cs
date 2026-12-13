using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.SmartPlaylists;

/// <summary>
/// Evaluates and stores smart playlist definitions and notifies screens when their results may change.
/// </summary>
public sealed class SmartPlaylistService : IDisposable
{
    private readonly LibraryDbWriter writer;
    private readonly TimeProvider time;
    private readonly PlaylistService playlists;
    private readonly Action unsubscribe;
    private event Action? libraryChanged;
    private event Action? listeningChanged;
    private ConcurrentDictionary<long, (DateTimeOffset At, int Count)> counts = new();

    /// <summary>
    /// Shares count invalidation across the library, search and car catalogue, even while no screen is open.
    /// </summary>
    public SmartPlaylistService(LibraryDbWriter writer, TimeProvider time, PlaylistService playlists,
        LibraryEvents changes, IFavoritesService favorites, PlayEventRepository? journal = null, TasteReactions? reactions = null)
    {
        this.writer = writer;
        this.time = time;
        this.playlists = playlists;
        void OnLibrary(object? sender, LibraryChange change) => OnCollection();
        void OnFavorites(object? sender, EventArgs args) => OnCollection();
        void OnCollection()
        {
            Invalidate();
            libraryChanged?.Invoke();
        }
        // The rules about the tempo read the sound analysis.
        void OnSound(IReadOnlyList<long> tracks) => OnCollection();
        void OnListening()
        {
            Invalidate();
            listeningChanged?.Invoke();
        }
        changes.Changed += OnLibrary;
        changes.SoundChanged += OnSound;
        favorites.Changed += OnFavorites;
        playlists.Changed += OnCollection;
        if (journal != null) journal.PlaysChanged += OnListening;
        if (reactions != null) reactions.Changed += OnListening;
        unsubscribe = () =>
        {
            changes.Changed -= OnLibrary;
            changes.SoundChanged -= OnSound;
            favorites.Changed -= OnFavorites;
            playlists.Changed -= OnCollection;
            if (journal != null) journal.PlaysChanged -= OnListening;
            if (reactions != null) reactions.Changed -= OnListening;
        };
    }

    /// <summary>
    /// Releases the subscriptions to library and listening events.
    /// </summary>
    public void Dispose() => unsubscribe();

    // A read already in flight can populate only the previous dictionary.
    private void Invalidate() => Interlocked.Exchange(ref counts, new());

    internal static int Count(SqliteConnection c, long id, TimeProvider clock, SmartPlaylistService? service)
    {
        if (service == null) return SmartRuleCompiler.Load(c, id, clock)?.Count(c) ?? 0;
        var cache = Volatile.Read(ref service.counts);
        var now = service.time.GetLocalNow();
        // Relative date rules move even without writes. Never reuse yesterday's random budget after 04:00.
        if (cache.TryGetValue(id, out var item) && now >= item.At && now - item.At < TimeSpan.FromMinutes(1)
            && now.AddHours(-4).Date == item.At.AddHours(-4).Date)
            return item.Count;
        var count = SmartRuleCompiler.Load(c, id, service.time)?.Count(c) ?? 0;
        cache[id] = (now, count);
        return count;
    }

    // Until the sound analysis has found the first tempo, a share of zero would only look like a bad result. Like the rules, it looks at the version
    // of the models in use and not at the one that still goes through the collection.
    internal static bool HasTempoData(SqliteConnection c) =>
        c.Scalar<bool>($"SELECT EXISTS(SELECT 1 FROM track_vec WHERE bpm>0 AND model={Analysis.Sound.SoundStore.ActiveModel})");

    /// <summary>
    /// Returns the rounded percentage of visible tracks with a known tempo, or null when unavailable.
    /// </summary>
    public Task<int?> TempoPercentAsync() => writer.Database.ReadAsync(c => HasTempoData(c)
        ? c.Scalar<int?>($"""
            SELECT round(100.0 * avg(EXISTS(SELECT 1 FROM track_vec v WHERE v.recording_id=t.recording_id AND v.bpm>0
                AND v.model={Analysis.Sound.SoundStore.ActiveModel})))
            FROM v_track_visible t
            """) : null);

    /// <summary>
    /// Reads a saved definition, returning null for a missing or invalid smart playlist.
    /// </summary>
    public Task<SmartRules?> ReadAsync(long id) => writer.Database.ReadAsync(c => SmartRules.Parse(
        c.Scalar<string>("SELECT rules_json FROM playlist WHERE id=@id AND kind='smart'", ("@id", id))));

    /// <summary>
    /// Counts the tracks and totals their playing time with the proposed rules and limit.
    /// </summary>
    public Task<ListTotals> PreviewAsync(SmartRules rules) =>
        writer.Database.ReadAsync(c => SmartRuleCompiler.Compile(c, rules, time).Totals(c));

    /// <summary>
    /// Creates or updates a smart playlist after checking its references to ordinary playlists.
    /// </summary>
    public async Task<long> SaveAsync(string name, SmartRules rules, long? id = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim();
        var json = rules.ToJson();
        var result = await writer.ExecuteAsync(c =>
        {
            foreach (var rule in rules.Rules.Where(r => r.Field == "playlist"))
                if (!c.Scalar<bool>("SELECT EXISTS(SELECT 1 FROM playlist WHERE id=@id AND kind IN ('manual','imported'))",
                    ("@id", rule.Value!.Value.GetInt64())))
                    throw new ArgumentException("Expected an ordinary playlist.", nameof(rules));

            (string, object?)[] args = [("@name", name), ("@norm", NameNormalizer.Normalize(name)),
                ("@now", time.GetUtcNow().ToUnixTimeMilliseconds()), ("@json", json)];
            if (id is null)
                return c.Insert("""
                    INSERT INTO playlist(name,name_norm,kind,created_at,modified_at,rules_json)
                    VALUES(@name,@norm,'smart',@now,@now,@json)
                    """, args);
            if (c.Execute("""
                UPDATE playlist SET name=@name,name_norm=@norm,modified_at=@now,rules_json=@json WHERE id=@id AND kind='smart'
                """, [.. args, ("@id", id)]) == 0) throw new InvalidOperationException("Missing smart playlist.");
            return id.Value;
        });
        playlists.Notify();
        return result;
    }

    /// <summary>
    /// Freezes the current selection in a new manual playlist and returns its ID.
    /// </summary>
    public async Task<long> CopyAsync(long id, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var copy = await writer.ExecuteAsync(c =>
        {
            var selection = SmartRuleCompiler.Load(c, id, time) ?? throw new InvalidOperationException("Missing smart playlist.");
            var now = time.GetUtcNow().ToUnixTimeMilliseconds();
            var target = c.Insert("INSERT INTO playlist(name,name_norm,created_at,modified_at) VALUES(@name,@norm,@now,@now)",
                ("@name", name.Trim()), ("@norm", NameNormalizer.Normalize(name.Trim())), ("@now", now));
            c.Execute($"""
                INSERT INTO playlist_item(playlist_id,pos,track_id,added_at)
                SELECT @id,pos-1,track_id,@now FROM {selection.Entries}
                """, [.. selection.Parameters, ("@id", target), ("@now", now)]);
            return target;
        });
        playlists.Notify();
        return copy;
    }

    /// <summary>
    /// Finds up to twelve local suggestions for the selected rule field.
    /// </summary>
    public Task<List<(long Id, string Name)>> ChoicesAsync(string field, string input) => writer.Database.ReadAsync(c =>
    {
        var sql = field switch
        {
            "artist" => "SELECT id,name FROM artist WHERE kind='normal'",
            "album" => "SELECT id,title name FROM release",
            "genre" => "SELECT 0 id,genre name FROM track_genre",
            "format" => "SELECT 0 id,codec name FROM file",
            "playlist" => "SELECT id,name FROM playlist WHERE kind IN ('manual','imported')",
            _ => throw new ArgumentException("Unknown choice field."),
        };
        return c.Query($"SELECT DISTINCT id,name FROM ({sql}) WHERE instr(pm_norm(name),@q)>0 ORDER BY name LIMIT 12",
            r => (r.GetInt64(0), r.GetString(1)), ("@q", Search.Text.TextNormalizer.Normalize(input)));
    });

    /// <summary>
    /// Coalesces changes over two seconds and refreshes at the local 04:00 boundary until disposed.
    /// </summary>
    public IDisposable Watch(Action refresh, bool includeLibrary = true) =>
        new Subscription(refresh, time, this, includeLibrary);

    // One fixed window from the first change prevents a long import from starving the screen.
    private sealed class Subscription : IDisposable
    {
        private readonly ITimer timer;
        private readonly Lock gate = new();
        private readonly Action unsubscribe;
        private bool pending;
        private bool disposed;

        internal Subscription(Action refresh, TimeProvider clock, SmartPlaylistService service, bool includeLibrary)
        {
            TimeSpan UntilNextDay()
            {
                var now = clock.GetLocalNow();
                var next = now.Date.AddHours(4);
                if (now.DateTime >= next) next = next.AddDays(1);
                // Recompute the offset each day, including after a daylight saving transition.
                while (clock.LocalTimeZone.IsInvalidTime(next)) next = next.AddMinutes(1);
                return new DateTimeOffset(next, clock.LocalTimeZone.GetUtcOffset(next)) - now;
            }

            timer = clock.CreateTimer(Tick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            timer.Change(UntilNextDay(), Timeout.InfiniteTimeSpan);
            void Tick(object? state)
            {
                lock (gate)
                {
                    if (disposed) return;
                    pending = false;
                    timer!.Change(UntilNextDay(), Timeout.InfiniteTimeSpan);
                }
                refresh();
            }
            void Schedule()
            {
                lock (gate)
                {
                    if (pending || disposed) return;
                    pending = true;
                    timer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
                }
            }
            if (includeLibrary) service.libraryChanged += Schedule;
            service.listeningChanged += Schedule;
            unsubscribe = () =>
            {
                if (includeLibrary) service.libraryChanged -= Schedule;
                service.listeningChanged -= Schedule;
            };
        }

        public void Dispose()
        {
            lock (gate) disposed = true;
            unsubscribe();
            timer.Dispose();
        }
    }
}
