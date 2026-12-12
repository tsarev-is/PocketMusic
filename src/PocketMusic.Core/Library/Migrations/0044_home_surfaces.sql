-- An edition is seen independently of its temporary playlist.
ALTER TABLE generated_issue ADD COLUMN seen_at INTEGER;

-- A seed is identified by its kind and ID. Keep its display name even if the seed is renamed.
CREATE TABLE home_resume (
    object_type TEXT NOT NULL CHECK (object_type IN ('album', 'playlist', 'queue', 'edition',
        'my_radio', 'track_radio', 'artist_radio', 'album_radio', 'playlist_radio')),
    object_id INTEGER NOT NULL,
    track_id INTEGER NOT NULL,
    source_index INTEGER NOT NULL,
    position_ms INTEGER NOT NULL DEFAULT 0 CHECK (position_ms >= 0),
    finished INTEGER NOT NULL DEFAULT 0 CHECK (finished IN (0, 1)),
    source_track_ids TEXT,
    updated_at_utc INTEGER NOT NULL,
    radio_title TEXT,
    PRIMARY KEY (object_type, object_id)
);
INSERT INTO home_resume SELECT object_type, object_id, track_id, source_index, position_ms, finished, source_track_ids, updated_at_utc, NULL FROM resume_point;
DROP TABLE resume_point;
ALTER TABLE home_resume RENAME TO resume_point;
CREATE INDEX ix_resume_point_updated ON resume_point (updated_at_utc DESC);
