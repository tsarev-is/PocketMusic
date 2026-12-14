using PocketMusic.Core.Sources;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Text;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Texts;

namespace PocketMusic.Discography;

internal static class DiscographyText
{
    internal static string Title => Strings.Discography_Title;
    internal static string Retry => Strings.Discography_Retry;
    internal static string Completing => Strings.Discography_Completing;
    internal static string Review => Strings.Discography_Review;
    internal static string StreamUnavailable => Strings.Discography_StreamUnavailable;
    internal static string Missing => Strings.Discography_Missing;
    internal static string NoSource => Strings.Discography_NoSource;
    internal static string FindCopies => Strings.Discography_FindCopies;
    internal static string Estimates => Strings.Discography_Estimates;

    internal static (ReleaseTypes Type, string Label)[] Types =>
    [
        (ReleaseTypes.Album, Strings.Discography_Type_Albums), (ReleaseTypes.Ep, "EP"), (ReleaseTypes.Single, Strings.Discography_Type_Singles),
        (ReleaseTypes.Live, Strings.Discography_Type_Live), (ReleaseTypes.Compilation, Strings.Discography_Type_Compilations),
        (ReleaseTypes.Soundtrack, Strings.Discography_Type_Soundtracks), (ReleaseTypes.Remix, Strings.Discography_Type_Remixes),
        (ReleaseTypes.DjMix, Strings.Discography_Type_DjMixes), (ReleaseTypes.Demo, Strings.Discography_Type_Demos),
        (ReleaseTypes.Mixtape, Strings.Discography_Type_Mixtapes), (ReleaseTypes.Other, Strings.Discography_Type_OtherReleases),
    ];

    internal static string Size(long bytes) => bytes >= 1_000_000_000
        ? Loc.Format(Strings.Discography_Gigabytes, (bytes / 1e9).ToString("0.#", TextFormat.Current.Culture))
        : Loc.Format(Strings.Discography_Megabytes, Math.Ceiling(bytes / 1e6).ToString("0", TextFormat.Current.Culture));

    internal static string Shortage(long bytes) => Loc.Format(Strings.Discography_Shortage, Size(bytes));

    internal static string Selection(int number, long size, long free) =>
        Loc.Format(Strings.Discography_Selection, TextFormat.Number(number), Size(size), Size(free));

    internal static (string Text, bool Owned) Mark(DiscographyRow row) => row.Job switch
    {
        { State: DownloadState.Downloading } job => job.Discography is { EstimatedBytes: > 0 } plan
            ? ($"{Math.Clamp(job.BytesDone * 100.0 / plan.EstimatedBytes, 0, 99):0} %", false) : (Strings.Discography_Downloading, false),
        { State: DownloadState.WaitingForUser, Reason: DownloadReason.ChoiceRequired } => (Strings.Discography_ChoiceRequired, false),
        { State: DownloadState.Queued or DownloadState.WaitingForNetwork } => (Strings.Discography_Queued, false),
        { State: DownloadState.Paused } => (Strings.Discography_Paused, false),
        _ when row.Complete => (row.Presence?.Format ?? "", true),
        _ when row.Review => (Review, false),
        { State: DownloadState.Failed, Reason: DownloadReason.NoMatchingCopy, Discography.Handled: false } => (NoSource, false),
        { State: DownloadState.Failed, Reason: DownloadReason.PartialAlbum } when row.Presence is { Tracks.Count: > 0 } partial =>
            (Loc.Format(Strings.Discography_PartOf, partial.Tracks.Count, partial.Total), false),
        { State: DownloadState.Failed, Discography.Handled: false } => (Strings.Discography_FailedRetry, false),
        _ when row.Presence is { Tracks.Count: > 0 } presence => (Loc.Format(Strings.Discography_PartOf, presence.Tracks.Count, presence.Total), false),
        _ when row.Release.Source == SourceIds.Bandcamp => (Missing, false),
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
            return sources.FirstOrDefault() is { } only && only != "YouTubeMusic"
                ? Loc.Format(Strings.Discography_CatalogOf, SourceName(only)) : Strings.Discography_CatalogYouTubeMusic;
        return Loc.Format(Strings.Discography_CatalogsOf, Join(sources.Select(SourceName).ToList()));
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
    internal static string PartialCatalog(string source) => Loc.Format(Strings.Discography_PartialCatalog, SourceName(source));

    /// <summary>
    /// The name of MusicBrainz in the lines of the catalog.
    /// </summary>
    internal const string MusicBrainz = "MusicBrainz";

    /// <summary>
    /// «Дополнить альбом» of an album whose edition is not known.
    /// </summary>
    internal static string WhichEdition => Strings.Discography_WhichEdition;
    internal static string WhichEditionHint => Strings.Discography_WhichEditionHint;
    internal static string ChooseEdition => Strings.Discography_ChooseEdition;
    internal static string EditionsUnavailableHint => Strings.Discography_EditionsUnavailableHint;
    internal static string Download => Strings.Discography_Download;

    /// <summary>
    /// «MusicBrainz выключен в настройках».
    /// </summary>
    internal static string MusicBrainzOff => Loc.Format(Strings.Discography_SourceOff, MusicBrainz);

    /// <summary>
    /// «Включить».
    /// </summary>
    internal static string EnableMusicBrainz => Strings.Discography_EnableMusicBrainz;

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
        var state = disabled ? MusicBrainzOff : Loc.Format(Strings.Discography_SourceUnavailable, MusicBrainz);
        return names.Count <= 1
            ? Loc.Format(Strings.Discography_ShowingCatalog, state, names.FirstOrDefault() ?? OnlineSearchTexts.SourceName)
            : Loc.Format(Strings.Discography_ShowingCatalogs, state, Join(names));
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
        return Loc.Format(names.Count == 1 ? Strings.Discography_SourceUnavailable : Strings.Discography_SourcesUnavailable, Join(names));
    }

    private static string Join(IReadOnlyList<string> names) =>
        names.Count == 1 ? names[0] : Loc.Format(Strings.Discography_And, string.Join(", ", names.Take(names.Count - 1)), names[^1]);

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
        Loc.Format(Strings.Discography_AlbumTaskSummary, result.Published.Count, result.Total, result.Missing);

    /// <summary>
    /// «Повторить альбом».
    /// </summary>
    internal static string RetryAlbum => Strings.Discography_RetryAlbum;

    /// <summary>
    /// «В желаемое».
    /// </summary>
    internal static string ToWishlist => Strings.Discography_ToWishlist;

    /// <summary>
    /// «Освободить место».
    /// </summary>
    internal static string FreeSpace => Strings.Discography_FreeSpace;

    /// <summary>
    /// The title of the list of the candidates of an album.
    /// </summary>
    internal static string CandidatesTitle => Strings.Discography_CandidatesTitle;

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
        SourceName(facts.Source), facts.Format, facts.SizeBytes > 0 ? TextFormat.Size(facts.SizeBytes) : "",
        Loc.Format(Strings.Discography_TracksMatched, facts.Matched, facts.Total), Loc.Format(Strings.Discography_DurationsMatched, facts.DurationsMatched, facts.Matched),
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
