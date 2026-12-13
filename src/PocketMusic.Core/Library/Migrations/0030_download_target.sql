-- The target of a download job: a new track (every job before this script) or a replacement candidate for an existing track,
-- bound to the version of its primary file it expects to replace. A candidate never publishes a new track: its verified file is
-- handed from staging to the logical replacement journal (file_swap) with swap_kind as the journal kind.
ALTER TABLE download_job ADD COLUMN target_kind TEXT NOT NULL DEFAULT 'new_track'
    CHECK (target_kind IN ('new_track', 'replacement'));
ALTER TABLE download_job ADD COLUMN target_track_id INTEGER;
ALTER TABLE download_job ADD COLUMN expected_file_id INTEGER;
ALTER TABLE download_job ADD COLUMN expected_sha256 TEXT;
ALTER TABLE download_job ADD COLUMN swap_kind TEXT CHECK (swap_kind IS NULL OR swap_kind IN ('repair', 'manual', 'upgrade'));

-- Repairs queued by an earlier version carry their target only in target_ref: pocketmusic-repair:<file ID>:<SHA-256>[:<format>].
UPDATE download_job SET
    target_kind = 'replacement',
    swap_kind = 'repair',
    target_track_id = track_id,
    expected_file_id = CAST(substr(target_ref, 20, instr(substr(target_ref, 20), ':') - 1) AS INTEGER),
    expected_sha256 = substr(target_ref, 20 + instr(substr(target_ref, 20), ':'), 64)
WHERE target_ref GLOB 'pocketmusic-repair:[0-9]*:*' AND track_id IS NOT NULL;

CREATE INDEX ix_download_job_replacement ON download_job(target_track_id) WHERE target_kind = 'replacement';
