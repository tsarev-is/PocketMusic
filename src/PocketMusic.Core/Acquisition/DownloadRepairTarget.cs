using System.Globalization;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// A repair job's durable target reference, scoped to the exact damaged bytes of a library file and, when the original download
/// recorded it, the source format that produced them.
/// </summary>
internal readonly record struct DownloadRepairTarget(long FileId, string OriginalSha256, string? Format = null)
{
    private const string Prefix = "pocketmusic-repair:";

    internal static DownloadRepairTarget? Parse(string reference)
    {
        if (!reference.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var target = reference.AsSpan(Prefix.Length);
        int separator = target.IndexOf(':');
        if (separator <= 0 || !long.TryParse(target[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var fileId))
            return null;
        var rest = target[(separator + 1)..];
        if (rest.Length < 64) return null;
        var hash = rest[..64];
        if (hash.ContainsAnyExcept("0123456789abcdef")) return null;
        string? format = null;
        if (rest.Length > 64)
        {
            if (rest[64] != ':' || !IsFormat(rest[65..])) return null;
            format = rest[65..].ToString();
        }
        return new(fileId, hash.ToString(), format);
    }

    /// <summary>
    /// The format the repair downloads and accepts: a copy an earlier version took from a «stable volume» (<c>-drc</c>) stream is
    /// repaired from the regular stream of the same codec and bitrate.
    /// </summary>
    internal string? RegularFormat => Format is { } format && format.EndsWith(DrcSuffix, StringComparison.OrdinalIgnoreCase)
        ? format[..^DrcSuffix.Length]
        : Format;

    private const string DrcSuffix = "-drc";

    /// <summary>
    /// The reference without the format, shared by every repair of the same bytes.
    /// </summary>
    internal string Bytes => string.Create(CultureInfo.InvariantCulture, $"{Prefix}{FileId}:{OriginalSha256}");

    // yt-dlp format IDs are short tokens such as "251", "251-drc" or "hls-128"; anything else would change the selector.
    internal static bool IsFormat(ReadOnlySpan<char> format) => format.Length is > 0 and <= 40
        && !format.ContainsAnyExcept("0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ-_.");

    public override string ToString() => Format is null ? Bytes : Bytes + ":" + Format;
}
