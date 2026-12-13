-- Listening journal, reactions, continue positions and track play counts.
-- Times are Unix milliseconds (UTC); tz_offset_min is minutes east of UTC.

CREATE TABLE play_event (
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
    route TEXT NOT NULL CHECK (route IN ('speaker', 'wired', 'bt_headphones', 'bt_car', 'cast')),
    route_name TEXT,
    prev_track_id INTEGER,
    signal_ignore TEXT CHECK (signal_ignore IS NULL OR signal_ignore IN (
        'focus_loss', 'output_disconnected', 'long_pause', 'process_killed', 'route_change_skip')),
    pause_reason TEXT CHECK (pause_reason IS NULL OR pause_reason IN (
        'user', 'focus_loss', 'noisy', 'sleep_timer')),
    paused_at_utc INTEGER,
    last_checkpoint_at_utc INTEGER NOT NULL,
    counted INTEGER NOT NULL DEFAULT 0 CHECK (counted IN (0, 1)),
    exposure_id INTEGER
);
CREATE INDEX ix_play_event_ended_at ON play_event (ended_at_utc);
CREATE INDEX ix_play_event_track_ended ON play_event (track_id, ended_at_utc);
CREATE INDEX ix_play_event_session ON play_event (session_id);
CREATE INDEX ix_play_event_started_at ON play_event (started_at_utc);

CREATE TABLE feedback (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    target_type TEXT NOT NULL CHECK (target_type IN ('recording', 'artist', 'release_group', 'style', 'tag')),
    target_id INTEGER NOT NULL,
    kind TEXT NOT NULL CHECK (kind IN ('like', 'dislike', 'never', 'not_now', 'more_like', 'less_like')),
    created_at_utc INTEGER NOT NULL,
    surface TEXT NOT NULL,
    context_track_id INTEGER,
    UNIQUE (target_type, target_id, kind)
);

CREATE TABLE resume_point (
    object_type TEXT NOT NULL CHECK (object_type IN ('album', 'playlist', 'queue')),
    object_id INTEGER NOT NULL,
    track_id INTEGER NOT NULL,
    source_index INTEGER NOT NULL,
    position_ms INTEGER NOT NULL DEFAULT 0 CHECK (position_ms >= 0),
    finished INTEGER NOT NULL DEFAULT 0 CHECK (finished IN (0, 1)),
    source_track_ids TEXT,
    updated_at_utc INTEGER NOT NULL,
    PRIMARY KEY (object_type, object_id)
);
CREATE INDEX ix_resume_point_updated ON resume_point (updated_at_utc DESC);

CREATE TABLE listen_stats (
    track_id INTEGER PRIMARY KEY,
    play_count INTEGER NOT NULL CHECK (play_count >= 0),
    last_played_at_utc INTEGER NOT NULL
);

-- Allow local untagged album release groups to carry a separate local_key identity with mbid IS NULL,
-- reconciled into a genuine MusicBrainz release_group when MBID tags become available.
CREATE TEMP TABLE _mig_release_group AS
    SELECT id, mbid, title, primary_type, secondary_types, first_release_date, artist_id
    FROM release_group;
CREATE TEMP TABLE _mig_release_rg AS
    SELECT id AS release_id, release_group_id
    FROM release
    WHERE release_group_id IS NOT NULL;
UPDATE release SET release_group_id = NULL WHERE release_group_id IS NOT NULL;
DROP TABLE release_group;
CREATE TABLE release_group (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    mbid TEXT UNIQUE,
    local_key TEXT UNIQUE,
    title TEXT NOT NULL,
    primary_type TEXT,
    secondary_types TEXT,
    first_release_date TEXT,
    artist_id INTEGER REFERENCES artist (id),
    CHECK (mbid IS NOT NULL OR local_key IS NOT NULL)
);
INSERT INTO release_group (id, mbid, local_key, title, primary_type, secondary_types, first_release_date, artist_id)
SELECT id, mbid, NULL, title, primary_type, secondary_types, first_release_date, artist_id
FROM _mig_release_group;
UPDATE release
SET release_group_id = (SELECT release_group_id FROM _mig_release_rg WHERE _mig_release_rg.release_id = release.id)
WHERE id IN (SELECT release_id FROM _mig_release_rg);
DROP TABLE _mig_release_rg;
DROP TABLE _mig_release_group;

ALTER TABLE playback_state ADD COLUMN user_selected_entry_id INTEGER;

ALTER TABLE queue_entry ADD COLUMN origin_surface_type TEXT NOT NULL DEFAULT 'tracks';
ALTER TABLE queue_entry ADD COLUMN origin_surface_id TEXT;
ALTER TABLE queue_entry ADD COLUMN origin_initiated_by TEXT NOT NULL DEFAULT 'auto'
    CHECK (origin_initiated_by IN ('user', 'auto'));

UPDATE queue_entry
SET origin_surface_type = CASE
        WHEN part = 'manual' THEN 'queue_manual'
        ELSE COALESCE(NULLIF((SELECT source_type FROM playback_state WHERE id = 1), ''), 'tracks')
    END,
    origin_surface_id = CASE
        WHEN part = 'manual' THEN NULL
        ELSE (SELECT source_id FROM playback_state WHERE id = 1)
    END,
    origin_initiated_by = CASE
        WHEN part = 'manual' THEN 'user'
        ELSE 'auto'
    END;
