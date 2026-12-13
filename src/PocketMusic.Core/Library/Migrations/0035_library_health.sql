-- The report «Здоровье библиотеки» and its fixes. Times are Unix milliseconds (UTC).

-- Files in Library/ and Inbox/ whose container the library does not take (WMA, APE, WAV...). Only the scanner of the collection
-- writes them; a file offered through «Поделиться» or «Добавить файлы» is skipped by the import and never lands here.
CREATE TABLE unsupported_file (
    path TEXT PRIMARY KEY,
    container TEXT NOT NULL,
    size INTEGER NOT NULL,
    mtime INTEGER NOT NULL,
    seen_at INTEGER NOT NULL
);
-- The files skipped before this version are looked at again by the next scan, so that they reach the report.
DELETE FROM scan_skip WHERE code = 'LIB-UNSUPPORTED';

-- «Не показывать» and «Это разные треки». subject_key: the SHA-256 of a file (upscale, below_target), the path of an
-- unsupported file, or the ordered pair «sha|sha» of two files (duplicate_pair), so that a move of the files keeps the choice.
CREATE TABLE health_dismissal (
    kind TEXT NOT NULL CHECK (kind IN ('duplicate_pair', 'upscale', 'unsupported', 'below_target')),
    subject_key TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    PRIMARY KEY (kind, subject_key)
);

-- A candidate refused for one version of the primary file of a track (by the owner or by the check on the phone).
-- candidate_key: «source:id», «soulseek:peer:path» or «sha256:...» of a file the owner sent. The refusal is lifted only by another
-- primary file, another size or format at the source, or a newer verifier for a refusal of the check.
CREATE TABLE replacement_rejection (
    id INTEGER PRIMARY KEY,
    candidate_key TEXT NOT NULL,
    track_id INTEGER NOT NULL REFERENCES track (id) ON DELETE CASCADE,
    expected_file_id INTEGER NOT NULL,
    reason TEXT NOT NULL CHECK (reason IN ('owner', 'different_recording', 'not_confirmed')),
    verifier_version INTEGER,
    source_size INTEGER,
    source_format TEXT,
    created_at INTEGER NOT NULL,
    UNIQUE (candidate_key, track_id)
);
CREATE INDEX ix_replacement_rejection_track ON replacement_rejection (track_id);

-- The merge of a group of possible duplicates: one transaction, and the previous references for «Отменить».
CREATE TABLE duplicate_merge (
    id INTEGER PRIMARY KEY,
    kept_track_id INTEGER NOT NULL,
    created_at INTEGER NOT NULL,
    undone_at INTEGER
);

-- kind trashed: ref_a = track; playlist_item: ref_a = playlist_item.entry_id, old_track = the track before;
-- play_event: ref_a = event, old_track and old_recording; feedback: ref_a = the row added for the kept recording;
-- listen_stats: ref_a = track, ref_b = play_count, extra = last_played_at_utc of the row before (no row: ref_b NULL).
CREATE TABLE duplicate_merge_move (
    merge_id INTEGER NOT NULL REFERENCES duplicate_merge (id) ON DELETE CASCADE,
    kind TEXT NOT NULL CHECK (kind IN ('trashed', 'playlist_item', 'play_event', 'feedback', 'listen_stats')),
    ref_a INTEGER NOT NULL,
    ref_b INTEGER,
    old_track INTEGER,
    old_recording INTEGER,
    extra INTEGER
);
CREATE INDEX ix_duplicate_merge_move ON duplicate_merge_move (merge_id);

-- A batch of the report («Найти обложки», «Найти тексты») that goes on after the process was unloaded.
-- subject_id: a release for covers, a track for lyrics.
CREATE TABLE health_batch_item (
    kind TEXT NOT NULL CHECK (kind IN ('covers', 'lyrics')),
    subject_id INTEGER NOT NULL,
    state TEXT NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'found', 'not_found', 'failed')),
    updated_at INTEGER NOT NULL,
    PRIMARY KEY (kind, subject_id)
);

-- «Распознать» of a file with a fingerprint: AcoustID is asked first and out of turn; the search by tags and identifiers starts only
-- after its outcome, and the row goes away then.
CREATE TABLE health_recognize (
    file_id INTEGER PRIMARY KEY REFERENCES file (id) ON DELETE CASCADE,
    requested_at INTEGER NOT NULL
);

-- Whether the tags of a file carry a title (0: the title comes from the file name; NULL: not read yet). The facts of the files indexed
-- before this version are read again by the facts pass of the scanner, in portions in the background; until then they are not judged.
ALTER TABLE file ADD COLUMN fact_title INTEGER CHECK (fact_title IN (0, 1));
UPDATE file SET facts_read_at = NULL;

-- The primary file is the sound of a video clip and the album track linked to it is known (album_video_id): «Ниже цели качества» lists
-- the track with «звук из клипа» at any bitrate. Written by whoever learns the link (the search of the sources). The link holds for
-- the bytes it was learnt for (file_sha256): a replaced or rewritten file is no longer known to be the clip.
CREATE TABLE clip_counterpart (
    file_id INTEGER PRIMARY KEY REFERENCES file (id) ON DELETE CASCADE,
    file_sha256 TEXT NOT NULL,
    album_video_id TEXT NOT NULL,
    found_at INTEGER NOT NULL
);

-- «Не показывать для этого файла» of a file hidden before its hash was known follows the file to its SHA-256.
CREATE TRIGGER health_dismissal_hashed AFTER UPDATE OF sha256 ON file WHEN new.sha256 IS NOT NULL BEGIN
    UPDATE OR IGNORE health_dismissal SET subject_key = new.sha256 WHERE kind = 'upscale' AND subject_key = 'file:' || new.id;
END;
