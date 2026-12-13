-- An album header and its tracks share one commit and one undo. A single-track swap has no header.
CREATE TABLE file_swap (
    id INTEGER PRIMARY KEY,
    parent_id INTEGER REFERENCES file_swap(id),
    track_id INTEGER REFERENCES track(id),
    position INTEGER,
    kind TEXT NOT NULL CHECK (kind IN ('repair', 'manual', 'upgrade', 'import')),
    state TEXT NOT NULL CHECK (state IN ('review', 'pending', 'switched', 'retired', 'done', 'cancelled', 'expired')),
    expected_file_id INTEGER,
    expected_sha256 TEXT,
    expected_mtime INTEGER,
    previous_path TEXT,
    trash_path TEXT,
    new_file_id INTEGER,
    new_sha256 TEXT,
    staging_path TEXT,
    target_path TEXT,
    undo_of INTEGER REFERENCES file_swap(id),
    operation TEXT,
    grant_epoch INTEGER,
    created_at INTEGER NOT NULL,
    retired_at INTEGER,
    previous_removed INTEGER NOT NULL DEFAULT 0,
    discard_previous INTEGER NOT NULL DEFAULT 0,
    notified INTEGER NOT NULL DEFAULT 0,
    -- 1: the system media index confirmed the scan of both paths after the switch; 2: also the old path after retirement.
    media_scanned INTEGER NOT NULL DEFAULT 0,
    review_as_new INTEGER NOT NULL DEFAULT 0,
    imported INTEGER NOT NULL DEFAULT 0,
    -- The track that holds an import candidate published as new (a retry finds its own earlier publication by hash).
    added_track_id INTEGER,
    -- The owner has seen an expired review («Срок решения истёк») and removed it from «Нужна проверка».
    dismissed INTEGER NOT NULL DEFAULT 0,
    error_code TEXT,
    error_position INTEGER,
    download_job_id INTEGER,
    CHECK ((operation IS NULL) = (grant_epoch IS NULL)),
    CHECK (track_id IS NULL OR (expected_file_id IS NOT NULL AND expected_sha256 IS NOT NULL)),
    UNIQUE (parent_id, track_id)
);
CREATE INDEX ix_file_swap_work ON file_swap(state, parent_id);
CREATE INDEX ix_file_swap_previous ON file_swap(expected_file_id) WHERE previous_removed=0;
CREATE INDEX ix_file_swap_target ON file_swap(target_path) WHERE state='pending';
CREATE UNIQUE INDEX ux_file_swap_download ON file_swap(download_job_id) WHERE download_job_id IS NOT NULL;

-- Paths that must not be discovered as library audio, even between physical steps of a swap.
CREATE VIEW v_file_swap_scan_exclusion AS
SELECT target_path AS path FROM file_swap WHERE target_path IS NOT NULL AND state IN ('pending','cancelled')
UNION
SELECT f.path FROM file f JOIN file_swap s ON s.expected_file_id=f.id
WHERE s.state IN ('switched','retired','done') AND s.previous_removed=0
  AND NOT EXISTS (
      SELECT 1 FROM track_file tf WHERE tf.file_id=f.id AND NOT EXISTS (
          SELECT 1 FROM file_swap active WHERE active.expected_file_id=f.id
            AND active.track_id=tf.track_id AND active.state='switched' AND tf.is_primary=0));

-- The sharing catalogue lists primary published audio only.
CREATE VIEW v_shareable_file AS
SELECT DISTINCT f.id, f.path, f.size FROM track_file tf
JOIN file f ON f.id=tf.file_id JOIN track t ON t.id=tf.track_id
LEFT JOIN release r ON r.id=t.release_id
WHERE tf.is_primary=1 AND f.publish_state='published'
  AND t.state='active' AND t.hidden_at IS NULL AND r.hidden_at IS NULL;
