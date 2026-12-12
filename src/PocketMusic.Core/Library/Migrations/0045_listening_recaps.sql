-- «Итоги» of a calendar month and «Мой год», made on the phone from the listening journal. They are a digest of the
-- listening history, so they go only to the encrypted part of a backup (TableClasses).

-- kind 'month': one issue for a calendar month, made once. kind 'year': one row for a year, written anew every day of December until the
-- final issue of 1 January. period_start, period_end: the first and the last day the issue counts (yyyy-MM-dd), by the local day a listen
-- began. generated_at: Unix milliseconds (UTC) of the last writing. payload_json: RecapData, numbers and IDs of artists, albums and tracks
-- without their names. playlist_id: the playlist of the kind 'generated' with the top tracks, made again from payload_json when it is gone.
CREATE TABLE recap (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    kind TEXT NOT NULL CHECK (kind IN ('month', 'year')),
    period_start TEXT NOT NULL,
    period_end TEXT NOT NULL,
    generated_at INTEGER NOT NULL,
    payload_json TEXT NOT NULL,
    playlist_id INTEGER,
    UNIQUE (kind, period_start)
);
