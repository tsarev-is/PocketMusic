-- «Есть копии лучше» keeps the copy it found, the check follows «Достаточное качество», and single tracks are checked too.
-- Times are Unix milliseconds (UTC).

-- goal: «Достаточное качество» of the last look (0 «Обычное», 1 «MP3 320», 2 «Без потерь»); a look under a lower goal is made again.
ALTER TABLE album_quality_check ADD COLUMN goal INTEGER;

-- copy_json: the copy found (its tracklist, the copy with its tracks, and the track of the library at each position), so that «Заменить»
-- downloads that very copy; NULL for an offer of an older version, which searches again. unavailable_at: when the copy could not be fetched
-- (its peer offline or no longer sharing it); the offer stays.
ALTER TABLE album_quality_offer ADD COLUMN copy_json TEXT;
ALTER TABLE album_quality_offer ADD COLUMN unavailable_at INTEGER;
-- versions: the primary file of each track the copy was weighed against, with its size and modification time
-- ('track:file:size:mtime,...'): «Заменить» queues the copy only while the files are these.
ALTER TABLE album_quality_offer ADD COLUMN versions TEXT;

-- The single tracks (without an album, or the only track of theirs), as album_quality_check. file_id: the primary file of the last look.
CREATE TABLE track_quality_check (
    track_id INTEGER PRIMARY KEY REFERENCES track (id) ON DELETE CASCADE,
    asked_at INTEGER,
    checked_at INTEGER,
    file_id INTEGER,
    goal INTEGER,
    refused_codec TEXT,
    refused_kbps REAL
);

-- The better copy of a single track, until its file changes, the owner answers or a later look finds nothing. candidate_key: the copy as the
-- refusals of the replacement name it; copy_json: the result of its source. version: the size and modification time of the file the copy was
-- weighed against ('size:mtime'). job_id: the last download «Заменить» queued for this offer, which tells whether the copy came.
CREATE TABLE track_quality_offer (
    track_id INTEGER PRIMARY KEY REFERENCES track (id) ON DELETE CASCADE,
    file_id INTEGER NOT NULL,
    version TEXT,
    job_id INTEGER,
    candidate_key TEXT NOT NULL,
    source TEXT NOT NULL,
    codec TEXT NOT NULL,
    kbps REAL,
    quality TEXT NOT NULL,
    current_quality TEXT NOT NULL,
    copy_json TEXT,
    unavailable_at INTEGER,
    found_at INTEGER NOT NULL
);
