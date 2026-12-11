using System.Globalization;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Settings;

internal static class SettingsText
{
    internal const string CollectionFolder = "Music/\u2060PocketMusic";
    internal const string BackupFolder = CollectionFolder + "/.backup";

    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    internal const string AlbumPriority = "Приоритет источников для альбомов";

    internal static string AlbumPriorityLabel(Core.Acquisition.Discography.AlbumSourcePriority priority) =>
        priority == Core.Acquisition.Discography.AlbumSourcePriority.Quality ? "качество" : "официальные";

    internal static string Size(long bytes) => RuSize.Format(bytes, preciseGigabytes: true);
    internal static string Usage(long bytes, long tracks) => $"{Size(bytes)} · {RuPlural.Track.Count(tracks)}";

    internal static string Preamp(decimal db) =>
        (db switch { > 0 => "+", < 0 => "−", _ => "" }) + RuNumber.Format(Math.Abs(db)) + "\u00A0дБ";

    internal static string BackupDate(DateTimeOffset date, TimeProvider clock)
    {
        var local = TimeZoneInfo.ConvertTime(date, clock.LocalTimeZone);
        var today = clock.GetLocalNow().Date;
        var day = (today - local.Date).Days switch
        {
            0 => Strings.SettingsToday,
            1 => Strings.SettingsYesterday,
            _ => local.ToString(today.Year == local.Year ? "d MMMM" : "d MMMM yyyy", Russian),
        };
        return $"{day}, {local:HH:mm}";
    }

    internal static string SnapshotLabel(SnapshotEntry entry, TimeZoneInfo zone)
    {
        var date = TimeZoneInfo.ConvertTime(entry.CreatedAt, zone).ToString("d MMMM yyyy, HH:mm", Russian);
        var known = new[] { entry.Open, entry.Private }.OfType<PartInfo>().ToArray();
        var size = known.Length > 0 && known.All(part => part.SizeBytes is not null)
            ? Size(known.Sum(part => part.SizeBytes.GetValueOrDefault())) : Strings.SettingsSnapshotUnknownSize;
        var tracks = entry.Open?.Header is { } header
            ? RuPlural.Track.Count(header.Tracks) : Strings.SettingsSnapshotUnknownTracks;
        var note = entry.Open?.Status switch
        {
            PartStatus.Corrupt or null => $" ({Texts.DataSafetyTexts.Corrupt})",
            PartStatus.NewerVersion => $" ({Strings.SettingsNewerSnapshot})",
            _ => "",
        };
        return $"{date} · {size} · {tracks}{note}";
    }
}
