using System.Globalization;

namespace PocketMusic.Core.Presentation;

/// <summary>
/// Builds the short format caption of the «Сейчас играет» format button («MP3 320», «Opus 160», «FLAC»).
/// </summary>
public static class FormatLabel
{
    private static readonly int[] StandardBitrates = [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];

    /// <summary>
    /// Formats the codec and bitrate of a file.
    /// </summary>
    /// <param name="codec">
    /// Codec name as the catalogue stores it (<c>MP3</c>, <c>AAC</c>, <c>Opus</c>, <c>Vorbis</c>, <c>FLAC</c>...).
    /// </param>
    /// <param name="bitrateKbps">
    /// Average bitrate in kbit/s, or <see langword="null"/> when unknown.
    /// </param>
    /// <returns>
    /// «FLAC» for lossless files, «&lt;codec&gt; &lt;bitrate&gt;» for lossy ones, the codec alone when the bitrate is unknown.
    /// </returns>
    public static string Of(string? codec, int? bitrateKbps)
    {
        var name = Name(codec);
        if (name.Length == 0)
        {
            return string.Empty;
        }

        if (IsLossless(codec))
        {
            return "FLAC";
        }

        if (bitrateKbps is not > 0)
        {
            return name;
        }

        return name + " " + Round(bitrateKbps.Value).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Keeps a standard constant bitrate and rounds any other (a variable bitrate average) to the nearest multiple of 32.
    /// </summary>
    /// <param name="kbps">
    /// Average bitrate in kbit/s.
    /// </param>
    /// <returns>
    /// The bitrate to show.
    /// </returns>
    public static int Round(int kbps)
    {
        if (Array.IndexOf(StandardBitrates, kbps) >= 0)
        {
            return kbps;
        }

        return Math.Max(32, (int)Math.Round(kbps / 32d, MidpointRounding.AwayFromZero) * 32);
    }

    /// <summary>
    /// Whether a codec keeps every bit of the sound: the button and the badges call all of them «FLAC».
    /// </summary>
    /// <param name="codec">
    /// Codec name as the catalogue stores it.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a lossless codec.
    /// </returns>
    internal static bool IsLossless(string? codec) =>
        codec?.Trim().ToUpperInvariant() is "FLAC" or "ALAC" or "WAV" or "WAVE" or "PCM" or "AIFF" or "APE" or "WAVPACK" or "WV" or "TTA";

    private static string Name(string? codec)
    {
        return codec?.Trim().ToUpperInvariant() switch
        {
            null or "" => string.Empty,
            "MP3" or "MPEG" => "MP3",
            "AAC" or "MP4A" or "AAC-LC" => "AAC",
            "OPUS" => "Opus",
            "VORBIS" => "Vorbis",
            _ => codec.Trim(),
        };
    }
}
