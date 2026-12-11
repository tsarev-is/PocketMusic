using PocketMusic.Core.Sources;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Text;
using PocketMusic.Search;

namespace PocketMusic.Discography;

internal static class DiscographyText
{
    internal const string Title = "Дискография";
    internal const string Retry = "Повторить";
    internal const string Review = "Проверьте издание";
    internal const string StreamUnavailable = "Поток недоступен";
    internal const string Owned = "есть";
    internal const string Missing = "нет";
    internal const string NoSource = "Нет источника";
    internal const string FindCopies = "Найти копии";
    internal const string Estimates = "Формат и размер указаны приблизительно";

    internal static readonly (ReleaseTypes Type, string Label)[] Types =
    [
        (ReleaseTypes.Album, "Альбомы"), (ReleaseTypes.Ep, "EP"), (ReleaseTypes.Single, "Синглы"),
        (ReleaseTypes.Live, "Концертные"), (ReleaseTypes.Compilation, "Сборники"), (ReleaseTypes.Soundtrack, "Саундтреки"),
        (ReleaseTypes.Remix, "Ремиксы"), (ReleaseTypes.DjMix, "DJ-миксы"), (ReleaseTypes.Demo, "Демо"),
        (ReleaseTypes.Mixtape, "Микстейпы"), (ReleaseTypes.Other, "Прочее"),
    ];

    internal static string Size(long bytes) => bytes >= 1_000_000_000 ? (bytes / 1e9).ToString("0.#", System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) + " ГБ" : $"{Math.Ceiling(bytes / 1e6):0} МБ";

    internal static string Shortage(long bytes) => $"Не хватает ~{Size(bytes)}";

    internal static string Selection(int number, long size, long free) =>
        $"Выбрано {RuNumber.Format(number)} · ~{Size(size)} · свободно {Size(free)}";

    internal static string Mark(DiscographyRow row) => row.Job switch
    {
        { State: DownloadState.Downloading } job => job.Discography is { EstimatedBytes: > 0 } plan
            ? $"{Math.Clamp(job.BytesDone * 100.0 / plan.EstimatedBytes, 0, 99):0} %" : "Скачивается",
        { State: DownloadState.WaitingForUser, Reason: DownloadReason.ChoiceRequired } => "Нужен ваш выбор",
        { State: DownloadState.Queued or DownloadState.WaitingForNetwork } => "в очереди",
        { State: DownloadState.Paused } => "На паузе",
        _ when row.Complete => row.Presence?.Format is { } format ? $"есть · {format}" : "есть",
        _ when row.Review => Review,
        { State: DownloadState.Failed, Reason: DownloadReason.NoMatchingCopy, Discography.Handled: false } => NoSource,
        { State: DownloadState.Failed, Reason: DownloadReason.PartialAlbum } when row.Presence is { Tracks.Count: > 0 } partial =>
            $"{partial.Tracks.Count} из {partial.Total}",
        { State: DownloadState.Failed, Discography.Handled: false } => "ошибка · ещё раз",
        _ when row.Presence is { Tracks.Count: > 0 } presence => $"{presence.Tracks.Count} из {presence.Total}",
        _ when row.Release.Source == SourceIds.Bandcamp => "нет",
        _ => "",
    };

    internal static string Source(AlbumCandidate candidate) =>
        $"{SourceName(candidate.Copy.Source)} · {Format(candidate)} · {candidate.Matches.Count}/{candidate.Total}";

    private static string SourceName(string source) => source == "YouTubeMusic" ? OnlineSearchTexts.SourceName : source;

    private static string Format(AlbumCandidate candidate) => candidate.Copy.Source == SourceIds.Bandcamp ? "MP3 128" :
        candidate.Copy.Format is { } format
            ? (format.BitrateKbps is { } rate ? $"{Codec(candidate, format)} {rate}" : Codec(candidate, format))
            : DiscographyMatching.NominalFormat;

    private static string Codec(AlbumCandidate candidate, Core.Sources.AudioFormat format) =>
        candidate.Copy.Source == SourceIds.Soulseek ? format.Codec.ToUpperInvariant() : format.Codec;
}
