-- Public source album IDs distinguish same-title editions without putting them in MBID tags.
ALTER TABLE release ADD COLUMN source_edition TEXT;
WITH downloaded AS (
    SELECT DISTINCT t.release_id AS release_id,
        coalesce(json_extract(a.discography_json,'$.edition.source'),'YouTubeMusic') || ':' ||
        json_extract(a.discography_json,'$.edition.id') AS edition
    FROM download_job j JOIN download_job a ON a.id=j.parent_id JOIN track t ON t.id=j.track_id
    WHERE j.state='imported' AND j.reason IS NOT 'already_in_collection' AND t.release_id IS NOT NULL
        AND json_extract(a.discography_json,'$.edition.types')=0
), unique_editions AS (
    SELECT release_id,min(edition) AS edition FROM downloaded GROUP BY release_id HAVING count(*)=1
)
UPDATE release SET source_edition=e.edition
FROM unique_editions e WHERE release.id=e.release_id AND release.mbid IS NULL
    AND (SELECT count(*) FROM downloaded d WHERE d.edition=e.edition)=1;

CREATE UNIQUE INDEX ix_release_source_edition ON release(source_edition) WHERE source_edition IS NOT NULL;
ALTER TABLE release ADD COLUMN edition_artwork_id INTEGER REFERENCES artwork(id);
ALTER TABLE publish_job ADD COLUMN edition_track_id INTEGER REFERENCES track(id) ON DELETE SET NULL;
CREATE INDEX ix_download_job_edition ON download_job(coalesce(json_extract(discography_json,'$.edition.playlistId'),json_extract(discography_json,'$.edition.id'))) WHERE superseded=0;
