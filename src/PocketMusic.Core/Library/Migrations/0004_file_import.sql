-- File import: one batch per share, pick or folder step; one item per file. Times are Unix milliseconds (UTC).
-- Service state of this phone: not copied into a backup.

-- errors_seen: how many of the failed items the owner has already looked at in the «Импорт» sheet.
-- summarized: the summary snackbar of the finished batch has been shown.
-- session: the process that created the batch. A batch of another session that was cut off by a kill is recovered at the
-- next start; a batch of the running session is still being received and is left alone.
CREATE TABLE import_batch (
    id INTEGER PRIMARY KEY,
    origin TEXT NOT NULL CHECK (origin IN ('share', 'picker', 'first_run_move', 'first_run_copy')),
    created_at INTEGER NOT NULL,
    total INTEGER NOT NULL DEFAULT 0,
    published INTEGER NOT NULL DEFAULT 0,
    failed INTEGER NOT NULL DEFAULT 0,
    errors_seen INTEGER NOT NULL DEFAULT 0,
    summarized INTEGER NOT NULL DEFAULT 0 CHECK (summarized IN (0, 1)),
    session TEXT
);

-- source_ref: the content:// address for share and pick, the file path for a folder step. staging_path: the app's private copy.
-- parent_id: the archive an item was unpacked from. detail: free text of the reason (the path of a source that stays,
-- the space needed and free).
CREATE TABLE import_item (
    id INTEGER PRIMARY KEY,
    batch_id INTEGER NOT NULL,
    parent_id INTEGER,
    display_name TEXT NOT NULL,
    source_ref TEXT NOT NULL,
    staging_path TEXT,
    sha256 TEXT,
    size INTEGER,
    kind TEXT NOT NULL DEFAULT 'other' CHECK (kind IN ('audio', 'zip', 'image', 'other')),
    state TEXT NOT NULL CHECK (state IN ('receiving', 'staged', 'waiting_access', 'extracting', 'publishing', 'done', 'duplicate', 'already_in_library', 'skipped', 'failed')),
    reason TEXT,
    detail TEXT,
    publish_job_id INTEGER,
    track_id INTEGER,
    created_at INTEGER NOT NULL
);
CREATE INDEX ix_import_item_batch ON import_item (batch_id, id);
CREATE INDEX ix_import_item_state ON import_item (state);
