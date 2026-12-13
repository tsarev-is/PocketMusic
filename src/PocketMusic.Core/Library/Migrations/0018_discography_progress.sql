-- Keep the recording details on each track and the full plan on its parent album.
UPDATE download_job
SET discography_json = json_set(json_remove(discography_json, '$.edition', '$.profile'),
    '$.track', json_extract(discography_json, '$.edition.tracks[0]'))
WHERE kind = 'track' AND json_type(discography_json, '$.edition.tracks[0]') = 'object'
    AND json_extract(discography_json, '$.position') IS NOT NULL;

-- The artist page refreshes only the albums in its catalog.
CREATE INDEX ix_download_job_discography_group ON download_job (json_extract(discography_json, '$.edition.groupId'))
    WHERE superseded = 0 AND kind = 'album';
