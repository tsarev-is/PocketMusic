-- Playback snapshots. Times are Unix milliseconds (UTC).
CREATE TABLE playback_state (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    current_entry_id INTEGER,
    position_ms INTEGER NOT NULL CHECK (position_ms >= 0),
    shuffle INTEGER NOT NULL CHECK (shuffle IN (0, 1)),
    shuffle_seed INTEGER NOT NULL,
    repeat_mode INTEGER NOT NULL CHECK (repeat_mode BETWEEN 0 AND 2),
    source_type TEXT,
    source_id TEXT,
    source_title TEXT,
    updated_at INTEGER NOT NULL,
    ended INTEGER NOT NULL DEFAULT 0 CHECK (ended IN (0, 1)),
    stop_after_current INTEGER NOT NULL DEFAULT 0 CHECK (stop_after_current IN (0, 1))
);

CREATE TABLE queue_entry (
    entry_id INTEGER PRIMARY KEY,
    seq INTEGER NOT NULL UNIQUE,
    track_id INTEGER NOT NULL,
    part TEXT NOT NULL CHECK (part IN ('manual', 'source')),
    source_index INTEGER NOT NULL
);
