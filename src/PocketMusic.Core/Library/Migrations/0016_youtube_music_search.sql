-- The state of the «Найти и скачать» screen, the queue a preview replaced, and the wishlist.
-- Times are Unix milliseconds (UTC).

-- The screen state that survives the end of the process (one row): what the owner typed, the chip, the scroll and the
-- results shown, so that opening the app shows them again without a network request. results_json is a snapshot of the
-- shown cards (the copy ids included).
CREATE TABLE search_session (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    query TEXT NOT NULL,
    chip TEXT NOT NULL,
    scroll REAL NOT NULL DEFAULT 0,
    results_json TEXT,
    updated_at INTEGER NOT NULL
);

-- A preview is playing (one row). The queue, the current track, the modes and the position before the preview are kept in
-- playback_state and queue_entry, which are not written while the row exists; this row says that the owner was in a preview, at
-- which position of the saved track, and whether the music played before it. A process killed during the preview finds the row
-- at the next start: the saved queue is restored paused and the row is deleted.
CREATE TABLE preview_snapshot (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    position_ms INTEGER NOT NULL,
    was_playing INTEGER NOT NULL CHECK (was_playing IN (0, 1)),
    created_at INTEGER NOT NULL
);

-- «Желаемое»: a recording the owner wants and does not have. One row per copy reference (source and its id).
CREATE TABLE wishlist_item (
    id INTEGER PRIMARY KEY,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    url TEXT,
    title TEXT NOT NULL,
    artist TEXT,
    album TEXT,
    duration_ms INTEGER,
    created_at INTEGER NOT NULL,
    UNIQUE (source, source_id)
);
CREATE INDEX ix_wishlist_item_created ON wishlist_item (created_at DESC, id DESC);
