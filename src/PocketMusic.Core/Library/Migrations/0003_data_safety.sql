-- Data safety: the publication journal and the state of the backup parts. Times are Unix milliseconds (UTC).

-- One row per file that goes into Library/. The track is created only in the transaction that sets state = 'published'.
-- staging = 1: source_path is the app's private copy (content:// input, download), deleted after 'published'.
-- remove_source_after_publish = 1: source_path is a file on shared storage that is removed after 'published'.
-- cleaned = 0 on a published job: staging, the moved source or the media index notification may still be pending.
CREATE TABLE publish_job (
    id INTEGER PRIMARY KEY,
    kind TEXT NOT NULL CHECK (kind IN ('share', 'picker', 'inbox', 'move', 'copy', 'download')),
    source_path TEXT NOT NULL,
    source_sha256 TEXT NOT NULL,
    source_size INTEGER NOT NULL,
    source_mtime INTEGER,
    staging INTEGER NOT NULL DEFAULT 0 CHECK (staging IN (0, 1)),
    remove_source_after_publish INTEGER NOT NULL DEFAULT 0 CHECK (remove_source_after_publish IN (0, 1)),
    target_path TEXT NOT NULL,
    part_sha256 TEXT,
    state TEXT NOT NULL CHECK (state IN ('copying', 'copied', 'renamed', 'published', 'failed')),
    error_code TEXT,
    media_scanned INTEGER NOT NULL DEFAULT 0 CHECK (media_scanned IN (0, 1)),
    cleaned INTEGER NOT NULL DEFAULT 0 CHECK (cleaned IN (0, 1)),
    file_id INTEGER,
    provenance_source_id TEXT,
    provenance_url TEXT,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);
CREATE UNIQUE INDEX ux_publish_job_target ON publish_job (target_path) WHERE state IN ('copying', 'copied', 'renamed');
CREATE INDEX ix_publish_job_state ON publish_job (state, cleaned);

-- State of this phone's backup parts: not copied into a backup.
CREATE TABLE backup_status (
    part TEXT PRIMARY KEY CHECK (part IN ('open', 'private')),
    last_success_at INTEGER,
    last_attempt_at INTEGER,
    last_error_code TEXT,
    last_snapshot_id TEXT
);
