namespace PocketMusic.Desktop.Playback;

/// <summary>
/// What a finished HLS playlist names: the parts of one recording in their order, or the playlists of its variants.
/// </summary>
/// <param name="Parts">
/// The addresses of the parts, the header of the recording first.
/// </param>
/// <param name="Variant">
/// The first playlist of a variant when this one only lists them.
/// </param>
internal sealed record HlsPlaylist(IReadOnlyList<Uri> Parts, Uri? Variant)
{
    /// <summary>
    /// Reads a playlist.
    /// </summary>
    /// <param name="text">
    /// Its text.
    /// </param>
    /// <param name="address">
    /// Where it came from: the addresses in it may be relative.
    /// </param>
    /// <returns>
    /// The playlist, or <c>null</c> when it is not one its parts are encrypted, or they are ranges of one file.
    /// </returns>
    public static HlsPlaylist? Read(string text, Uri address)
    {
        var lines = text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        if (lines.Count == 0 || lines[0] != "#EXTM3U")
            return null;
        var parts = new List<Uri>();
        var variants = false;
        foreach (var line in lines)
        {
            if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal) && !line.Contains("METHOD=NONE", StringComparison.Ordinal)
                || line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal)
                || line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal) && line.Contains("BYTERANGE=", StringComparison.Ordinal))
                return null;
            variants |= line.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal);
            if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                const string mark = "URI=\"";
                var start = line.IndexOf(mark, StringComparison.Ordinal);
                var end = start < 0 ? -1 : line.IndexOf('"', start + mark.Length);
                if (end > 0 && Uri.TryCreate(address, line[(start + mark.Length)..end], out var header))
                    parts.Add(header);
            }
            else if (!line.StartsWith('#'))
            {
                if (!Uri.TryCreate(address, line, out var part))
                    return null;
                parts.Add(part);
            }
        }

        return parts.Count == 0 ? null : variants ? new([], parts[0]) : new(parts, null);
    }
}
