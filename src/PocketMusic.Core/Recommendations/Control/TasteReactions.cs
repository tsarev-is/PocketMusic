using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Recommendations.Control;

/// <summary>
/// What the owner says about a track the app offers.
/// </summary>
public enum TasteReaction
{
    /// <summary>
    /// «Больше такого»: the artist and the styles. The menus no longer offer it, a ♥ says the same; the answers given before still count.
    /// </summary>
    MoreLike,

    /// <summary>
    /// «Меньше такого», in the menus «Не рекомендовать такое»: strongly the track, weaker its artist and styles.
    /// </summary>
    LessLike,

    /// <summary>
    /// «Не сейчас»: the app does not put the track on for 24 hours. The menus no longer offer it.
    /// </summary>
    NotNow,

    /// <summary>
    /// «Не играть никогда»: the app never chooses the target itself.
    /// </summary>
    Never,
}

/// <summary>
/// A thing that can be excluded with «Никогда».
/// </summary>
/// <param name="Type">
/// A recording, an artist or a style.
/// </param>
/// <param name="Id">
/// The row of the target; 0 for a style that was never excluded yet, and for a guest the app knows only by the name.
/// </param>
/// <param name="Name">
/// The name to show.
/// </param>
/// <param name="Artist">
/// The artist of a track.
/// </param>
public sealed record NeverTarget(FeedbackTargetType Type, long Id, string Name, string? Artist = null);

/// <summary>
/// What a menu can offer to exclude for one track.
/// </summary>
/// <param name="Track">
/// The track itself.
/// </param>
/// <param name="Artists">
/// Its main artists.
/// </param>
/// <param name="Styles">
/// Its styles.
/// </param>
/// <param name="ReleaseId">
/// Its album.
/// </param>
public sealed record ReactionTargets(NeverTarget Track, IReadOnlyList<NeverTarget> Artists, IReadOnlyList<NeverTarget> Styles, long? ReleaseId = null)
{
    /// <summary>
    /// Its guests: «Никогда» may be said about them, while the thumbs of the track are about its main artists.
    /// </summary>
    public IReadOnlyList<NeverTarget> Guests { get; init; } = [];

    /// <summary>
    /// The exclusions of artists that hold for the track, for «Вернуть».
    /// </summary>
    public IReadOnlyList<NeverTarget> Excluded { get; init; } = [];

    /// <summary>
    /// Its main artists and guests that are not excluded.
    /// </summary>
    public IReadOnlyList<NeverTarget> Allowed { get; init; } = [];
}

/// <summary>
/// One reaction as it was written: enough to take it back.
/// </summary>
/// <param name="Reaction">
/// The reaction.
/// </param>
/// <param name="ActionId">
/// The signals it wrote.
/// </param>
/// <param name="Target">
/// What «Никогда» excluded.
/// </param>
/// <param name="Never">
/// The record of «Никогда», or <see langword="null"/> when the target was excluded before.
/// </param>
public sealed record ReactionReceipt(TasteReaction Reaction, string ActionId, NeverTarget? Target = null, FeedbackRecord? Never = null)
{
    internal IReadOnlyList<ThumbSignal> Previous { get; init; } = [];
}

internal sealed record ThumbSignal(string Action, string Kind, string Type, long Target, string? Style, long At, string Surface, long Track);

/// <summary>
/// Where the library shows a track.
/// </summary>
/// <param name="TrackId">
/// The track, or another copy of the same recording when this one is not shown.
/// </param>
/// <param name="Title">
/// Its title.
/// </param>
/// <param name="ReleaseId">
/// Its album, or <see langword="null"/>.
/// </param>
/// <param name="Folder">
/// The folder of its file; without an album there always is one.
/// </param>
public sealed record TrackPlace(long TrackId, string Title, long? ReleaseId, string? Folder);

/// <summary>
/// The reactions «Больше такого», «Меньше такого», «Не сейчас» and «Никогда». They stay on the phone; «Никогда» goes to the open part
/// of a backup like ♥.
/// </summary>
public sealed class TasteReactions
{
    // The copies of a recording share one answer, as they are one track for the recommendations. «Меньше такого» names the recording it is
    // about, also when the copy it was given to is another recording by now; «Больше такого» names only that copy.
    private const string OfTrack =
        """
        kind IN ('more_like', 'less_like') AND action_id IN (
            SELECT action_id FROM taste_signal WHERE kind = 'less_like' AND target_type IN ('recording', 'network_track')
                AND target_id = coalesce((SELECT recording_id FROM track WHERE id = @track), @track)
            UNION SELECT action_id FROM taste_signal WHERE kind = 'more_like' AND context_track_id IN
                (SELECT @track UNION SELECT id FROM track WHERE recording_id = (SELECT recording_id FROM track WHERE id = @track)))
        """;

    private readonly LibraryDbWriter _writer;
    private readonly TimeProvider _clock;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="writer">
    /// The library.
    /// </param>
    /// <param name="clock">
    /// Clock source.
    /// </param>
    /// <param name="favorites">
    /// The hearts: one takes a «Меньше такого» before it back.
    /// </param>
    public TasteReactions(LibraryDbWriter writer, TimeProvider clock, Library.Favorites.IFavoritesService? favorites = null)
    {
        (_writer, _clock) = (writer, clock);
        Changed += () => AnswersChanged?.Invoke();
        if (favorites is not null)
        {
            favorites.Changed += (_, _) => AnswersChanged?.Invoke();
        }
    }

    /// <summary>
    /// Raised after a reaction was written or taken back: a radio builds the tracks after the current one again.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Raised when the answer that holds for a track may be another one: after <see cref="Changed"/>, and after a ♥.
    /// </summary>
    public event Action? AnswersChanged;

    /// <summary>
    /// Tells that the answers from before «Сбросить профиль» no longer count.
    /// </summary>
    internal void Forgotten() => Changed?.Invoke();

    private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>
    /// What the owner can exclude beside a track.
    /// </summary>
    /// <param name="trackId">
    /// <c>track.id</c>.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The targets, or <see langword="null"/> when the track is gone.
    /// </returns>
    public async Task<ReactionTargets?> TargetsAsync(long trackId, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c =>
        {
            var track = c.Query(
                "SELECT t.recording_id, coalesce(t.title_override, r.title), t.release_id FROM track t JOIN recording r ON r.id = t.recording_id WHERE t.id = @id",
                r => ((long Recording, string Title, long? Release)?)(r.GetInt64(0), r.GetString(1), r.GetInt64OrNull(2)), ("@id", trackId)).FirstOrDefault();
            if (track is not { } found)
            {
                return NetworkTargets(c, trackId);
            }

            var artists = c.Query(
                """
                SELECT a.id, a.name, ra.role = 'primary' FROM recording_artist ra JOIN artist a ON a.id = ra.artist_id
                WHERE ra.recording_id = @id AND a.kind = 'normal' ORDER BY ra.position
                """,
                r => (Target: new NeverTarget(FeedbackTargetType.Artist, r.GetInt64(0), r.GetString(1)), Main: r.GetBoolean(2)), ("@id", found.Recording))
                .ToLookup(artist => artist.Main, artist => artist.Target);
            var written = c.Query(
                "SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id WHERE ra.recording_id = @id AND ra.role = 'primary' AND a.kind = 'normal' ORDER BY ra.position LIMIT 1",
                r => r.GetString(0), ("@id", found.Recording)).FirstOrDefault();
            var styles = c.Query("SELECT genre FROM track_genre WHERE track_id = @id ORDER BY rowid", r => r.GetString(0), ("@id", trackId))
                .DistinctBy(TextNormalizer.Normalize, StringComparer.Ordinal).Where(s => TextNormalizer.Normalize(s).Length > 0)
                .Select(name => new NeverTarget(FeedbackTargetType.Style, 0, name)).ToArray();
            var excluded = c.Query(
                """
                SELECT a.id, a.name FROM feedback f JOIN artist a ON a.id = f.target_id WHERE f.target_type = 'artist' AND f.kind = 'never'
                    AND a.id IN (SELECT artist_id FROM recording_artist WHERE recording_id = @id UNION SELECT credit_id FROM recording_artist WHERE recording_id = @id) ORDER BY f.id
                """, r => new NeverTarget(FeedbackTargetType.Artist, r.GetInt64(0), r.GetString(1)), ("@id", found.Recording));
            return new ReactionTargets(new NeverTarget(FeedbackTargetType.Recording, found.Recording, found.Title, written), [.. artists[true]], styles, found.Release)
            {
                Guests = [.. artists[false]], Excluded = excluded,
                Allowed = [.. artists[true].Concat(artists[false]).DistinctBy(artist => artist.Id).Where(artist => excluded.All(e => e.Id != artist.Id))],
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds a track where the owner can go to it: not a hidden one, and not one in the trash.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// Its place, or <see langword="null"/> when no screen shows it.
    /// </returns>
    public async Task<TrackPlace?> PlaceAsync(long trackId, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT t.id, coalesce(t.title_override, r.title), t.release_id, f.path FROM v_track_visible t JOIN recording r ON r.id = t.recording_id
            LEFT JOIN file f ON f.id = (SELECT file_id FROM v_track_playable_file WHERE track_id = t.id)
            WHERE t.recording_id = (SELECT recording_id FROM track WHERE id = @id) AND (t.release_id IS NOT NULL OR f.path IS NOT NULL)
            ORDER BY t.id = @id DESC, t.id LIMIT 1
            """,
            r => new TrackPlace(r.GetInt64(0), r.GetString(1), r.GetInt64OrNull(2), Path.GetDirectoryName(r.GetStringOrNull(3))), ("@id", trackId)).FirstOrDefault(), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Writes «Больше такого», «Меньше такого» or «Не сейчас» for a track.
    /// </summary>
    /// <param name="trackId">
    /// <c>track.id</c>.
    /// </param>
    /// <param name="reaction">
    /// The reaction; «Никогда» has its own method.
    /// </param>
    /// <param name="surface">
    /// Where it was given.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// What «Отменить» takes back, or <see langword="null"/> when the track is gone.
    /// </returns>
    public async Task<ReactionReceipt?> ReactAsync(long trackId, TasteReaction reaction, string surface, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual((int)reaction, (int)TasteReaction.Never);
        if (await TargetsAsync(trackId, cancellationToken).ConfigureAwait(false) is not { } targets)
        {
            return null;
        }

        var receipt = new ReactionReceipt(reaction, Guid.NewGuid().ToString("N"));
        var now = Now;
        await _writer.ExecuteAsync(c => Insert(c, trackId, targets, receipt, surface, now), cancellationToken).ConfigureAwait(false);
        Changed?.Invoke();
        return receipt;
    }

    private static void Insert(SqliteConnection c, long trackId, ReactionTargets targets, ReactionReceipt receipt, string surface, long now)
    {
        var reaction = receipt.Reaction;
        var kind = reaction switch { TasteReaction.MoreLike => "more_like", TasteReaction.LessLike => "less_like", _ => "not_now" };
        void Write(FeedbackTargetType kindOf, long id, string? style) => WriteSignal(c, new ThumbSignal(receipt.ActionId, kind,
            style is null ? NetworkTracks.NetworkTrackTable.SignalType(kindOf, id) : "style", id, style, now, surface, trackId));
        if (reaction != TasteReaction.MoreLike)
        {
            Write(FeedbackTargetType.Recording, targets.Track.Id, null);
        }

        if (reaction != TasteReaction.NotNow)
        {
            foreach (var artist in targets.Artists)
            {
                Write(FeedbackTargetType.Artist, artist.Id, null);
            }

            foreach (var style in targets.Styles)
            {
                Write(FeedbackTargetType.Style, 0, TextNormalizer.Normalize(style.Name));
            }
        }
    }

    private static void WriteSignal(SqliteConnection c, ThumbSignal signal) => c.Execute(
        """
        INSERT INTO taste_signal (action_id, kind, target_type, target_id, style_key, created_at_utc, surface, context_track_id)
        VALUES (@action, @kind, @type, @id, @style, @now, @surface, @track)
        """,
        ("@action", signal.Action), ("@kind", signal.Kind), ("@type", signal.Type), ("@id", signal.Target), ("@style", signal.Style),
        ("@now", signal.At), ("@surface", signal.Surface), ("@track", signal.Track));

    /// <summary>
    /// A thumb of a track: a track has one answer. The same answer again takes it back, the other one replaces it.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="reaction">
    /// «Больше такого» or «Меньше такого».
    /// </param>
    /// <param name="surface">
    /// Where it was given.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// The new answer, or <see langword="null"/> when the old one was taken back or the track is gone.
    /// </returns>
    public async Task<ReactionReceipt?> ToggleAsync(long trackId, TasteReaction reaction, string surface, CancellationToken cancellationToken = default)
    {
        if (await TargetsAsync(trackId, cancellationToken).ConfigureAwait(false) is not { } targets)
        {
            return null;
        }

        var now = Now;
        var given = await _writer.ExecuteAsync(c =>
        {
            // Menus can leave several actions. Preserve their order even when their timestamps are equal.
            var before = c.Query(
                $"""
                SELECT action_id, kind, target_type, target_id, style_key, created_at_utc, surface, context_track_id
                FROM taste_signal WHERE {OfTrack}
                ORDER BY created_at_utc, id
                """, r => new ThumbSignal(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetStringOrNull(4), r.GetInt64(5), r.GetString(6), r.GetInt64(7)),
                ("@track", trackId));
            var shown = Given(c, trackId)?.Reaction;
            c.Execute($"DELETE FROM taste_signal WHERE {OfTrack}", ("@track", trackId));
            if (shown == reaction)
            {
                return null;
            }

            var receipt = new ReactionReceipt(reaction, Guid.NewGuid().ToString("N")) { Previous = before };
            Insert(c, trackId, targets, receipt, surface, now);
            return receipt;
        }, cancellationToken).ConfigureAwait(false);
        Changed?.Invoke();
        return given;
    }

    /// <summary>
    /// The thumbs by the track they were given to, also those a ♥ after them covers: the other device has both and covers them itself.
    /// </summary>
    /// <param name="c">
    /// The connection.
    /// </param>
    /// <returns>
    /// Whether the thumb is up, and its time.
    /// </returns>
    internal static Dictionary<long, (bool Up, long At)> Thumbs(SqliteConnection c)
    {
        var thumbs = new Dictionary<long, (bool, long)>();
        foreach (var track in c.Query("SELECT DISTINCT context_track_id FROM taste_signal WHERE kind IN ('more_like', 'less_like') AND context_track_id > 0",
            r => r.GetInt64(0)))
        {
            if (Given(c, track, covered: true) is { } given)
                thumbs[track] = (given.Reaction == TasteReaction.MoreLike, c.Scalar<long>("SELECT min(created_at_utc) FROM taste_signal WHERE action_id = @a", ("@a", given.ActionId)));
        }

        return thumbs;
    }

    /// <summary>
    /// Sets the thumb of a track to what the owner gave it on another device.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="reaction">
    /// The thumb, or <c>null</c> for none.
    /// </param>
    /// <param name="at">
    /// When it was given.
    /// </param>
    /// <param name="allows">
    /// Asked first in the transaction of the change.
    /// </param>
    /// <param name="then">
    /// Runs in the same transaction and hears whether the thumb was set; not when it is older than the last reset of the taste.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the write.
    /// </param>
    /// <returns>
    /// Whether the thumb was set.
    /// </returns>
    internal async Task<bool> SetAsync(long trackId, TasteReaction? reaction, long at, Func<SqliteConnection, bool> allows, Action<SqliteConnection, bool> then,
        CancellationToken cancellationToken = default)
    {
        if (await TargetsAsync(trackId, cancellationToken).ConfigureAwait(false) is not { } targets)
            return false;
        return await _writer.ExecuteAsync(c =>
        {
            if (!allows(c) || reaction is not null && at < c.Scalar<long>($"SELECT {Dislikes.ResetAt}"))
                return false;
            if (Given(c, trackId, covered: true)?.Reaction == reaction)
            {
                then(c, false);
                return false;
            }

            c.Execute($"DELETE FROM taste_signal WHERE {OfTrack}", ("@track", trackId));
            if (reaction is { } given)
                Insert(c, trackId, targets, new ReactionReceipt(given, Guid.NewGuid().ToString("N")), "unknown", at);
            then(c, true);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static TasteReaction Reaction(string kind) => kind == "more_like" ? TasteReaction.MoreLike : TasteReaction.LessLike;

    // By the same rules as Dislikes: «Сбросить профиль» forgets the answers, and a ♥ takes back a «Меньше такого» before it.
    private static ReactionReceipt? Given(SqliteConnection c, long trackId, bool covered = false) => c.Query(
        $"""
        SELECT kind, action_id FROM (SELECT * FROM taste_signal WHERE {OfTrack} AND created_at_utc >= {Dislikes.ResetAt}
            ORDER BY created_at_utc DESC, id DESC LIMIT 1) s
        WHERE @covered OR kind = 'more_like' OR NOT EXISTS (SELECT 1 FROM taste_signal t JOIN feedback f ON f.target_type = 'recording' AND f.kind = 'like' AND f.target_id = t.target_id
            WHERE t.action_id = s.action_id AND t.target_type IN ('recording', 'network_track') AND f.created_at_utc > t.created_at_utc)
        """,
        r => new ReactionReceipt(Reaction(r.GetString(0)), r.GetString(1)),
        ("@track", trackId), ("@covered", covered)).FirstOrDefault();

    /// <summary>
    /// The latest «Больше такого» or «Меньше такого» given to a track, while it holds.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The answer with what takes it back, or <see langword="null"/> when there is none.
    /// </returns>
    public async Task<ReactionReceipt?> GivenAsync(long trackId, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => Given(c, trackId), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Leaves out the disliked tracks of a list the app made and the ones of excluded artists, when it is added to the queue or to a playlist as a whole.
    /// </summary>
    /// <param name="tracks">
    /// The tracks.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The other tracks, in their order.
    /// </returns>
    public async Task<List<long>> WithoutDislikedAsync(IReadOnlyList<long> tracks, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var (disliked, excluded) = await _writer.Database.ReadAsync(c => (Dislikes.Tracks(c), ExcludedArtists.Tracks(c)), cancellationToken).ConfigureAwait(false);
        return [.. tracks.Where(id => !disliked.ContainsKey(id) && !excluded.ContainsKey(id))];
    }

    /// <summary>
    /// Excludes a track, an artist or a style from everything the app chooses itself.
    /// </summary>
    /// <param name="target">
    /// The target.
    /// </param>
    /// <param name="surface">
    /// Where the owner did it.
    /// </param>
    /// <param name="contextTrackId">
    /// The track whose menu it was.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// What «Отменить» takes back.
    /// </returns>
    public async Task<ReactionReceipt> NeverAsync(NeverTarget target, string surface, long? contextTrackId = null, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var now = Now;
        var (id, record, added) = await _writer.ExecuteAsync(c =>
        {
            var id = target.Id != 0 ? target.Id : target.Type == FeedbackTargetType.Style ? StyleId(c, target.Name) : ArtistId(c, target.Name, null);
            var (record, added) = FeedbackRepository.AddIfMissingCore(c, target.Type, id, FeedbackKind.Never, now, surface, contextTrackId);
            return (id, record, added);
        }, cancellationToken).ConfigureAwait(false);
        Changed?.Invoke();
        return new ReactionReceipt(TasteReaction.Never, string.Empty, target with { Id = id }, added ? record : null);
    }

    /// <summary>
    /// «Никогда» of an artist of a page of the network: the artist of the library when it is linked, otherwise an artist outside the
    /// collection, who gets a row on the first exclusion.
    /// </summary>
    /// <param name="name">
    /// The name on the page.
    /// </param>
    /// <param name="mbid">
    /// The identifier of the artist, when the page knows it.
    /// </param>
    /// <param name="libraryId">
    /// The artist of the library the page stands for, when it is known.
    /// </param>
    /// <param name="surface">
    /// Where the owner did it.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// What «Отменить» takes back.
    /// </returns>
    public async Task<ReactionReceipt> NeverArtistAsync(string name, string? mbid, long? libraryId, string surface, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        // An artist the collection has is excluded as that artist: the radio and the mixes know it by its number in the library.
        var id = libraryId ?? await _writer.ExecuteAsync(c => ArtistId(c, name, mbid), cancellationToken).ConfigureAwait(false);
        return await NeverAsync(new NeverTarget(FeedbackTargetType.Artist, id, name), surface, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    internal static long ArtistId(SqliteConnection c, string name, string? mbid)
    {
        var num = NetworkTracks.NetworkTrackTable.ArtistNum(c, name, mbid);
        if (LibraryArtist(c, name, mbid) is { } own)
        {
            NetworkTracks.NetworkTrackTable.LinkArtist(c, num, own);
            return own;
        }

        return ArtistNumber(c, num);
    }

    /// <summary>
    /// Whether an artist of a page of the network is excluded, see <see cref="NeverArtistAsync"/>.
    /// </summary>
    /// <param name="name">
    /// The name on the page.
    /// </param>
    /// <param name="mbid">
    /// The identifier of the artist, when the page knows it.
    /// </param>
    /// <param name="libraryId">
    /// The artist of the library the page stands for, when it is known.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The exclusion, for «Вернуть»; <see langword="null"/> when the artist may be offered.
    /// </returns>
    public async Task<NeverTarget?> ArtistNeverAsync(string name, string? mbid, long? libraryId, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => ArtistNever(c, name, mbid, libraryId), cancellationToken).ConfigureAwait(false);
    }

    internal static NeverTarget? ArtistNever(SqliteConnection c, string name, string? mbid, long? libraryId)
    {
        var id = libraryId ?? LibraryArtist(c, name, mbid) ?? (KnownArtistNum(c, name, mbid) is { } num ? ArtistNumber(c, num) : null);
        return id is { } artist && FeedbackRepository.FindCore(c, FeedbackTargetType.Artist, artist, FeedbackKind.Never) is not null
            ? new NeverTarget(FeedbackTargetType.Artist, artist, name)
            : libraryId is null ? ExcludedArtists.Read(c).Find(mbid, name)?.Target : null;
    }

    /// <summary>
    /// Takes a reaction back: the affinities are as before it.
    /// </summary>
    /// <param name="receipt">
    /// The reaction.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// A task that completes with the signals removed.
    /// </returns>
    public async Task UndoAsync(ReactionReceipt receipt, CancellationToken cancellationToken = default)
    {
        await _writer.ExecuteAsync(c =>
        {
            if (receipt.ActionId.Length > 0)
            {
                // A later thumb may already have replaced this one, or the owner may have withdrawn it.
                var restore = receipt.Previous.Count > 0 && Given(c, receipt.Previous[0].Track)?.ActionId == receipt.ActionId;
                c.Execute("DELETE FROM taste_signal WHERE action_id = @action", ("@action", receipt.ActionId));
                if (restore)
                {
                    foreach (var signal in receipt.Previous) WriteSignal(c, signal);
                }
            }

            if (receipt.Never is { } never)
            {
                FeedbackRepository.RemoveCore(c, never.TargetType, never.TargetId, FeedbackKind.Never);
            }
        }, cancellationToken).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>
    /// The list «Не играть никогда», the newest first. A target stays excluded and listed when its files leave the
    /// library.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The targets.
    /// </returns>
    public async Task<IReadOnlyList<NeverTarget>> NeverListAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT f.target_type, f.target_id, coalesce(a.name, s.name,
                    (SELECT t.title_override FROM track t WHERE t.recording_id = f.target_id AND t.title_override IS NOT NULL ORDER BY t.id LIMIT 1), r.title, nt.title, na.name),
                coalesce(nt.artist, (SELECT pa.name FROM recording_credit ra JOIN artist pa ON pa.id = ra.artist_id
                    WHERE f.target_type = 'recording' AND ra.recording_id = f.target_id AND ra.role = 'primary' ORDER BY ra.position LIMIT 1))
            FROM feedback f
            LEFT JOIN network_track nt ON f.target_type = 'recording' AND nt.num = -f.target_id
            LEFT JOIN network_artist na ON f.target_type = 'artist' AND na.num = -f.target_id
            LEFT JOIN artist a ON f.target_type = 'artist' AND a.id = f.target_id
            LEFT JOIN style s ON f.target_type = 'style' AND s.id = f.target_id
            LEFT JOIN recording r ON f.target_type = 'recording' AND r.id = f.target_id
            WHERE f.kind = 'never' AND coalesce(a.name, s.name, r.title, nt.title, na.name) IS NOT NULL ORDER BY f.created_at_utc DESC, f.id DESC
            """,
            r => new NeverTarget(FeedbackCodes.ParseTargetType(r.GetString(0)), r.GetInt64(1), r.GetString(2), r.GetStringOrNull(3))), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// «Вернуть»: the app may offer the target again. Its affinity is the one it had.
    /// </summary>
    /// <param name="target">
    /// The target.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// A task that completes with the exclusion removed.
    /// </returns>
    public async Task AllowAsync(NeverTarget target, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _writer.ExecuteAsync(c => FeedbackRepository.RemoveCore(c, target.Type, target.Id, FeedbackKind.Never), cancellationToken).ConfigureAwait(false);
        Changed?.Invoke();
    }

    // A track outside the collection: its artist may already stand in the library.
    private static ReactionTargets? NetworkTargets(SqliteConnection connection, long trackId)
    {
        var row = connection.Query(
            $"SELECT n.title, n.artist, {NetworkTracks.NetworkTrackTable.ArtistNumber}, n.styles_json, na.mbid, la.id, n.copy_json FROM network_track n {NetworkTracks.NetworkTrackTable.ArtistJoin} WHERE n.num = -@id",
            r => (Targets: new ReactionTargets(new NeverTarget(FeedbackTargetType.Recording, trackId, r.GetString(0), r.GetString(1)),
                [new NeverTarget(FeedbackTargetType.Artist, r.GetInt64(2), r.GetString(1))],
                [.. NetworkTracks.NetworkTrackTable.ReadStyles(r.GetString(3)).Select(style => new NeverTarget(FeedbackTargetType.Style, 0, style))]),
                Mbid: r.GetStringOrNull(4), Linked: r.GetInt64OrNull(5), Copy: r.GetStringOrNull(6) is { } json ? NetworkTracks.NetworkTrackTable.ReadCopy(json) : null),
            ("@id", trackId));
        if (row.Count == 0)
        {
            return null;
        }

        // The other artists have no row until one of them is excluded: only their names are known.
        var (targets, mbid, linked, copy) = row[0];
        var main = targets.Artists[0];
        var guests = copy is null ? [] : ExcludedArtists.NamesOf(copy, main.Name).Select(name =>
            new NeverTarget(FeedbackTargetType.Artist, LibraryArtist(connection, name, null) ?? 0, name)).Where(guest => guest.Id != main.Id).ToArray();
        var excluded = ExcludedArtists.Read(connection);
        return targets with
        {
            Guests = guests,
            Excluded = [.. excluded.OfTrack(main.Name, mbid, linked, copy).Select(artist => artist.Target)],
            Allowed = [.. excluded.OfTrack(main.Name, mbid, linked, null).Count > 0 ? Array.Empty<NeverTarget>() : [main],
                .. guests.Where(guest => excluded.InCredit(null, guest.Name).Count == 0)],
        };
    }

    // The number of an artist outside the collection in the signals: the artist of the library once linked, as the rankings read it.
    private static long ArtistNumber(SqliteConnection connection, long num) => connection.Scalar<long>(
        $"SELECT {NetworkTracks.NetworkTrackTable.ArtistNumber} FROM network_artist na LEFT JOIN artist la ON la.id = na.artist_id AND la.kind = 'normal' WHERE na.num = @num",
        ("@num", num));

    // The one artist of the library a name of the network means, by the rule that links the artists of the network: the same identifier, or
    // the same name when it chooses one artist and no other identifier speaks against it. None speaks against a name the owner joined.
    private static long? LibraryArtist(SqliteConnection connection, string name, string? mbid)
    {
        if (mbid is not null && connection.Scalar<long?>("SELECT id FROM artist WHERE mbid = @mbid AND kind = 'normal' ORDER BY id LIMIT 1", ("@mbid", mbid)) is { } known)
        {
            return known;
        }

        var key = PocketMusic.Core.Text.NameNormalizer.Normalize(name);
        var artists = connection.Query(
            """
            SELECT a.id, iif(EXISTS (SELECT 1 FROM artist_name j WHERE j.artist_id = a.id AND j.name_norm = @key AND j.joined_at IS NOT NULL), NULL, a.mbid)
            FROM artist a WHERE a.kind = 'normal' AND (a.name_norm = @key OR a.id IN (SELECT artist_id FROM artist_name WHERE name_norm = @key))
            """, r => (Id: r.GetInt64(0), Mbid: r.GetStringOrNull(1)), ("@key", key));
        return NetworkTracks.NetworkTrackTable.Only(artists, mbid, null);
    }

    // The row NetworkTrackTable.ArtistNum would give, without making one: by the identifier, then by the name of the same artist.
    private static long? KnownArtistNum(SqliteConnection connection, string name, string? mbid)
    {
        if (mbid is not null && connection.Scalar<long?>("SELECT num FROM network_artist WHERE mbid = @mbid ORDER BY num LIMIT 1", ("@mbid", mbid)) is { } known)
        {
            return known;
        }

        var key = TextNormalizer.Normalize(name);
        return connection.Scalar<long?>(
            "SELECT num FROM network_artist WHERE key = @key AND (@mbid IS NULL OR mbid IS NULL OR mbid = @mbid) ORDER BY num LIMIT 1",
            ("@key", key), ("@mbid", mbid));
    }

    internal static long StyleId(SqliteConnection connection, string name)
    {
        var key = TextNormalizer.Normalize(name);
        connection.Execute("INSERT INTO style (key, name) VALUES (@key, @name) ON CONFLICT (key) DO NOTHING", ("@key", key), ("@name", name));
        return connection.Scalar<long>("SELECT id FROM style WHERE key = @key", ("@key", key));
    }
}
