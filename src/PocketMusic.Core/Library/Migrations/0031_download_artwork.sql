ALTER TABLE download_job ADD COLUMN artwork_json TEXT;
ALTER TABLE publish_job ADD COLUMN cover_json TEXT;
ALTER TABLE publish_job ADD COLUMN release_source_key TEXT;
ALTER TABLE release ADD COLUMN download_source_key TEXT;
ALTER TABLE release ADD COLUMN download_cover_repair INTEGER;

-- Keep the existing cover provenance while admitting private download cover assets.
ALTER TABLE cover_origin RENAME TO cover_origin_previous;
CREATE TABLE cover_origin (
    release_id INTEGER PRIMARY KEY REFERENCES release (id) ON DELETE CASCADE,
    artwork_id INTEGER REFERENCES artwork (id) ON DELETE SET NULL,
    track_id INTEGER REFERENCES track (id) ON DELETE SET NULL,
    provider TEXT NOT NULL CHECK (provider IN ('caa', 'caa-group', 'ytmusic', 'bandcamp', 'folder', 'embedded', 'owner',
        'download-release', 'download-thumbnail')),
    ref TEXT,
    requested_size INTEGER,
    width INTEGER,
    height INTEGER,
    sha256 TEXT NOT NULL,
    phash TEXT,
    small INTEGER NOT NULL DEFAULT 0 CHECK (small IN (0, 1)),
    app_managed INTEGER NOT NULL DEFAULT 0 CHECK (app_managed IN (0, 1)),
    available INTEGER NOT NULL DEFAULT 1 CHECK (available IN (0, 1)),
    folder_file TEXT,
    folder_sha256 TEXT,
    copy_target TEXT,
    replaced_artwork_id INTEGER REFERENCES artwork (id) ON DELETE SET NULL
);
INSERT INTO cover_origin SELECT * FROM cover_origin_previous;
DROP TABLE cover_origin_previous;
