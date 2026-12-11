using System.Text.Json;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Acquisition;

public sealed partial class DownloadJobStore
{
    internal async Task<bool> EnqueueRepairAsync(long fileId, string path, string originalHash,
        Func<DownloadRequest, DownloadRequest> withPreferences, CancellationToken token)
    {
        var target = new DownloadRepairTarget(fileId, originalHash);
        var created = await _writer.ExecuteAsync(c =>
        {
            if (c.Scalar<long>("""
                SELECT EXISTS(SELECT 1 FROM download_job WHERE (target_ref=@target OR substr(target_ref,1,length(@target)+1)=@target||':')
                    AND superseded=0)
                """, ("@target", target.Bytes)) != 0)
                return false;

            var source = c.Query("""
                SELECT t.id, coalesce(t.title_override,r.title), a.name, rel.title, p.source_id, p.url, j.wifi_only,
                    j.link_json, coalesce(fa.target_mbid,j.target_recording_mbid), j.expected_duration_ms, j.format_id
                FROM file f JOIN track_file tf ON tf.file_id=f.id JOIN track t ON t.id=tf.track_id
                JOIN recording r ON r.id=t.recording_id
                LEFT JOIN release rel ON rel.id=t.release_id
                LEFT JOIN artist a ON a.id=(SELECT ra.artist_id FROM recording_artist ra
                    WHERE ra.recording_id=r.id ORDER BY ra.position LIMIT 1)
                JOIN provenance p ON p.file_id=f.id AND p.source='download'
                LEFT JOIN file_analysis fa ON fa.file_id=f.id
                LEFT JOIN download_job j ON j.id=(SELECT d.id FROM download_job d
                    JOIN publish_job pub ON pub.id=d.publish_job_id WHERE pub.file_id=f.id AND d.state='imported'
                    AND (p.source_id IS NULL OR d.source||':'||d.source_id=p.source_id)
                    ORDER BY d.id DESC LIMIT 1)
                WHERE f.id=@file AND f.path=@path AND f.publish_state='published' AND f.container='webm' AND t.state='active' AND tf.is_primary=1
                ORDER BY tf.is_primary DESC, t.id, p.fetched_at DESC, p.id DESC LIMIT 1
                """, r => new
                {
                    TrackId = r.GetInt64(0), Title = r.GetString(1), Artist = r.GetStringOrNull(2), Album = r.GetStringOrNull(3),
                    SourceId = r.GetStringOrNull(4), Url = r.GetStringOrNull(5), WifiOnly = !r.IsDBNull(6) && r.GetBoolean(6),
                    Link = r.GetStringOrNull(7), TargetMbid = r.GetStringOrNull(8),
                    Duration = r.GetInt64OrNull(9), Format = r.GetStringOrNull(10),
                }, ("@file", fileId), ("@path", path)).SingleOrDefault();
            if (source is null) return false;

            var reference = source.SourceId?.Split(':', 2);
            var link = DownloadLinks.Parse(source.Url ?? "");
            var provider = reference is [var name, _] ? name : link?.Source ?? "Link";
            var id = reference is [_, { Length: > 0 } value] ? value : null;
            var url = link?.Url;
            if (provider is "YouTube" or "YouTubeMusic" && id is not null &&
                (link is not { Type: LinkType.Track, Source: "YouTube" or "YouTubeMusic" } || link.Id != id) &&
                id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            {
                var host = provider == "YouTubeMusic" ? "music.youtube.com" : "www.youtube.com";
                url = $"https://{host}/watch?v={id}";
            }

            var metadata = source.Link is { } json ? JsonSerializer.Deserialize(json, DownloadJson.Default.LinkMetadata) : null;
            var available = url is not null && (provider != SourceIds.Bandcamp || id is not null && metadata?.BandId is not null);
            var item = new DownloadItem(provider, id, url, source.Title, source.Artist, source.Album, ExpectedDurationMs: source.Duration)
            {
                InitialReason = available ? DownloadReason.None : DownloadReason.Unavailable,
                Link = metadata,
                TargetRecordingMbid = source.TargetMbid,
            };
            // The original format is part of the durable reference: a failed attempt clears the job's format ID, the profile stays.
            var format = source.Format is { } original && DownloadRepairTarget.IsFormat(original) ? original : null;
            var job = Insert(c, withPreferences(new DownloadRequest(DownloadKind.Track, item, WifiOnly: source.WifiOnly)), null,
                repair: target with { Format = format },
                replacement: new(source.TrackId, new(fileId, originalHash), FileSwapKind.Repair));
            if (format is not null)
                c.Execute("UPDATE download_job SET format_id=@format WHERE id=@id", ("@format", format), ("@id", job));
            return true;
        }, token).ConfigureAwait(false);
        if (created) Changed?.Invoke();
        return created;
    }
}
