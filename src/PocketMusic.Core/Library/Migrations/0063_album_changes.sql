-- Scattered tracks gathered into albums, and the covers of albums written into their files: changes of several files that happen together.
-- Times are Unix milliseconds (UTC).

-- What was looked at together: one import ('batch:<id>') or one folder of the collection ('folder:<path>'). stamp: the files and the recordings
-- known when it was looked at; another stamp (a file arrived, a recording was recognized) makes the pass look again.
CREATE TABLE album_cohort (
    id INTEGER PRIMARY KEY,
    key TEXT NOT NULL UNIQUE,
    stamp TEXT,
    checked_at INTEGER
);

-- kind: regroup (tags, order and places of the tracks of an album) or cover (its picture in the files).
-- state: offer (several editions fit: the owner chooses), planned (decided, the files are not touched), installing (finished copies go to their new
-- places, the library still names the old ones), switched (the library names the new files, the old ones are being removed), done, cancelled.
-- decision: undone («Вернуть как было»), kept («Оставить как есть»), accepted («Принять все»); it is final for the files of the change.
-- undo_of: the change this one takes back. candidates: the editions of an offer (JSON). problem: why the last try did not finish.
CREATE TABLE album_change (
    id INTEGER PRIMARY KEY,
    kind TEXT NOT NULL CHECK (kind IN ('regroup', 'cover')),
    state TEXT NOT NULL CHECK (state IN ('offer', 'planned', 'installing', 'switched', 'done', 'cancelled')),
    decision TEXT CHECK (decision IN ('undone', 'kept', 'accepted')),
    automatic INTEGER NOT NULL DEFAULT 1 CHECK (automatic IN (0, 1)),
    undo_of INTEGER REFERENCES album_change (id) ON DELETE CASCADE,
    cohort TEXT,
    release_id INTEGER REFERENCES release (id) ON DELETE SET NULL,
    release_mbid TEXT,
    group_mbid TEXT,
    title TEXT,
    artist TEXT,
    matched INTEGER NOT NULL DEFAULT 0,
    total INTEGER NOT NULL DEFAULT 0,
    candidates TEXT,
    problem TEXT,
    attempts INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);
CREATE INDEX ix_album_change_state ON album_change (state, decision);

-- One file of a change. disc, position: its place in the edition; evidence: recording, position or copy. lesser_of: the better copy of the same track,
-- the one peers see. edit, undo: tags (JSON of TagEdit) to write and to put back. part_path: the finished copy beside its new place,
-- which the library names while the place still holds the old file of another track. aside_path: the hidden name the old file waits under until all
-- the new files were read in their places.
-- tidy_undo, tidy_album: what the record of the tidied names held before the change. was_primary: the track played this copy before the better one
-- took its place. source_sha: the bytes the change was decided for; another file at the same path ends the change. problem: changed when another
-- program replaced the new file before the change was finished: the file is left as it is, and the undo does not touch it.
CREATE TABLE album_change_member (
    change_id INTEGER NOT NULL REFERENCES album_change (id) ON DELETE CASCADE,
    file_id INTEGER NOT NULL REFERENCES file (id) ON DELETE CASCADE,
    disc INTEGER,
    position INTEGER,
    evidence TEXT,
    lesser_of INTEGER REFERENCES file (id) ON DELETE SET NULL,
    edit TEXT NOT NULL,
    undo TEXT,
    old_path TEXT NOT NULL,
    new_path TEXT NOT NULL,
    source_sha TEXT,
    old_sha TEXT,
    new_sha TEXT,
    part_path TEXT,
    aside_path TEXT,
    tidy_undo TEXT,
    tidy_album TEXT,
    was_primary INTEGER NOT NULL DEFAULT 0 CHECK (was_primary IN (0, 1)),
    problem TEXT CHECK (problem IN ('changed')),
    PRIMARY KEY (change_id, file_id)
);
CREATE INDEX ix_album_change_member_file ON album_change_member (file_id);

-- The cover of a tidied album is in its files too: the change that wrote it.
ALTER TABLE tidy_cover ADD COLUMN change_id INTEGER REFERENCES album_change (id) ON DELETE SET NULL;

-- An original on its way to the previous copies: the file row has its bytes (its path is where they are now, under no track), new_file_id is the file
-- that took its place. The row goes when the stored copy was read and is listed in file_swap.
CREATE TABLE displaced_file (
    file_id INTEGER PRIMARY KEY REFERENCES file (id) ON DELETE CASCADE,
    new_file_id INTEGER NOT NULL,
    sha256 TEXT NOT NULL,
    new_sha256 TEXT NOT NULL,
    previous_path TEXT NOT NULL,
    created_at INTEGER NOT NULL
);

-- displaced: the previous copy is the original of a file whose tags or place the app changed. Its former path is not kept free for it.
ALTER TABLE file_swap ADD COLUMN displaced INTEGER NOT NULL DEFAULT 0 CHECK (displaced IN (0, 1));

-- While the files of a change pass to their places the scanner leaves them alone: it takes neither a copy the library does not name yet for a new
-- track, nor an old file that is still to be removed, nor a place that is empty for a moment for a missing file. A place another program took
-- (problem) is read at once: the change is done only when the library knows what is there.
DROP VIEW v_file_swap_scan_exclusion;
CREATE VIEW v_file_swap_scan_exclusion AS
SELECT target_path AS path FROM file_swap WHERE target_path IS NOT NULL AND state IN ('pending','cancelled')
UNION
SELECT f.path FROM file f JOIN file_swap s ON s.expected_file_id=f.id
WHERE s.state IN ('switched','retired','done') AND s.previous_removed=0
  AND NOT EXISTS (
      SELECT 1 FROM track_file tf WHERE tf.file_id=f.id AND NOT EXISTS (
          SELECT 1 FROM file_swap active WHERE active.expected_file_id=f.id
            AND active.track_id=tf.track_id AND active.state='switched' AND tf.is_primary=0))
UNION
SELECT m.new_path FROM album_change_member m JOIN album_change g ON g.id=m.change_id WHERE g.state IN ('installing','switched') AND m.problem IS NULL
UNION
SELECT m.part_path FROM album_change_member m JOIN album_change g ON g.id=m.change_id WHERE g.state='switched' AND m.part_path IS NOT NULL
UNION
SELECT m.old_path FROM album_change_member m JOIN album_change g ON g.id=m.change_id WHERE g.state='switched' AND m.problem IS NULL
  AND NOT EXISTS (SELECT 1 FROM album_change_member p WHERE p.change_id=m.change_id AND p.new_path=m.old_path AND p.problem IS NOT NULL);

-- New tags do not change the sound: the fingerprint and the measurements stay when the bytes are the ones a change of the album wrote.
DROP TRIGGER analysis_replaced;
CREATE TRIGGER analysis_replaced AFTER UPDATE OF sha256,container,codec,sample_rate,channels,duration_ms,bitrate ON file
BEGIN
    UPDATE file_analysis SET state='pending',generation=generation+1,waiting_file=0,analyzer_version=NULL,
        loudness_lufs=NULL,true_peak=NULL,rg_track_gain_calc=NULL,r128_hist=NULL,fingerprint=NULL,fp_duration_ms=NULL,
        band_limit_hz=NULL,analyzed_at=NULL,error_code=NULL,acoustid_state='none',acoustid_recording_mbid=NULL,
        identity_by_fingerprint=0,attempts=0,retry_at=0,decode_attempts=0,transient_failures=0,decode_after=0
    WHERE file_id=new.id AND (new.sha256<>content_sha OR new.container<>old.container OR new.codec<>old.codec
        OR new.sample_rate IS NOT old.sample_rate OR new.channels IS NOT old.channels OR new.bitrate IS NOT old.bitrate
        OR new.duration_ms IS NOT old.duration_ms)
      AND NOT EXISTS(SELECT 1 FROM enrichment_item e WHERE e.file_id=new.id
          AND e.write_state='swapped' AND new.sha256 IN (e.write_sha,e.write_old_sha))
      AND NOT EXISTS(SELECT 1 FROM album_change_member m JOIN album_change g ON g.id=m.change_id
          WHERE m.file_id=new.id AND m.new_sha=new.sha256 AND g.state IN ('installing','switched'));
    UPDATE file_analysis SET content_sha=new.sha256 WHERE file_id=new.id AND new.sha256 IS NOT NULL AND content_sha IS NOT new.sha256;
END;
