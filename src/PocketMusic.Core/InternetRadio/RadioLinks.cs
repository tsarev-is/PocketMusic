namespace PocketMusic.Core.InternetRadio;

/// <summary>
/// The kind of a link the owner pasted into «Добавить по ссылке».
/// </summary>
public enum RadioLinkKind
{
    /// <summary>
    /// The address of the stream itself.
    /// </summary>
    Stream,

    /// <summary>
    /// A playlist <c>.pls</c> with the address of the stream.
    /// </summary>
    Pls,

    /// <summary>
    /// A playlist <c>.m3u</c> with the address of the stream.
    /// </summary>
    M3u,

    /// <summary>
    /// An HLS playlist <c>.m3u8</c>: the player reads it itself, unless it only lists other streams.
    /// </summary>
    M3u8,
}

/// <summary>
/// Reads the links of «Добавить по ссылке»: an address of a stream, or a playlist <c>.pls</c>, <c>.m3u</c>, <c>.m3u8</c> with one.
/// </summary>
public static class RadioLinks
{
    /// <summary>
    /// The longest playlist the app reads.
    /// </summary>
    public const int MaxPlaylistBytes = 64 * 1024;

    /// <summary>
    /// Reads the address the owner pasted.
    /// </summary>
    /// <param name="text">
    /// The text of the field.
    /// </param>
    /// <returns>
    /// The address, or <see langword="null"/> when it is not an <c>http</c> or <c>https</c> address.
    /// </returns>
    public static Uri? ParseAddress(string? text)
    {
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value) || value.Any(char.IsWhiteSpace))
            return null;
        if (!value.Contains("://", StringComparison.Ordinal))
            return null;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.IdnHost.Length > 0 &&
            uri.UserInfo.Length == 0 ? uri : null;
    }

    /// <summary>
    /// The kind of a link by its path.
    /// </summary>
    /// <param name="uri">
    /// The address.
    /// </param>
    /// <returns>
    /// The kind.
    /// </returns>
    public static RadioLinkKind KindOf(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (path.EndsWith(".pls", StringComparison.OrdinalIgnoreCase))
            return RadioLinkKind.Pls;
        if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            return RadioLinkKind.M3u8;
        return path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase) ? RadioLinkKind.M3u : RadioLinkKind.Stream;
    }

    /// <summary>
    /// The first stream of a playlist <c>.pls</c> (<c>File1=...</c>).
    /// </summary>
    /// <param name="text">
    /// The playlist.
    /// </param>
    /// <param name="baseUri">
    /// The address of the playlist, for relative entries.
    /// </param>
    /// <returns>
    /// The address of the stream, or <see langword="null"/> when there is none.
    /// </returns>
    public static Uri? FirstOfPls(string text, Uri baseUri)
    {
        var entries = new SortedDictionary<int, string>();
        foreach (var raw in Lines(text))
        {
            var line = raw.Trim();
            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 4 || !line.StartsWith("File", StringComparison.OrdinalIgnoreCase))
                continue;
            if (int.TryParse(line.AsSpan(4, equals - 4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index))
                entries.TryAdd(index, line[(equals + 1)..].Trim());
        }

        return entries.Values.Select(entry => Resolve(entry, baseUri)).FirstOrDefault(uri => uri is not null);
    }

    /// <summary>
    /// The first stream of a playlist <c>.m3u</c> or <c>.m3u8</c>: the first line that is an address. An HLS playlist of segments has
    /// no stream inside: it is the stream itself.
    /// </summary>
    /// <param name="text">
    /// The playlist.
    /// </param>
    /// <param name="baseUri">
    /// The address of the playlist, for relative entries.
    /// </param>
    /// <returns>
    /// The address of the stream, or <see langword="null"/> when there is none.
    /// </returns>
    public static Uri? FirstOfM3u(string text, Uri baseUri)
    {
        if (IsHlsMedia(text))
            return null;
        foreach (var raw in Lines(text))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            if (Resolve(line, baseUri) is { } uri)
                return uri;
        }

        return null;
    }

    /// <summary>
    /// Tells whether a playlist is an HLS stream (segments or variants) that the player opens itself.
    /// </summary>
    /// <param name="text">
    /// The playlist.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for an HLS playlist.
    /// </returns>
    public static bool IsHlsMedia(string text) =>
        text.Contains("#EXT-X-TARGETDURATION", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("#EXT-X-MEDIA-SEQUENCE", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Tells whether the type of an answer is that of a playlist rather than of sound.
    /// </summary>
    /// <param name="contentType">
    /// The media type of the answer.
    /// </param>
    /// <returns>
    /// The kind of playlist, or <see langword="null"/>.
    /// </returns>
    public static RadioLinkKind? PlaylistType(string? contentType) => contentType?.ToLowerInvariant() switch
    {
        "audio/x-scpls" or "audio/scpls" => RadioLinkKind.Pls,
        "audio/x-mpegurl" or "audio/mpegurl" => RadioLinkKind.M3u,
        "application/vnd.apple.mpegurl" or "application/x-mpegurl" => RadioLinkKind.M3u8,
        _ => null,
    };

    /// <summary>
    /// Tells whether an answer of a server carries sound: an audio type, Ogg, or the headers of a radio server.
    /// </summary>
    /// <param name="contentType">
    /// The media type of the answer.
    /// </param>
    /// <param name="icy">
    /// Whether the answer has <c>icy-*</c> headers.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it is a stream.
    /// </returns>
    public static bool IsAudio(string? contentType, bool icy)
    {
        var type = contentType?.ToLowerInvariant();
        if (type is null)
            return icy;
        if (PlaylistType(type) is not null)
            return false;
        return type.StartsWith("audio/", StringComparison.Ordinal) || type is "application/ogg" or "video/mp2t" or "application/aacp" ||
            icy && type is "application/octet-stream" or "text/plain";
    }

    /// <summary>
    /// The first segment of an HLS media playlist.
    /// </summary>
    /// <param name="text">
    /// The playlist.
    /// </param>
    /// <param name="baseUri">
    /// The address of the playlist, for relative entries.
    /// </param>
    /// <returns>
    /// The address of the segment, or <see langword="null"/> when the playlist has none.
    /// </returns>
    public static Uri? FirstSegment(string text, Uri baseUri)
    {
        if (text.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            return null;
        foreach (var raw in Lines(text))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            return Resolve(line, baseUri);
        }

        return null;
    }

    /// <summary>
    /// The first variant of an HLS master playlist.
    /// </summary>
    /// <param name="text">
    /// The playlist.
    /// </param>
    /// <param name="baseUri">
    /// The address of the playlist, for relative entries.
    /// </param>
    /// <returns>
    /// The address of the variant, or <see langword="null"/> when it is not a master playlist.
    /// </returns>
    public static Uri? FirstVariant(string text, Uri baseUri)
    {
        if (!text.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            return null;
        var variant = false;
        foreach (var raw in Lines(text))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
                variant = true;
            else if (variant && line.Length > 0 && !line.StartsWith('#'))
                return Resolve(line, baseUri);
        }

        return null;
    }

    /// <summary>
    /// Tells whether the first bytes of an answer are sound a player can decode: MPEG audio or AAC frames (two in a row), Ogg, FLAC, an
    /// MPEG transport stream, fragmented MP4 or WAVE, also after an ID3 tag. A page, an error text or noise is not.
    /// </summary>
    /// <param name="data">
    /// The first bytes of the answer.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it is sound.
    /// </returns>
    public static bool IsAudioData(ReadOnlySpan<byte> data)
    {
        // An ID3 tag before the frames (HLS packed audio, the start of a file).
        if (data.Length >= 10 && data[..3].SequenceEqual("ID3"u8))
        {
            var size = 10 + (data[6] << 21 | data[7] << 14 | data[8] << 7 | data[9]) + ((data[5] & 0x10) != 0 ? 10 : 0);
            if (size >= data.Length)
                return false;
            data = data[size..];
        }

        if (data.Length < 8)
            return false;
        if (data[..4].SequenceEqual("OggS"u8) || data[..4].SequenceEqual("fLaC"u8) ||
            data[..4].SequenceEqual("RIFF"u8) && data.Length >= 12 && data[8..12].SequenceEqual("WAVE"u8) ||
            data[4..8].SequenceEqual("ftyp"u8) || data[4..8].SequenceEqual("styp"u8) || data[4..8].SequenceEqual("moof"u8))
            return true;

        // A transport stream: a sync byte every 188 bytes.
        for (var i = 0; i < Math.Min(188, data.Length - 376); i++)
        {
            if (data[i] == 0x47 && data[i + 188] == 0x47 && data[i + 376] == 0x47)
                return true;
        }

        // A live stream starts anywhere in a frame: two frame headers that agree.
        var limit = Math.Min(data.Length - 4, 8192);
        for (var i = 0; i < limit; i++)
        {
            if (data[i] != 0xFF || (data[i + 1] & 0xE0) != 0xE0)
                continue;
            if (AdtsLength(data[i..]) is { } adts && i + adts + 2 <= data.Length && data[i + adts] == 0xFF && (data[i + adts + 1] & 0xF6) == 0xF0)
                return true;
            if (IsMpegHeader(data[i..]))
            {
                for (var j = i + 24; j < Math.Min(data.Length - 3, i + 4096); j++)
                {
                    if (data[j] == 0xFF && data[j + 1] == data[i + 1] && (data[j + 2] & 0x0C) == (data[i + 2] & 0x0C) && IsMpegHeader(data[j..]))
                        return true;
                }
            }
        }

        return false;
    }

    // The length of an ADTS frame (AAC), when the bytes are its header.
    private static int? AdtsLength(ReadOnlySpan<byte> header)
    {
        if (header.Length < 7 || (header[1] & 0xF6) != 0xF0 || (header[2] >> 2 & 0x0F) > 12)
            return null;
        var length = (header[3] & 0x03) << 11 | header[4] << 3 | header[5] >> 5;
        return length >= 7 ? length : null;
    }

    // A header of an MPEG audio frame: a known version and layer, a bitrate and a sample rate that exist.
    private static bool IsMpegHeader(ReadOnlySpan<byte> header) =>
        header.Length >= 4 && header[0] == 0xFF && (header[1] & 0xE0) == 0xE0 && (header[1] >> 3 & 0x03) != 1 && (header[1] >> 1 & 0x03) != 0 &&
        (header[2] >> 4) is not (0 or 15) && (header[2] >> 2 & 0x03) != 3;

    private static Uri? Resolve(string entry, Uri baseUri)
    {
        if (!Uri.TryCreate(baseUri, entry, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0)
            return null;
        return uri;
    }

    private static IEnumerable<string> Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
}
