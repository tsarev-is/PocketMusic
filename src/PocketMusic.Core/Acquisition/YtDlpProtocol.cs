using System.Globalization;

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
public sealed record ItemStarted(string FormatId, string Extension, long? Size, long? DurationMs, string? Quality) : EngineEvent;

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
public sealed record ItemFailed(EngineError Error, string Code) : EngineEvent;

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
}

/// <summary>
/// The command line of a download process and the parsing of its output: progress and results
/// carry <c>playlist_index</c> and <c>id</c>, so one process of an album updates the right track job.
/// </summary>
public static class YtDlpProtocol
{
    /// <summary>
    /// The format order of M2 when a job has no format yet: lossy audio the phone decodes, FLAC only when there is nothing else.
    /// Every step names a container the collection takes (MP3, MP4, Ogg, WebM, FLAC), so a file that passes the decoder check
    /// is never refused by the publication (a WAV or a Matroska file would be).
    /// </summary>
    public const string DefaultFormat =
        "bestaudio[acodec=opus][ext=webm]/bestaudio[acodec=opus][ext=ogg]/bestaudio[acodec=opus][ext=opus]"
        + "/bestaudio[ext=m4a][acodec!=ec-3][acodec!=ac-3]/bestaudio[acodec=mp3][ext=mp3]"
        + "/bestaudio[ext=webm]/bestaudio[ext=ogg]/bestaudio[ext=mp3]/bestaudio[ext=flac]";

    private const string Started = "PMSTART";
    private const string Progress = "PMPROG";
    private const string Done = "PMDONE";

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
        var format = FormatOf(unit);
        var args = new List<string>
        {
            "--newline", "--progress", "--color", "never", "--continue", "--no-overwrites", "--no-mtime",
            "-f", format,
            "--print", "before_dl:" + Started + "\t%(playlist_index|0)d\t%(id)s\t%(format_id)s\t%(ext)s\t%(filesize,filesize_approx|0)d\t%(duration|0)d\t%(acodec)s\t%(abr|0)d",
            "--print", "after_move:" + Done + "\t%(playlist_index|0)d\t%(id)s\t%(format_id)s\t%(filepath)s",
            "--progress-template", "download:" + Progress
                + "\t%(info.playlist_index|0)d\t%(info.id)s\t%(progress.downloaded_bytes|0)d\t%(progress.total_bytes,progress.total_bytes_estimate|0)d\t%(progress.speed|0)d\t%(progress.eta|0)d",
        };
        if (unit.IsPlaylist)
        {
            // Each track has its folder under the album's staging: a partial file of one track never meets another track.
            args.AddRange(["--yes-playlist", "--ignore-errors", "-I", string.Join(',', unit.Indexes.Select(i => i.ToString(CultureInfo.InvariantCulture))),
                "-o", Path.Combine(stagingRoot, "%(playlist_index)d", "%(id)s.f%(format_id)s.%(ext)s")]);
        }
        else
        {
            args.AddRange(["--no-playlist", "-o", Path.Combine(stagingRoot, "%(id)s.f%(format_id)s.%(ext)s")]);
        }

        args.Add("--");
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
    /// <returns>
    /// The event, or <see langword="null"/> for a line that says nothing about an item.
    /// </returns>
    public static EngineEvent? Parse(string line, bool stderr = false)
    {
        if (stderr || line.StartsWith("ERROR:", StringComparison.Ordinal))
        {
            return line.StartsWith("ERROR:", StringComparison.Ordinal) ? ParseError(line) : null;
        }

        var parts = line.Split('\t');
        switch (parts[0])
        {
            case Started when parts.Length >= 9:
                return new ItemStarted(parts[3], parts[4], Positive(parts[5]), Positive(parts[6]) * 1000,
                    QualityLabel(parts[7], Positive(parts[8])))
                {
                    Index = Index(parts[1]),
                    SourceId = Id(parts[2]),
                };
            case Progress when parts.Length >= 7:
                return new ItemProgress(Positive(parts[3]) ?? 0, Positive(parts[4]), Positive(parts[5]),
                    Positive(parts[6]) is { } eta ? TimeSpan.FromSeconds(eta) : null)
                {
                    Index = Index(parts[1]),
                    SourceId = Id(parts[2]),
                };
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

        if (Has(message, "DRM"))
        {
            return (EngineError.Protected, "drm");
        }

        if (Has(message, "No space left") || Has(message, "Errno 28"))
        {
            return (EngineError.InsufficientStorage, "enospc");
        }

        if (Has(message, "Sign in to confirm your age") || Has(message, "members-only") || Has(message, "Join this channel")
            || Has(message, "requires authentication") || Has(message, "login required") || Has(message, "Use --cookies"))
        {
            return (EngineError.SignInRequired, "sign_in");
        }

        if (Has(message, "Private video") || Has(message, "Video unavailable") || Has(message, "has been removed")
            || Has(message, "This video is not available") || Has(message, "account associated") || Has(message, "HTTP Error 404")
            || Has(message, "does not exist"))
        {
            return (EngineError.Unavailable, "unavailable");
        }

        if (Has(message, "not available in your country") || Has(message, "geo restrict") || Has(message, "blocked it in your country")
            || Has(message, "confirm you") && Has(message, "not a bot"))
        {
            return (EngineError.Blocked, "blocked");
        }

        if (Has(message, "HTTP Error 403"))
        {
            return (EngineError.ExpiredLink, "http_403");
        }

        if (Has(message, "Unable to extract") || Has(message, "Signature extraction failed") || Has(message, "nsig extraction failed")
            || Has(message, "Unsupported URL") || Has(message, "please report this issue") || Has(message, "Requested format is not available"))
        {
            return (EngineError.ExtractorBroken, "extractor");
        }

        if (Has(message, "timed out") || Has(message, "Connection reset") || Has(message, "Temporary failure in name resolution")
            || Has(message, "Unable to download") || Has(message, "HTTP Error 429") || Has(message, "HTTP Error 5")
            || Has(message, "Network is unreachable") || Has(message, "Failed to resolve") || Has(message, "Remote end closed"))
        {
            return (EngineError.Transient, "network");
        }

        return (EngineError.Other, "other");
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

    private static string FormatOf(DownloadUnit unit)
    {
        // A format chosen before is tried first, so that the partial file continues; when it is gone, the order of M2 picks another
        // one and the file starts again under another name.
        var known = unit.Tracks.Select(t => t.FormatId).Where(f => f is { Length: > 0 }).Distinct().ToList();
        return known.Count == 1 && !unit.IsPlaylist ? known[0] + "/" + DefaultFormat : DefaultFormat;
    }

    private static ItemFailed ParseError(string line)
    {
        var (error, code) = Classify(line);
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

    private static long? Positive(string text)
    {
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0 ? (long)value : null;
    }
}
