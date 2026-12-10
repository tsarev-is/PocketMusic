CREATE TABLE cover_origin (
    release_id INTEGER PRIMARY KEY REFERENCES release (id) ON DELETE CASCADE,
    artwork_id INTEGER REFERENCES artwork (id) ON DELETE SET NULL,
    track_id INTEGER REFERENCES track (id) ON DELETE SET NULL,
    provider TEXT NOT NULL CHECK (provider IN ('caa', 'caa-group', 'ytmusic', 'bandcamp', 'folder', 'embedded', 'owner')),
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

-- The app checks legacy CAA files by content after the migration, with storage access.
INSERT INTO cover_origin (release_id, artwork_id, track_id, provider, width, height, sha256)
SELECT r.id, a.id, (SELECT min(t.id) FROM track t JOIN track_file tf ON tf.track_id=t.id JOIN file f ON f.id=tf.file_id
                   WHERE t.release_id=r.id AND f.artwork_id=a.id), CASE
    WHEN EXISTS (SELECT 1 FROM track t JOIN track_file tf ON tf.track_id = t.id JOIN file f ON f.id = tf.file_id
                 WHERE t.release_id = r.id AND f.artwork_id = a.id) THEN 'embedded'
    WHEN EXISTS (SELECT 1 FROM track t JOIN track_file tf ON tf.track_id = t.id JOIN file f ON f.id = tf.file_id
                 WHERE t.release_id = r.id AND f.folder_artwork_id = a.id) THEN 'folder'
    ELSE 'owner' END,
    a.width, a.height, a.sha256
FROM release r JOIN artwork a ON a.id = r.artwork_id;

CREATE TABLE download_cover (
    job_id INTEGER PRIMARY KEY REFERENCES download_job (id) ON DELETE CASCADE,
    album_id TEXT NOT NULL,
    url TEXT,
    tracks TEXT NOT NULL,
    bytes BLOB,
    requested_size INTEGER
);

CREATE TABLE operation_grant (
    operation TEXT PRIMARY KEY,
    grant_epoch INTEGER NOT NULL,
    enabled INTEGER NOT NULL CHECK (enabled IN (0, 1))
);
INSERT INTO operation_grant VALUES ('CoverFromSources', 0, 1);
