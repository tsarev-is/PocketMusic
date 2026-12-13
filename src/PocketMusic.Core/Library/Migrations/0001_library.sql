-- Library schema v1. Times are Unix milliseconds (UTC).

CREATE TABLE artist (
    id INTEGER PRIMARY KEY,
    mbid TEXT,
    name TEXT NOT NULL,
    name_norm TEXT NOT NULL,
    sort_name TEXT NOT NULL,
    kind TEXT NOT NULL DEFAULT 'normal' CHECK (kind IN ('normal', 'unknown', 'various')),
    followed INTEGER NOT NULL DEFAULT 0,
    follow_auto_download INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX ix_artist_name_norm ON artist (name_norm);
CREATE INDEX ix_artist_mbid ON artist (mbid) WHERE mbid IS NOT NULL;

CREATE TABLE recording (
    id INTEGER PRIMARY KEY,
    mbid TEXT,
    isrc TEXT,
    title TEXT NOT NULL,
    duration_ms INTEGER,
    version TEXT NOT NULL DEFAULT 'unknown' CHECK (version IN ('original', 'live', 'remix', 'cover', 'acoustic',
        'instrumental', 'karaoke', 'sped', 'extended', 'radio_edit', 'remaster', 'unknown'))
);
CREATE INDEX ix_recording_mbid ON recording (mbid) WHERE mbid IS NOT NULL;

CREATE TABLE recording_artist (
    recording_id INTEGER NOT NULL REFERENCES recording (id) ON DELETE CASCADE,
    artist_id INTEGER NOT NULL REFERENCES artist (id),
    role TEXT NOT NULL DEFAULT 'primary' CHECK (role IN ('primary', 'feat', 'remixer')),
    position INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (recording_id, artist_id, role)
);
CREATE INDEX ix_recording_artist_artist ON recording_artist (artist_id);

-- Only for releases whose tags carry a release group MBID.
CREATE TABLE release_group (
    id INTEGER PRIMARY KEY,
    mbid TEXT NOT NULL UNIQUE,
    title TEXT NOT NULL,
    primary_type TEXT,
    secondary_types TEXT,
    first_release_date TEXT,
    artist_id INTEGER REFERENCES artist (id)
);

CREATE TABLE artwork (
    id INTEGER PRIMARY KEY,
    sha256 TEXT NOT NULL UNIQUE,
    source_kind TEXT NOT NULL CHECK (source_kind IN ('embedded', 'folder')),
    source_path TEXT NOT NULL,
    width INTEGER,
    height INTEGER,
    mime TEXT NOT NULL
);

CREATE TABLE release (
    id INTEGER PRIMARY KEY,
    mbid TEXT,
    release_group_id INTEGER REFERENCES release_group (id),
    title TEXT NOT NULL,
    title_norm TEXT NOT NULL,
    album_artist_id INTEGER NOT NULL REFERENCES artist (id),
    date TEXT,
    edition_note TEXT,
    disc_count INTEGER NOT NULL DEFAULT 1,
    artwork_id INTEGER REFERENCES artwork (id),
    hidden_at INTEGER,
    created_at INTEGER NOT NULL
);
CREATE INDEX ix_release_key ON release (album_artist_id, title_norm, mbid);

-- state 'deleted' is a tombstone: listening history refers to the track, lists and playlists do not show it.
CREATE TABLE track (
    id INTEGER PRIMARY KEY,
    recording_id INTEGER NOT NULL REFERENCES recording (id),
    release_id INTEGER REFERENCES release (id),
    disc_no INTEGER,
    track_no INTEGER,
    title_override TEXT,
    title_norm TEXT NOT NULL,
    added_at INTEGER NOT NULL,
    state TEXT NOT NULL DEFAULT 'active' CHECK (state IN ('active', 'trashed', 'deleted')),
    trashed_at INTEGER,
    hidden_at INTEGER
);
CREATE INDEX ix_track_position ON track (release_id, disc_no, track_no);
CREATE INDEX ix_track_state ON track (state, hidden_at);
CREATE INDEX ix_track_recording ON track (recording_id);

-- tag_digest: SHA-256 of the tags as read, to recognise a moved file before its content hash is known.
-- folder_artwork_id: cover image found in the file's folder (cover|folder|front.jpg|jpeg|png).
CREATE TABLE file (
    id INTEGER PRIMARY KEY,
    path TEXT NOT NULL UNIQUE,
    size INTEGER NOT NULL,
    mtime INTEGER NOT NULL,
    sha256 TEXT,
    container TEXT NOT NULL,
    codec TEXT NOT NULL,
    bitrate INTEGER,
    sample_rate INTEGER,
    bit_depth INTEGER,
    channels INTEGER,
    duration_ms INTEGER,
    publish_state TEXT NOT NULL DEFAULT 'published' CHECK (publish_state IN ('publishing', 'published', 'missing')),
    missing_since INTEGER,
    rg_track_gain REAL,
    rg_track_peak REAL,
    rg_album_gain REAL,
    rg_album_peak REAL,
    fingerprint TEXT,
    band_limit_hz INTEGER,
    enrichment_state TEXT NOT NULL DEFAULT 'pending' CHECK (enrichment_state IN ('pending', 'done', 'partial', 'failed')),
    artwork_id INTEGER REFERENCES artwork (id),
    folder_artwork_id INTEGER REFERENCES artwork (id),
    tag_digest TEXT,
    tags_read_at INTEGER NOT NULL
);
CREATE INDEX ix_file_sha256 ON file (sha256);
CREATE INDEX ix_file_size ON file (size);

CREATE TABLE track_file (
    track_id INTEGER NOT NULL REFERENCES track (id),
    file_id INTEGER NOT NULL REFERENCES file (id) ON DELETE CASCADE,
    is_primary INTEGER NOT NULL DEFAULT 0 CHECK (is_primary IN (0, 1)),
    PRIMARY KEY (track_id, file_id)
);
CREATE UNIQUE INDEX ux_track_file_primary ON track_file (track_id) WHERE is_primary = 1;
CREATE INDEX ix_track_file_file ON track_file (file_id);

CREATE TABLE provenance (
    id INTEGER PRIMARY KEY,
    file_id INTEGER NOT NULL REFERENCES file (id) ON DELETE CASCADE,
    source TEXT NOT NULL CHECK (source IN ('local_scan', 'inbox', 'share', 'picker', 'folder_move', 'folder_copy', 'download')),
    source_id TEXT,
    url TEXT,
    fetched_at INTEGER NOT NULL,
    license TEXT,
    verification_json TEXT
);
CREATE INDEX ix_provenance_file ON provenance (file_id);

CREATE TABLE track_genre (
    track_id INTEGER NOT NULL REFERENCES track (id) ON DELETE CASCADE,
    genre TEXT NOT NULL,
    PRIMARY KEY (track_id, genre)
);

-- Internal state of the app (for example first_run.access_done), not the owner's settings.
CREATE TABLE app_state (
    key TEXT PRIMARY KEY,
    value TEXT
);

-- Files in Library/ that are not in the library (unsupported or unreadable): retried when size or mtime changes.
CREATE TABLE scan_skip (
    path TEXT PRIMARY KEY,
    size INTEGER NOT NULL,
    mtime INTEGER NOT NULL,
    code TEXT NOT NULL
);

-- Shown in lists, search and mixes: active, not hidden, album not hidden. Tracks whose files are missing stay (greyed).
CREATE VIEW v_track_visible AS
SELECT t.*
FROM track t
LEFT JOIN release r ON r.id = t.release_id
WHERE t.state = 'active' AND t.hidden_at IS NULL AND r.hidden_at IS NULL;

-- Status of every track for playlists.
CREATE VIEW v_track_status AS
SELECT t.id AS track_id,
    CASE
        WHEN t.state = 'deleted' THEN 'deleted'
        WHEN t.state = 'trashed' THEN 'trashed'
        WHEN t.hidden_at IS NOT NULL OR r.hidden_at IS NOT NULL THEN 'hidden'
        WHEN NOT EXISTS (
            SELECT 1 FROM track_file tf JOIN file f ON f.id = tf.file_id
            WHERE tf.track_id = t.id AND f.publish_state = 'published') THEN 'missing'
        ELSE 'visible'
    END AS status
FROM track t
LEFT JOIN release r ON r.id = t.release_id;

-- The file a track plays from: the primary copy when it is available, otherwise the first available copy.
CREATE VIEW v_track_playable_file AS
SELECT tf.track_id, f.id AS file_id, f.path
FROM track_file tf
JOIN file f ON f.id = tf.file_id
WHERE f.id = (
    SELECT f2.id FROM track_file tf2 JOIN file f2 ON f2.id = tf2.file_id
    WHERE tf2.track_id = tf.track_id AND f2.publish_state = 'published'
    ORDER BY tf2.is_primary DESC, f2.id
    LIMIT 1);
