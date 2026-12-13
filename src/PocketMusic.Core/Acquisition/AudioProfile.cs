namespace PocketMusic.Core.Acquisition;

/// <summary>
/// The bands of the quality profile as format selectors of yt-dlp.
/// </summary>
internal static class AudioProfile
{
    // Each alternative selects the best audio-only stream in one quality band. yt-dlp
    // sorts ties by bitrate. Never fall back to an unrestricted format or a saved ID, and never to a «stable volume» (-drc) one.
    private const string Aac = "[acodec~='^(?:aac(?:_lc|_he)?|mp4a\\.40\\.(?:1|2|3|4|5|17|23|29|39|42))$']";
    private const string Mp3 = "[acodec=mp3]";
    private const string Opus = "[acodec=opus]";
    private static readonly (string Codec, int Minimum)[] Bands =
    [
        (Mp3, 320), (Aac, 256), (Opus, 160), (Mp3, 256), (Opus, 128),
        ("[acodec=flac]", 0),
        (Aac, 192), (Mp3, 192), (Opus, 96), (Aac, 128), (Mp3, 128),
        (Opus, 0), (Aac, 0), (Mp3, 0), ("[acodec=vorbis]", 0),
    ];

    public static readonly string Selector = Select(Bands);

    // SoundCloud: the same bands, with every AAC stream before the MP3 128 of an old upload (AAC 160, then AAC 96, then MP3 128).
    private static readonly (string Codec, int Minimum)[] SoundCloudBands =
        [.. Bands.TakeWhile(b => b != (Mp3, 128)), (Aac, 0), .. Bands.SkipWhile(b => b != (Mp3, 128)).Where(b => b != (Aac, 0))];

    /// <summary>
    /// The place of a stream in the bands of SoundCloud: the stream with the lower place is the one the app takes.
    /// </summary>
    /// <param name="codec">
    /// <c>aac</c>, <c>mp3</c>, <c>opus</c>, <c>flac</c> or <c>vorbis</c>.
    /// </param>
    /// <param name="kbps">
    /// The bitrate, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The place, or <see cref="int.MaxValue"/> for a format no band takes.
    /// </returns>
    public static int SoundCloudPlace(string codec, int? kbps)
    {
        var fragment = Fragment(codec);
        for (var i = 0; i < SoundCloudBands.Length; i++)
        {
            if (SoundCloudBands[i].Codec == fragment && (kbps ?? 0) >= SoundCloudBands[i].Minimum)
                return i;
        }

        return int.MaxValue;
    }

    private static string? Fragment(string? name) => name?.ToLowerInvariant() switch
    {
        "aac" => Aac,
        "mp3" => Mp3,
        "opus" => Opus,
        "flac" => "[acodec=flac]",
        "vorbis" => "[acodec=vorbis]",
        _ => null,
    };

    public static string? ForCodec(string? name, string fallback)
    {
        var codec = Fragment(name);
        return codec is null ? null : Select(Bands.Where(b => b.Codec == codec)) + "/" + WithoutDrc(fallback);
    }

    /// <summary>
    /// The filter that leaves out YouTube's «stable volume» formats: the same codec and bitrate as the regular stream, with the
    /// dynamic range compressed (yt-dlp marks them with <c>-drc</c> in <c>format_id</c>, issues 11145 and 14499).
    /// </summary>
    public const string NoDrc = "[format_id!*=-drc]";

    /// <summary>
    /// Adds <see cref="NoDrc"/> to every alternative of a selector, including a profile saved in a job before the filter
    /// existed; an alternative that already has it is left as it is.
    /// </summary>
    /// <param name="selector">
    /// A yt-dlp format selector: alternatives separated by <c>/</c> outside brackets, parentheses and quotes.
    /// </param>
    /// <returns>
    /// The selector whose every alternative excludes <c>-drc</c> formats.
    /// </returns>
    public static string WithoutDrc(string selector)
    {
        var alternatives = new List<string>();
        var depth = 0;
        char? quote = null;
        var start = 0;
        for (var i = 0; i < selector.Length; i++)
        {
            var ch = selector[i];
            if (quote is { } open)
            {
                if (ch == '\\') i++;
                else if (ch == open) quote = null;
            }
            else if (ch is '\'' or '"') quote = ch;
            else if (ch is '[' or '(') depth++;
            else if (ch is ']' or ')') depth--;
            else if (ch == '/' && depth == 0)
            {
                alternatives.Add(selector[start..i]);
                start = i + 1;
            }
        }
        alternatives.Add(selector[start..]);
        return string.Join('/', alternatives.Select(a => a.Trim()).Where(a => a.Length > 0)
            .Select(a => a.Contains(NoDrc, StringComparison.Ordinal) ? a : a + NoDrc));
    }

    private static string Select(IEnumerable<(string Codec, int Minimum)> bands) => string.Join('/', bands.Select(b =>
        "bestaudio" + b.Codec + (b.Minimum == 0 ? "" : $"[abr>={b.Minimum}]") + NoDrc));
}
