using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Sources.Telegram;

/// <summary>
/// How one file of an archive was published.
/// </summary>
/// <param name="Name">
/// The name of the entry in the archive.
/// </param>
/// <param name="TrackId">
/// The track, or <see langword="null"/> when the file was not published.
/// </param>
/// <param name="PublishJobId">
/// The publication, for the provenance of the file.
/// </param>
/// <param name="ErrorCode">
/// Why the file was not published.
/// </param>
public sealed record TelegramArchiveFile(string Name, long? TrackId, long? PublishJobId, string? ErrorCode);

/// <summary>
/// How the import of an archive from a channel ended.
/// </summary>
/// <param name="TrackIds">
/// The tracks of the album, in the order of the archive.
/// </param>
/// <param name="Rejection">
/// Why nothing was imported (an <see cref="ImportReasons"/> value); <see langword="null"/> when the album was imported.
/// </param>
/// <param name="NoSpace">
/// Whether the collection ran out of space while publishing.
/// </param>
public sealed record TelegramArchiveResult(IReadOnlyList<long> TrackIds, string? Rejection, bool NoSpace = false)
{
    /// <summary>
    /// The code of an archive whose audio was published only in part.
    /// </summary>
    public const string Partial = "archive_partial";

    /// <summary>
    /// Every audio file of the archive with its outcome.
    /// </summary>
    public IReadOnlyList<TelegramArchiveFile> Files { get; init; } = [];

    /// <summary>
    /// Whether the whole album was imported.
    /// </summary>
    public bool Imported => Rejection is null && !NoSpace && TrackIds.Count > 0;
}

/// <summary>
/// Imports a ZIP archive downloaded from a channel as one album through the same safe ZIP unpacking as an archive from «Поделиться»
/// (the limits and the cover of the archive of file import); the provenance of every file is the channel and the message.
/// An archive that is damaged, encrypted, over the limits or holds an entry with an unsafe path is refused as a whole: nothing appears
/// in the library. The files are prepared as one album before the first one is published: the album and the album artist the files
/// share (or the name of the archive) fill the files that lack them, and the files go as one batch for the compilation rule.
/// </summary>
public sealed class TelegramArchive(ZipExtractor zip, IPublishRequests publish, AlbumCoverPublisher? covers, ILogger<TelegramArchive> logger,
    TagReader? tags = null)
{
    /// <summary>
    /// Unpacks the archive and publishes its audio, then the cover of the archive.
    /// </summary>
    /// <param name="archive">
    /// The downloaded archive in staging.
    /// </param>
    /// <param name="folder">
    /// The staging folder of the job; the archive is unpacked under it.
    /// </param>
    /// <param name="provenanceId">
    /// <c>Telegram:c123/45</c>.
    /// </param>
    /// <param name="url">
    /// The address of the message.
    /// </param>
    /// <param name="token">
    /// Cancels the unpacking.
    /// </param>
    /// <param name="name">
    /// The name of the archive in the message, the album of files that name none.
    /// </param>
    /// <returns>
    /// The tracks, or why the archive was refused.
    /// </returns>
    public async Task<TelegramArchiveResult> ImportAsync(string archive, string folder, string? provenanceId, string? url, CancellationToken token,
        string? name = null)
    {
        var target = Path.Combine(folder, "unpacked");
        var result = zip.Extract(archive, target, token);
        if (!result.IsSuccess)
            return new([], result.FailureReason);
        if (result.Entries.FirstOrDefault(entry => entry.Reason == ImportReasons.UnsafePath) is { } unsafeEntry)
        {
            logger.LogWarning("{Code} A Telegram archive with an unsafe entry is refused.", unsafeEntry.Reason);
            return new([], ImportReasons.UnsafePath);
        }

        var audio = result.Entries.Where(entry => entry is { Kind: ImportKind.Audio, State: ImportItemState.Staged, Path: not null }).ToList();
        if (audio.Count == 0)
            return new([], ImportReasons.NotAudio);

        var album = Album(audio, name);
        var tracks = new List<long>();
        var files = new List<TelegramArchiveFile>();
        for (var i = 0; i < audio.Count; i++)
        {
            var entry = audio[i];
            var published = await publish.PublishAsync(new PublishRequest(PublishKind.Download, entry.Path!, Staging: true,
                ProvenanceSourceId: provenanceId, ProvenanceUrl: url, BatchPeers: album.Facts.Skip(i + 1).ToList(),
                Hints: new TagHints(null, null, album.Name, null, AlbumArtist: album.Artist)), CancellationToken.None).ConfigureAwait(false);
            if (published.Outcome is PublishOutcome.Published or PublishOutcome.Duplicate && published.TrackId is { } track)
            {
                tracks.Add(track);
                files.Add(new(entry.Name, track, published.JobId == 0 ? null : published.JobId, null));
            }
            else
            {
                files.Add(new(entry.Name, null, published.JobId == 0 ? null : published.JobId, published.ErrorCode ?? "publish_failed"));
                if (published.ErrorCode == PublishCodes.NoSpace)
                    return new(tracks, null, NoSpace: true) { Files = files };
                logger.LogInformation("A file of a Telegram archive was not published ({Code}).", published.ErrorCode);
            }
        }

        if (tracks.Count == 0)
            return new([], ImportReasons.Unreadable) { Files = files };
        if (covers is not null)
        {
            var pictures = result.Entries.Where(entry => entry is { Kind: ImportKind.Image, State: ImportItemState.Staged, Path: not null })
                .Select(entry => new CoverCandidate(entry.Name, entry.Path!, entry.Size)).ToList();
            if (pictures.Count > 0)
            {
                try
                {
                    await covers.PublishAsync(pictures, tracks, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    logger.LogWarning("The cover of a Telegram archive could not be published ({ErrorType}).", ex.GetType().Name);
                }
            }
        }
        // A file that was not published leaves the album incomplete: the job does not end as «Готово».
        return new(tracks, files.Any(file => file.TrackId is null) ? TelegramArchiveResult.Partial : null) { Files = files };
    }

    private sealed record AlbumPlan(string? Name, string? Artist, IReadOnlyList<TagFacts> Facts);

    // The album of the archive: the album and album artist most files name, else the name of the archive and the artist all files share.
    private AlbumPlan Album(IReadOnlyList<ZipEntryInfo> audio, string? name)
    {
        var read = audio.Select(entry => (Path: entry.Path!, Tags: Read(entry.Path!))).ToList();
        var album = Most(read.Select(file => file.Tags?.Album)) ??
            (string.IsNullOrWhiteSpace(name) ? null : Path.GetFileNameWithoutExtension(name.Trim()));
        var artists = read.Select(file => file.Tags?.Artists.FirstOrDefault()).ToList();
        var artist = Most(read.Select(file => file.Tags?.AlbumArtist)) ??
            (artists.All(a => !string.IsNullOrWhiteSpace(a)) && artists.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 ? artists[0] : null);
        var hints = new TagHints(null, null, album, null, AlbumArtist: artist);
        var facts = read.Select(file => TagFacts.From(file.Path, hints.Fill(file.Tags ?? TagSnapshot.Empty))).ToList();
        return new(album, artist, facts);
    }

    private TagSnapshot? Read(string path)
    {
        if (tags is null)
            return null;
        try
        {
            var sniff = tags.Sniff(path);
            return sniff.Status == SniffStatus.Supported ? tags.Read(path, sniff, withArtwork: false) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation("The tags of a file of a Telegram archive could not be read ({ErrorType}).", ex.GetType().Name);
            return null;
        }
    }

    private static string? Most(IEnumerable<string?> values) => values
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .GroupBy(value => value!.Trim(), StringComparer.OrdinalIgnoreCase)
        .OrderByDescending(group => group.Count())
        .Select(group => group.Key)
        .FirstOrDefault();
}
