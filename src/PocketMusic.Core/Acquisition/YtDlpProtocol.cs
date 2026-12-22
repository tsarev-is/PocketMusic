using System.Globalization;
using PocketMusic.Core.Extractor;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// What one output line of the extractor process says about one item of the process.
/// </summary>
public abstract record EngineEvent
{
    /// <summary>
    /// Gets the <c>playlist_index</c> of the item, when the process opened a playlist.
    /// </summary>
    public int? Index { get; init; }

    /// <summary>
    /// Gets the <c>id</c> of the item.
    /// </summary>
    public string? SourceId { get; init; }
}

/// <summary>
/// The extractor chose a format and starts the download of an item.
/// </summary>
/// <param name="FormatId">
/// The chosen format.
/// </param>
/// <param name="Extension">
/// File extension of the format.
/// </param>
/// <param name="Size">
/// Size the source announced.
/// </param>
/// <param name="DurationMs">
/// Duration the source announced.
/// </param>
/// <param name="Quality">
/// Quality label («Opus 160»).
/// </param>
public sealed record ItemStarted(string FormatId, string Extension, long? Size, long? DurationMs, string? Quality) : EngineEvent
{
    /// <summary>
    /// The release image or track thumbnails found while resolving this item.
    /// </summary>
    public DownloadArtwork? Artwork { get; init; }

    /// <summary>
    /// The source title of the recording.
    /// </summary>
    public string? Title { get; init; }
    /// <summary>
    /// The performing artist from the source.
    /// </summary>
    public string? Artist { get; init; }
    /// <summary>
    /// The release title supplied by the source.
    /// </summary>
    public string? Album { get; init; }
    /// <summary>
    /// The canonical recording address reported by the extractor.
    /// </summary>
    public string? Url { get; init; }
    /// <summary>
    /// Metadata for publishing a link-originated download.
    /// </summary>
    public LinkMetadata? Metadata { get; init; }
}

/// <summary>
/// Progress of an item.
/// </summary>
/// <param name="BytesDone">
/// Downloaded bytes.
/// </param>
/// <param name="BytesTotal">
/// Size, when known.
/// </param>
/// <param name="Speed">
/// Bytes per second.
/// </param>
/// <param name="Eta">
/// Remaining time.
/// </param>
public sealed record ItemProgress(long BytesDone, long? BytesTotal, long? Speed, TimeSpan? Eta) : EngineEvent;

/// <summary>
/// The peer queued the transfer.
/// </summary>
/// <param name="Position">
/// The position reported by the peer, or zero when it is unknown.
/// </param>
public sealed record ItemPeerQueued(int Position) : EngineEvent;

/// <summary>
/// An item is complete in staging.
/// </summary>
/// <param name="FilePath">
/// The file.
/// </param>
/// <param name="FormatId">
/// Its format.
/// </param>
public sealed record ItemFinished(string FilePath, string? FormatId) : EngineEvent;

/// <summary>
/// An item failed.
/// </summary>
/// <param name="Error">
/// The class of the error.
/// </param>
/// <param name="Code">
/// A short technical code for «Подробности».
/// </param>
public sealed record ItemFailed(EngineError Error, string Code) : EngineEvent
{
    /// <summary>
    /// The title of the item, when the source read it before it refused it.
    /// </summary>
    public string? Title { get; init; }

    /// <summary>
    /// The artist of the item, when the source read it.
    /// </summary>
    public string? Artist { get; init; }

    /// <summary>
    /// The page of the item, when the source read it.
    /// </summary>
    public string? Url { get; init; }
}

/// <summary>
/// Classes of the errors of a source.
/// </summary>
public enum EngineError
{
    /// <summary>
    /// The network failed or the source answered «try later»: retried.
    /// </summary>
    Transient,

    /// <summary>
    /// The address of the stream expired (HTTP 403): a new process gets a fresh one and continues the partial file.
    /// </summary>
    ExpiredLink,

    /// <summary>
    /// Not reachable from the current network.
    /// </summary>
    Blocked,

    /// <summary>
    /// Removed or private.
    /// </summary>
    Unavailable,

    /// <summary>
    /// The source needs a sign-in for the item.
    /// </summary>
    SignInRequired,

    /// <summary>
    /// DRM.
    /// </summary>
    Protected,

    /// <summary>
    /// The extractor no longer understands the source.
    /// </summary>
    ExtractorBroken,

    /// <summary>
    /// The disk is full.
    /// </summary>
    InsufficientStorage,

    /// <summary>
    /// Anything else.
    /// </summary>
    Other,

    /// <summary>
    /// The extractor cannot handle the address.
    /// </summary>
    Unsupported,
    /// <summary>
    /// The recognized media has no compatible audio format.
    /// </summary>
    FormatUnsupported,
    /// <summary>
    /// A live broadcast or upcoming premiere may become available later.
    /// </summary>
    Live,
    /// <summary>
    /// The recording has no audio stream.
    /// </summary>
    NoAudio,
    /// <summary>
    /// Audio is available only in a video stream.
    /// </summary>
    MuxedOnly,
    /// <summary>
    /// The source restricts access by age.
    /// </summary>
    AgeRestricted,
    /// <summary>
    /// The owner disabled the source.
    /// </summary>
    SourceDisabled,
    /// <summary>
    /// Without a subscription of the source only a snippet plays: «Только по подписке SoundCloud».
    /// </summary>
    SubscriptionOnly,
    /// <summary>
    /// The source does not give the item in the region of the request: «Недоступен в вашем регионе».
    /// </summary>
    RegionRestricted,
    /// Bandcamp offers the track only with purchase.
    /// </summary>
    PurchaseRequired,
    /// <summary>
    /// A source's direct API response could not be read.
    /// </summary>
    ResponseBroken,
    /// <summary>
    /// The named peer is unavailable or refused the file.
    /// </summary>
    PeerUnavailable,
    /// <summary>
    /// The Soulseek connection broke during the operation.
    /// </summary>
    SoulseekConnectionLost,

    /// <summary>
    /// Every format with audio is a «stable volume» (<c>-drc</c>) one; there is no regular audio.
    /// </summary>
    DrcOnly,
}

/// <summary>
/// The command line of a download process and the parsing of its output: progress and results
/// carry <c>playlist_index</c> and <c>id</c>, so one process of an album updates the right track job.
/// </summary>
public static class YtDlpProtocol
{
    /// <summary>
    /// The audio-only codec and bitrate profile used for both initial downloads and resumes.
    /// </summary>
    public static string DefaultFormat => AudioProfile.Selector;

    private const string Done = "PMDONE";

    // A repair downloads only the source format of the damaged copy; without a recorded format, the same codec in WebM. A copy
    // an earlier version took from a «stable volume» stream is repaired from the regular stream of the same codec and bitrate.
    private static string RepairFormat(DownloadJob job)
    {
        var codec = job.RepairCodec == "vorbis" ? "vorbis" : "opus";
        var profile = $"[acodec={codec}][ext=webm]";
        return job.RepairTarget?.RegularFormat is { } original ? original + profile : "bestaudio" + profile;
    }

    /// <summary>
    /// The limit of the day of work without a press: a file the server declares larger is not started. The transfer is read in small steps
    /// at a low rate, so that the process has about a second to end before 1 MB over the limit arrives; the work in the background needs no
    /// more.
    /// </summary>
    /// <param name="unit">
    /// The process.
    /// </param>
    /// <returns>
    /// The arguments; none for a download of the owner.
    /// </returns>
    internal static IReadOnlyList<string> BudgetArguments(DownloadUnit unit) => unit.Upgrade is not { } upgrade ? [] :
        ["--max-filesize", Math.Max(0, upgrade.LargestFile).ToString(CultureInfo.InvariantCulture),
            "--buffer-size", "64K", "--no-resize-buffer", "--limit-rate", "1M"];

    /// <summary>
    /// The arguments of a process.
    /// </summary>
    /// <param name="unit">
    /// The process: an album with its missing indexes, or a track.
    /// </param>
    /// <param name="stagingRoot">
    /// The staging folder of the unit's owner.
    /// </param>
    /// <returns>
    /// The arguments after the fixed part the runtime adds.
    /// </returns>
    public static IReadOnlyList<string> Arguments(DownloadUnit unit, string stagingRoot)
    {
        var profile = unit.Owner.Discography?.Profile ?? DefaultFormat;
        // The last step for every selector, whatever its origin (the bands, a codec retry, a profile saved in a job before this
        // version, a repair): each alternative leaves out the «stable volume» (-drc) formats of YouTube.
        var format = AudioProfile.WithoutDrc(unit.Owner.RepairFileId is not null
            ? RepairFormat(unit.Owner)
            : AudioProfile.ForCodec(unit.Owner.Discography?.Format, profile) ?? profile);
        // An upgrade downloads the stream its check before the download chose and weighed, and nothing else.
        if (unit.Upgrade is not null && unit.Owner.FormatId is { } chosen && DownloadRepairTarget.IsFormat(chosen))
            format = AudioProfile.WithoutDrc(chosen);
        var args = new List<string>
        {
            "--newline", "--progress", "--color", "never", "--continue", "--no-overwrites", "--no-mtime",
            "-f", format, "-S", "abr", "--no-simulate",
            "--match-filter", "!is_live & live_status!=?is_upcoming",
            "--print", "pre_process:PMCHECK\t{\"id\":%(id)j,\"live_status\":%(live_status|null)j,\"formats\":%(formats.:.{format_id,acodec,vcodec}|[])j}",
            "--print", "before_dl:PMMETA\t%(.{id,playlist_index,title,track,artist,creators,album,album_artist,track_number,release_year,channel,channel_is_verified,uploader,ext,format_id,filesize,filesize_approx,duration,abr,tbr,acodec,webpage_url,original_url,url,thumbnail,thumbnails})j",
            "--print", "after_move:" + Done + "\t%(playlist_index|0)d\t%(id)s\t%(format_id)s\t%(filepath)s",
            "--progress-template", "download:PMTRANSFER\t%(info.playlist_index|0)d\t%(info.id)s\t%(progress.{downloaded_bytes,total_bytes,total_bytes_estimate,speed,eta})j",
        };
        args.AddRange(BudgetArguments(unit));

        if (unit.IsPlaylist)
        {
            // Each track has its folder under the album's staging: a partial file of one track never meets another track.
            args.AddRange(["--yes-playlist", "--ignore-errors", "-I", string.Join(',', unit.Indexes.Select(i => i.ToString(CultureInfo.InvariantCulture))),
                "-o", Path.Combine(stagingRoot, "%(playlist_index)d", "%(id)s.f%(format_id)s.%(ext)s")]);
        }
        else if (unit.IsSeparateAlbum)
        {
            args.AddRange(["--no-playlist", "--ignore-errors", "-o",
                Path.Combine(stagingRoot, "%(id)s", "%(id)s.f%(format_id)s.%(ext)s")]);
        }
        else
        {
            if (unit.Owner is { Kind: DownloadKind.Link, Link.Type: LinkType.Unknown })
                args.AddRange(["--flat-playlist", "--print", "playlist:PMPLAYLIST\t%(.{entries,title,album,artist,uploader,webpage_url,original_url,url,thumbnail,thumbnails})j"]);
            else
                args.Add("--no-playlist");
            args.AddRange(["-o", Path.Combine(stagingRoot, "%(id)s.f%(format_id)s.%(ext)s")]);
        }

        args.Add("--");
        if (unit.IsSeparateAlbum)
            args.AddRange(unit.Tracks.Select(t => t.CandidateRef ?? t.Url ?? t.TargetRef));
        else
            args.Add(unit.IsPlaylist ? unit.Owner.Url ?? unit.Owner.TargetRef : unit.Tracks[0].CandidateRef ?? unit.Tracks[0].Url ?? unit.Tracks[0].TargetRef);
        return args;
    }

    /// <summary>
    /// The staging folder of one track of a unit.
    /// </summary>
    /// <param name="unit">
    /// The process.
    /// </param>
    /// <param name="stagingRoot">
    /// The staging folder of the unit's owner.
    /// </param>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <returns>
    /// The folder the process writes the track into.
    /// </returns>
    public static string TrackFolder(DownloadUnit unit, string stagingRoot, DownloadJob track)
    {
        if (unit.IsSeparateAlbum && track.Source == Sources.SourceIds.Soulseek)
            return Path.Combine(stagingRoot, track.Id.ToString(CultureInfo.InvariantCulture));
        if (unit.IsSeparateAlbum && track.SourceId is { } id)
            return Path.Combine(stagingRoot, id);
        return unit.IsPlaylist && track.ItemIndex is { } index
            ? Path.Combine(stagingRoot, index.ToString(CultureInfo.InvariantCulture))
            : stagingRoot;
    }

    /// <summary>
    /// Parses one line of the process.
    /// </summary>
    /// <param name="line">
    /// The line.
    /// </param>
    /// <param name="stderr">
    /// Whether the line came from the error stream.
    /// </param>
    /// <param name="owner">
    /// The job owning this process, for link-specific source metadata.
    /// </param>
    /// <returns>
    /// The event, or <see langword="null"/> for a line that says nothing about an item.
    /// </returns>
    public static EngineEvent? Parse(string line, bool stderr = false, DownloadJob? owner = null)
    {
        if (stderr || line.StartsWith("ERROR:", StringComparison.Ordinal))
        {
            // The error of a broken transfer has a carriage return after «ERROR: », and the reader of the output splits it there: the first
            // half says nothing, the second begins with the words of every attempt. Only the last one is an error.
            if (line.StartsWith(BrokenTransfer, StringComparison.Ordinal))
                return line.Contains("Retrying", StringComparison.Ordinal) ? null : ParseError("ERROR: " + line);
            return line.StartsWith("ERROR:", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(line["ERROR:".Length..]) ? ParseError(line) : null;
        }

        if (line.StartsWith("PMMETA\t", StringComparison.Ordinal))
            return LinkOutput.Started(line[7..], owner);

        var parts = line.Split('\t');
        switch (parts[0])
        {
            case "PMTRANSFER" when parts.Length == 4:
                // The Python encoder emits bare NaN for unavailable measurements. Only numeric values are printed here.
                using (var doc = System.Text.Json.JsonDocument.Parse(parts[3].Replace("NaN", "null", StringComparison.Ordinal)))
                {
                    var p = doc.RootElement;
                    return new ItemProgress((long?)p.Number("downloaded_bytes") ?? 0, (long?)(p.Number("total_bytes") ?? p.Number("total_bytes_estimate")),
                        (long?)p.Number("speed"), p.Number("eta") is { } seconds ? TimeSpan.FromSeconds(seconds) : null)
                    { Index = Index(parts[1]), SourceId = Id(parts[2]) };
                }
            case Done when parts.Length >= 5:
                return new ItemFinished(string.Join('\t', parts[4..]), Id(parts[3]))
                {
                    Index = Index(parts[1]),
                    SourceId = Id(parts[2]),
                };
            default:
                return null;
        }
    }

    internal const string RateLimited = "http_429";

    private const string BotCheck = "bot_check";

    /// <summary>
    /// Tells whether an error means that the source wants fewer requests, whatever is asked for.
    /// </summary>
    internal static bool IsRateLimit(string? code) => code is RateLimited or BotCheck;

    /// <summary>
    /// Reads how long the source asked to wait, from the line the process prints for an answer with <c>Retry-After</c>.
    /// </summary>
    internal static TimeSpan? RetryAfter(string line) => line.StartsWith(ExtractorResultHosts.RetryAfter, StringComparison.Ordinal)
        && long.TryParse(line[ExtractorResultHosts.RetryAfter.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(Math.Min(seconds, (long)LongestRetry.TotalSeconds)) : null;

    // How yt-dlp begins the line about a transfer that broke.
    private const string BrokenTransfer = "[download] Got error:";

    // A broken header must not hold the requests back for ever.
    private static readonly TimeSpan LongestRetry = TimeSpan.FromDays(30);

    /// <summary>
    /// Classifies an error message of the extractor.
    /// </summary>
    /// <param name="message">
    /// The message, for example «ERROR: [youtube] abc: Private video».
    /// </param>
    /// <returns>
    /// The class and a short code.
    /// </returns>
    public static (EngineError Error, string Code) Classify(string message)
    {
        static bool Has(string text, string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);

        if (Has(message, "no impersonate target") || Has(message, "Unsupported URL") || Has(message, "no video formats found") && Has(message, "[generic]"))
            return (EngineError.Unsupported, "unsupported");
        if (Has(message, "live event will begin") || Has(message, "Premieres in"))
            return (EngineError.Live, "is_upcoming");
        if (Has(message, "Requested format is not available") || Has(message, "No video formats found"))
            return (EngineError.FormatUnsupported, "format");
        if (Has(message, "Sign in to confirm your age") || Has(message, "age-restricted"))
            return (EngineError.AgeRestricted, "age");
        if (Has(message, "Join this channel") || Has(message, "channel's members") || Has(message, "members-only"))
            return (EngineError.Protected, "members");
        if (Has(message, "HTTP Error 451") || Has(message, "available in your country") || Has(message, "geo restrict")
            || Has(message, "blocked it in your country"))
            return (EngineError.RegionRestricted, "region");
        if (Has(message, "JS challenge") || Has(message, "challenge solving failed"))
            return (EngineError.ExtractorBroken, "js");
        if (Has(message, "DRM"))
        {
            return (EngineError.Protected, "drm");
        }

        if (Has(message, "No space left") || Has(message, "Errno 28"))
        {
            return (EngineError.InsufficientStorage, "enospc");
        }

        if (Has(message, "confirm you") && Has(message, "not a bot"))
            return (EngineError.Blocked, BotCheck);

        if (Has(message, "requires authentication") || Has(message, "login required") || Has(message, "Use --cookies"))
        {
            return (EngineError.SignInRequired, "sign_in");
        }

        if (Has(message, "Private video") || Has(message, "Video unavailable") || Has(message, "has been removed")
            || Has(message, "This video is not available") || Has(message, "account associated") || Has(message, "HTTP Error 404")
            || Has(message, "does not exist"))
        {
            return (EngineError.Unavailable, "unavailable");
        }

        if (Has(message, "HTTP Error 403"))
        {
            return (EngineError.ExpiredLink, "http_403");
        }

        if (Has(message, "Unable to extract") || Has(message, "Signature extraction failed") || Has(message, "nsig extraction failed")
            || Has(message, "please report this issue"))
        {
            return (EngineError.ExtractorBroken, "extractor");
        }

        if (Has(message, "HTTP Error 429"))
            return (EngineError.Transient, RateLimited);
        if (Has(message, "HTTP Error 5"))
            return (EngineError.Transient, "http_retry");
        if (Has(message, "timed out") || Has(message, "Connection reset") || Has(message, "Temporary failure in name resolution")
            || Has(message, "Connection refused") || Has(message, "No route to host") || Has(message, "Name or service not known")
            || Has(message, "Network is unreachable") || Has(message, "Failed to resolve") || Has(message, "Remote end closed"))
        {
            return (EngineError.Transient, "connection");
        }
        // «Got error» is how a transfer ends once its own retries are spent, whatever broke the connection.
        if (Has(message, "Unable to download") || Has(message, BrokenTransfer) || Has(message, "more expected"))
            return (EngineError.Transient, "network");

        return (EngineError.Unavailable, "unknown");
    }

    /// <summary>
    /// The quality label of a format: codec and bitrate.
    /// </summary>
    /// <param name="codec">
    /// The <c>acodec</c> of the format.
    /// </param>
    /// <param name="bitrate">
    /// The <c>abr</c> in kbit/s.
    /// </param>
    /// <returns>
    /// «Opus 160», «AAC 128», or <see langword="null"/> when the codec is unknown.
    /// </returns>
    public static string? QualityLabel(string? codec, long? bitrate)
    {
        var name = codec?.ToLowerInvariant() switch
        {
            null or "" or "none" or "na" => null,
            var c when c.StartsWith("opus", StringComparison.Ordinal) => "Opus",
            var c when c.StartsWith("mp4a", StringComparison.Ordinal) || c.StartsWith("aac", StringComparison.Ordinal) => "AAC",
            var c when c.StartsWith("mp3", StringComparison.Ordinal) => "MP3",
            var c when c.StartsWith("vorbis", StringComparison.Ordinal) => "Vorbis",
            var c when c.StartsWith("flac", StringComparison.Ordinal) => "FLAC",
            var c => c.ToUpperInvariant(),
        };
        if (name is null)
        {
            return null;
        }

        return bitrate is > 0 && name != "FLAC" ? name + " " + bitrate.Value.ToString(CultureInfo.InvariantCulture) : name;
    }

    private static ItemFailed ParseError(string line)
    {
        // «ERROR: [youtube] <id>: message»: the ID ties the error of one item of an album to its track.
        string? id = null;
        var close = line.IndexOf("] ", StringComparison.Ordinal);
        if (close > 0)
        {
            var rest = line[(close + 2)..];
            var colon = rest.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0 && !rest[..colon].Contains(' ', StringComparison.Ordinal))
            {
                id = rest[..colon];
            }
        }

        // The ID is no part of the message: its letters may spell «DRM».
        var message = id is null ? line["ERROR:".Length..].Trim() : line[(close + 2 + id.Length + 2)..];
        var (error, code) = Classify(id is null ? line : line[..(close + 2)] + message);
        if (code == "unknown")
        {
            var safe = Diagnostics.LogRedactor.PathsAndNames(Diagnostics.LogRedactor.Secrets(message));
            code += "\n" + safe[..Math.Min(safe.Length, 400)];
        }
        return new ItemFailed(error, code) { SourceId = id };
    }

    private static int? Index(string text)
    {
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null;
    }

    private static string? Id(string text)
    {
        return text is "" or "NA" or "None" ? null : text;
    }


}
