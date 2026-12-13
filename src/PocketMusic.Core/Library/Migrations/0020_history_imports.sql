-- History imports. Times are Unix milliseconds (UTC).
-- history_import is one applied (or interrupted) export. Listening rows that came from it are private;
-- playlists and hearts stay in the open tables and only carry the id.

CREATE TABLE history_import (
    id INTEGER PRIMARY KEY,
    batch_key TEXT NOT NULL UNIQUE,
    source TEXT NOT NULL CHECK (source IN ('pending', 'spotify', 'spotify_extended', 'youtube_music', 'm3u', 'csv', 'text')),
    file_hash TEXT NOT NULL,
    state TEXT NOT NULL CHECK (state IN ('running', 'applied', 'interrupted', 'dismissed')),
    phase TEXT NOT NULL DEFAULT 'applying' CHECK (phase IN ('parsing', 'applying', 'done')),
    created_at INTEGER NOT NULL,
    playlist_count INTEGER NOT NULL DEFAULT 0,
    found_count INTEGER NOT NULL DEFAULT 0,
    review_count INTEGER NOT NULL DEFAULT 0,
    missing_count INTEGER NOT NULL DEFAULT 0,
    listen_count INTEGER NOT NULL DEFAULT 0,
    loved_count INTEGER NOT NULL DEFAULT 0,
    wishlist_count INTEGER NOT NULL DEFAULT 0
);

-- Keys of listens that were written, so a later export adds only the new seconds.
CREATE TABLE history_listen (
    id INTEGER PRIMARY KEY,
    history_import_id INTEGER NOT NULL REFERENCES history_import (id) ON DELETE CASCADE,
    track_id INTEGER,
    artist_key TEXT NOT NULL,
    title_key TEXT NOT NULL,
    played_at_sec INTEGER NOT NULL,
    play_event_id INTEGER
);
CREATE UNIQUE INDEX ux_history_listen_track ON history_listen (track_id, played_at_sec) WHERE track_id IS NOT NULL;
CREATE UNIQUE INDEX ux_history_listen_pair ON history_listen (artist_key, title_key, played_at_sec);
CREATE INDEX ix_history_listen_import ON history_listen (history_import_id);

-- Keep the existing copy identities, editions and search results. Batch keys and display labels
-- travel with the open wishlist even when a backup omits private history_import rows.
ALTER TABLE external_item ADD COLUMN added_from TEXT NOT NULL DEFAULT 'search'
    CHECK (added_from IN ('search', 'discography', 'import', 'playlist'));
UPDATE external_item SET added_from = origin;
ALTER TABLE external_item DROP COLUMN origin;
ALTER TABLE external_item RENAME COLUMN added_from TO origin;
ALTER TABLE external_item ADD COLUMN import_batches TEXT NOT NULL DEFAULT '{}';
ALTER TABLE external_item ADD COLUMN recording_key TEXT;
CREATE INDEX ix_external_item_recording_key ON external_item(recording_key);

ALTER TABLE play_event ADD COLUMN history_import_id INTEGER;
ALTER TABLE play_event ADD COLUMN import_weight REAL;
ALTER TABLE play_event ADD COLUMN import_batch TEXT;
CREATE INDEX ix_play_event_history_import ON play_event (history_import_id) WHERE history_import_id IS NOT NULL;
CREATE INDEX ix_play_event_import_batch ON play_event (import_batch) WHERE import_batch IS NOT NULL;

ALTER TABLE feedback ADD COLUMN history_import_id INTEGER;
ALTER TABLE feedback ADD COLUMN import_batch TEXT;
CREATE INDEX ix_feedback_history_import ON feedback (history_import_id) WHERE history_import_id IS NOT NULL;
CREATE INDEX ix_feedback_import_batch ON feedback (import_batch) WHERE import_batch IS NOT NULL;

ALTER TABLE playlist ADD COLUMN history_import_id INTEGER;
ALTER TABLE playlist ADD COLUMN import_batch TEXT;
ALTER TABLE playlist ADD COLUMN import_origin TEXT;
ALTER TABLE playlist ADD COLUMN source_title TEXT;
ALTER TABLE playlist ADD COLUMN composition_hash TEXT;
ALTER TABLE playlist ADD COLUMN origin_label TEXT;
CREATE INDEX ix_playlist_history_import ON playlist (history_import_id) WHERE history_import_id IS NOT NULL;
CREATE INDEX ix_playlist_import_batch ON playlist (import_batch) WHERE import_batch IS NOT NULL;
CREATE UNIQUE INDEX ux_playlist_import_composition ON playlist (import_origin, source_title, composition_hash)
    WHERE composition_hash IS NOT NULL;

-- Grey rows («Нет в коллекции») have no track. The old table required a track, so it is rebuilt.
CREATE TABLE playlist_item_new (
    playlist_id INTEGER NOT NULL REFERENCES playlist (id) ON DELETE CASCADE,
    pos INTEGER NOT NULL,
    track_id INTEGER REFERENCES track (id) ON DELETE CASCADE,
    added_at INTEGER,
    artist TEXT,
    title TEXT,
    album TEXT,
    video_id TEXT,
    PRIMARY KEY (playlist_id, pos)
);
INSERT INTO playlist_item_new (playlist_id, pos, track_id, added_at)
SELECT playlist_id, pos, track_id, added_at FROM playlist_item;
DROP TABLE playlist_item;
ALTER TABLE playlist_item_new RENAME TO playlist_item;
-- Identity is (playlist_id, pos). A repeated track in an export stays repeated.
-- Manual add checks for the track itself, so it still reports «already added».

-- The owner's answer for an uncertain pair, so a later export does not ask again.
CREATE TABLE history_choice (
    pair_key TEXT PRIMARY KEY,
    track_id INTEGER,
    accepted INTEGER NOT NULL CHECK (accepted IN (0, 1))
);

-- Imported plays have no audio route. 'unknown' keeps route statistics about real playback.
CREATE TABLE play_event_route (
    id INTEGER PRIMARY KEY,
    track_id INTEGER NOT NULL,
    recording_id INTEGER NOT NULL,
    session_id TEXT NOT NULL,
    started_at_utc INTEGER NOT NULL,
    tz_offset_min INTEGER NOT NULL,
    ended_at_utc INTEGER,
    duration_ms INTEGER NOT NULL DEFAULT 0 CHECK (duration_ms >= 0),
    played_ms INTEGER NOT NULL DEFAULT 0 CHECK (played_ms >= 0),
    max_pos_ms INTEGER NOT NULL DEFAULT 0 CHECK (max_pos_ms >= 0),
    end_reason TEXT CHECK (end_reason IS NULL OR end_reason IN (
        'completed', 'skip_next', 'skip_prev', 'seek_away', 'stop', 'interrupted', 'killed')),
    surface_type TEXT NOT NULL,
    surface_id TEXT,
    initiated_by TEXT NOT NULL CHECK (initiated_by IN ('user', 'auto')),
    route TEXT NOT NULL CHECK (route IN ('speaker', 'wired', 'bt_headphones', 'bt_car', 'cast', 'unknown')),
    route_name TEXT,
    prev_track_id INTEGER,
    signal_ignore TEXT CHECK (signal_ignore IS NULL OR signal_ignore IN (
        'focus_loss', 'output_disconnected', 'long_pause', 'process_killed', 'route_change_skip')),
    pause_reason TEXT CHECK (pause_reason IS NULL OR pause_reason IN (
        'user', 'focus_loss', 'noisy', 'sleep_timer')),
    paused_at_utc INTEGER,
    last_checkpoint_at_utc INTEGER NOT NULL,
    counted INTEGER NOT NULL DEFAULT 0 CHECK (counted IN (0, 1)),
    exposure_id INTEGER,
    history_import_id INTEGER,
    import_weight REAL,
    import_batch TEXT
);
INSERT INTO play_event_route (
    id, track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, duration_ms, played_ms, max_pos_ms,
    end_reason, surface_type, surface_id, initiated_by, route, route_name, prev_track_id, signal_ignore, pause_reason,
    paused_at_utc, last_checkpoint_at_utc, counted, exposure_id, history_import_id, import_weight, import_batch)
SELECT
    id, track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, duration_ms, played_ms, max_pos_ms,
    end_reason, surface_type, surface_id, initiated_by, route, route_name, prev_track_id, signal_ignore, pause_reason,
    paused_at_utc, last_checkpoint_at_utc, counted, exposure_id, history_import_id, import_weight, import_batch
FROM play_event;
DROP TABLE play_event;
ALTER TABLE play_event_route RENAME TO play_event;
CREATE INDEX ix_play_event_ended_at ON play_event (ended_at_utc);
CREATE INDEX ix_play_event_track_ended ON play_event (track_id, ended_at_utc);
CREATE INDEX ix_play_event_session ON play_event (session_id);
CREATE INDEX ix_play_event_started_at ON play_event (started_at_utc);
CREATE INDEX ix_play_event_history_import ON play_event (history_import_id) WHERE history_import_id IS NOT NULL;
CREATE INDEX ix_play_event_import_batch ON play_event (import_batch) WHERE import_batch IS NOT NULL;
