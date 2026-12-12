-- Tracks outside the collection that the radio and the mixes play by a stream. They follow from the
-- owner's taste, so they go only to the encrypted part of a backup (TableClasses). Times are Unix milliseconds (UTC).
--
-- A network track has no row in track or recording. Where the taste counts by recording (play_event.recording_id, exposure.track_id,
-- exposure.recording_id, feedback.target_id, taste_signal.target_id, affinity_cache) it stands as -network_track.num, and its artist as
-- -network_artist.num; rows of the library are always positive. The stable ID is network_track.id, '<Source>:<Id>'. The address of a stream
-- is never stored.

-- key: the normalised name. It is how an artist outside the collection is known, also to «Никогда» (never_at). artist_id: the artist of the
-- library with the same name or MBID, once the collection has one.
CREATE TABLE network_artist (
    num INTEGER PRIMARY KEY AUTOINCREMENT,
    key TEXT NOT NULL UNIQUE,
    name TEXT NOT NULL,
    mbid TEXT,
    artist_id INTEGER,
    never_at INTEGER
);
CREATE INDEX ix_network_artist_mbid ON network_artist (mbid) WHERE mbid IS NOT NULL;

-- pooled: the radio and the mixes may choose it; without it the row stays only for the listens, the editions and the queue that name it.
-- refused: «Никогда» of the track; such a row is never deleted, so that the pool does not take the track again.
-- version: recording.version as the title tells it. copy_json: the copy as the search found it (RawResult), for the download.
-- format_id: the format of the stream the cache holds. failed_day, failures: how often the stream broke on that day of the phone.
-- liked_at: the ♥ given before the track was downloaded (it stands in feedback too). owned_track_id: the track of the library it became.
CREATE TABLE network_track (
    num INTEGER PRIMARY KEY AUTOINCREMENT,
    id TEXT NOT NULL UNIQUE,
    artist_num INTEGER NOT NULL REFERENCES network_artist (num),
    artist TEXT NOT NULL,
    title TEXT NOT NULL,
    album TEXT,
    duration_ms INTEGER NOT NULL DEFAULT 0 CHECK (duration_ms >= 0),
    version TEXT NOT NULL DEFAULT 'unknown',
    styles_json TEXT NOT NULL DEFAULT '[]',
    copy_json TEXT,
    sound_model TEXT,
    sound_vec BLOB,
    format_id TEXT,
    found_at INTEGER NOT NULL,
    last_offered_at INTEGER,
    pooled INTEGER NOT NULL DEFAULT 1 CHECK (pooled IN (0, 1)),
    refused INTEGER NOT NULL DEFAULT 0 CHECK (refused IN (0, 1)),
    liked_at INTEGER,
    failed_day TEXT,
    failures INTEGER NOT NULL DEFAULT 0,
    owned_track_id INTEGER
);
CREATE INDEX ix_network_track_pool ON network_track (pooled, artist_num);
CREATE INDEX ix_network_track_owned ON network_track (owned_track_id) WHERE owned_track_id IS NOT NULL;

-- network_search: when the tracks of an artist were last asked for; the oldest answer is renewed first. network_pool_night: how many searches
-- of a night are spent, counted before each request.
CREATE TABLE network_search (
    artist_num INTEGER PRIMARY KEY REFERENCES network_artist (num) ON DELETE CASCADE,
    asked_at INTEGER NOT NULL
);
CREATE TABLE network_pool_night (
    night TEXT PRIMARY KEY,
    searches INTEGER NOT NULL DEFAULT 0
);

-- A ♥ and a «Никогда» of a network track or artist are rows of feedback like any other; the open part of a backup leaves them out, and the
-- private part keeps them here.
CREATE TRIGGER network_feedback_insert AFTER INSERT ON feedback WHEN NEW.target_id < 0 AND NEW.kind IN ('like', 'never') BEGIN
    UPDATE network_track SET liked_at = NEW.created_at_utc WHERE NEW.target_type = 'recording' AND NEW.kind = 'like' AND num = -NEW.target_id;
    UPDATE network_track SET refused = 1, pooled = 0 WHERE NEW.target_type = 'recording' AND NEW.kind = 'never' AND num = -NEW.target_id;
    UPDATE network_artist SET never_at = NEW.created_at_utc WHERE NEW.target_type = 'artist' AND NEW.kind = 'never' AND num = -NEW.target_id;
END;
CREATE TRIGGER network_feedback_delete AFTER DELETE ON feedback WHEN OLD.target_id < 0 AND OLD.kind IN ('like', 'never') BEGIN
    UPDATE network_track SET liked_at = NULL WHERE OLD.target_type = 'recording' AND OLD.kind = 'like' AND num = -OLD.target_id;
    UPDATE network_track SET refused = 0, pooled = owned_track_id IS NULL WHERE OLD.target_type = 'recording' AND OLD.kind = 'never' AND num = -OLD.target_id;
    UPDATE network_artist SET never_at = NULL WHERE OLD.target_type = 'artist' AND OLD.kind = 'never' AND num = -OLD.target_id;
END;

-- The queue: a track of the library or a network track, exactly one of the two.
CREATE TABLE queue_entry_new (
    entry_id INTEGER PRIMARY KEY,
    seq INTEGER NOT NULL UNIQUE,
    track_id INTEGER,
    network_track_id TEXT,
    part TEXT NOT NULL CHECK (part IN ('manual', 'source', 'autoplay')),
    source_index INTEGER NOT NULL,
    origin_surface_type TEXT NOT NULL DEFAULT 'tracks',
    origin_surface_id TEXT,
    origin_initiated_by TEXT NOT NULL DEFAULT 'auto' CHECK (origin_initiated_by IN ('user', 'auto')),
    origin_exposure_id INTEGER,
    origin_list_id TEXT,
    origin_list_row INTEGER,
    CHECK ((track_id IS NULL) <> (network_track_id IS NULL))
);
INSERT INTO queue_entry_new (entry_id, seq, track_id, part, source_index, origin_surface_type, origin_surface_id, origin_initiated_by,
    origin_exposure_id, origin_list_id, origin_list_row)
SELECT entry_id, seq, track_id, part, source_index, origin_surface_type, origin_surface_id, origin_initiated_by,
    origin_exposure_id, origin_list_id, origin_list_row FROM queue_entry;
DROP TABLE queue_entry;
ALTER TABLE queue_entry_new RENAME TO queue_entry;

-- The editions. network_json: the network track as it stood in this edition (NetworkSnapshot). An offer has neither of the two.
CREATE TABLE generated_issue_item_new (
    issue_id INTEGER NOT NULL REFERENCES generated_issue (id) ON DELETE CASCADE,
    pos INTEGER NOT NULL,
    track_id INTEGER,
    recording_id INTEGER,
    offer_id INTEGER,
    reason_json TEXT,
    offer_json TEXT,
    network_track_id TEXT,
    network_json TEXT,
    score_json TEXT,
    PRIMARY KEY (issue_id, pos),
    CHECK ((track_id IS NOT NULL) + (network_track_id IS NOT NULL) + (offer_id IS NOT NULL) = 1)
);
INSERT INTO generated_issue_item_new (issue_id, pos, track_id, recording_id, offer_id, reason_json, offer_json)
SELECT issue_id, pos, track_id, recording_id, offer_id, reason_json, offer_json FROM generated_issue_item
WHERE (track_id IS NOT NULL) + (offer_id IS NOT NULL) = 1;
DROP TABLE generated_issue_item;
ALTER TABLE generated_issue_item_new RENAME TO generated_issue_item;
CREATE INDEX ix_generated_issue_item_recording ON generated_issue_item (recording_id) WHERE recording_id IS NOT NULL;
CREATE INDEX ix_generated_issue_item_network ON generated_issue_item (network_track_id) WHERE network_track_id IS NOT NULL;

-- The listening journal. recording_id of a network track is -network_track.num.
DROP TRIGGER taste_playlist_update;
CREATE TABLE play_event_new (
    id INTEGER PRIMARY KEY,
    track_id INTEGER,
    network_track_id TEXT,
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
    import_batch TEXT,
    outcome TEXT CHECK (outcome IS NULL OR outcome IN ('finished', 'late_skip', 'early_skip', 'repeat', 'partial')),
    signal_factor REAL NOT NULL DEFAULT 1,
    loved_skip INTEGER NOT NULL DEFAULT 0 CHECK (loved_skip IN (0, 1)),
    excluded INTEGER NOT NULL DEFAULT 0 CHECK (excluded IN (0, 1)),
    reaction_skip INTEGER NOT NULL DEFAULT 0 CHECK (reaction_skip IN (0, 1)),
    rec_surface TEXT,
    list_id TEXT,
    list_row INTEGER,
    CHECK ((track_id IS NULL) <> (network_track_id IS NULL))
);
INSERT INTO play_event_new (id, track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, duration_ms, played_ms, max_pos_ms,
    end_reason, surface_type, surface_id, initiated_by, route, route_name, prev_track_id, signal_ignore, pause_reason, paused_at_utc,
    last_checkpoint_at_utc, counted, exposure_id, history_import_id, import_weight, import_batch, outcome, signal_factor, loved_skip, excluded,
    reaction_skip, rec_surface, list_id, list_row)
SELECT id, track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, duration_ms, played_ms, max_pos_ms,
    end_reason, surface_type, surface_id, initiated_by, route, route_name, prev_track_id, signal_ignore, pause_reason, paused_at_utc,
    last_checkpoint_at_utc, counted, exposure_id, history_import_id, import_weight, import_batch, outcome, signal_factor, loved_skip, excluded,
    reaction_skip, rec_surface, list_id, list_row FROM play_event;
DROP TABLE play_event;
ALTER TABLE play_event_new RENAME TO play_event;
CREATE INDEX ix_play_event_ended_at ON play_event (ended_at_utc);
CREATE INDEX ix_play_event_track_ended ON play_event (track_id, ended_at_utc);
CREATE INDEX ix_play_event_network ON play_event (network_track_id) WHERE network_track_id IS NOT NULL;
CREATE INDEX ix_play_event_session ON play_event (session_id);
CREATE INDEX ix_play_event_started_at ON play_event (started_at_utc);
CREATE INDEX ix_play_event_history_import ON play_event (history_import_id) WHERE history_import_id IS NOT NULL;
CREATE INDEX ix_play_event_import_batch ON play_event (import_batch) WHERE import_batch IS NOT NULL;
CREATE INDEX ix_play_event_recording ON play_event (recording_id, started_at_utc);
CREATE INDEX ix_play_event_unclassified ON play_event (id) WHERE outcome IS NULL;
CREATE INDEX ix_play_event_exposure ON play_event (exposure_id) WHERE exposure_id IS NOT NULL;
CREATE INDEX ix_play_event_list ON play_event (list_id, list_row) WHERE list_id IS NOT NULL;

-- The triggers of the journal, as they were.
CREATE TRIGGER taste_play_insert AFTER INSERT ON play_event WHEN NEW.outcome IS NOT NULL OR NEW.import_weight IS NOT NULL BEGIN
    INSERT INTO affinity_dirty VALUES (NEW.recording_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_play_update AFTER UPDATE OF recording_id, outcome, signal_factor, loved_skip, excluded, signal_ignore, reaction_skip ON play_event BEGIN
    INSERT INTO affinity_dirty VALUES (OLD.recording_id), (NEW.recording_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_play_delete AFTER DELETE ON play_event BEGIN
    INSERT INTO affinity_dirty VALUES (OLD.recording_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER exposure_played AFTER UPDATE OF outcome, excluded, exposure_id ON play_event WHEN NEW.exposure_id IS NOT NULL AND NEW.outcome IS NOT NULL BEGIN
    UPDATE exposure SET (outcome, played_at, excluded) = (
        SELECT e.outcome, e.started_at_utc, max(exposure.excluded, e.excluded) FROM play_event e
        WHERE e.exposure_id = NEW.exposure_id AND e.outcome IS NOT NULL ORDER BY e.signal_ignore IS NOT NULL, e.id LIMIT 1)
    WHERE id = NEW.exposure_id;
END;
CREATE TRIGGER taste_playlist_update AFTER UPDATE OF exclude_from_recs ON playlist WHEN OLD.exclude_from_recs <> NEW.exclude_from_recs BEGIN
    INSERT INTO affinity_dirty
        SELECT t.recording_id FROM playlist_item i JOIN track t ON t.id = i.track_id WHERE i.playlist_id = NEW.id ON CONFLICT DO NOTHING;
    INSERT INTO affinity_dirty
        SELECT recording_id FROM play_event WHERE surface_type = 'playlist' AND surface_id = CAST(NEW.id AS TEXT) ON CONFLICT DO NOTHING;
    INSERT INTO graph_stale VALUES (1, 1) ON CONFLICT (id) DO UPDATE SET version = version + 1;
END;

-- The reactions: 'network_track' and 'network_artist' carry -num in target_id.
DROP TRIGGER taste_track_moved;
DROP TRIGGER taste_recording_delete;
DROP TRIGGER taste_artist_delete;
CREATE TABLE taste_signal_new (
    id INTEGER PRIMARY KEY,
    action_id TEXT NOT NULL,
    kind TEXT NOT NULL CHECK (kind IN ('less_like', 'more_like', 'not_now', 'download')),
    target_type TEXT NOT NULL CHECK (target_type IN ('recording', 'artist', 'style', 'network_track', 'network_artist')),
    target_id INTEGER NOT NULL DEFAULT 0,
    style_key TEXT,
    created_at_utc INTEGER NOT NULL,
    surface TEXT NOT NULL,
    context_track_id INTEGER,
    CHECK ((target_type = 'style') = (style_key IS NOT NULL)),
    CHECK ((target_type IN ('network_track', 'network_artist')) = (target_id < 0))
);
INSERT INTO taste_signal_new SELECT id, action_id, kind, target_type, target_id, style_key, created_at_utc, surface, context_track_id FROM taste_signal;
DROP TABLE taste_signal;
ALTER TABLE taste_signal_new RENAME TO taste_signal;
CREATE INDEX ix_taste_signal_target ON taste_signal (target_type, target_id);
CREATE INDEX ix_taste_signal_action ON taste_signal (action_id);
CREATE TRIGGER taste_signal_insert AFTER INSERT ON taste_signal WHEN NEW.target_type IN ('recording', 'network_track') BEGIN
    INSERT INTO affinity_dirty VALUES (NEW.target_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_signal_delete AFTER DELETE ON taste_signal WHEN OLD.target_type IN ('recording', 'network_track') BEGIN
    INSERT INTO affinity_dirty VALUES (OLD.target_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_track_moved AFTER UPDATE OF recording_id ON track WHEN OLD.recording_id <> NEW.recording_id
    AND NOT EXISTS (SELECT 1 FROM track WHERE recording_id = OLD.recording_id) BEGIN
    UPDATE taste_signal SET target_id = NEW.recording_id WHERE target_type = 'recording' AND target_id = OLD.recording_id;
    UPDATE exposure SET recording_id = NEW.recording_id WHERE recording_id = OLD.recording_id;
END;
CREATE TRIGGER taste_recording_delete AFTER DELETE ON recording BEGIN
    DELETE FROM taste_signal WHERE target_type = 'recording' AND target_id = OLD.id;
    INSERT INTO affinity_dirty VALUES (OLD.id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_artist_delete AFTER DELETE ON artist BEGIN
    DELETE FROM taste_signal WHERE target_type = 'artist' AND target_id = OLD.id;
END;
CREATE TRIGGER exposure_reacted AFTER INSERT ON taste_signal WHEN NEW.target_type IN ('recording', 'network_track') AND NEW.kind = 'less_like' BEGIN
    UPDATE exposure SET less_like_at = NEW.created_at_utc WHERE id = (SELECT e.id FROM exposure e WHERE e.recording_id = NEW.target_id
        AND e.shown_at BETWEEN NEW.created_at_utc - 604800000 AND NEW.created_at_utc ORDER BY e.shown_at DESC, e.id DESC LIMIT 1);
END;
CREATE TRIGGER exposure_reaction_undone AFTER DELETE ON taste_signal WHEN OLD.target_type IN ('recording', 'network_track') AND OLD.kind = 'less_like'
    AND (OLD.target_id < 0 OR EXISTS (SELECT 1 FROM recording WHERE id = OLD.target_id)) BEGIN
    UPDATE exposure SET less_like_at = NULL WHERE recording_id = OLD.target_id AND less_like_at = OLD.created_at_utc;
END;
