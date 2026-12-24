using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.DataSafety.Publishing;

/// <summary>
/// Where a published file comes from (<c>publish_job.kind</c>).
/// </summary>
public enum PublishKind
{
    /// <summary>
    /// The system «Поделиться».
    /// </summary>
    Share,

    /// <summary>
    /// «Добавить файлы».
    /// </summary>
    Picker,

    /// <summary>
    /// A file of <c>Inbox/</c>.
    /// </summary>
    Inbox,

    /// <summary>
    /// A file of a folder found on the phone, moved into the collection.
    /// </summary>
    Move,

    /// <summary>
    /// A file of a folder found on the phone, copied into the collection.
    /// </summary>
    Copy,

    /// <summary>
    /// A file downloaded by the app.
    /// </summary>
    Download,
}

/// <summary>
/// State of a publication job (<c>publish_job.state</c>).
/// </summary>
public enum PublishState
{
    /// <summary>
    /// The path is reserved and <c>.part</c> is being written.
    /// </summary>
    Copying,

    /// <summary>
    /// <c>.part</c> is complete and its hash is recorded.
    /// </summary>
    Copied,

    /// <summary>
    /// <c>.part</c> got the final name; the track is not in the library yet.
    /// </summary>
    Renamed,

    /// <summary>
    /// The track is in the library.
    /// </summary>
    Published,

    /// <summary>
    /// The publication ended with <see cref="PublishJob.ErrorCode"/>.
    /// </summary>
    Failed,
}

/// <summary>
/// Error codes of a publication (<c>publish_job.error_code</c>).
/// </summary>
public static class PublishCodes
{
    /// <summary>
    /// Not enough free space: «Не хватает места».
    /// </summary>
    public const string NoSpace = "no_space";

    /// <summary>
    /// The file could not be written or read.
    /// </summary>
    public const string IoError = "io_error";

    /// <summary>
    /// Neither a copy nor the source is left: «Файл потерян при импорте».
    /// </summary>
    public const string Lost = "lost";

    /// <summary>
    /// The source changed while it was copied; it waits for quiet again.
    /// </summary>
    public const string SourceChanged = "source_changed";

    /// <summary>
    /// The track is published but the source could not be removed.
    /// </summary>
    public const string SourceNotRemoved = "source_not_removed";

    /// <summary>
    /// The format is not supported.
    /// </summary>
    public const string Unsupported = "unsupported";

    /// <summary>
    /// The app closed while a staged copy was decoded: the copy is held back and kept until the owner retries it.
    /// </summary>
    public const string Interrupted = "app_exited";

    /// <summary>
    /// The file could not be read as audio.
    /// </summary>
    public const string Unreadable = "unreadable";
}

/// <summary>
/// One row of the publication journal.
/// </summary>
/// <param name="Id">
/// Job ID.
/// </param>
/// <param name="Kind">
/// Where the file comes from.
/// </param>
/// <param name="SourcePath">
/// Source file: the staging copy or a file on shared storage.
/// </param>
/// <param name="SourceSha256">
/// SHA-256 of the source, taken when the job was accepted.
/// </param>
/// <param name="SourceSize">
/// Size of the source.
/// </param>
/// <param name="SourceMtimeMs">
/// Modification time of the source when the job was accepted.
/// </param>
/// <param name="Staging">
/// Whether the source is the app's private staging copy.
/// </param>
/// <param name="RemoveSourceAfterPublish">
/// Whether the source is removed after <see cref="PublishState.Published"/>.
/// </param>
/// <param name="TargetPath">
/// Reserved final path in <c>Library/</c>.
/// </param>
/// <param name="PartSha256">
/// Hash of <c>.part</c> recorded in <see cref="PublishState.Copied"/>.
/// </param>
/// <param name="State">
/// Current state.
/// </param>
/// <param name="ErrorCode">
/// Error of a failed job.
/// </param>
/// <param name="MediaScanned">
/// Whether the system media index was told about the file.
/// </param>
/// <param name="Cleaned">
/// Whether staging and the moved source are dealt with.
/// </param>
/// <param name="FileId">
/// <c>file.id</c> of the published file.
/// </param>
/// <param name="ProvenanceSourceId">
/// Identifier of the origin (for downloads).
/// </param>
/// <param name="ProvenanceUrl">
/// Address of the origin (for downloads).
/// </param>
public sealed record PublishJob(
    long Id,
    PublishKind Kind,
    string SourcePath,
    string SourceSha256,
    long SourceSize,
    long? SourceMtimeMs,
    bool Staging,
    bool RemoveSourceAfterPublish,
    string TargetPath,
    string? PartSha256,
    PublishState State,
    string? ErrorCode,
    bool MediaScanned,
    bool Cleaned,
    long? FileId,
    string? ProvenanceSourceId,
    string? ProvenanceUrl)
{
    /// <summary>
    /// Tags of the origin used where the file has none.
    /// </summary>
    public TagHints? Hints { get; init; }

    internal long? EditionTrackId { get; init; }

    /// <summary>
    /// The tracks of the file that left the trash with this publication.
    /// </summary>
    internal IReadOnlyList<long> RestoredTracks { get; init; } = [];

    /// <summary>
    /// What the published file was when this run read it: the stamp and the SHA-256.
    /// </summary>
    internal (FileStamp? Stamp, string Sha256)? Verified { get; init; }
    internal string? AttachedArtworkHash { get; init; }

    internal long? IntoFileId { get; init; }
    internal bool IsOwnTrack { get; init; }

    /// <summary>
    /// Path of the hidden temporary file next to <see cref="TargetPath"/>.
    /// </summary>
    public string PartPath => PartPathOf(TargetPath);

    /// <summary>
    /// Path of the hidden temporary file of a final path: <c>.&lt;name&gt;.pocketmusic.part</c> in the same folder; the marker tells it from a <c>.part</c> of another program.
    /// </summary>
    /// <param name="targetPath">
    /// Final absolute path.
    /// </param>
    /// <returns>
    /// The path of <c>.part</c>.
    /// </returns>
    public static string PartPathOf(string targetPath)
    {
        return Path.Combine(Path.GetDirectoryName(targetPath) ?? "", "." + Path.GetFileName(targetPath) + ".pocketmusic.part");
    }

    internal ProvenanceSource ProvenanceSource => Kind switch
    {
        PublishKind.Share => ProvenanceSource.Share,
        PublishKind.Picker => ProvenanceSource.Picker,
        PublishKind.Inbox => ProvenanceSource.Inbox,
        PublishKind.Move => ProvenanceSource.FolderMove,
        PublishKind.Copy => ProvenanceSource.FolderCopy,
        _ => ProvenanceSource.Download,
    };
}

/// <summary>
/// A file to publish.
/// </summary>
/// <param name="Kind">
/// Where the file comes from.
/// </param>
/// <param name="SourcePath">
/// Absolute path of the file (the staging copy for <see cref="Staging"/>).
/// </param>
/// <param name="Staging">
/// Whether <paramref name="SourcePath"/> is a staging copy that is deleted after the publication.
/// </param>
/// <param name="RemoveSourceAfterPublish">
/// Whether the source file is removed after the publication (a move).
/// </param>
/// <param name="LinkToTrackId">
/// A track that must also be linked to the file when the content is already in the collection.
/// </param>
/// <param name="ProvenanceSourceId">
/// Identifier of the origin (for downloads).
/// </param>
/// <param name="ProvenanceUrl">
/// Address of the origin (for downloads).
/// </param>
/// <param name="ExpectedStamp">
/// The size and time the file had when it was last seen quiet; a file that differs when the worker takes it has changed again.
/// </param>
/// <param name="BatchPeers">
/// Tag facts of the other files that come with this one (an import batch) and are not published yet: the rule «Сборник без
/// признака» decides the folder over all of them together with the library.
/// </param>
/// <param name="Hints">
/// Tags of the origin (a download) used where the file has none; they survive a crash with the journal row.
/// </param>
public sealed record PublishRequest(
    PublishKind Kind,
    string SourcePath,
    bool Staging = false,
    bool RemoveSourceAfterPublish = false,
    long? LinkToTrackId = null,
    string? ProvenanceSourceId = null,
    string? ProvenanceUrl = null,
    FileStamp? ExpectedStamp = null,
    IReadOnlyList<TagFacts>? BatchPeers = null,
    TagHints? Hints = null)
{
    /// <summary>
    /// The lost file whose place this one takes: the tracks of that file have this one from now on.
    /// </summary>
    internal long? IntoFileId { get; init; }

    /// <summary>
    /// Whether the file is known to be another song than any in the library, whatever its names say.
    /// </summary>
    internal bool IsOwnTrack { get; init; }
}

/// <summary>
/// Tags the origin of a file knows (the title, artist and album of a download), used where the file itself has none.
/// </summary>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="Album">
/// The album.
/// </param>
/// <param name="TrackNumber">
/// The number of the track in its album.
/// </param>
public sealed record TagHints(string? Title, string? Artist, string? Album, int? TrackNumber, int? Year = null, string? AlbumArtist = null)
{
    public PocketMusic.Core.Metadata.Enrichment.TagEdit? Edition { get; init; }

    internal PocketMusic.Core.Metadata.CoverArt.CoverSource? Cover { get; init; }
    internal string? ReleaseSourceKey { get; init; }

    /// <summary>
    /// Gets the key the album of the file is found by. A song downloaded alone is an album of its own, but only under its own name: when its
    /// file names an album, the song belongs to that one, together with the other songs of it.
    /// </summary>
    /// <param name="tags">
    /// The tags of the file.
    /// </param>
    /// <returns>
    /// The key of the source, or <see cref="NamedAlbumKey"/>.
    /// </returns>
    internal string? ReleaseKeyFor(TagSnapshot tags) =>
        ReleaseSourceKey?.StartsWith(SongKey, StringComparison.Ordinal) == true && Album is not null && !string.IsNullOrWhiteSpace(tags.Album)
            && NameNormalizer.Normalize(tags.Album) != NameNormalizer.Normalize(Album) ? NamedAlbumKey : ReleaseSourceKey;

    /// <summary>
    /// The beginning of the key of a song that is downloaded alone.
    /// </summary>
    internal const string SongKey = "track:";

    /// <summary>
    /// Stands for a key where only the tags of the file name the album: it is looked up by its name, but never among the songs that are
    /// albums of their own. It is not stored.
    /// </summary>
    internal const string NamedAlbumKey = "tags";

    /// <summary>
    /// Stands between the artists in <see cref="Artist"/> when the source names them separately.
    /// </summary>
    internal const char ArtistSeparator = '\u001f';

    internal static string JoinArtists(IReadOnlyList<string> artists) => string.Join(", ", artists);

    /// <summary>
    /// Fills the empty fields of <paramref name="tags"/> from the hints.
    /// </summary>
    /// <param name="tags">
    /// Tags read from the file.
    /// </param>
    /// <returns>
    /// The tags with the gaps filled.
    /// </returns>
    public TagSnapshot Fill(TagSnapshot tags) => Apply(tags, preferSource: false);

    internal TagSnapshot Apply(TagSnapshot tags, bool preferSource)
    {
        if (Edition is not null)
            return Edition.ApplyTo(tags);

        // The source may name several artists; the file gets them written together.
        IReadOnlyList<string> artists = Artist?.Split(ArtistSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        var written = JoinArtists(artists);
        var ofSource = (preferSource || tags.Artists.Count == 0) && artists.Count > 0;
        return tags with
        {
            Title = (preferSource || string.IsNullOrWhiteSpace(tags.Title)) && !string.IsNullOrWhiteSpace(Title) ? Title : tags.Title,
            Artists = ofSource ? [written] : tags.Artists,
            CreditedArtists = ofSource || tags.Artists.Count == 1 && tags.CreditedArtists.Count == 0 && NameNormalizer.Normalize(tags.Artists[0]) == NameNormalizer.Normalize(written)
                ? artists.Count > 1 ? artists.Select(name => new CreditedArtist(name)).ToList() : [] : tags.CreditedArtists,
            Album = (preferSource || string.IsNullOrWhiteSpace(tags.Album)) && !string.IsNullOrWhiteSpace(Album) ? Album : tags.Album,
            TrackNumber = preferSource ? TrackNumber ?? tags.TrackNumber : tags.TrackNumber ?? TrackNumber,
            Date = tags.Date ?? (Year is > 0 and <= 9999 ? Year.Value.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) : null),
            Year = tags.Year ?? Year,
            AlbumArtist = tags.AlbumArtist ?? AlbumArtist,
        };
    }
}

/// <summary>
/// How a publication ended.
/// </summary>
public enum PublishOutcome
{
    /// <summary>
    /// The file is in the collection and its track is in the library.
    /// </summary>
    Published,

    /// <summary>
    /// The same bytes were already published; no second file was written.
    /// </summary>
    Duplicate,

    /// <summary>
    /// The publication failed; see <see cref="PublishResult.ErrorCode"/>.
    /// </summary>
    Failed,

    /// <summary>
    /// The source changed while it was copied: nothing was published, the source waits for quiet again.
    /// </summary>
    SourceChanged,

    /// <summary>
    /// A replacement candidate waits in «Нужна проверка» for the owner's decision; <see cref="PublishResult.ErrorCode"/> holds
    /// the conflict (<see cref="FileSwapService.IsrcConflict"/>, <see cref="FileSwapService.RecordingConflict"/>) or nothing
    /// when the comparison was only not certain. Nothing is switched yet, and nothing failed.
    /// </summary>
    AwaitingReview,

    /// <summary>
    /// The copy check found that a replacement candidate is another recording: nothing is switched, and nothing failed.
    /// </summary>
    Rejected,
}

/// <summary>
/// Result of one publication.
/// </summary>
/// <param name="Outcome">
/// How it ended.
/// </param>
/// <param name="JobId">
/// Journal row of the job; 0 when the job was not recorded.
/// </param>
/// <param name="ErrorCode">
/// <see cref="PublishCodes"/> value of a failure.
/// </param>
/// <param name="TargetPath">
/// Final path of the file.
/// </param>
/// <param name="TrackId">
/// The track of the file.
/// </param>
/// <param name="Warning">
/// <see cref="PublishCodes.SourceNotRemoved"/> when the track is published but the source stays.
/// </param>
public sealed record PublishResult(
    PublishOutcome Outcome,
    long JobId = 0,
    string? ErrorCode = null,
    string? TargetPath = null,
    long? TrackId = null,
    string? Warning = null)
{
    /// <summary>
    /// Whether the track is in the library.
    /// </summary>
    public bool IsSuccess => Outcome is PublishOutcome.Published or PublishOutcome.Duplicate;

    /// <summary>
    /// What the file in the library was when the publication read it: the stamp and the SHA-256.
    /// </summary>
    internal (FileStamp? Stamp, string Sha256)? Verified { get; init; }
}

/// <summary>
/// Accepts files for publication.
/// </summary>
public interface IPublishRequests
{
    /// <summary>
    /// Publishes a file; completes when the publication has ended.
    /// </summary>
    /// <param name="request">
    /// The file.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the wait in the queue.
    /// </param>
    /// <returns>
    /// The result of the publication.
    /// </returns>
    Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken cancellationToken = default);
}
