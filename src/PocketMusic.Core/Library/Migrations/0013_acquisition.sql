-- Download jobs: discography -> album -> track, a link expands into an album or a set of tracks.
-- Times are Unix milliseconds (UTC). The row is the right to continue: every step is resumed from it after the process dies.
-- staging_path is the private folder of the job (noBackupFilesDir/staging/downloads/...); staged_file is a finished download
-- that still waits for verification and publication. AUTOINCREMENT: an ID is never given again after the list is cleared, so a
-- staging path (and the publication journal row that names it) always belongs to one job.
-- staged_from is the file being moved to staged_file (both paths are checked after a crash); verified marks a staged file that
-- passed the check; superseded marks a cancelled track replaced by a new attempt (kept as history, hidden from the list).
CREATE TABLE download_job (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    parent_id INTEGER REFERENCES download_job (id) ON DELETE CASCADE,
    kind TEXT NOT NULL CHECK (kind IN ('track', 'album', 'discography', 'link')),
    target_ref TEXT NOT NULL,
    source TEXT,
    source_id TEXT,
    url TEXT,
    item_index INTEGER,
    title TEXT NOT NULL,
    artist TEXT,
    album TEXT,
    state TEXT NOT NULL CHECK (state IN ('queued', 'resolving', 'waiting_for_network', 'downloading', 'paused',
        'waiting_for_user', 'verifying', 'publishing', 'imported', 'failed', 'cancelled')),
    reason TEXT,
    stop_kind TEXT CHECK (stop_kind IN ('user_pause', 'network', 'schedule_refused', 'system_stopped', 'user_stop')),
    attempt INTEGER NOT NULL DEFAULT 0,
    bytes_done INTEGER NOT NULL DEFAULT 0,
    bytes_total INTEGER,
    speed INTEGER,
    format_id TEXT,
    quality TEXT,
    engine_version TEXT,
    staging_path TEXT,
    staged_file TEXT,
    staged_from TEXT,
    verified INTEGER NOT NULL DEFAULT 0 CHECK (verified IN (0, 1)),
    superseded INTEGER NOT NULL DEFAULT 0 CHECK (superseded IN (0, 1)),
    publish_job_id INTEGER,
    track_id INTEGER,
    wifi_only INTEGER NOT NULL DEFAULT 0 CHECK (wifi_only IN (0, 1)),
    candidate_ref TEXT,
    candidates_json TEXT,
    expected_duration_ms INTEGER,
    expected_size INTEGER,
    error_detail TEXT,
    stage_times TEXT,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL,
    finished_at INTEGER
);
CREATE INDEX ix_download_job_parent ON download_job (parent_id);
CREATE INDEX ix_download_job_state ON download_job (state);
CREATE INDEX ix_download_job_target ON download_job (target_ref);

-- Tags the source knows, used by the publication when the file itself has none (containers that cannot be tagged, such as WebM).
ALTER TABLE publish_job ADD COLUMN hint_title TEXT;
ALTER TABLE publish_job ADD COLUMN hint_artist TEXT;
ALTER TABLE publish_job ADD COLUMN hint_album TEXT;
ALTER TABLE publish_job ADD COLUMN hint_track INTEGER;
