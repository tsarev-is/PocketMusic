-- «Искать альбомы в лучшем качестве»: about once a month the app looks for a better copy of each downloaded album, and offers it.
-- Times are Unix milliseconds (UTC). The consent is a row of operation_grant, made by the owner's first press: without it nothing is asked.

-- asked_at: when the sources were last asked about the album, also when they did not answer; NULL when nothing had to be asked.
-- checked_at: the last look that came to an answer. files: the tracks of the album and their files at that look («track:file,…»): an album
-- that changed since is looked at again. refused_codec, refused_kbps: the quality of the last copy the owner answered with «Не предлагать».
CREATE TABLE album_quality_check (
    release_id INTEGER PRIMARY KEY REFERENCES release (id) ON DELETE CASCADE,
    asked_at INTEGER,
    checked_at INTEGER,
    files TEXT,
    refused_codec TEXT,
    refused_kbps REAL
);

-- The better copy found, until the album changes, the owner answers or a later look finds nothing. quality and current_quality are captions
-- («MP3 320»), coverage is «12/12».
CREATE TABLE album_quality_offer (
    release_id INTEGER PRIMARY KEY REFERENCES release (id) ON DELETE CASCADE,
    files TEXT NOT NULL,
    source TEXT NOT NULL,
    codec TEXT NOT NULL,
    kbps REAL,
    quality TEXT NOT NULL,
    current_quality TEXT NOT NULL,
    coverage TEXT,
    found_at INTEGER NOT NULL
);
