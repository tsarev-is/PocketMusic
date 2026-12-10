namespace PocketMusic.Core.Acquisition;

internal static class AudioProfile
{
    // Each alternative selects the best audio-only stream in one quality band. yt-dlp
    // sorts ties by bitrate. Never fall back to an unrestricted format or a saved ID.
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

    public static string? ForCodec(string? name, string fallback)
    {
        var codec = name?.ToLowerInvariant() switch
        {
            "aac" => Aac,
            "mp3" => Mp3,
            "opus" => Opus,
            "flac" => "[acodec=flac]",
            "vorbis" => "[acodec=vorbis]",
            _ => null,
        };
        return codec is null ? null : Select(Bands.Where(b => b.Codec == codec)) + "/" + fallback;
    }

    private static string Select(IEnumerable<(string Codec, int Minimum)> bands) => string.Join('/', bands.Select(b =>
        "bestaudio" + b.Codec + (b.Minimum == 0 ? "" : $"[abr>={b.Minimum}]")));
}
