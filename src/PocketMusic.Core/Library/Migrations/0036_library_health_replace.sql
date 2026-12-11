-- «Найти копию лучше» down to the replacement, the album replaced whole, files sent by the owner held
-- as replacement candidates, and the tags in the old encoding. Times are Unix milliseconds (UTC).

-- A copy the owner chose in «Найти копию лучше»: the download job, the candidate as the source showed it (for a refusal) and the quality
-- it declared (for «Качество не подтвердилось» after the download). album_id: the album replacement the job belongs to. recording_mbid,
-- source_title, source_album: what the source showed, for the copy check.
CREATE TABLE better_copy_job (
    job_id INTEGER PRIMARY KEY,
    track_id INTEGER NOT NULL,
    candidate_key TEXT NOT NULL,
    source_size INTEGER,
    source_format TEXT,
    codec TEXT NOT NULL,
    kbps REAL,
    linked_album INTEGER NOT NULL DEFAULT 0 CHECK (linked_album IN (0, 1)),
    album_id INTEGER,
    staged_path TEXT,
    recording_mbid TEXT,
    source_title TEXT,
    source_album TEXT,
    created_at INTEGER NOT NULL
);
CREATE INDEX ix_better_copy_job_album ON better_copy_job (album_id);

-- An album replaced whole: its tracks download into staging, and only when all are there
-- the group goes to the replacement journal at once. state: downloading, submitted (the journal decides, swap_id), replaced, waiting (the
-- journal keeps it in «Нужна проверка»), rejected, cancelled.
CREATE TABLE album_replacement (
    id INTEGER PRIMARY KEY,
    release_id INTEGER NOT NULL,
    candidate_key TEXT NOT NULL,
    state TEXT NOT NULL CHECK (state IN ('downloading', 'submitted', 'replaced', 'waiting', 'rejected', 'cancelled')),
    reason TEXT,
    position INTEGER,
    swap_id INTEGER,
    -- The tracks of the album: the album is submitted only once each of them has its queued copy.
    track_count INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL
);

-- A file of an import that is a replacement candidate for a track: it stays in the
-- private staging of the import (staging_path), out of the batch folder, until the journal owns it (swap_id). released: the check said
-- «другая запись», and the file goes on as a new track.
CREATE TABLE import_hold (
    item_id INTEGER PRIMARY KEY,
    batch_id INTEGER NOT NULL,
    track_id INTEGER NOT NULL,
    expected_file_id INTEGER NOT NULL,
    expected_sha256 TEXT NOT NULL,
    staging_path TEXT NOT NULL,
    swap_id INTEGER,
    released INTEGER NOT NULL DEFAULT 0 CHECK (released IN (0, 1)),
    created_at INTEGER NOT NULL
);
CREATE INDEX ix_import_hold_batch ON import_hold (batch_id);

-- The decision of the copy check for each staged file of a replacement (same_version, needs_review, different_recording) and its
-- reason, so that a group in «Нужна проверка» names the track that needs a look.
ALTER TABLE file_swap ADD COLUMN copy_decision TEXT;
ALTER TABLE file_swap ADD COLUMN copy_reason TEXT;
-- The download a file of a group came from (a track of an album replaced whole): the origin of the new file in «О треке».
ALTER TABLE file_swap ADD COLUMN source_job_id INTEGER;

-- Whether the indexing of a file read its single-byte tags as cp1251: «Теги в старой кодировке». The MP3 files
-- indexed before this version are read again by the facts pass of the scanner.
ALTER TABLE file ADD COLUMN fact_legacy_tags INTEGER CHECK (fact_legacy_tags IN (0, 1));
UPDATE file SET facts_read_at = NULL WHERE codec = 'mp3';

-- «Исправить теги» of a file with tags in the old encoding: the rewrite and the copy of the file before it, for «Отменить». state: writing
-- (written before any copy is made; a killed process leaves it, and the next start settles it by the bytes of the file), done (the file
-- has the new tags and the index knows them). sha_after: the bytes of the hidden copy once it carries the new tags.
CREATE TABLE legacy_tags_fix (
    file_id INTEGER PRIMARY KEY,
    part_path TEXT NOT NULL,
    backup_path TEXT NOT NULL,
    sha_before TEXT NOT NULL,
    sha_after TEXT,
    state TEXT NOT NULL CHECK (state IN ('writing', 'done')),
    created_at INTEGER NOT NULL
);

-- «Найти обложки» and «Найти тексты» started again count only the items of the new batch; the items of a finished one stay with their
-- outcome instead of being deleted, so that retrying one album keeps «Сервис недоступен» of the others.
ALTER TABLE health_batch_item ADD COLUMN in_batch INTEGER NOT NULL DEFAULT 1 CHECK (in_batch IN (0, 1));
