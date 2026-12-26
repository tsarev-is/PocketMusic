using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// The parts of one album that lie in the library as several albums of one artist under one name: some songs came from a folder, others were recognized
/// by MusicBrainz or downloaded later.
/// </summary>
public sealed partial class AlbumRegroups
{
    private const string PartsCohort = "parts:";
    private const double SameSong = 0.85;

    private sealed record PartSong(Row File, string Title, int Disc, int? Number);

    private sealed record AlbumPart(long Id, string Title, string Key, string Artist, long ArtistId, string? Date, int? Year, string? Mbid, string? GroupMbid,
        string? SourceEdition, string? Page, IReadOnlyList<PartSong> Songs);

    private sealed record ListedSong(int Disc, int Number, string Title, long? LengthMs);

    // A name of an album without the year behind it, by its letters and digits: «Album - Name» and «Album — Name (2007)» are one.
    private static (string Key, int? Year) PartName(string title)
    {
        var year = YearNote().Match(title);
        var name = NameNormalizer.Normalize(year.Success ? title[..year.Index] : title);
        var letters = string.Concat(name.Where(char.IsLetterOrDigit));
        return (letters.Length > 0 ? letters : name, year.Success ? int.Parse(year.Groups["year"].Value, CultureInfo.InvariantCulture) : null);
    }

    private static IEnumerable<(string Key, IReadOnlyList<AlbumPart> Parts)> SplitAlbums(SqliteConnection c, IReadOnlyList<Row> rows)
    {
        var names = c.Query(
            """
            SELECT r.id, r.title, a.name, a.id, r.date, r.mbid, g.mbid, r.source_edition, r.download_source_key
            FROM release r JOIN artist a ON a.id = r.album_artist_id LEFT JOIN release_group g ON g.id = r.release_group_id
            WHERE r.hidden_at IS NULL AND a.kind = 'normal'
            ORDER BY r.id
            """,
            r => (Id: r.GetInt64(0), Title: r.GetString(1), Artist: r.GetString(2), ArtistId: r.GetInt64(3), Date: r.GetStringOrNull(4), Mbid: r.GetStringOrNull(5),
                Group: r.GetStringOrNull(6), Edition: r.GetStringOrNull(7), Source: r.GetStringOrNull(8)));
        var groups = names.Select(n => (Album: n, Name: PartName(n.Title))).Where(n => n.Name.Key.Length > 0 && !AlbumRegroupPlanner.SaysNothing(n.Album.Title))
            .GroupBy(n => (n.Album.ArtistId, n.Name.Key)).Where(g => g.Count() > 1).ToList();
        if (groups.Count == 0)
        {
            yield break;
        }

        var files = rows.Where(r => r is { Primary: true, ReleaseId: not null }).ToLookup(r => r.ReleaseId!.Value);
        foreach (var group in groups)
        {
            var parts = new List<AlbumPart>();
            foreach (var (album, name) in group)
            {
                var songs = c.Query("SELECT t.id, coalesce(t.title_override, rec.title), t.disc_no, t.track_no FROM track t JOIN recording rec ON rec.id = t.recording_id "
                        + "WHERE t.release_id = @r AND +t.state = 'active'",
                    r => (Id: r.GetInt64(0), Title: r.GetString(1), Disc: r.GetInt32OrNull(2), Number: r.GetInt32OrNull(3)), ("@r", album.Id)).ToDictionary(t => t.Id);
                var own = files[album.Id].Where(f => songs.ContainsKey(f.TrackId))
                    .Select(f => new PartSong(f, songs[f.TrackId].Title, songs[f.TrackId].Disc ?? 1, songs[f.TrackId].Number)).ToList();
                if (own.Count > 0)
                {
                    parts.Add(new AlbumPart(album.Id, album.Title, name.Key, album.Artist, album.ArtistId, album.Date, name.Year ?? YearOf(album.Date), album.Mbid, album.Group,
                        album.Edition, PageOf(album.Source, album.Edition), own));
                }
            }

            // Two known editions are two albums, and so are two pages of a source: one of them may be the version without the strong words.
            if (parts.Count > 1 && parts.Select(p => p.Mbid).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count() <= 1
                && parts.Select(p => p.SourceEdition).OfType<string>().Distinct(StringComparer.Ordinal).Count() <= 1
                && !parts.SelectMany(p => p.Songs).Any(s => s.File.Decided))
            {
                yield return (PartsCohort + group.Key.ArtistId.ToString(CultureInfo.InvariantCulture) + ":" + group.Key.Key, parts);
            }
        }
    }

    private static int? YearOf(string? date) => date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), CultureInfo.InvariantCulture, out var year) && year > 0 ? year : null;

    private static string StampOf(IReadOnlyList<AlbumPart> parts) => HashOf(string.Join('\n', parts.SelectMany(p => p.Songs.Select(s =>
        $"{p.Id}:{p.Mbid}:{p.SourceEdition}:{s.File.FileId}:{s.Disc}:{s.Number}:{s.Title}")).Order(StringComparer.Ordinal)));

    private static IEnumerable<(string Key, string Stamp)> DueParts(SqliteConnection c, IReadOnlyList<Row> rows, IReadOnlyDictionary<string, string?> known) =>
        SplitAlbums(c, rows).Where(g => !g.Parts.SelectMany(p => p.Songs).Any(s => s.File.IsWritten || s.File.InChange))
            .Select(g => (g.Key, Stamp: StampOf(g.Parts))).Where(g => known.GetValueOrDefault(g.Key) != g.Stamp);

    // The parts of one album become the part that is known best: the edition of MusicBrainz, the page it was downloaded from, else the largest one.
    private async Task<int> LookAtPartsAsync(long cohortId, string key, OutboundIntent intent, Func<bool>? mayGoOn, CancellationToken token)
    {
        var parts = await _writer.Database.ReadAsync(c => SplitAlbums(c, ReadRows(c)).FirstOrDefault(g => g.Key == key).Parts, token).ConfigureAwait(false);
        if (parts is null)
        {
            return 0;
        }

        var stamp = StampOf(parts);
        var target = parts.OrderByDescending(p => p.Mbid is not null).ThenByDescending(p => p.SourceEdition is not null).ThenByDescending(p => p.Songs.Count).ThenBy(p => p.Id).First();
        var (list, answered) = await ListOfAsync(parts, target, intent, token).ConfigureAwait(false);
        if (PlacesOf(parts, target, list) is not { } places)
        {
            if (answered)
            {
                await SetStampAsync(cohortId, stamp, token).ConfigureAwait(false);
            }

            return 0;
        }

        if (mayGoOn?.Invoke() == false || await PlanPartsAsync(key, parts, target, places, list, token).ConfigureAwait(false) is not { } plan)
        {
            return 0;
        }

        var change = await _writer.ExecuteAsync(c => plan.Save(c, Now), token).ConfigureAwait(false);
        if (await RunAsync(change, mayGoOn, token).ConfigureAwait(false) != AlbumRun.Done)
        {
            return 0;
        }

        _signals?.Raise();
        return 1;
    }

    // The tracklist that tells the place of every song. Without an answer now the album is looked at again later; an album no service knows has none.
    private async Task<(IReadOnlyList<ListedSong>? List, bool Answered)> ListOfAsync(IReadOnlyList<AlbumPart> parts, AlbumPart target, OutboundIntent intent, CancellationToken token)
    {
        var answered = true;
        if (target.Mbid is { } mbid && _services.IsEnabled(OutboundProvider.MusicBrainz))
        {
            try
            {
                if ((await _client.GetReleaseAsync(mbid, intent, token).ConfigureAwait(false)).Value is { Media.Count: > 0 } edition
                    && edition.Media.All(m => m.Tracks.Count > 0 && m.Tracks.Count >= m.TrackCount)
                    && Fits([.. edition.Media.SelectMany(m => m.Tracks.Select(t => new ListedSong(m.Position, t.Position, t.Title, t.LengthMs ?? t.RecordingLengthMs)))]) is { } list)
                {
                    return (list, true);
                }
            }
            catch (Exception exception) when (exception is MetadataUnavailableException or OutboundServiceDisabledException or OutboundBlockedException)
            {
                answered = false;
            }
        }

        if (_tracklists is not null && _services.IsEnabled(OutboundProvider.YouTubeMusic))
        {
            foreach (var page in parts.Select(p => p.Page).OfType<string>().Distinct(StringComparer.Ordinal))
            {
                try
                {
                    if (Fits([.. (await _tracklists.ReadAsync(page, intent, token).ConfigureAwait(false)).Select(t => new ListedSong(1, t.Index, t.Title, t.DurationMs))]) is { } list)
                    {
                        return (list, true);
                    }
                }
                catch (Exception exception) when (DiscographyDownloads.IsSourceFailure(exception))
                {
                    answered = false;
                }
            }
        }

        return (null, answered);

        // The songs of the known part stand in this list where they stand in the library: it is a list of the same edition.
        IReadOnlyList<ListedSong>? Fits(IReadOnlyList<ListedSong> list) =>
            list.Count > 0 && target.Songs.All(s => s.Number is null || list.Any(l => l.Number == s.Number && l.Disc == s.Disc && IsSong(s, l))) ? list : null;
    }

    private static bool IsSong(PartSong song, ListedSong listed) => IsSong(song, listed.Title, listed.LengthMs);

    private static bool IsSong(PartSong song, string title, long? length) =>
        (song.File.DurationMs is not { } own || length is not { } known || Math.Abs(own - known) <= TidyFixes.DurationLimitMs)
        && RecordingMatcher.VersionOf(song.Title) == RecordingMatcher.VersionOf(title)
        && RecordingMatcher.TitleSimilarity(WithoutGuests(song.Title), WithoutGuests(title)) >= SameSong;

    private static string WithoutGuests(string title) => CreditText.SplitGuests(title).Main;

    /// <summary>
    /// The place of every song in the joined album, or <see langword="null"/> when nothing proves that the parts are one album.
    /// </summary>
    private static Dictionary<long, (int Disc, int Number)>? PlacesOf(IReadOnlyList<AlbumPart> parts, AlbumPart target, IReadOnlyList<ListedSong>? list)
    {
        var songs = parts.OrderByDescending(p => p == target).ThenByDescending(p => p.Songs.Count).ThenBy(p => p.Id)
            .SelectMany(p => p.Songs.OrderBy(s => s.Disc).ThenBy(s => s.Number ?? int.MaxValue).ThenBy(s => s.File.FileId).Select(s => (Part: p, Song: s))).ToList();
        var places = new Dictionary<long, (int Disc, int Number)>();
        if (list is null && (target.Mbid is not null || target.Page is not null))
        {
            // The numbers of a known edition and those of a folder may be of two orders: without the list nobody can tell.
            return null;
        }

        if (list is not null)
        {
            foreach (var (_, song) in songs)
            {
                var fitting = list.Where(l => IsSong(song, l)).ToList();
                if ((fitting.Find(l => l.Number == song.Number && l.Disc == song.Disc) ?? fitting.FirstOrDefault()) is { } place)
                {
                    places[song.File.FileId] = (place.Disc, place.Number);
                }
            }
        }

        // Albums of one name and one year are one. Of other years they are one only when a list has the songs of all of them.
        var isOneYear = parts.Select(p => p.Year).OfType<int>().Distinct().Count() <= 1;
        if (list is null ? !isOneYear : parts.Any(p => p.Songs.Count(s => places.ContainsKey(s.File.FileId)) is var found && (isOneYear ? found * 2 < p.Songs.Count : found < p.Songs.Count)))
        {
            return null;
        }

        var last = list?.Where(l => l.Disc == 1).Max(l => l.Number) ?? 0;
        var named = songs.Where(s => list is not null && places.ContainsKey(s.Song.File.FileId)).ToList();
        foreach (var (part, song) in songs.Where(s => !places.ContainsKey(s.Song.File.FileId)))
        {
            var taken = places.Values.ToHashSet();
            if (named.Find(n => n.Part != part && IsSong(song, n.Song.Title, n.Song.File.DurationMs)) is { Song: { } same })
            {
                places[song.File.FileId] = places[same.File.FileId];
            }
            else if (song.Number is { } number && !taken.Contains((song.Disc, number)) && (list is null || number > last || song.Disc > 1))
            {
                places[song.File.FileId] = (song.Disc, number);
            }
            else
            {
                // Its place is taken or unknown: it stands behind the others.
                places[song.File.FileId] = (1, Math.Max(last, taken.Where(p => p.Disc == 1).Select(p => p.Number).DefaultIfEmpty().Max()) + 1);
            }

            named.Add((part, song));
        }

        return places;
    }

    private async Task<AlbumChangePlan?> PlanPartsAsync(string key, IReadOnlyList<AlbumPart> parts, AlbumPart target, IReadOnlyDictionary<long, (int Disc, int Number)> places,
        IReadOnlyList<ListedSong>? list, CancellationToken token)
    {
        var title = YearNote().Match(target.Title) is { Success: true } year ? target.Title[..year.Index].TrimEnd() : target.Title;
        var date = target.Date is { } known && YearOf(known) == target.Year ? known : target.Year?.ToString(CultureInfo.InvariantCulture) ?? target.Date
            ?? parts.Select(p => p.Year).OfType<int>().FirstOrDefault() switch { 0 => null, var y => y.ToString(CultureInfo.InvariantCulture) };
        var discs = Math.Max(1, places.Values.Max(p => p.Disc));
        var picture = await PictureOfAsync(target.Songs.Select(s => s.File), token).ConfigureAwait(false);
        var changes = new List<(RegroupTrack Track, TagEdit Edit)>();
        foreach (var part in parts)
        {
            foreach (var song in part.Songs)
            {
                if (await TrackOfAsync(song.File, true, token).ConfigureAwait(false) is not { } track)
                {
                    // The library has not read yet what is on the disk now.
                    return null;
                }

                var (disc, number) = places[song.File.FileId];
                var edit = new TagEdit
                {
                    Album = title, AlbumArtist = target.Artist, Date = date, TrackNumber = number, TrackTotal = list?.Count(l => l.Disc == disc),
                    DiscNumber = discs > 1 ? disc : null, DiscTotal = discs > 1 ? discs : null,
                    ReleaseMbid = target.Mbid, ReleaseGroupMbid = target.GroupMbid, SourceEdition = target.Mbid is null ? target.SourceEdition : null,
                    Clear = target.Mbid is null ? [TagEdit.ReleaseIdentity] : null,
                };
                if (part != target && picture is { } cover && track.Tags.Artwork?.Sha256 != cover.Sha256 && IsWritable(track.Path))
                {
                    edit = edit with { CoverPath = cover.Path, CoverSha256 = cover.Sha256 };
                }

                // The names of a file that takes no tags are in the library only.
                var names = await _writer.Database.ReadAsync(c => CatalogueTags.OnlyHere(c, song.File.FileId), token).ConfigureAwait(false);
                changes.Add((track, names is null ? edit : TagEdit.Merge(names, edit)));
            }
        }

        var targets = _rewriter.AlbumTargets([.. changes.Select(m => (m.Track.FileId, m.Track.Path, m.Edit.ApplyTo(m.Track.Tags)))]);
        var matched = places.Values.Distinct().Count();
        return new AlbumChangePlan(AlbumChangePlan.Regroup, [.. changes
            .Where(m => m.Track.ReleaseId != target.Id || targets[m.Track.FileId] != m.Track.Path || !m.Edit.IsAlreadyIn(m.Track.Tags))
            .Select(m => new AlbumChangeFile(m.Track.FileId, m.Track.Path, targets[m.Track.FileId], m.Edit)
            {
                Source = m.Track.Source, Disc = places[m.Track.FileId].Disc, Position = places[m.Track.FileId].Number, Evidence = SourceEvidence,
            })])
        {
            Cohort = key, ReleaseId = target.Id, ReleaseMbid = target.Mbid, GroupMbid = target.GroupMbid, Title = title, Artist = target.Artist,
            Matched = matched, Total = Math.Max(matched, list?.Count ?? 0),
        };
    }

    [GeneratedRegex(@"\s*[\(\[]\s*(?<year>(?:19|20)[0-9]{2})\s*[\)\]]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex YearNote();
}
