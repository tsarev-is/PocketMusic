using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Sources.Links;
using PocketMusic.Core.Sources.Soulseek;

namespace PocketMusic.Core.Sharing;

/// <summary>
/// Why a track cannot be shared now.
/// </summary>
public enum TrackShareBlock
{
    /// <summary>
    /// It can.
    /// </summary>
    None,

    /// <summary>
    /// The track has no page at a source, and Soulseek is off or nobody is signed in to it.
    /// </summary>
    SoulseekOff,

    /// <summary>
    /// Soulseek is on, but the collection is not shared.
    /// </summary>
    SharingOff,

    /// <summary>
    /// The collection is shared, but the file is not a part of it.
    /// </summary>
    NotInCollection,
}

/// <summary>
/// How another person with this app gets the same copy of a track.
/// </summary>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Artist">
/// The artists, when they are known.
/// </param>
/// <param name="Page">
/// The public page of the copy at its source.
/// </param>
/// <param name="File">
/// The file of this phone, for a track without a page.
/// </param>
/// <param name="Block">
/// Why there is neither.
/// </param>
public sealed record TrackShare(string Title, string? Artist, string? Page, SoulseekLink? File, TrackShareBlock Block);

/// <summary>
/// Finds how a track can be given to another person: by the page it was downloaded from, or by Soulseek when the collection is shared there.
/// </summary>
/// <param name="writer">
/// The library.
/// </param>
/// <param name="network">
/// The tracks outside the collection.
/// </param>
/// <param name="soulseek">
/// The Soulseek client.
/// </param>
public sealed class TrackSharing(LibraryDbWriter writer, NetworkTrackStore network, SoulseekSession? soulseek = null)
{
    private sealed record Row(string Title, string? Artist, string? Album, long? DurationMs, string? Reference, string? Url, string? BandId, string? ReleaseId);

    /// <summary>
    /// Reads what there is to share of a track.
    /// </summary>
    /// <param name="trackId">
    /// The track of the collection, or the negative number of one outside it.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The answer; <see langword="null"/> for a track that is gone.
    /// </returns>
    public async Task<TrackShare?> ReadAsync(long trackId, CancellationToken cancellationToken = default)
    {
        if (NetworkTrackIds.IsNetwork(trackId))
        {
            if ((await network.ReadAsync([trackId], cancellationToken).ConfigureAwait(false)).FirstOrDefault() is not { } track)
                return null;
            if (track.OwnedTrackId is { } owned)
                return await ReadAsync(owned, cancellationToken).ConfigureAwait(false);
            var copy = NetworkTrackTable.CopyOf(track).Raw;
            var address = SharedPages.Of(copy.Source, copy.Id, copy.PageUrl ?? copy.Url, copy.ArtistId, copy.AlbumId);
            return new(track.Title, track.Artist, address, null, address is null ? TrackShareBlock.NotInCollection : TrackShareBlock.None);
        }

        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (await writer.Database.ReadAsync(c => c.Query("""
                SELECT coalesce(t.title_override, rec.title),
                    (SELECT group_concat(name, ', ') FROM (
                        SELECT a.name FROM recording_artist ra JOIN artist a ON a.id=ra.artist_id
                        WHERE ra.recording_id=t.recording_id AND a.kind<>'unknown' ORDER BY ra.position)),
                    rel.title, coalesce(f.duration_ms, rec.duration_ms), p.source_id, p.url,
                    coalesce(CASE WHEN json_valid(p.verification_json) THEN json_extract(p.verification_json, '$.bandId') END,
                        (SELECT json_extract(j.link_json, '$.bandId') FROM download_job j
                         WHERE j.source='Bandcamp' AND p.source_id='Bandcamp:' || j.source_id AND json_valid(j.link_json)
                           AND json_extract(j.link_json, '$.bandId') IS NOT NULL LIMIT 1)),
                    CASE WHEN json_valid(p.verification_json) THEN json_extract(p.verification_json, '$.releaseId') END
                FROM track t
                JOIN recording rec ON rec.id=t.recording_id
                LEFT JOIN release rel ON rel.id=t.release_id
                LEFT JOIN v_track_playable_file pf ON pf.track_id=t.id
                LEFT JOIN file f ON f.id=pf.file_id
                LEFT JOIN provenance p ON p.id=(SELECT pr.id FROM provenance pr WHERE pr.file_id=f.id AND pr.source='download'
                    ORDER BY pr.fetched_at DESC, pr.id DESC LIMIT 1)
                WHERE t.id=@t
                """, r => new Row(r.GetString(0), r.GetStringOrNull(1), r.GetStringOrNull(2), r.GetInt64OrNull(3), r.GetStringOrNull(4), r.GetStringOrNull(5),
                    r.GetStringOrNull(6), r.GetStringOrNull(7)), ("@t", trackId)).FirstOrDefault(), cancellationToken).ConfigureAwait(false) is not { } row)
            return null;

        var split = row.Reference?.IndexOf(':', StringComparison.Ordinal) ?? -1;
        if (split > 0 && SharedPages.Of(row.Reference![..split], row.Reference[(split + 1)..], row.Url, row.BandId, row.ReleaseId) is { } page)
            return new(row.Title, row.Artist, page, null, TrackShareBlock.None);

        if (soulseek is not null)
            await soulseek.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (soulseek is not { CanUse: true, Preferences.Name: { } user })
            return new(row.Title, row.Artist, null, null, TrackShareBlock.SoulseekOff);
        if (!soulseek.Preferences.Share)
            return new(row.Title, row.Artist, null, null, TrackShareBlock.SharingOff);

        var link = await soulseek.SharedFileAsync(trackId, cancellationToken).ConfigureAwait(false) is { } file
            ? SoulseekLink.Parse(new SoulseekLink(user, file.VirtualPath, file.Size,
                // The message drops the addresses the names hold, and the link must not carry them either.
                SharedTrackText.Line(row.Title), SharedTrackText.Line(row.Artist), SharedTrackText.Line(row.Album), row.DurationMs).Address) : null;
        return new(row.Title, row.Artist, null, link, link is null ? TrackShareBlock.NotInCollection : TrackShareBlock.None);
    }
}
