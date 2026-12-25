using System.Globalization;
using System.Text.RegularExpressions;

namespace PocketMusic.Core.Recommendations.Fragments;

/// <summary>
/// What a preview and a fragment need of an HLS playlist: the parts of the stream with their lengths.
/// </summary>
/// <param name="Variant">
/// The first stream of a playlist that only lists streams, otherwise <see langword="null"/>.
/// </param>
/// <param name="Header">
/// The part every other one needs before it, when there is one.
/// </param>
/// <param name="Segments">
/// The parts in their order.
/// </param>
/// <param name="Whole">
/// Everything that makes the whole stream, each header at its place.
/// </param>
internal sealed record HlsPlaylist(Uri? Variant, Uri? Header, IReadOnlyList<(Uri Address, double Seconds)> Segments, IReadOnlyList<Uri> Whole)
{
    /// <summary>
    /// Reads a playlist.
    /// </summary>
    /// <param name="text">
    /// The playlist.
    /// </param>
    /// <param name="address">
    /// Where it came from: its addresses may be relative.
    /// </param>
    /// <returns>
    /// The playlist.
    /// </returns>
    /// <exception cref="InvalidDataException">
    /// This is no playlist.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The parts are encrypted or are ranges of one file.
    /// </exception>
    internal static HlsPlaylist Parse(string text, Uri address)
    {
        var lines = text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
        if (lines.Length == 0 || lines[0] != "#EXTM3U")
        {
            throw new InvalidDataException("This is no HLS playlist.");
        }

        Uri? variant = null, header = null;
        var segments = new List<(Uri, double)>();
        var whole = new List<Uri>();
        var (seconds, isVariant) = (0.0, false);
        foreach (var line in lines.Skip(1))
        {
            if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal) && Attribute(line, "METHOD") is not "NONE" || line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                throw new NotSupportedException("The parts of the stream cannot be read one by one.");
            }

            if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                if (Attribute(line, "BYTERANGE") is not null || Attribute(line, "URI") is not { } map)
                {
                    throw new NotSupportedException("The header of the stream is a part of a file.");
                }

                whole.Add(header = new Uri(address, map));
            }
            else if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                isVariant = true;
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                _ = double.TryParse(line["#EXTINF:".Length..].Split(',')[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out seconds);
            }
            else if (line[0] != '#')
            {
                if (isVariant)
                {
                    variant ??= new Uri(address, line);
                }
                else
                {
                    whole.Add(new Uri(address, line));
                    segments.Add((whole[^1], seconds));
                }

                (seconds, isVariant) = (0, false);
            }
        }

        return new HlsPlaylist(segments.Count == 0 ? variant : null, header, segments, whole);
    }

    /// <summary>
    /// The length of the track.
    /// </summary>
    internal double Seconds => Segments.Sum(s => s.Seconds);

    /// <summary>
    /// The parts that make a fragment: neighbours with the middle of the track among them, the nearest to it, no longer than a fragment together and no
    /// shorter than its least length. A track that is no longer than a fragment is taken whole.
    /// </summary>
    /// <returns>
    /// The parts, none when the stream is cut in a way that gives no such fragment.
    /// </returns>
    internal IReadOnlyList<Uri> Middle()
    {
        // The lengths are rounded where they are written.
        const double rounding = 0.05;
        if (Segments.Any(s => s.Seconds <= 0))
        {
            return [];
        }

        if (Seconds <= FragmentTuning.Seconds + rounding)
        {
            return [.. Segments.Select(s => s.Address)];
        }

        var middle = Seconds / 2;
        var best = (First: 0, Count: 0, Away: double.MaxValue);
        var start = 0.0;
        for (var first = 0; first < Segments.Count && start <= middle; first++)
        {
            var length = 0.0;
            for (var last = first; last < Segments.Count && (length += Segments[last].Seconds) <= FragmentTuning.Seconds + rounding; last++)
            {
                var away = Math.Abs(start + length / 2 - middle);
                if (length >= FragmentTuning.LeastSeconds - rounding && start + length >= middle && away < best.Away)
                {
                    best = (first, last - first + 1, away);
                }
            }

            start += Segments[first].Seconds;
        }

        return [.. Segments.Skip(best.First).Take(best.Count).Select(s => s.Address)];
    }

    // The name is looked for between the values: an address may hold the same letters.
    private static string? Attribute(string line, string name)
    {
        var found = Regex.Match(line, $"^#[^:]*:(?:[^=]*=(?:\"[^\"]*\"|[^\",]*),)*? *{name}=(?:\"([^\"]*)\"|([^,]*))", RegexOptions.CultureInvariant);
        return !found.Success ? null : found.Groups[1].Success ? found.Groups[1].Value : found.Groups[2].Value;
    }
}
