using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Acquisition;

public sealed partial class DownloadJobStore
{
    /// <summary>
    /// Reads the album jobs and track jobs for the selected edition.
    /// </summary>
    /// <param name="edition">
    /// The selected edition.
    /// </param>
    /// <param name="token">
    /// Cancels the queue read.
    /// </param>
    /// <returns>
    /// The matching jobs in insertion order.
    /// </returns>
    public async Task<IReadOnlyList<DownloadJob>> GetEditionOverviewAsync(DiscographyEdition edition, CancellationToken token)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query($"""
            WITH edition_jobs AS (
                SELECT id FROM download_job WHERE superseded=0 AND
                    coalesce(json_extract(discography_json,'$.edition.playlistId'),json_extract(discography_json,'$.edition.id')) IN (@key,@edition)
                    AND coalesce(json_extract(discography_json,'$.edition.source'),'YouTubeMusic')=@source)
            SELECT {OverviewColumns} FROM download_job WHERE superseded=0 AND
                (id IN edition_jobs OR parent_id IN edition_jobs) ORDER BY id
            """, Map, ("@key", edition.PlaylistId ?? edition.Id), ("@edition", edition.BrowseId ?? edition.Id), ("@source", edition.Source)), token).ConfigureAwait(false);
    }

    internal Task<(long? TrackId, bool HiddenMissing)> FindEditionTrackAsync(DownloadJob job) => _writer.Database.ReadAsync(c =>
        job.Discography is { } track ? FindEditionTrack(c, track.TrackDetails, track.Edition ?? AlbumEdition(c, job.ParentId), job.ProvenanceId) : default);

    internal async Task<bool> SkipHiddenPositionAsync(DownloadJob job)
    {
        var skipped = await _writer.ExecuteAsync(c =>
        {
            // The file is still in staging and has not been handed to the publication journal.
            if (job.State == DownloadState.Publishing &&
                ApplyCore(c, job.Id, DownloadTrigger.Recover, DownloadReason.None, null) is not { Accepted: true })
                return false;

            // Exclude the position from the album just as if it had been hidden when the album was queued.
            if (c.Execute("UPDATE download_job SET superseded=1 WHERE id=@id AND state='queued'", ("@id", job.Id)) == 0)
                return false;
            ApplyCore(c, job.Id, DownloadTrigger.Cancel, DownloadReason.None, j => j with { StagedFile = null, BytesDone = 0 });
            if (job.ParentId is { } parent && !c.Scalar<bool>(
                "SELECT EXISTS(SELECT 1 FROM download_job WHERE parent_id=@id AND superseded=0)", ("@id", parent)))
                ApplyCore(c, parent, DownloadTrigger.Cancel, DownloadReason.None, null);
            return true;
        }).ConfigureAwait(false);
        if (skipped) RaiseChanged();
        return skipped;
    }

    internal Task<bool> HasPublishedCoverAsync(DownloadJob job, DiscographyEdition? edition, CancellationToken token) =>
        _writer.Database.ReadAsync(c => c.Scalar<bool>("""
            SELECT EXISTS (
                SELECT 1 FROM release r JOIN artist a ON a.id=r.album_artist_id
                WHERE r.artwork_id IS NOT NULL AND (
                    (@edition IS NOT NULL AND r.mbid=@edition)
                    OR (@edition IS NULL AND r.title_norm=@album AND a.id IN (SELECT artist_id FROM artist_spelling WHERE name_norm=@artist))
                ))
            """, ("@edition", edition?.IsMusicBrainz == true ? edition.Id : null),
            ("@album", Text.NameNormalizer.Normalize(job.Album)),
            ("@artist", Text.NameNormalizer.Normalize(job.Link?.AlbumArtist ?? job.Artist))), token);

    internal Task<DiscographyEdition?> AlbumEditionAsync(DownloadJob job) =>
        job.Discography?.Edition is { } edition ? Task.FromResult<DiscographyEdition?>(edition)
            : _writer.Database.ReadAsync(c => AlbumEdition(c, job.ParentId));

    private static DiscographyEdition? AlbumEdition(SqliteConnection c, long? albumId) =>
        albumId is not null && c.Scalar<string>("SELECT json_set(json_extract(discography_json,'$.edition'), '$.tracks', json('[]')) FROM download_job WHERE id=@id",
            ("@id", albumId)) is { } json ? JsonSerializer.Deserialize(json, DiscographyJson.Default.DiscographyEdition) : null;

    private static (long? TrackId, bool HiddenMissing) FindEditionTrack(SqliteConnection c, DiscographyTrack? target, DiscographyEdition? edition, string? provenance)
    {
        if (edition is null || target is null)
            return default;
        return c.Query("""
            SELECT CASE WHEN f.publish_state='published' THEN t.id END, f.publish_state='missing'
            FROM track t JOIN recording r ON r.id=t.recording_id
            LEFT JOIN release al ON al.id=t.release_id LEFT JOIN release_group g ON g.id=al.release_group_id
            JOIN track_file tf ON tf.track_id=t.id JOIN file f ON f.id=tf.file_id
            WHERE t.state='active' AND (f.publish_state='published'
                OR f.publish_state='missing' AND (t.hidden_at IS NOT NULL OR al.hidden_at IS NOT NULL))
            -- What can match at all, found by the indexes: this is asked for every track of an album in the queue.
            AND t.id IN (
                SELECT x.id FROM track x WHERE x.release_id IN (
                    SELECT y.id FROM release y LEFT JOIN release_group z ON z.id=y.release_group_id
                    WHERE y.source_edition IN (@sourceEdition,@previousEdition) OR y.mbid=@edition OR z.mbid=@group
                        OR y.mbid IN (SELECT value FROM json_each(@related)) OR y.title_norm=@album)
                UNION ALL SELECT x.id FROM track x JOIN recording y ON y.id=x.recording_id WHERE y.mbid=@recording
                UNION ALL SELECT y.track_id FROM provenance x JOIN track_file y ON y.file_id=x.file_id WHERE x.source='download' AND x.source_id=@source)
            AND (al.source_edition IN (@sourceEdition,@previousEdition) AND coalesce(t.disc_no,1)=@disc AND t.track_no=@number AND t.title_norm=@title
                OR (al.source_edition IS NULL OR @group IS NOT NULL) AND ((@recording IS NOT NULL AND r.mbid=@recording)
                OR (r.mbid IS NULL AND abs(coalesce(f.duration_ms,r.duration_ms)-@length)<=3000 AND t.title_norm=@title
                    AND (al.mbid=@edition OR g.mbid=@group OR al.mbid IN (SELECT value FROM json_each(@related))
                        OR @group IS NULL AND al.title_norm=@album
                        AND al.album_artist_id IN (SELECT artist_id FROM artist_spelling WHERE name_norm=@artist)))
                OR (@group IS NULL AND EXISTS (SELECT 1 FROM provenance p WHERE p.file_id=f.id AND p.source='download' AND p.source_id=@source))))
            ORDER BY f.publish_state='published' DESC, (al.mbid=@edition) DESC, tf.is_primary DESC LIMIT 1
            """, r => (r.GetInt64OrNull(0), r.GetBoolean(1)),
            ("@previousEdition", edition.PreviousSourceEdition), ("@disc", target.Disc), ("@number", target.Number), ("@sourceEdition", edition.SourceEdition), ("@edition", edition.Id), ("@group", edition.IsMusicBrainz ? edition.GroupId : null),
            ("@recording", target.RecordingMbid), ("@length", target.DurationMs), ("@title", Text.NameNormalizer.Normalize(target.Title)),
            ("@related", edition.RelatedMbids is { Count: > 0 } related ? JsonSerializer.Serialize(related, DiscographyJson.Default.IReadOnlyListString) : null),
            ("@album", Text.NameNormalizer.Normalize(edition.Title)), ("@artist", Text.NameNormalizer.Normalize(edition.Artist)), ("@source", provenance)).FirstOrDefault();
    }

    internal async Task<bool> AdvanceDiscographyCandidateAsync(long id)
    {
        var changed = await _writer.ExecuteAsync(c =>
        {
            if (Load(c, id) is not { State: DownloadState.Failed, Discography: { Handled: false, Edition: { } edition, Candidates: { } candidates } plan } album ||
                plan.CandidateIndex < 0 || plan.CandidateIndex >= candidates.Count ||
                album.ParentId is { } parent && Load(c, parent)?.State == DownloadState.Cancelled)
                return false;
            var rows = Children(c, id);
            // Every position the album did not get goes to the candidates that are left, also one the current candidate never had
            // («Нет подходящей копии»): eleven tracks of one copy and the twelfth of another make the whole album.
            var missing = rows.Where(r => r.State == DownloadState.Failed).Select(r => r.Discography?.Position).OfType<int>().ToHashSet();
            if (missing.Count == 0)
                return false;

            // An album that started from the folder of a peer goes on only with a copy of the same codec and quality group: its files stay
            // of one format.
            var current = candidates[plan.CandidateIndex].Copy;
            var open = Enumerable.Range(plan.CandidateIndex + 1, Math.Max(0, candidates.Count - plan.CandidateIndex - 1))
                .Where(i => candidates[i].Matches.Keys.Any(missing.Contains) &&
                    (current.Source != Sources.SourceIds.Soulseek || candidates[i].Copy.Format is { } nextFormat &&
                        current.Format?.Codec == nextFormat.Codec && QualityProfile.GroupOf(current.Format) == QualityProfile.GroupOf(nextFormat)))
                .ToList();
            if (open.Count == 0)
                return false;

            var found = new Dictionary<int, OwnedTrack>();
            foreach (var row in rows.Where(r => r.State == DownloadState.Imported && r.TrackId.HasValue && r.Discography?.Position is not null))
                found[row.Discography!.Position!.Value] = new(row.TrackId!.Value, row.Title, row.ExpectedDurationMs, null, row.Quality, row.ProvenanceId);
            var finishedBytes = rows.Where(r => r.State == DownloadState.Imported && r.Reason != DownloadReason.AlreadyInCollection)
                .Sum(r => Math.Max(r.BytesDone, r.ExpectedSize ?? 0));
            var root = album.ParentId is { } rootId ? Load(c, rootId) : album;
            var otherBytes = root is { Kind: DownloadKind.Discography }
                ? Children(c, root.Id).Where(j => j.Id != id).Sum(j => j.Discography?.EstimatedBytes ?? 0) : 0;

            var hidden = DiscographyMatching.Presence(edition, DiscographyStore.Collection(c, edition.Artist, edition.ArtistMbid, edition.GroupId)).HiddenMissing;

            // The candidates are tried as AlbumTask tries them: the same format first; the first one that fits the space and the profile
            // is taken, and only when none does the album waits for the owner at the first of them.
            int? held = null;
            foreach (var next in AlbumTask.SameFormatFirst(open, i => candidates[i], candidates.ElementAtOrDefault(plan.CandidateIndex)))
            {
                var prepared = new PreparedAlbum(edition, new(found, edition.Tracks.Count) { HiddenMissing = hidden }, candidates, Selected: next);
                var expected = finishedBytes + prepared.Estimate;
                var known = candidates[next].Copy.Format;
                if (expected + otherBytes > root?.Discography?.Budget ||
                    known is not null && QualityProfile.GroupOf(known) > QualityGroup.Flac ||
                    known is not null && plan.Format is { } format && !string.Equals(known.Codec, format, StringComparison.OrdinalIgnoreCase))
                {
                    held ??= next;
                    continue;
                }

                var request = DiscographyDownloads.Request(prepared, album.WifiOnly);
                ReplaceAlbum(c, album, request with
                {
                    Item = request.Item with { Discography = request.Item.Discography! with { AutomaticCandidate = true } },
                }, expected);
                return true;
            }

            HoldCandidate(c, album, plan with { CandidateIndex = held!.Value });
            return true;
        }).ConfigureAwait(false);
        if (changed)
            RaiseChanged();
        return changed;
    }

    internal async Task ReplaceDiscographyAlbumAsync(long id, DownloadRequest request, long budget, bool ownerChoseCandidate, bool wifiOnly)
    {
        var changed = await _writer.ExecuteAsync(c =>
        {
            if (Load(c, id) is not { Kind: DownloadKind.Album, Discography: not null } album ||
                album.State is not (DownloadState.Failed or DownloadState.WaitingForUser or DownloadState.Cancelled) ||
                Children(c, id).Any(c => DownloadStateMachine.IsActive(c.State)))
                return false;
            // «Повторить» and another copy are presses of the owner: an album of the nightly recheck goes on in the ordinary queue, with the
            // Wi-Fi rule set now. An album the owner started keeps the rule of its sheet.
            if (TakeOver(c, id).Count > 0)
            {
                SetWifiOnly(c, Tree(c, id).Select(job => job.Id), wifiOnly);
                album = Load(c, id)!;
                request = request with { WifiOnly = wifiOnly, Children = request.Children?.Select(child => child with { WifiOnly = wifiOnly }).ToList() };
            }

            var old = album.Discography!.EstimatedBytes;
            var retained = Children(c, id).Where(c => c.State == DownloadState.Imported && c.Reason != DownloadReason.AlreadyInCollection)
                .Sum(c => Math.Max(c.BytesDone, c.ExpectedSize ?? 0));
            var expected = retained + (request.Item.Discography?.EstimatedBytes ?? 0);
            var root = album.ParentId is { } parent ? Load(c, parent) : album;
            var otherBytes = root is { Kind: DownloadKind.Discography }
                ? Children(c, root.Id).Where(j => j.Id != id).Sum(j => j.Discography?.EstimatedBytes ?? 0) : 0;
            if (!ownerChoseCandidate && request.Item.Discography is { Candidates.Count: > 0 } candidate &&
                expected + otherBytes > root?.Discography?.Budget)
            {
                HoldCandidate(c, album, album.Discography with { Candidates = candidate.Candidates, CandidateIndex = candidate.CandidateIndex });
                return true;
            }
            if (root is { Kind: DownloadKind.Discography, Discography: { } plan })
            {
                Save(c, root with
                {
                    State = root.State == DownloadState.Cancelled ? DownloadState.Queued : root.State,
                    Discography = ownerChoseCandidate
                        ? plan with { Budget = Math.Max(0, plan.Budget - old) + retained + budget }
                        : plan,
                });
            }
            ReplaceAlbum(c, album, request, expected, ownerChoseCandidate ? retained + budget : null);
            return true;
        }).ConfigureAwait(false);
        if (changed)
            RaiseChanged();
    }

    private void HoldCandidate(SqliteConnection c, DownloadJob album, DiscographyJob plan)
    {
        Save(c, album with
        {
            State = DownloadState.WaitingForUser, Reason = DownloadReason.ChoiceRequired,
            Discography = plan, FinishedAt = null, UpdatedAt = _time.GetUtcNow(),
        });
        if (album.ParentId is { } parent)
            RefreshAncestors(c, parent);
    }

    private void ReplaceAlbum(SqliteConnection c, DownloadJob album, DownloadRequest request, long expected, long? budget = null)
    {
        SaveCover(c, album.Id, request.Item.Cover);
        // An album of a subscription stays one with its next candidate: «Подписка», a background job, on Wi-Fi only.
        var subscription = album.Discography!.Subscription;
        var children = Children(c, album.Id);
        var retained = children.Where(t => t.State == DownloadState.Imported).Select(t => t.Discography?.Position).ToHashSet();
        c.Execute("UPDATE download_job SET superseded=1 WHERE parent_id=@id AND state<>'imported'", ("@id", album.Id));
        Save(c, album with
        {
            Url = request.Item.Url,
            Source = request.Item.Source,
            Artwork = request.Item.Artwork,
            State = DownloadState.Queued,
            Reason = DownloadReason.None,
            StopKind = StopKind.None,
            FinishedAt = null,
            UpdatedAt = _time.GetUtcNow(),
            Discography = request.Item.Discography! with
            {
                EstimatedBytes = expected,
                Budget = budget ?? album.Discography!.Budget,
                Format = album.Discography!.Format,
                Profile = album.Discography.Profile,
                Subscription = subscription,
            },
        });
        foreach (var child in request.Children ?? [])
        {
            if (retained.Contains(child.Item.Discography?.Position))
                continue;
            var next = subscription
                ? child with
                {
                    Item = child.Item with { Discography = (child.Item.Discography ?? new()) with { Subscription = true } },
                    WifiOnly = true,
                }
                : child;
            Insert(c, next, album.Id, request.Item.Discography?.Edition);
        }
        // An album of the nightly recheck stays with its pass, also with its next candidate.
        if (album is { RunsAtNight: true, GrantEpoch: { } grant })
            MarkRecheck(c, album.Id, grant);
        RefreshAncestors(c, album.Id);
    }

    public async Task MarkDiscographyHandledAsync(long id)
    {
        var changed = await _writer.ExecuteAsync(c =>
        {
            if (Load(c, id) is not { Kind: DownloadKind.Album, Discography: { } plan, State: DownloadState.Failed } album)
                return false;
            Save(c, album with { Discography = plan with { Handled = true } });
            if (album.ParentId is { } parent)
                RefreshAncestors(c, parent);
            return true;
        }).ConfigureAwait(false);
        if (changed)
            RaiseChanged();
    }

    internal Task<AlbumFormatDecision> CheckAlbumFormatAsync(DownloadJob track)
    {
        if (track is not { ParentId: { } id, Discography.Position: not null, Quality: { Length: > 0 } quality })
            return Task.FromResult(AlbumFormatDecision.Accept);
        var parts = quality.Split(' ', 2);
        var codec = parts[0];
        var bitrate = parts.Length == 2 && int.TryParse(parts[1], out var rate) ? rate : (int?)null;
        return _writer.ExecuteAsync(c =>
        {
            if (Load(c, id) is not { Discography: { } album } parent)
                return AlbumFormatDecision.Accept;
            if (album.AutomaticCandidate && QualityProfile.GroupOf(new Sources.AudioFormat(codec, bitrate)) > QualityGroup.Flac)
                return AlbumFormatDecision.ChoiceRequired;
            if (album.Format is { } expected)
                return string.Equals(expected, codec, StringComparison.OrdinalIgnoreCase) ? AlbumFormatDecision.Accept : AlbumFormatDecision.Mismatch;
            Save(c, parent with { Discography = album with { Format = codec } });
            return AlbumFormatDecision.Accept;
        });
    }

    private static List<DownloadJob> Children(SqliteConnection c, long id) =>
        c.Query($"SELECT {Columns} FROM download_job WHERE parent_id=@id AND superseded=0 ORDER BY id", Map, ("@id", id));

    private static string? DiscographyJsonOf(DiscographyJob? job) =>
        job is null ? null : JsonSerializer.Serialize(job, DiscographyJson.Default.DiscographyJob);

    private static DiscographyJob? ReadDiscography(string? value) =>
        value is null ? null : JsonSerializer.Deserialize(value, DiscographyJson.Default.DiscographyJob);
}

internal enum AlbumFormatDecision { Accept, Mismatch, ChoiceRequired }
