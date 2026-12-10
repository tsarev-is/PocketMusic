using System.Globalization;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// A repair job's durable target reference, scoped to the exact damaged bytes of a library file.
/// </summary>
internal readonly record struct DownloadRepairTarget(long FileId, string OriginalSha256)
{
    private const string Prefix = "pocketmusic-repair:";

    internal static DownloadRepairTarget? Parse(string reference)
    {
        if (!reference.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var target = reference.AsSpan(Prefix.Length);
        int separator = target.IndexOf(':');
        if (separator <= 0 || !long.TryParse(target[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var fileId))
            return null;
        var hash = target[(separator + 1)..];
        if (hash.Length != 64 || hash.ContainsAnyExcept("0123456789abcdef")) return null;
        return new(fileId, hash.ToString());
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Prefix}{FileId}:{OriginalSha256}");
}
