using System.Text.RegularExpressions;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Indexing;

/// <summary>
/// A track as the compilation rule sees it.
/// </summary>
/// <param name="Id">
/// Identifies the track in the result of <see cref="CompilationRule.Evaluate"/>.
/// </param>
/// <param name="AlbumNorm">
/// Normalised album title.
/// </param>
/// <param name="Year">
/// Release year; <see langword="null"/> when the track has none.
/// </param>
/// <param name="Artist">
/// The track's own (first) artist as written in the tags, guests included.
/// </param>
/// <param name="DiscNo">
/// Disc number.
/// </param>
/// <param name="TrackNo">
/// Track number.
/// </param>
public sealed record CompilationMember(long Id, string AlbumNorm, int? Year, string Artist, int? DiscNo, int? TrackNo);

/// <summary>
/// The album artist the rule picked for a track.
/// </summary>
/// <param name="IsVarious">
/// Whether the track goes to the «Various Artists» album.
/// </param>
/// <param name="Name">
/// Display name of the album artist.
/// </param>
public sealed record AlbumArtistChoice(bool IsVarious, string Name);

/// <summary>
/// The «Сборник без признака» rule of untagged compilations: tracks without an album artist, a compilation flag and a
/// release MBID that share an album and a year form one «Various Artists» album when they are many, from many artists and none
/// of the artists prevails. Pure: the same tracks always give the same answer.
/// </summary>
public static partial class CompilationRule
{
    /// <summary>
    /// The fewest tracks of a compilation.
    /// </summary>
    public const int MinTracks = 3;

    /// <summary>
    /// The fewest different main artists of a compilation.
    /// </summary>
    public const int MinArtists = 3;

    /// <summary>
    /// The main artist of a track artist: the part before «feat.», «ft.», «featuring», « &amp; », « x » or a comma.
    /// </summary>
    /// <param name="artist">
    /// The artist as written in the tags.
    /// </param>
    /// <returns>
    /// The normalised name of the main artist; the whole normalised name when there is no separator.
    /// </returns>
    public static string MainArtist(string? artist)
    {
        var normal = NameNormalizer.Normalize(artist);
        var match = Separator().Match(normal);
        if (!match.Success || match.Index == 0)
        {
            return normal;
        }

        return normal[..match.Index].Trim();
    }

    /// <summary>
    /// Whether the tracks of one album and year (settled ones included) are a compilation.
    /// </summary>
    /// <param name="group">
    /// Tracks with the same album and year.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the tracks are a compilation.
    /// </returns>
    public static bool IsCompilation(IReadOnlyList<CompilationMember> group)
    {
        if (group.Count < MinTracks)
        {
            return false;
        }

        var perArtist = group.GroupBy(m => MainArtist(m.Artist)).ToList();
        if (perArtist.Count < MinArtists || perArtist.Max(g => g.Count()) * 2 > group.Count)
        {
            return false;
        }

        var positions = new HashSet<(int Disc, int Track)>();
        return group.Where(m => m.TrackNo is not null).All(m => positions.Add((m.DiscNo ?? 1, m.TrackNo!.Value)));
    }

    /// <summary>
    /// Decides the album artist of the tracks: «Various Artists» for the tracks of a compilation, the
    /// artist of the album for the tracks with guests («X feat. Y») of an album that has tracks by «X» alone.
    /// </summary>
    /// <param name="members">
    /// Every track the rule is about.
    /// </param>
    /// <returns>
    /// The choice by <see cref="CompilationMember.Id"/>; tracks that stay as they are are absent.
    /// </returns>
    public static IReadOnlyDictionary<long, AlbumArtistChoice> Evaluate(IReadOnlyList<CompilationMember> members)
    {
        var result = new Dictionary<long, AlbumArtistChoice>();
        foreach (var group in members.GroupBy(m => (m.AlbumNorm, m.Year)))
        {
            var tracks = group.ToList();
            if (IsCompilation(tracks))
            {
                foreach (var member in tracks)
                {
                    result[member.Id] = new AlbumArtistChoice(true, TrackDescriptor.VariousArtistsName);
                }

                continue;
            }

            foreach (var member in tracks)
            {
                var main = MainArtist(member.Artist);
                if (main.Length == 0 || main == NameNormalizer.Normalize(member.Artist))
                {
                    continue;
                }

                // The spelling of the artist's own tracks names the album; the order the tracks came in does not matter.
                var owner = tracks
                    .Where(m => NameNormalizer.Normalize(m.Artist) == main)
                    .OrderBy(m => m.Artist.Trim(), StringComparer.Ordinal)
                    .FirstOrDefault();
                if (owner is not null)
                {
                    result[member.Id] = new AlbumArtistChoice(false, owner.Artist.Trim());
                }
            }
        }

        return result;
    }

    [GeneratedRegex(@"\s+(?:feat|ft)\.|\s+(?:feat|ft|featuring)(?=\s)|\s+[&x×]\s+|\s*,\s*|\s*[(\[]\s*(?:feat|ft)\b")]
    private static partial Regex Separator();
}
