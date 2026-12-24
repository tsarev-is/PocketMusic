using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Text;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

internal static class SettingsText
{
    internal const string CollectionFolder = "Music/\u2060PocketMusic";
    internal const string BackupFolder = CollectionFolder + "/.backup";

    /// <summary>
    /// The title of the storage page.
    /// </summary>
    internal static string MusicHere => HostFeatures.Current.IsPhone ? Strings.Settings_PhoneMusic : Strings.Settings_ComputerMusic;

    internal static string AlbumPriority => Strings.Settings_AlbumPriority;

    /// <summary>
    /// The value of «Язык».
    /// </summary>
    /// <param name="chosen">
    /// The language chosen for the app, or <see langword="null"/> when it follows the system.
    /// </param>
    /// <param name="current">
    /// The interface language in use.
    /// </param>
    /// <returns>
    /// «Как в системе: English», «English», «Русский»: a language is named in itself, as the system list does.
    /// </returns>
    internal static string Language(string? chosen, string current) =>
        chosen is null ? Loc.Format(Strings.Settings_LanguageSystem, LanguageName(current)) : LanguageName(chosen);

    private static string LanguageName(string language)
    {
        var native = UiLanguage.Culture(language).Parent.NativeName;
        return native.Length == 0 ? language : char.ToUpper(native[0], UiLanguage.Culture(language)) + native[1..];
    }

    /// <summary>
    /// A word of a spoken name, such as «выключен», as a value that stands alone: «Выключен».
    /// </summary>
    /// <param name="text">
    /// The word.
    /// </param>
    /// <returns>
    /// The word with a capital letter.
    /// </returns>
    internal static string Sentence(string text) =>
        text.Length == 0 ? text : char.ToUpper(text[0], System.Globalization.CultureInfo.CurrentUICulture) + text[1..];

    internal static string AlbumPriorityLabel(Core.Acquisition.Discography.AlbumSourcePriority priority) =>
        priority == Core.Acquisition.Discography.AlbumSourcePriority.Quality ? Strings.Settings_AlbumPriorityQuality : Strings.Settings_AlbumPriorityOfficial;

    internal static string Size(long bytes) => TextFormat.Size(bytes, preciseGigabytes: true);
    internal static string Usage(long bytes, long tracks) => $"{Size(bytes)} · {Nouns.Track.Count(tracks)}";

    internal static string Preamp(decimal db) =>
        Loc.Format(Strings.Settings_Preamp, (db switch { > 0 => "+", < 0 => "−", _ => "" }) + TextFormat.Number(Math.Abs(db)));

    internal static string BackupDate(DateTimeOffset date, TimeProvider clock)
    {
        var local = TimeZoneInfo.ConvertTime(date, clock.LocalTimeZone);
        var today = clock.GetLocalNow().Date;
        var day = (today - local.Date).Days switch
        {
            0 => Strings.SettingsToday,
            1 => Strings.SettingsYesterday,
            _ => TextFormat.Current.Date(local.DateTime, withYear: today.Year != local.Year),
        };
        return $"{day}, {local:HH:mm}";
    }

    internal static string SnapshotLabel(SnapshotEntry entry, TimeZoneInfo zone) => $"{SnapshotDate(entry, zone)} · {SnapshotDetails(entry)}";

    internal static string SnapshotDate(SnapshotEntry entry, TimeZoneInfo zone)
    {
        var created = TimeZoneInfo.ConvertTime(entry.CreatedAt, zone);
        return $"{TextFormat.Current.Date(created.DateTime, withYear: true)}, {created:HH:mm}";
    }

    internal static string SnapshotDetails(SnapshotEntry entry)
    {
        var known = new[] { entry.Open, entry.Private }.OfType<PartInfo>().ToArray();
        var size = known.Length > 0 && known.All(part => part.SizeBytes is not null)
            ? Size(known.Sum(part => part.SizeBytes.GetValueOrDefault())) : Strings.SettingsSnapshotUnknownSize;
        var tracks = entry.Open?.Header is { } header
            ? Nouns.Track.Count(header.Tracks) : Strings.SettingsSnapshotUnknownTracks;
        var note = (entry.Open?.Status, entry.Private?.Status) switch
        {
            (PartStatus.Unreadable, _) or (null, PartStatus.Unreadable) => $" ({Texts.DataSafetyTexts.NotReadable})",
            (PartStatus.Ok, PartStatus.Unreadable) => $" ({Texts.DataSafetyTexts.PrivateNotReadable})",
            (PartStatus.Corrupt or null, _) => $" ({Texts.DataSafetyTexts.Corrupt})",
            (PartStatus.NewerVersion, _) => $" ({Strings.SettingsNewerSnapshot})",
            _ => "",
        };
        return $"{size} · {tracks}{note}";
    }
}
