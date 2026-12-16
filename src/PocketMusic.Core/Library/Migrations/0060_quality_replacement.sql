-- «Заменять автоматически»: a better copy the check found for sure is downloaded and put in place of the files without a press.
-- Times are Unix milliseconds (UTC).

-- auto_replace: a download of the automatic replacement. While it carries its permission (grant_epoch) only the background work of the
-- replacement runs it; neither the queue of the owner nor the screen «Загрузки» shows it.
ALTER TABLE download_job ADD COLUMN auto_replace INTEGER NOT NULL DEFAULT 0;

-- grant_epoch: the permission an automatic replacement of an album was started with; NULL for one the owner started. Such an album is replaced
-- whole or not at all, and only while the permission is the same.
ALTER TABLE album_replacement ADD COLUMN grant_epoch INTEGER;

-- Each automatic replacement of an album (album_replacement_id) or of a single track (job_id), for «Заменено автоматически» and its
-- «Вернуть прежнюю». found_at: the offer it was made for, which is not tried again by itself. codec, kbps: the quality of the copy, which the
-- album or the track is not offered again after «Вернуть прежнюю».
CREATE TABLE quality_replacement (
    id INTEGER PRIMARY KEY,
    release_id INTEGER REFERENCES release (id) ON DELETE CASCADE,
    track_id INTEGER REFERENCES track (id) ON DELETE CASCADE,
    found_at INTEGER NOT NULL,
    album_replacement_id INTEGER,
    job_id INTEGER,
    source TEXT NOT NULL,
    codec TEXT NOT NULL,
    kbps REAL,
    quality TEXT NOT NULL,
    previous_quality TEXT NOT NULL,
    started_at INTEGER NOT NULL,
    restored_at INTEGER,
    CHECK ((release_id IS NULL) <> (track_id IS NULL))
);
CREATE INDEX quality_replacement_release ON quality_replacement (release_id);
CREATE INDEX quality_replacement_track ON quality_replacement (track_id);

-- What the automatic replacement spent on a calendar day of the phone: the copies started (an album is one) and the traffic.
CREATE TABLE quality_replacement_budget (
    day_local TEXT PRIMARY KEY,
    items INTEGER NOT NULL DEFAULT 0,
    bytes INTEGER NOT NULL DEFAULT 0
);

-- v0, nominal: what the source declared of a copy on its way, which the measure of the downloaded file is compared with: a copy its source
-- names V0, and a bitrate that is only the rule of its source (YouTube Music names no format).
ALTER TABLE better_copy_job ADD COLUMN v0 INTEGER NOT NULL DEFAULT 0;
ALTER TABLE better_copy_job ADD COLUMN nominal INTEGER NOT NULL DEFAULT 0;
