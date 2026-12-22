using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Lrclib;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// The lyrics YouTube Music shows for a song: asked when LRCLIB, which knows few songs outside the large catalogs, has no words. A track that
/// was downloaded from there is asked about by its own ID; for any other one the song is looked for by the artist and the title.
/// </summary>
/// <param name="client">
/// The InnerTube client.
/// </param>
/// <param name="tuning">
/// The tolerance of the duration and the least time between two requests.
/// </param>
/// <param name="time">
/// The clock of the pauses.
/// </param>
/// <param name="logger">
/// Log.
/// </param>
public sealed partial class YouTubeMusicLyrics(YouTubeMusicClient client, MetadataTuning tuning, TimeProvider time, ILogger<YouTubeMusicLyrics> logger)
{
    // A song stands on its album, on a single and on collections; the words are often known for one of them only.
    private const int MaxSongs = 2;
    // Two spellings of one name, not two names that look alike: the words of another song are worse than none.
    private const double SameName = 0.95;
    // A fade that is cut: the words are the same. Further apart it is a longer cut with other verses, or another song of that name.
    private const double SameSongSeconds = 5;
    // These differ in the sound or in the length only.
    private const RecordingVersion SameWords = RecordingVersion.Remaster | RecordingVersion.Extended | RecordingVersion.RadioEdit;
    private const string LyricsPage = "MPLY";

    private readonly SemaphoreSlim _turn = new(1, 1);
    private long? _last;

    /// <summary>
    /// Looks for the lyrics of a track.
    /// </summary>
    /// <param name="query">
    /// The track.
    /// </param>
    /// <param name="intent">
    /// The purpose of the request.
    /// </param>
    /// <param name="mayAsk">
    /// Tells whether an automatic request may go out now; <see langword="null"/> for a lookup the owner asked for.
    /// </param>
    /// <param name="isOn">
    /// Tells whether lyrics are looked for at all; asked right before each request.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// What YouTube Music shows.
    /// </returns>
    /// <exception cref="MetadataUnavailableException">
    /// YouTube Music did not answer.
    /// </exception>
    /// <exception cref="OutboundServiceDisabledException">
    /// YouTube Music or the search of the lyrics is switched off.
    /// </exception>
    /// <exception cref="PlaybackDeferredException">
    /// The guard of an automatic lookup said no before a request left: music plays.
    /// </exception>
    public async Task<LyricsAnswer> FindAsync(LyricsQuery query, OutboundIntent intent, Func<bool>? mayAsk, Func<bool> isOn, CancellationToken cancellationToken)
    {
        try
        {
            if (query.VideoId is { } own && await ReadAsync(own, intent, mayAsk, isOn, cancellationToken).ConfigureAwait(false) is { } lyrics)
            {
                // The file is this very recording: the time marks are its own. Another file of the track may be another master.
                return lyrics.AsAnswer(query.VideoDurationMs is null || Distance(query.VideoDurationMs, query) <= tuning.LyricsDurationTolerance.TotalSeconds);
            }

            foreach (var wanted in Names(query))
            {
                foreach (var song in await SongsAsync(wanted, query, intent, mayAsk, isOn, cancellationToken).ConfigureAwait(false))
                {
                    if (await ReadAsync(song.Id, intent, mayAsk, isOn, cancellationToken).ConfigureAwait(false) is { } found)
                    {
                        return found.AsAnswer(Distance(song.DurationMs, query) <= tuning.LyricsDurationTolerance.TotalSeconds);
                    }
                }
            }

            return LyricsAnswer.None;
        }
        catch (Exception exception) when (exception is OutboundServiceDisabledException or PlaybackDeferredException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or InnerTubeFormatException)
        {
            // The form of the answer changed: asking again in an hour would change nothing, so the track is over until its next check.
            logger.LogWarning(exception, "{Code} The lyrics of YouTube Music could not be read.", "MD-007");
            return LyricsAnswer.None;
        }
        catch (Exception exception) when (YouTubeDiagnostics.IsFailure(exception, cancellationToken))
        {
            throw new MetadataUnavailableException("YouTube Music did not answer.", exception) { RetryAfter = (exception as SourceRateLimitException)?.RetryAfter };
        }
    }

    /// <summary>
    /// Tells whether there is anything to ask by: the ID of a song, or an artist with a title.
    /// </summary>
    /// <param name="query">
    /// The track.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when <see cref="FindAsync"/> would send a request.
    /// </returns>
    internal static bool CanAsk(LyricsQuery query) => query.VideoId is not null || Names(query).Any();

    /// <summary>
    /// Reads the page of the lyrics.
    /// </summary>
    /// <param name="root">
    /// The answer.
    /// </param>
    /// <returns>
    /// The text; <see langword="null"/> when the page has no words.
    /// </returns>
    internal static SongLyrics? Parse(JsonElement root)
    {
        var lines = YouTubeAlbums.Properties(root, "timedLyricsData").FirstOrDefault(e => e.ValueKind == JsonValueKind.Array) is { ValueKind: JsonValueKind.Array } data
            ? data.EnumerateArray().Select(Line).ToList()
            : [];
        if (lines.Count == 0)
        {
            // The page of the site keeps the text in one piece.
            var text = YouTubeAlbums.Properties(root, "musicDescriptionShelfRenderer")
                .Select(shelf => shelf.ValueKind == JsonValueKind.Object && shelf.TryGetProperty("description", out var description)
                    ? string.Concat(YouTubeAlbums.Properties(description, "text").Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()))
                    : string.Empty)
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            lines = text?.ReplaceLineEndings("\n").Split('\n').Select(line => new SongLine(Words(line), null)).ToList() ?? [];
        }

        return lines.Any(line => line.Text.Length > 0) ? new SongLyrics(lines) : null;
    }

    private static SongLine Line(JsonElement line)
    {
        var text = line.ValueKind == JsonValueKind.Object && line.TryGetProperty("lyricLine", out var words) && words.ValueKind == JsonValueKind.String
            ? words.GetString() : null;
        var start = YouTubeAlbums.Properties(line, "startTimeMilliseconds").FirstOrDefault();
        long? at = start.ValueKind switch
        {
            JsonValueKind.String when long.TryParse(start.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var ms) => ms,
            JsonValueKind.Number when start.TryGetInt64(out var ms) => ms,
            _ => null,
        };
        return new SongLine(Words(text), at);
    }

    // A note stands where nobody sings: it is a gap between two verses, not a line of the song.
    private static string Words(string? text) => text?.Trim().Trim('♪', '♫', ' ') ?? string.Empty;

    /// <summary>
    /// The names the song is looked for by: the tags, then what the title of an upload says («Исполнитель - Песня» of a channel).
    /// </summary>
    private static IEnumerable<NormalizedCopy> Names(LyricsQuery query)
    {
        var artists = query.Artists.Count > 0 ? query.Artists : string.IsNullOrWhiteSpace(query.Artist) ? [] : [query.Artist];
        var raw = new RawResult(RawKind.Track, string.Empty, string.Empty, query.Title, artists, query.Album, query.DurationMs, 0);
        var tags = ResultNormalizer.Normalize(raw);
        if (tags.Artists.Count > 0)
        {
            yield return tags;
        }

        var upload = ResultNormalizer.Normalize(raw with { ArtistIsChannel = true });
        if (upload.Artists.Count > 0 && (upload.Title != tags.Title || !upload.Artists.SequenceEqual(tags.Artists, StringComparer.OrdinalIgnoreCase)))
        {
            yield return upload;
        }
    }

    private async Task<IReadOnlyList<RawResult>> SongsAsync(NormalizedCopy wanted, LyricsQuery query, OutboundIntent intent, Func<bool>? mayAsk, Func<bool> isOn, CancellationToken cancellationToken)
    {
        using var answer = await AskAsync("search", "query", wanted.Artists[0] + " " + wanted.Title, intent, mayAsk, isOn, cancellationToken,
            YouTubeMusicSearch.SongFilter).ConfigureAwait(false);
        return InnerTubeSearchParser.Parse(answer.RootElement)
            .Where(song => song.Kind == RawKind.Track && song.Id != query.VideoId && IsSameSong(wanted, ResultNormalizer.Normalize(song)) && IsSameRecording(song, query))
            .OrderByDescending(song => IsSameAlbum(song, query))
            .ThenBy(song => Distance(song.DurationMs, query))
            .Take(MaxSongs)
            .ToList();
    }

    // A live recording, a cover and a remix may have other words, and two remixes of one song differ too.
    private static bool IsSameSong(NormalizedCopy wanted, NormalizedCopy found)
    {
        var (own, other) = (wanted.Version | RecordingMatcher.VersionOf(wanted.Title), found.Version | RecordingMatcher.VersionOf(found.Title));
        return RecordingMatcher.TitleSimilarity(wanted.Title, found.Title) >= SameName
            && Digits(wanted.Title) == Digits(found.Title)
            && RecordingMatcher.ArtistSimilarity(wanted.Artists, found.Artists) >= SameName
            && ((own ^ other) & ~SameWords) == 0
            && (!own.HasFlag(RecordingVersion.Remix) || RecordingMatcher.Similarity(wanted.Raw.Title, found.Raw.Title) >= SameName);
    }

    // One artist has an «Intro» on every album: the album tells which one it is, or the same length to the second.
    private bool IsSameRecording(RawResult song, LyricsQuery query) =>
        IsSameAlbum(song, query)
        || Distance(song.DurationMs, query) <= (OnEveryAlbum().IsMatch(song.Title) ? tuning.LyricsDurationTolerance.TotalSeconds : SameSongSeconds);

    private static bool IsSameAlbum(RawResult song, LyricsQuery query) =>
        NameNormalizer.Normalize(query.Album) is { Length: > 0 } album && album == NameNormalizer.Normalize(song.Album);

    [GeneratedRegex(@"^\W*(intro|outro|interlude|prelude|skit|introduction|интро|аутро|интерлюдия|прелюдия|скит|вступление)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OnEveryAlbum();

    private static string Digits(string title) => string.Concat(title.Where(char.IsDigit));

    private static double Distance(long? duration, LyricsQuery query) =>
        duration is { } found && query.DurationMs is { } own ? Math.Abs(found - own) / 1000.0 : double.MaxValue;

    /// <summary>
    /// Reads the lyrics of one song: the page of the song names the page of its lyrics.
    /// </summary>
    private async Task<SongLyrics?> ReadAsync(string videoId, OutboundIntent intent, Func<bool>? mayAsk, Func<bool> isOn, CancellationToken cancellationToken)
    {
        string? page;
        using (var next = await AskAsync("next", "videoId", videoId, intent, mayAsk, isOn, cancellationToken).ConfigureAwait(false))
        {
            page = YouTubeAlbums.Properties(next.RootElement, "browseId").Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString())
                .FirstOrDefault(id => id!.StartsWith(LyricsPage, StringComparison.Ordinal));
        }

        if (page is null)
        {
            return null;
        }

        // The page of the phone app has the time marks, the page of the site has none.
        using var lyrics = await AskAsync("browse", "browseId", page, intent, mayAsk, isOn, cancellationToken, asPhone: true).ConfigureAwait(false);
        return Parse(lyrics.RootElement);
    }

    // One request at a time, never two closer than the pause: a whole collection is asked about in the background.
    private async Task<JsonDocument> AskAsync(string endpoint, string key, string value, OutboundIntent intent, Func<bool>? mayAsk, Func<bool> isOn, CancellationToken cancellationToken,
        string? searchParams = null, bool asPhone = false)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_last is { } last && tuning.LyricsRequestInterval - time.GetElapsedTime(last) is var wait && wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, time, cancellationToken).ConfigureAwait(false);
            }

            // The turn may have taken seconds: the owner may have switched the search of the lyrics off, or started to play music.
            if (!isOn())
            {
                throw new OutboundServiceDisabledException();
            }

            PlaybackDeferredException.ThrowIfHeld(mayAsk);
            _last = time.GetTimestamp();
            return await client.PostAsync(endpoint, key, value, intent, cancellationToken, searchParams, mayAsk: mayAsk, forLyrics: true, asPhone: asPhone).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// One line of a song.
    /// </summary>
    /// <param name="Text">
    /// The words; empty between two verses.
    /// </param>
    /// <param name="StartMs">
    /// When it is sung, when the page tells.
    /// </param>
    internal readonly record struct SongLine(string Text, long? StartMs);

    /// <summary>
    /// The lyrics of a song as the page shows them.
    /// </summary>
    /// <param name="Lines">
    /// The lines in their order.
    /// </param>
    internal sealed record SongLyrics(IReadOnlyList<SongLine> Lines)
    {
        /// <summary>
        /// Gets the lyrics for a track.
        /// </summary>
        /// <param name="isSameMaster">
        /// Whether the time marks fit the file of the track.
        /// </param>
        /// <returns>
        /// The synchronized text with the plain one, or the plain one alone.
        /// </returns>
        public LyricsAnswer AsAnswer(bool isSameMaster)
        {
            var plain = string.Join('\n', Lines.Select(line => line.Text)).Trim('\n');
            if (!isSameMaster || Lines.Any(line => line.StartMs is null))
            {
                return new LyricsAnswer(LyricsAnswerKind.Plain, plain);
            }

            var synced = new StringBuilder();
            foreach (var (text, start) in Lines)
            {
                var at = TimeSpan.FromMilliseconds(start!.Value);
                synced.Append(CultureInfo.InvariantCulture, $"[{(int)at.TotalMinutes:00}:{at.Seconds:00}.{at.Milliseconds / 10:00}]").Append(text).Append('\n');
            }

            return new LyricsAnswer(LyricsAnswerKind.Synced, plain, synced.ToString().TrimEnd('\n'));
        }
    }
}
