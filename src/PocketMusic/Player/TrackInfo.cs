using PocketMusic.Resources;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Metadata.AcoustId;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;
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
/// The sheet «О треке»: «Звук» («Файл», «Формат», «Громкость»), «Происхождение и проверка», «Кредиты», «В плейлистах».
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
    /// How the track sounds; <see langword="null"/> when this build has no sound analysis.
    /// </summary>
    public TrackSoundSection? Sound { get; init; }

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
            return Loc.Format(Strings.AnalysisBandUpperLimit, sampleRate / 2000d);
        string label = Loc.Format(Strings.AnalysisBandCut, hz / 1000d);
        if (!AnalysisTuning.SuspectedUpscale(hz, codec, bitrate, sampleRate)) return label;
        return label + (hz <= AnalysisTuning.LowCutoff ? Strings.AnalysisBandLow : Strings.AnalysisBandMedium);
    }

    /// <summary>
    /// Gets the MusicBrainz row; <see langword="null"/> for a track the enrichment does not concern.
    /// </summary>
    public MusicBrainzRowModel? MusicBrainz { get; init; }

    /// <summary>
    /// Gets the track of the sheet.
    /// </summary>
    public long TrackId { get; init; }

    /// <summary>
    /// Gets the lines of «Происхождение и проверка»: the source, its link or ID, the date the file was received, the format it
    /// came in and the marks of its check.
    /// </summary>
    public IReadOnlyList<TrackInfoLine> Provenance { get; init; } = [];

    /// <summary>
    /// Gets the section «Кредиты»; <see langword="null"/> when nothing reads credits.
    /// </summary>
    public CreditsSectionModel? Credits { get; init; }

    /// <summary>
    /// Gets the playlists of the owner that hold the track; <see langword="null"/> when they were not read.
    /// </summary>
    public IReadOnlyList<TrackPlaylist>? Playlists { get; init; }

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
            file.Add(new(Strings.Player_FileName, name));
            file.Add(new(Strings.Player_Folder, OwnerFolder(folder).Replace("Music/PocketMusic", "Music/\u2060PocketMusic", StringComparison.Ordinal)));
            file.Add(new(Strings.Player_Size, Size(details.Size)));
            file.Add(new(Strings.Player_Added, TextFormat.Current.Date(DateTimeOffset.FromUnixTimeMilliseconds(details.AddedAt).ToLocalTime().DateTime, true)));

            format.Add(new(Strings.Player_Container, details.Container.ToUpperInvariant()));
            format.Add(new(Strings.Player_Codec, details.Codec));
            if (details.BitrateKbps is { } bitrate)
            {
                format.Add(new(Strings.Player_Bitrate, Loc.Format(Strings.Player_BitrateValue, bitrate)));
            }

            if (details.SampleRate is { } rate)
            {
                format.Add(new(Strings.Player_SampleRate, Loc.Format(Strings.Player_SampleRateValue, (rate / 1000.0).ToString("0.#", TextFormat.Current.Culture))));
            }

            if (details.BitDepth is { } depth)
            {
                format.Add(new(Strings.Player_BitDepth, Loc.Format(Strings.Player_BitDepthValue, depth)));
            }

            if (details.Channels is { } channels)
            {
                format.Add(new(Strings.Player_Channels, ShellTexts.Channels(channels)));
            }

            var sourceLabel = details.TrackGainDb != null || details.AlbumGainDb != null ? Strings.AnalysisTagged
                : details.AnalysisState == AnalysisState.Done ? details.CalculatedTrackGain == null ? Strings.AnalysisUndefined : Strings.AnalysisCalculated
                : details.AnalysisState is AnalysisState.Failed or AnalysisState.Unsupported ? Strings.AnalysisUnavailable : Strings.AnalysisWaiting;
            volume.Add(new(Strings.AnalysisGainSource, sourceLabel));
            if (details.AnalysisState is AnalysisState.Failed or AnalysisState.Unsupported)
                format.Add(new(Strings.AnalysisTitle, details.AnalysisState == AnalysisState.Unsupported ? Strings.AnalysisUnsupported
                    : details.AnalysisError == AnalysisState.AppExited ? Strings.AnalysisInterrupted : Strings.AnalysisFailed));
            if (details.AnalysisState == AnalysisState.Done && details.BandLimitHz is { } hz)
                format.Add(new(Strings.AnalysisBand, BandLabel(hz, details.Codec, details.BitrateKbps, details.SampleRate)));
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
        var info = new TrackInfo(file, format, volume) { TrackId = details?.TrackId ?? 0 };
        if (details is null)
        {
            return info;
        }

        var received = DateTimeOffset.FromUnixTimeMilliseconds(details.FetchedAt ?? details.AddedAt).ToLocalTime();
        if (details.OriginId is { } archiveId && archiveId.StartsWith("BandcampArchive:", StringComparison.Ordinal) &&
            Uri.TryCreate(details.OriginUrl, UriKind.Absolute, out var archivePage) && archivePage.Scheme is "http" or "https")
        {
            var archived = $"{Strings.Player_BandcampArchive} · {archivePage.IdnHost} · {archiveId["BandcampArchive:".Length..]}";
            return info with { Origin = archived, SourceUri = archivePage, OriginHost = archivePage.IdnHost, Provenance = ProvenanceLines(details, archived, archivePage, received) };
        }

        if (details.Provenance != "download")
        {
            // A file the scanner found has no source to name; an import says how it came («Поделиться», Inbox, the files).
            var origin = details.Provenance is null or "local_scan" ? ShellTexts.UnknownSource(TextFormat.Current.Date(received.DateTime, true))
                : details.Provenance is "share" or "picker" or "folder_move" or "folder_copy" or "inbox" ? ShellTexts.Provenance(details.Provenance)
                : DownloadTexts.ImportedFile;
            return info with { Origin = origin, Provenance = ProvenanceLines(details, origin, null, received) };
        }

        if (details.OriginId?.StartsWith(SourceIds.Bandcamp + ":", StringComparison.Ordinal) == true &&
            Uri.TryCreate(details.OriginUrl, UriKind.Absolute, out var bandcampPage) && bandcampPage.Scheme == "https")
        {
            var day = TextFormat.Current.Date(received.DateTime, false);
            var host = Uri.TryCreate(details.SourcePage, UriKind.Absolute, out var page) ? page.IdnHost : bandcampPage.IdnHost;
            var bandcamp = $"Bandcamp · {host} · {day} · {DownloadTexts.Stream} · MP3 128";
            return info with { Origin = bandcamp, SourceUri = bandcampPage, OriginHost = host, Provenance = ProvenanceLines(details, bandcamp, bandcampPage, received) };
        }

        if (details.OriginId?.StartsWith(SourceIds.Telegram + ":", StringComparison.Ordinal) == true)
        {
            // «Telegram · канал · сообщение 45 · 12 марта»: the channel, the ID of the message and the day it was sent.
            var reference = details.OriginId[(SourceIds.Telegram.Length + 1)..];
            var message = reference[(reference.LastIndexOf('/') + 1)..];
            var sent = DateTimeOffset.FromUnixTimeMilliseconds(details.MessageDate ?? details.FetchedAt ?? details.AddedAt).ToLocalTime();
            var telegram = string.Join(" · ", new[] { SourceIds.Telegram, details.Account, Loc.Format(Strings.Player_TelegramMessage, message),
                TextFormat.Current.Date(sent.DateTime, sent.Year != DateTimeOffset.Now.Year) }.OfType<string>());
            var post = Uri.TryCreate(details.SourcePage, UriKind.Absolute, out var postPage) && postPage.Scheme == "https" ? postPage : null;
            return info with { Origin = telegram, SourceUri = post, Provenance = ProvenanceLines(details, telegram, post, received) };
        }

        var source = details.OriginId?.Split(':')[0];
        var official = details.Officiality switch
        {
            "topic" or "official_channel" or "music_track" => DownloadTexts.Official,
            "video" => DownloadTexts.VideoUpload,
            "artist_account" => DownloadTexts.ArtistAccount,
            "reupload" => DownloadTexts.Reupload,
            _ => null,
        };
        var date = TextFormat.Current.Date(DateTimeOffset.FromUnixTimeMilliseconds(details.FetchedAt ?? details.AddedAt).ToLocalTime().DateTime, false);
        // SoundCloud: «SoundCloud · <аккаунт> · дата · поток · AAC 160».
        var quality = details.EffectiveBitrateKbps is { } effective
            ? Core.Presentation.FormatLabel.Of(details.Codec, effective) : details.Quality;
        var parts = source == "SoundCloud"
            ? new[] { details.Account is { Length: > 0 } account ? DownloadTexts.SourceLabel(source) + " · " + account : DownloadTexts.SourceLabel(source), date,
                details.Delivery == "stream" && quality is { } stream ? DownloadTexts.Stream + " · " + stream : quality, official }
            : new[] { DownloadTexts.SourceLabel(source), date, quality, official };
        var summary = string.Join(" · ", parts.OfType<string>());
        var link = Uri.TryCreate(details.OriginUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" ? url : null;
        return info with { Origin = summary, SourceUri = link, Provenance = ProvenanceLines(details, summary, link, received) };
    }

    private static List<TrackInfoLine> ProvenanceLines(TrackFileDetails details, string origin, Uri? link, DateTimeOffset received)
    {
        var lines = new List<TrackInfoLine> { new(ShellTexts.SourceLabel, origin) };
        if (link is not null)
        {
            lines.Add(new(ShellTexts.SourceLinkLabel, link.ToString()));
        }
        else if (details.OriginId?.StartsWith(SourceIds.Soulseek + ":", StringComparison.Ordinal) == true)
        {
            // The ID of a file of Soulseek is the name of its user and its path, encoded: only these say something to a person.
            if (SoulseekReference.ReadId(details.OriginId[(SourceIds.Soulseek.Length + 1)..]) is { } file)
            {
                lines.Add(new(Strings.Shell_SourceUserLabel, file.Peer));
                lines.Add(new(Strings.Shell_SourceFileLabel, file.Path[(file.Path.LastIndexOfAny(['\\', '/']) + 1)..]));
            }
        }
        else if (!string.IsNullOrWhiteSpace(details.OriginId))
        {
            lines.Add(new(ShellTexts.SourceIdLabel, details.OriginId));
        }

        lines.Add(new(ShellTexts.ReceivedLabel, TextFormat.Current.Date(received.DateTime, true)));
        lines.Add(new(ShellTexts.OriginalFormatLabel, details.EffectiveBitrateKbps is not null || string.IsNullOrWhiteSpace(details.Quality)
            ? PocketMusic.Core.Presentation.FormatLabel.Of(details.Codec, details.BitrateKbps) : details.Quality));

        // The marks of the check from the analysis of the audio analyzer: what AcoustID said about the recording, and a spectrum cut
        // that suggests a lossy source. A file nobody analysed says so instead of showing nothing.
        var marks = new List<string>();
        if (VerificationLabel(details.Verification) is { } verified)
        {
            marks.Add(verified);
        }

        var analysed = details.AnalysisState == AnalysisState.Done;
        if (analysed && details.BandLimitHz is { } band && !(details.SampleRate > 0 && band >= details.SampleRate / 2 - 100))
        {
            // «Срез на 16 кГц», with «возможно, из 128 кбит/с» when the cut does not fit the format of the file.
            marks.Add(BandLabel(band, details.Codec, details.BitrateKbps, details.SampleRate));
        }

        lines.Add(new(ShellTexts.VerificationLabel, marks.Count > 0 ? string.Join(" · ", marks)
            : analysed && details.BandLimitHz is not null ? ShellTexts.FullBand : ShellTexts.NotVerified));
        if (details.FingerprintIdentity)
        {
            lines.Add(new(Strings.AnalysisIdentity, Strings.AnalysisFingerprint));
        }

        return lines;
    }

    /// <summary>
    /// What AcoustID said about the recording of a file, in the words of the analysis; <see langword="null"/> while nothing was asked.
    /// </summary>
    private static string? VerificationLabel(string? state) => state switch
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

    /// <summary>
    /// Gets every line, for tests and TalkBack.
    /// </summary>
    public IEnumerable<TrackInfoLine> All => File.Concat(Format).Concat(Loudness);

    /// <summary>
    /// The folder as the owner knows it, from the root of the phone's storage: «Music/PocketMusic/Library/...».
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
        ? Loc.Format(Strings.Player_SizeMegabytes, (bytes / 1024.0 / 1024.0).ToString("0.0", TextFormat.Current.Culture))
        : Loc.Format(Strings.Player_SizeKilobytes, Math.Max(1, bytes / 1024));
}
