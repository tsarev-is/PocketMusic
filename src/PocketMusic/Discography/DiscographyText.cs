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

    internal static (string Text, bool Owned) Mark(DiscographyRow row) => row.Job switch
    {
        { State: DownloadState.Downloading } job => job.Discography is { EstimatedBytes: > 0 } plan
            ? ($"{Math.Clamp(job.BytesDone * 100.0 / plan.EstimatedBytes, 0, 99):0} %", false) : ("Скачивается", false),
        { State: DownloadState.WaitingForUser, Reason: DownloadReason.ChoiceRequired } => ("Нужен ваш выбор", false),
        { State: DownloadState.Queued or DownloadState.WaitingForNetwork } => ("в очереди", false),
        { State: DownloadState.Paused } => ("На паузе", false),
        _ when row.Complete => (row.Presence?.Format ?? "", true),
        _ when row.Review => (Review, false),
        { State: DownloadState.Failed, Reason: DownloadReason.NoMatchingCopy, Discography.Handled: false } => (NoSource, false),
        { State: DownloadState.Failed, Reason: DownloadReason.PartialAlbum } when row.Presence is { Tracks.Count: > 0 } partial =>
            ($"{partial.Tracks.Count} из {partial.Total}", false),
        { State: DownloadState.Failed, Discography.Handled: false } => ("ошибка · ещё раз", false),
        _ when row.Presence is { Tracks.Count: > 0 } presence => ($"{presence.Tracks.Count} из {presence.Total}", false),
        _ when row.Release.Source == SourceIds.Bandcamp => ("нет", false),
        _ => ("", false),
    };

    /// <summary>
    /// Gets the line under the title of a catalog without MusicBrainz: which catalogs it is made of.
    /// </summary>
    /// <param name="catalog">
    /// The catalog.
    /// </param>
    /// <returns>
    /// «Каталог по YouTube Music, может быть неполным», «Каталог Bandcamp», «Каталоги YouTube Music, Bandcamp и SoundCloud».
    /// </returns>
    internal static string CatalogLine(ArtistCatalog catalog)
    {
        var sources = catalog.Releases.SelectMany(SourcesOf).Distinct().ToList();
        if (sources.Count <= 1)
            return sources.FirstOrDefault() is { } only && only != "YouTubeMusic" ? "Каталог " + SourceName(only) : "Каталог по YouTube Music, может быть неполным";
        var names = sources.Select(SourceName).ToList();
        return "Каталоги " + string.Join(", ", names.Take(names.Count - 1)) + " и " + names[^1];
    }

    /// <summary>
    /// Gets the note of a catalog that did not answer.
    /// </summary>
    /// <param name="source">
    /// The ID of the source.
    /// </param>
    /// <returns>
    /// «Bandcamp недоступен, показана часть каталога».
    /// </returns>
    internal static string PartialCatalog(string source) => SourceName(source) + " недоступен, показана часть каталога";

    /// <summary>
    /// The name of MusicBrainz in the lines of the catalog.
    /// </summary>
    internal const string MusicBrainz = "MusicBrainz";

    /// <summary>
    /// «Дополнить альбом» of an album whose edition is not known.
    /// </summary>
    internal const string WhichEdition = "Какое издание у вашего альбома?",
        WhichEditionHint = "От издания зависит, каких треков не хватает",
        ChooseEdition = "Выбрать издание",
        EditionsUnavailableHint = "Издания альбома не загрузились. Попробуйте ещё раз",
        Download = "Скачать";

    /// <summary>
    /// «MusicBrainz выключен в настройках».
    /// </summary>
    internal const string MusicBrainzOff = MusicBrainz + " выключен в настройках";

    /// <summary>
    /// «Включить».
    /// </summary>
    internal const string EnableMusicBrainz = "Включить";

    /// <summary>
    /// Gets the line of a catalog shown in place of MusicBrainz that did not answer or is switched off.
    /// </summary>
    /// <param name="catalog">
    /// The catalog of the sources.
    /// </param>
    /// <param name="disabled">
    /// Whether MusicBrainz is switched off rather than not answering.
    /// </param>
    /// <returns>
    /// «MusicBrainz недоступен, показан каталог YouTube Music», «MusicBrainz выключен в настройках, показаны каталоги YouTube Music и
    /// Bandcamp».
    /// </returns>
    internal static string MusicBrainzFallback(ArtistCatalog catalog, bool disabled)
    {
        var names = catalog.Releases.SelectMany(SourcesOf).Distinct().Select(SourceName).ToList();
        var state = disabled ? MusicBrainzOff : MusicBrainz + " недоступен";
        return names.Count <= 1
            ? state + ", показан каталог " + (names.FirstOrDefault() ?? OnlineSearchTexts.SourceName)
            : state + ", показаны каталоги " + Join(names);
    }

    /// <summary>
    /// Gets the reason of an empty discography: the services that did not answer.
    /// </summary>
    /// <param name="sources">
    /// The IDs of the sources that did not answer, or <see cref="MusicBrainz"/>.
    /// </param>
    /// <returns>
    /// «MusicBrainz недоступен», «MusicBrainz и YouTube Music недоступны».
    /// </returns>
    internal static string Unanswered(IReadOnlyList<string> sources)
    {
        var names = sources.Select(SourceName).Distinct().ToList();
        return Join(names) + (names.Count == 1 ? " недоступен" : " недоступны");
    }

    private static string Join(IReadOnlyList<string> names) =>
        names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " и " + names[^1];

    /// <summary>
    /// Gets the sources of a release.
    /// </summary>
    /// <param name="release">
    /// The release.
    /// </param>
    /// <returns>
    /// The IDs of its sources; the source of the release when the list is empty.
    /// </returns>
    internal static IReadOnlyList<string> SourcesOf(CatalogRelease release) =>
        release.KnownSources.Count > 0 ? release.KnownSources : [release.Source ?? "YouTubeMusic"];

    /// <summary>
    /// Gets the line of the sources of a release: «YouTube Music, Bandcamp».
    /// </summary>
    /// <param name="release">
    /// The release.
    /// </param>
    /// <returns>
    /// The names of its sources.
    /// </returns>
    internal static string Sources(CatalogRelease release) => string.Join(", ", SourcesOf(release).Select(SourceName));

    /// <summary>
    /// Gets the line of an album task that ended without every track: «Скачано 6 из 12 · не найдено 6».
    /// </summary>
    /// <param name="result">
    /// The end of the task.
    /// </param>
    /// <returns>
    /// The line.
    /// </returns>
    internal static string AlbumTaskSummary(AlbumTaskResult result) =>
        $"Скачано {result.Published.Count} из {result.Total} · не найдено {result.Missing}";

    /// <summary>
    /// «Повторить альбом».
    /// </summary>
    internal const string RetryAlbum = "Повторить альбом";

    /// <summary>
    /// «В желаемое».
    /// </summary>
    internal const string ToWishlist = "В желаемое";

    /// <summary>
    /// «Освободить место».
    /// </summary>
    internal const string FreeSpace = "Освободить место";

    /// <summary>
    /// The title of the list of the candidates of an album.
    /// </summary>
    internal const string CandidatesTitle = "Источники альбома";

    /// <summary>
    /// Gets the line of a candidate in the list: the source, the format, the size, the tracks and durations that agree and, for a peer, its
    /// queue and speed.
    /// </summary>
    /// <param name="facts">
    /// The facts of the candidate.
    /// </param>
    /// <returns>
    /// «Soulseek · MP3 320 · 98 МБ · треки 11/12 · длительности 11/11 · очередь 3 · скорость 450 КБ/с».
    /// </returns>
    internal static string CandidateLine(AlbumCandidateFacts facts) => string.Join(" · ", new[]
    {
        SourceName(facts.Source), facts.Format, facts.SizeBytes > 0 ? RuSize.Format(facts.SizeBytes) : "",
        $"треки {facts.Matched}/{facts.Total}", $"длительности {facts.DurationsMatched}/{facts.Matched}",
        facts.Peer is { } peer ? peer.FreeSlot ? OnlineSearchTexts.FreeSlot : OnlineSearchTexts.Queue(peer.QueueLength) : "",
        facts.Peer is { } speed ? OnlineSearchTexts.Speed(speed.SpeedKBps) : "",
    }.Where(p => p.Length > 0));

    internal static string Source(AlbumCandidate candidate) =>
        $"{SourceName(candidate.Copy.Source)} · {Format(candidate)} · {candidate.Matches.Count}/{candidate.Total}";

    internal static string SourceName(string source) => source == "YouTubeMusic" ? OnlineSearchTexts.SourceName : source;

    internal static string Format(AlbumCandidate candidate) => candidate.Copy.Source == SourceIds.Bandcamp ? "MP3 128" :
        candidate.Format is { } format
            ? OnlineSearchTexts.QualityCaption(format) is { Length: > 0 } caption ? caption
                : format.BitrateKbps is { } rate ? $"{Codec(candidate, format)} {rate}" : Codec(candidate, format)
            : DiscographyMatching.NominalFormat;

    private static string Codec(AlbumCandidate candidate, Core.Sources.AudioFormat format) =>
        candidate.Copy.Source == SourceIds.Soulseek ? format.Codec.ToUpperInvariant() : format.Codec;
}
