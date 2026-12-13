-- Lyrics read from the tags of the files, and the files already looked at.
CREATE TABLE lyrics (
    recording_id INTEGER PRIMARY KEY REFERENCES recording (id) ON DELETE CASCADE,
    plain TEXT,
    synced_lrc TEXT,
    source TEXT NOT NULL,
    fetched_at INTEGER NOT NULL,
    CHECK (plain IS NOT NULL OR synced_lrc IS NOT NULL)
);

CREATE TABLE lyrics_probe (
    file_id INTEGER PRIMARY KEY REFERENCES file (id) ON DELETE CASCADE,
    mtime INTEGER NOT NULL
);
