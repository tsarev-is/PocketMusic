using PocketMusic.Resources;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Metadata.AcoustId;
using System.Globalization;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Library;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Text;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// One line of the sheet «О треке».
/// </summary>
/// <param name="Label">
/// What the line is about.
/// </param>
/// <param name="Value">
/// The value.
/// </param>
public sealed record TrackInfoLine(string Label, string Value);

/// <summary>
/// The MusicBrainz row of the sheet: the state read when the sheet opened and what the owner can do with it.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="Status">
/// The state.
/// </param>
/// <param name="Actions">
/// What the buttons of the row do.
/// </param>
public sealed record MusicBrainzRowModel(long TrackId, EnrichmentStatus Status, ITrackEnrichment Actions);

/// <summary>
/// The sheet «О треке»: sections «Файл», «Формат», «Громкость».
/// </summary>
/// <param name="File">
/// Name and folder, size, date added, provenance.
/// </param>
/// <param name="Format">
/// Container, codec, bitrate, sample rate, bit depth, channels.
/// </param>
/// <param name="Loudness">
/// ReplayGain of the track and the album, the applied gain, the mode.
/// </param>
public sealed record TrackInfo(IReadOnlyList<TrackInfoLine> File, IReadOnlyList<TrackInfoLine> Format, IReadOnlyList<TrackInfoLine> Loudness)
{
    /// <summary>
    /// The source summary shown on the track card.
    /// </summary>
    public string Origin { get; init; } = DownloadTexts.ImportedFile;
    internal string? OriginHost { get; init; }
    /// <summary>
    /// The verified HTTP or HTTPS address for the source action.
    /// </summary>
    public Uri? SourceUri { get; init; }

    /// <summary>
    /// Queues a new analysis of the failed file.
    /// </summary>
    public Func<Task>? CheckAgain { get; init; }
    /// <summary>
    /// Requests recognition of an existing fingerprint.
    /// </summary>
    public Func<Task>? Recognize { get; init; }

    internal static string BandLabel(int hz, string codec, int? bitrate, int? sampleRate)
    {
        if (sampleRate > 0 && hz >= sampleRate / 2 - 100)
            return string.Format(Russian, Strings.AnalysisBandUpperLimit, sampleRate / 2000d);
        string label = string.Format(Russian, Strings.AnalysisBandCut, hz / 1000d);
        if (!AnalysisTuning.SuspectedUpscale(hz, codec, bitrate, sampleRate)) return label;
        return label + (hz <= AnalysisTuning.LowCutoff ? Strings.AnalysisBandLow : Strings.AnalysisBandMedium);
    }

    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>
    /// Gets the MusicBrainz row; <see langword="null"/> for a track the enrichment does not concern.
    /// </summary>
    public MusicBrainzRowModel? MusicBrainz { get; init; }

    /// <summary>
    /// Builds the sections.
    /// </summary>
    /// <param name="details">
    /// The file, or <see langword="null"/> when it is unknown.
    /// </param>
    /// <param name="loudness">
    /// What the player applies to this track, when it is the current one.
    /// </param>
    /// <param name="mode">
    /// The loudness mode.
    /// </param>
    /// <returns>
    /// The sheet's sections.
    /// </returns>
    public static TrackInfo Build(TrackFileDetails? details, LoudnessInfo? loudness, LoudnessMode mode)
    {
        var file = new List<TrackInfoLine>();
        var format = new List<TrackInfoLine>();
        var volume = new List<TrackInfoLine>();
        if (details is not null)
        {
            var name = System.IO.Path.GetFileName(details.Path);
            var folder = System.IO.Path.GetDirectoryName(details.Path) ?? string.Empty;
            file.Add(new("Имя", name));
            file.Add(new("Папка", OwnerFolder(folder).Replace("Music/PocketMusic", "Music/\u2060PocketMusic", StringComparison.Ordinal)));
            file.Add(new("Размер", Size(details.Size)));
            file.Add(new("Добавлен", DateTimeOffset.FromUnixTimeMilliseconds(details.AddedAt).ToLocalTime().ToString("d MMMM yyyy", Russian)));
            file.Add(new("Происхождение", ShellTexts.Provenance(details.Provenance)));

            format.Add(new("Контейнер", details.Container.ToUpperInvariant()));
            format.Add(new("Кодек", details.Codec));
            if (details.BitrateKbps is { } bitrate)
            {
                format.Add(new("Битрейт", bitrate.ToString(Russian) + " кбит/с"));
            }

            if (details.SampleRate is { } rate)
            {
                format.Add(new("Частота", (rate / 1000.0).ToString("0.#", Russian) + " кГц"));
            }

            if (details.BitDepth is { } depth)
            {
                format.Add(new("Разрядность", depth.ToString(Russian) + " бит"));
            }

            if (details.Channels is { } channels)
            {
                format.Add(new("Каналы", ShellTexts.Channels(channels)));
            }

            var sourceLabel = details.TrackGainDb != null || details.AlbumGainDb != null ? Strings.AnalysisTagged
                : details.AnalysisState == AnalysisState.Done ? details.CalculatedTrackGain == null ? Strings.AnalysisUndefined : Strings.AnalysisCalculated
                : details.AnalysisState is AnalysisState.Failed or AnalysisState.Unsupported ? Strings.AnalysisUnavailable : Strings.AnalysisWaiting;
            volume.Add(new(Strings.AnalysisGainSource, sourceLabel));
            if (details.AnalysisState is AnalysisState.Failed or AnalysisState.Unsupported)
                format.Add(new(Strings.AnalysisTitle, details.AnalysisState == AnalysisState.Failed ? Strings.AnalysisFailed : Strings.AnalysisUnsupported));
            if (details.AnalysisState == AnalysisState.Done && details.BandLimitHz is { } hz)
                format.Add(new(Strings.AnalysisBand, BandLabel(hz, details.Codec, details.BitrateKbps, details.SampleRate)));
            var verification = details.Verification switch
            {
                VerificationState.Confirmed => Strings.VerificationConfirmed,
                VerificationState.Unrecognized => Strings.VerificationUnknown,
                VerificationState.OtherRecording => Strings.VerificationMismatch,
                VerificationState.Deferred => Strings.VerificationDeferred,
                VerificationState.UnavailableInBuild => Strings.AcoustIdApplication,
                VerificationState.KeyRequired => Strings.VerificationKey,
                VerificationState.Disabled => Strings.VerificationDisabled,
                VerificationState.InvalidRequest => Strings.VerificationInvalid,
                _ => null,
            };
            if (verification != null) file.Add(new(Strings.VerificationTitle, verification));
            if (details.FingerprintIdentity) file.Add(new(Strings.AnalysisIdentity, Strings.AnalysisFingerprint));
            volume.Add(new(Strings.AnalysisTrackGain, (details.TrackGainDb ?? (details.AnalysisState == AnalysisState.Done ? details.CalculatedTrackGain : null)) is { } track ? ShellTexts.Decibels(track) : Strings.AnalysisNoData));
            volume.Add(new(Strings.AnalysisAlbumGain, (details.AlbumGainDb ?? details.CalculatedAlbumGain) is { } album ? ShellTexts.Decibels(album) : Strings.AnalysisNoData));
        }

        // The applied gain is the player's, so only the current track has it; another track shows only its stored tags, and
        // without any tags the sheet says there is no data and no gain.
        if (loudness is { } applied)
        {
            volume.Add(new(Strings.AnalysisApplied, ShellTexts.Loudness(applied)));
        }
        else if (details?.CalculatedTrackGain == null && details?.CalculatedAlbumGain == null && details is not { TrackGainDb: not null } and not { AlbumGainDb: not null })
        {
            volume.Add(new(Strings.AnalysisApplied, ShellTexts.Loudness(new LoudnessInfo(LoudnessBasis.NoData))));
        }

        volume.Add(new(Strings.AnalysisMode, mode == LoudnessMode.Off ? Strings.AnalysisModeOff : Strings.AnalysisModeAuto));
        var info = new TrackInfo(file, format, volume);
        if (details?.OriginId is { } origin && origin.StartsWith("BandcampArchive:", StringComparison.Ordinal) &&
            Uri.TryCreate(details.OriginUrl, UriKind.Absolute, out var archivePage) && archivePage.Scheme is "http" or "https")
        {
            return info with { Origin = $"Bandcamp (архив) · {archivePage.IdnHost} · {origin["BandcampArchive:".Length..]}", SourceUri = archivePage, OriginHost = archivePage.IdnHost };
        }

        if (details?.Provenance != "download") return info;
        if (details.OriginId?.StartsWith(SourceIds.Bandcamp + ":", StringComparison.Ordinal) == true &&
            Uri.TryCreate(details.OriginUrl, UriKind.Absolute, out var bandcampPage) && bandcampPage.Scheme == "https")
        {
            var day = DateTimeOffset.FromUnixTimeMilliseconds(details.FetchedAt ?? details.AddedAt).ToLocalTime().ToString("d MMMM", Russian);
            var host = Uri.TryCreate(details.SourcePage, UriKind.Absolute, out var page) ? page.IdnHost : bandcampPage.IdnHost;
            return info with { Origin = $"Bandcamp · {host} · {day} · поток · MP3 128", SourceUri = bandcampPage, OriginHost = host };
        }
        var source = details.OriginId?.Split(':')[0];
        var official = details.Officiality switch
        {
            "topic" or "official_channel" or "music_track" => DownloadTexts.Official,
            "video" => DownloadTexts.VideoUpload,
            _ => null,
        };
        return info with
        {
            Origin = string.Join(" · ", new[] { DownloadTexts.SourceLabel(source),
                DateTimeOffset.FromUnixTimeMilliseconds(details.FetchedAt ?? details.AddedAt).ToLocalTime().ToString("d MMMM", Russian),
                details.Quality, official }.OfType<string>()),
            SourceUri = Uri.TryCreate(details.OriginUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" ? url : null,
        };
    }

    /// <summary>
    /// Gets every line, for tests and TalkBack.
    /// </summary>
    public IEnumerable<TrackInfoLine> All => File.Concat(Format).Concat(Loudness);

    /// <summary>
    /// The folder as the owner knows it, from the root of the phone's storage: «Music/PocketMusic/Library/…».
    /// </summary>
    /// <param name="folder">
    /// The absolute folder.
    /// </param>
    /// <returns>
    /// The folder without the storage root.
    /// </returns>
    public static string OwnerFolder(string folder) =>
        System.Text.RegularExpressions.Regex.Replace(folder, "^/(?:storage/emulated/\\d+|sdcard|storage/self/primary)(?:/|$)", string.Empty);

    private static string Size(long bytes) => bytes >= 1024 * 1024
        ? (bytes / 1024.0 / 1024.0).ToString("0.0", Russian) + " МБ"
        : Math.Max(1, bytes / 1024).ToString(Russian) + " КБ";
}
