-- Identification may have assigned only the matched tracks to a MusicBrainz edition.
-- A single folder of downloaded files identifies a split even in an open backup.
-- Retain the older, stricter repair pattern for albums with no identified edition.
CREATE TEMP TABLE webm_album_restore AS
WITH RECURSIVE download_files(release_id, track_id, path, leaf) AS (
    SELECT t.release_id, t.id, f.path, f.path
    FROM track t
    JOIN track_file tf ON tf.track_id=t.id AND tf.is_primary=1
    JOIN file f ON f.id=tf.file_id
    WHERE t.release_id IS NOT NULL AND t.state<>'deleted'
      AND EXISTS (SELECT 1 FROM provenance p WHERE p.file_id=f.id AND p.source='download')
    UNION ALL
    SELECT release_id, track_id, path, substr(leaf,instr(leaf,'/')+1)
    FROM download_files WHERE instr(leaf,'/')>0
), download_folders AS (
    SELECT release_id, min(substr(path,1,length(path)-length(leaf))) AS folder
    FROM download_files WHERE instr(leaf,'/')=0 AND length(path)>length(leaf)
    GROUP BY release_id
    HAVING count(DISTINCT substr(path,1,length(path)-length(leaf)))=1
       AND count(DISTINCT track_id)=(SELECT count(*) FROM track t WHERE t.release_id=download_files.release_id AND t.state<>'deleted')
), editions AS (
    SELECT r.id, r.album_artist_id, r.title_norm, r.release_group_id, r.source_edition, f.folder,
           coalesce(r.mbid,'')<>'' OR coalesce(r.date,'') GLOB '????-??-??' AS identified
    FROM release r JOIN download_folders f ON f.release_id=r.id
    WHERE r.hidden_at IS NULL
), identified_matches AS (
    SELECT provisional.id AS source, identified.id AS destination, provisional.release_group_id AS source_group
    FROM editions provisional JOIN editions identified
      ON identified.album_artist_id=provisional.album_artist_id AND identified.title_norm=provisional.title_norm
      AND identified.folder=provisional.folder
    WHERE NOT provisional.identified AND identified.identified
      AND (provisional.source_edition IS NULL OR identified.source_edition IS NULL)
), repair_tracks AS (
    SELECT t.id AS track, t.release_id AS source, f.path, min(j.created_at) AS repair_started,
           j.album AS album, coalesce(CASE WHEN json_valid(j.link_json) THEN json_extract(j.link_json, '$.albumArtist') END, j.artist) AS artist
    FROM download_job j
    JOIN track t ON t.id=j.track_id
    JOIN track_file tf ON tf.track_id=t.id AND tf.is_primary=1
    JOIN file f ON f.id=tf.file_id
    WHERE j.state='imported' AND j.target_ref LIKE 'pocketmusic-repair:' || f.id || ':%'
      AND length(j.target_ref)=length('pocketmusic-repair:' || f.id || ':')+64
      AND f.container='webm' AND f.publish_state='published'
      AND EXISTS (SELECT 1 FROM provenance p WHERE p.file_id=f.id AND p.source='download')
    GROUP BY t.id
), folders(track, source, path, tail, repair_started, album, artist) AS (
    SELECT track, source, path, path, repair_started, album, artist FROM repair_tracks
    UNION ALL
    SELECT track, source, path, substr(tail,instr(tail,'/')+1), repair_started, album, artist
    FROM folders WHERE instr(tail,'/')>0
), members AS (
    SELECT track, source, substr(path,1,length(path)-length(tail)) AS folder, repair_started, album, artist
    FROM folders WHERE instr(tail,'/')=0
), repair_matches AS (
    SELECT split.id AS source, original.id AS destination, split.release_group_id AS source_group
    FROM release split JOIN artist sa ON sa.id=split.album_artist_id
    JOIN release original ON original.title_norm=split.title_norm AND original.id<>split.id
    JOIN artist oa ON oa.id=original.album_artist_id
    JOIN members m ON m.source=split.id AND m.folder<>''
    WHERE split.artwork_id IS NULL AND split.mbid IS NULL AND split.hidden_at IS NULL
      AND original.hidden_at IS NULL AND original.created_at<split.created_at
      AND (split.source_edition IS NULL OR original.source_edition IS NULL)
      AND NOT EXISTS (SELECT 1 FROM identified_matches WHERE source=split.id)
      AND coalesce(split.date,'') NOT GLOB '????-??-??'
      AND (sa.kind='unknown' OR (original.mbid IS NULL AND coalesce(original.date,'') NOT GLOB '????-??-??'))
      AND (SELECT min(repair_started) FROM members WHERE source=split.id)<=split.created_at
      AND NOT EXISTS (
          SELECT 1 FROM track t WHERE t.release_id=split.id AND NOT EXISTS (
              SELECT 1 FROM members peer WHERE peer.track=t.id AND peer.folder=m.folder
                AND (sa.id=oa.id OR (sa.kind='unknown' AND peer.album=original.title AND peer.artist=oa.name))
          )
      )
      AND (SELECT count(*) FROM track t WHERE t.release_id=original.id AND t.state='active' AND EXISTS (
          SELECT 1 FROM track_file tf JOIN file f ON f.id=tf.file_id
          JOIN provenance p ON p.file_id=f.id AND p.source='download'
          WHERE tf.track_id=t.id AND tf.is_primary=1 AND f.container='webm'
            AND substr(f.path,1,length(m.folder))=m.folder
            AND instr(substr(f.path,length(m.folder)+1),'/')=0
      )) > (SELECT count(*) FROM track t WHERE t.release_id=split.id)
    GROUP BY split.id, original.id
), matches AS (
    SELECT * FROM identified_matches
    UNION
    SELECT * FROM repair_matches
), unique_matches AS (
    SELECT source, min(destination) AS destination, min(source_group) AS source_group
    FROM matches GROUP BY source HAVING count(*)=1
)
SELECT m.*, split.source_edition, split.edition_artwork_id
FROM unique_matches m JOIN release split ON split.id=m.source
-- If several source editions claim the same unkeyed release, their identities cannot be reconciled.
WHERE split.source_edition IS NULL OR (
    SELECT count(*) FROM unique_matches peer JOIN release edition ON edition.id=peer.source
    WHERE peer.destination=m.destination AND edition.source_edition IS NOT NULL
)=1;

UPDATE track SET release_id=(SELECT destination FROM webm_album_restore m WHERE m.source=track.release_id)
WHERE release_id IN (SELECT source FROM webm_album_restore);

-- A newer Continue position wins when both editions have one. Rebuild the album order
-- for either winner because its track index and the snapshot of the old edition are stale.
INSERT INTO resume_point(object_type,object_id,track_id,source_index,position_ms,finished,source_track_ids,updated_at_utc)
SELECT 'album',m.destination,p.track_id,0,p.position_ms,p.finished,NULL,p.updated_at_utc
FROM resume_point p JOIN webm_album_restore m ON m.source=p.object_id
WHERE p.object_type='album'
ON CONFLICT(object_type,object_id) DO UPDATE SET track_id=excluded.track_id,position_ms=excluded.position_ms,
    finished=excluded.finished,updated_at_utc=excluded.updated_at_utc
WHERE excluded.updated_at_utc>resume_point.updated_at_utc;

UPDATE resume_point AS p SET source_track_ids=NULL,source_index=(
    SELECT count(*) FROM track t JOIN track current ON current.id=p.track_id
    WHERE t.release_id=p.object_id AND t.state<>'deleted' AND
      (coalesce(t.disc_no,1),t.track_no IS NULL,coalesce(t.track_no,0),t.id) <
      (coalesce(current.disc_no,1),current.track_no IS NULL,coalesce(current.track_no,0),current.id)
)
WHERE object_type='album' AND object_id IN (SELECT destination FROM webm_album_restore);
DELETE FROM resume_point WHERE object_type='album' AND object_id IN (SELECT source FROM webm_album_restore);

-- Track IDs and recordings do not change, so track hearts, playlist items and play events keep their references.
UPDATE release AS original SET release_group_id=(
    SELECT split.release_group_id FROM webm_album_restore m JOIN release split ON split.id=m.source
    WHERE m.destination=original.id AND split.release_group_id IS NOT NULL ORDER BY split.id LIMIT 1
)
WHERE original.release_group_id IS NULL AND original.id IN (SELECT destination FROM webm_album_restore);

INSERT OR IGNORE INTO feedback(target_type,target_id,kind,created_at_utc,surface,context_track_id)
SELECT 'release_group',original.release_group_id,f.kind,f.created_at_utc,f.surface,f.context_track_id
FROM webm_album_restore m JOIN release split ON split.id=m.source JOIN release original ON original.id=m.destination
JOIN feedback f ON f.target_type='release_group' AND f.target_id=split.release_group_id
WHERE original.release_group_id IS NOT NULL AND original.release_group_id<>split.release_group_id;

UPDATE OR IGNORE pin SET target_id=(SELECT destination FROM webm_album_restore m WHERE m.source=pin.target_id)
WHERE target_type='release' AND target_id IN (SELECT source FROM webm_album_restore);
DELETE FROM pin WHERE target_type='release' AND target_id IN (SELECT source FROM webm_album_restore);

UPDATE release AS original SET artwork_id=(
    SELECT split.artwork_id FROM webm_album_restore m JOIN release split ON split.id=m.source
    WHERE m.destination=original.id AND split.artwork_id IS NOT NULL ORDER BY split.id LIMIT 1
)
WHERE original.artwork_id IS NULL AND original.id IN (SELECT destination FROM webm_album_restore);

-- Keep the provenance of the artwork the restored release inherits from a split.
WITH inherited_cover AS MATERIALIZED (
    SELECT m.destination, min(o.release_id) AS source
    FROM webm_album_restore m
    JOIN release original ON original.id=m.destination
    JOIN cover_origin o ON o.release_id=m.source AND o.artwork_id=original.artwork_id
    WHERE NOT EXISTS (SELECT 1 FROM cover_origin own WHERE own.release_id=original.id)
    GROUP BY m.destination
)
UPDATE cover_origin SET release_id=(
    SELECT destination FROM inherited_cover WHERE source=cover_origin.release_id
)
WHERE release_id IN (SELECT source FROM inherited_cover);

DELETE FROM release WHERE id IN (SELECT source FROM webm_album_restore);

-- The source key is unique, so transfer it after deleting the emptied split release.
UPDATE release AS original SET
    source_edition=coalesce(original.source_edition, (
        SELECT m.source_edition FROM webm_album_restore m WHERE m.destination=original.id AND m.source_edition IS NOT NULL
    )),
    edition_artwork_id=coalesce(original.edition_artwork_id, (
        SELECT m.edition_artwork_id FROM webm_album_restore m
        WHERE m.destination=original.id AND m.edition_artwork_id IS NOT NULL
        ORDER BY m.source_edition IS NULL, m.source LIMIT 1
    ))
WHERE original.id IN (SELECT destination FROM webm_album_restore);

-- Only clean up groups made obsolete by this repair. Other unlinked groups may have their own feedback.
DELETE FROM feedback WHERE target_type='release_group' AND target_id IN (SELECT source_group FROM webm_album_restore)
    AND NOT EXISTS (SELECT 1 FROM release WHERE release_group_id=feedback.target_id);
DELETE FROM release_group WHERE id IN (SELECT source_group FROM webm_album_restore)
    AND NOT EXISTS (SELECT 1 FROM release WHERE release_group_id=release_group.id);
DROP TABLE webm_album_restore;

-- Keep the publication identity when enrichment corrects the name or moves the first file before its siblings arrive.
CREATE TABLE release_download_origin (
    folder TEXT NOT NULL,
    album_artist_id INTEGER NOT NULL REFERENCES artist(id) ON DELETE CASCADE,
    title_norm TEXT NOT NULL,
    release_id INTEGER NOT NULL REFERENCES release(id) ON DELETE CASCADE,
    PRIMARY KEY (folder, album_artist_id, title_norm, release_id)
);
CREATE INDEX ix_release_download_origin_release ON release_download_origin(release_id);

-- Only rewrite the exact title format generated by older versions of the link download flow.
UPDATE download_job SET title=artist || ' · ' || album
WHERE kind='album' AND title=artist || ' — ' || album;
