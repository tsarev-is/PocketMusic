using PocketMusic.Core.Acquisition;

namespace PocketMusic.Core.Sources.SoundCloud;

/// <summary>
/// The choice of the stream of a SoundCloud track: only the streams SoundCloud gives without an account,
/// ordered by the quality profile. The app chooses the stream itself from the answer of api-v2 and gives yt-dlp only the address of
/// its media: the original of the uploader and the 30-second previews are never asked for.
/// </summary>
public static class SoundCloudFormats
{
    /// <summary>
    /// Orders free streams by the quality profile and gives the first: AAC before the MP3 128 of an old upload, a higher bitrate first,
    /// and HLS before the progressive stream of the same quality.
    /// </summary>
    /// <param name="streams">
    /// The free streams of a track.
    /// </param>
    /// <returns>
    /// The best stream, or <see langword="null"/> when there is none.
    /// </returns>
    public static SoundCloudTranscoding? Best(IEnumerable<SoundCloudTranscoding> streams) => streams
        .Where(s => AudioProfile.SoundCloudPlace(s.Codec, s.BitrateKbps) != int.MaxValue)
        .OrderBy(s => AudioProfile.SoundCloudPlace(s.Codec, s.BitrateKbps))
        .ThenByDescending(s => s.BitrateKbps ?? 0)
        // HLS first: SoundCloud keeps the progressive stream only for old uploads.
        .ThenBy(s => s.IsHls ? 0 : 1)
        .FirstOrDefault();

    /// <summary>
    /// The label of a stream for the provenance and the rows: «AAC 160», «MP3 128».
    /// </summary>
    /// <param name="stream">
    /// The stream.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string Label(SoundCloudTranscoding stream) =>
        YtDlpProtocol.QualityLabel(stream.Codec, stream.BitrateKbps) ?? stream.Preset;

    /// <summary>
    /// The format ID of a stream in the job and in the name of its staged file: the protocol and the preset (<c>hls_aac_160k</c>,
    /// <c>progressive_mp3_0_0</c>).
    /// </summary>
    /// <param name="stream">
    /// The stream.
    /// </param>
    /// <returns>
    /// The ID, of letters, digits and underscores only.
    /// </returns>
    public static string FormatId(SoundCloudTranscoding stream) =>
        new((stream.Protocol + "_" + stream.Preset).Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_').ToArray());

    /// <summary>
    /// The extension of the file of a stream.
    /// </summary>
    /// <param name="stream">
    /// The stream.
    /// </param>
    /// <returns>
    /// <c>m4a</c>, <c>mp3</c> or <c>opus</c>.
    /// </returns>
    public static string Extension(SoundCloudTranscoding stream) => stream.Codec switch
    {
        "mp3" => "mp3",
        "opus" => "opus",
        _ => "m4a",
    };
}
