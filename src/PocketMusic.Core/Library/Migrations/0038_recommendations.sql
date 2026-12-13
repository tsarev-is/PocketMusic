-- The recorded outcome of a listen, the reactions, the graph of artists, the journal of shown
-- recommendations and the weekly metrics. Times are Unix milliseconds (UTC). Everything that tells the owner's taste stays on the
-- phone and goes only to the encrypted part of a backup (TableClasses); «Никогда» lives in feedback, which the open part keeps.

-- outcome: finished (90 % or more sounded), late_skip (60 to 90 %), early_skip (skipped before 30 s), repeat (finished again in the
--   same session), partial (none of these). NULL: the event is open, imported, or not classified yet.
-- signal_factor: 0.3 for a listen of a series of skips within 3 s, 0.6 for an early skip in «Открытия недели», both multiply.
-- loved_skip: an early skip of a track the owner loves: it counts only for the mood of the day.
-- excluded: the listen belongs to a session with «Не учитывать эту сессию».
-- reaction_skip: «Не сейчас» ended the listen: the reaction is the signal, the skip itself is not another one.
-- rec_surface: the surface that chose the track, also when it was started from a generated list (surface_type is 'playlist' then).
-- list_id, list_row: the edition of the generated list and the row the listen was started from (exposure.list_id, exposure.position).
ALTER TABLE play_event ADD COLUMN outcome TEXT CHECK (outcome IS NULL OR outcome IN ('finished', 'late_skip', 'early_skip', 'repeat', 'partial'));
ALTER TABLE play_event ADD COLUMN signal_factor REAL NOT NULL DEFAULT 1;
ALTER TABLE play_event ADD COLUMN loved_skip INTEGER NOT NULL DEFAULT 0 CHECK (loved_skip IN (0, 1));
ALTER TABLE play_event ADD COLUMN excluded INTEGER NOT NULL DEFAULT 0 CHECK (excluded IN (0, 1));
ALTER TABLE play_event ADD COLUMN reaction_skip INTEGER NOT NULL DEFAULT 0 CHECK (reaction_skip IN (0, 1));
ALTER TABLE play_event ADD COLUMN rec_surface TEXT;
ALTER TABLE play_event ADD COLUMN list_id TEXT;
ALTER TABLE play_event ADD COLUMN list_row INTEGER;
CREATE INDEX ix_play_event_recording ON play_event (recording_id, started_at_utc);
CREATE INDEX ix_play_event_unclassified ON play_event (id) WHERE outcome IS NULL;

ALTER TABLE playlist ADD COLUMN exclude_from_recs INTEGER NOT NULL DEFAULT 0 CHECK (exclude_from_recs IN (0, 1));
-- The explanation of a track of a generated list, written with the list and never changed afterwards.
ALTER TABLE playlist_item ADD COLUMN reason_json TEXT;
-- Its score, the parts of the score and the source of the candidate, for the row of exposure when the track is seen.
ALTER TABLE playlist_item ADD COLUMN score_json TEXT;
ALTER TABLE queue_entry ADD COLUMN origin_exposure_id INTEGER;
ALTER TABLE queue_entry ADD COLUMN origin_list_id TEXT;
ALTER TABLE queue_entry ADD COLUMN origin_list_row INTEGER;
-- A download the owner started from a recommendation: which one, and the count of plays its source gave.
ALTER TABLE download_job ADD COLUMN exposure_id INTEGER;
ALTER TABLE download_job ADD COLUMN source_count INTEGER;

-- When «Сбросить профиль» was last pressed (key 'reset_at'): it tells of the owner's taste, so it is not an ordinary setting.
CREATE TABLE taste_state (
    key TEXT PRIMARY KEY,
    value INTEGER NOT NULL
);

-- The language and the script MusicBrainz gives for a release (ISO 639-3, ISO 15924), kept apart from the cache of its answers.
CREATE TABLE release_language (
    mbid TEXT PRIMARY KEY,
    language TEXT,
    script TEXT
);
INSERT INTO release_language
    SELECT substr(key, 9), json_extract(payload, '$."text-representation".language'), json_extract(payload, '$."text-representation".script')
    FROM metadata_cache WHERE provider = 'musicbrainz' AND key LIKE 'release:%' AND json_valid(payload)
        AND json_extract(payload, '$."text-representation".language') IS NOT NULL;
CREATE TRIGGER release_language_insert AFTER INSERT ON metadata_cache WHEN NEW.provider = 'musicbrainz' AND NEW.key LIKE 'release:%' AND json_valid(NEW.payload)
    AND json_extract(NEW.payload, '$."text-representation".language') IS NOT NULL BEGIN
    INSERT INTO release_language VALUES (substr(NEW.key, 9), json_extract(NEW.payload, '$."text-representation".language'),
        json_extract(NEW.payload, '$."text-representation".script'))
        ON CONFLICT (mbid) DO UPDATE SET language = excluded.language, script = excluded.script;
END;
CREATE TRIGGER release_language_update AFTER UPDATE OF payload ON metadata_cache WHEN NEW.provider = 'musicbrainz' AND NEW.key LIKE 'release:%'
    AND json_valid(NEW.payload) AND json_extract(NEW.payload, '$."text-representation".language') IS NOT NULL BEGIN
    INSERT INTO release_language VALUES (substr(NEW.key, 9), json_extract(NEW.payload, '$."text-representation".language'),
        json_extract(NEW.payload, '$."text-representation".script'))
        ON CONFLICT (mbid) DO UPDATE SET language = excluded.language, script = excluded.script;
END;

-- Styles have names, feedback.target_id is a number: one row per style with a «Никогда». key is the normalised name (pm_norm).
CREATE TABLE style (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    key TEXT NOT NULL UNIQUE,
    name TEXT NOT NULL
);

-- Reactions and downloads from recommendations. Unlike feedback, the same reaction counts every time it is given; a download counts
-- once for its exposure (action_id 'download:<exposure.id>').
-- target_id: recording.id or artist.id; style_key: the normalised style. action_id: one tap, taken back as a whole by «Отменить».
CREATE TABLE taste_signal (
    id INTEGER PRIMARY KEY,
    action_id TEXT NOT NULL,
    kind TEXT NOT NULL CHECK (kind IN ('less_like', 'more_like', 'not_now', 'download')),
    target_type TEXT NOT NULL CHECK (target_type IN ('recording', 'artist', 'style')),
    target_id INTEGER NOT NULL DEFAULT 0,
    style_key TEXT,
    created_at_utc INTEGER NOT NULL,
    surface TEXT NOT NULL,
    context_track_id INTEGER,
    CHECK ((target_type = 'style') = (style_key IS NOT NULL))
);
CREATE INDEX ix_taste_signal_target ON taste_signal (target_type, target_id);
CREATE INDEX ix_taste_signal_action ON taste_signal (action_id);

-- The decayed signals of a recording, one row per half-life, as of a moment: a row ages by one multiplication.
-- own = 1: signals about the track itself that say nothing about its artist (a reaction, a removal).
CREATE TABLE affinity_cache (
    recording_id INTEGER NOT NULL,
    half_life_days REAL NOT NULL,
    own INTEGER NOT NULL CHECK (own IN (0, 1)),
    positive REAL NOT NULL,
    negative REAL NOT NULL,
    as_of INTEGER NOT NULL,
    PRIMARY KEY (recording_id, half_life_days, own)
);
-- Recordings whose signals changed since their rows were computed. Filled by the triggers below, whoever writes.
CREATE TABLE affinity_dirty (recording_id INTEGER PRIMARY KEY);

-- Nodes are 'mbid:<MBID>' or, for an artist without one, 'local:<artist.id>'. a and b keep the direction the relation has:
-- mb_member a is a member of b; mb_producer a produced b; the others have none. evidence: the label, for a reason with a name.
CREATE TABLE artist_edge (
    a TEXT NOT NULL,
    b TEXT NOT NULL,
    kind TEXT NOT NULL CHECK (kind IN ('lb_sim', 'mb_member', 'mb_collab', 'mb_producer', 'label', 'cooc_own')),
    weight REAL NOT NULL,
    evidence TEXT,
    updated_at INTEGER NOT NULL,
    PRIMARY KEY (a, b, kind)
);
CREATE INDEX ix_artist_edge_b ON artist_edge (b);
-- One row while the neighbours from the owner's own playlists and sessions no longer match what may be counted: they are found again
-- before the graph is read. version grows with every change, so a change during the search is not lost.
CREATE TABLE graph_stale (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    version INTEGER NOT NULL
);
-- Names of the nodes outside the collection.
CREATE TABLE graph_artist (
    key TEXT PRIMARY KEY,
    mbid TEXT,
    name TEXT NOT NULL
);

-- One shown recommendation: a track put into a queue by the app, or a row of a generated list that stood on the screen.
-- list_id: the radio or queue it belongs to, or 'playlist:<id>:<modified_at>' for one edition of a generated list.
-- popularity_pct: the percentile within popularity_source, NULL when the source gave no count («нет данных»).
CREATE TABLE exposure (
    id INTEGER PRIMARY KEY,
    list_id TEXT NOT NULL,
    surface TEXT NOT NULL,
    position INTEGER NOT NULL,
    track_id INTEGER,
    recording_id INTEGER,
    external_item_id INTEGER,
    candidate_source TEXT NOT NULL,
    score REAL NOT NULL,
    components_json TEXT,
    reason_json TEXT,
    popularity_source TEXT,
    popularity_pct REAL,
    excluded INTEGER NOT NULL DEFAULT 0 CHECK (excluded IN (0, 1)),
    shown_at INTEGER NOT NULL,
    played_at INTEGER,
    outcome TEXT,
    saved_at INTEGER,
    less_like_at INTEGER,
    never_at INTEGER,
    UNIQUE (list_id, position)
);
CREATE INDEX ix_exposure_shown ON exposure (surface, shown_at);
CREATE INDEX ix_exposure_recording ON exposure (recording_id, shown_at);
CREATE INDEX ix_exposure_track ON exposure (track_id, shown_at);
CREATE INDEX ix_play_event_exposure ON play_event (exposure_id) WHERE exposure_id IS NOT NULL;
CREATE INDEX ix_play_event_list ON play_event (list_id, list_row) WHERE list_id IS NOT NULL;

-- How often a source returned a count of this size (quarter-octaves of plays or views): enough for a percentile, and no names.
CREATE TABLE popularity_bucket (
    source TEXT NOT NULL,
    bucket INTEGER NOT NULL,
    samples INTEGER NOT NULL,
    PRIMARY KEY (source, bucket)
);

CREATE TABLE rec_metric (
    week_end INTEGER NOT NULL,
    surface TEXT NOT NULL,
    shown INTEGER NOT NULL,
    played INTEGER NOT NULL,
    early_skips INTEGER NOT NULL,
    finished INTEGER NOT NULL,
    saved INTEGER NOT NULL,
    disliked INTEGER NOT NULL,
    new_artists INTEGER NOT NULL,
    PRIMARY KEY (week_end, surface)
);
-- What both rankings would have put first, written every day from what was known then. JSON arrays of recording IDs, best first.
CREATE TABLE rec_guess (
    made_at INTEGER PRIMARY KEY,
    v1 TEXT NOT NULL,
    baseline TEXT NOT NULL
);
-- targets: the finished listens of the week that were guessed at; 0 with enough = 0 means «мало данных».
CREATE TABLE rec_baseline (
    week_end INTEGER PRIMARY KEY,
    enough INTEGER NOT NULL CHECK (enough IN (0, 1)),
    targets INTEGER NOT NULL,
    hits_v1 INTEGER NOT NULL,
    hits_baseline INTEGER NOT NULL
);

-- Which recordings are computed again. The conflicts are settled by a clause of their own: OR IGNORE in a trigger gives way to the
-- policy of the statement that fires it.
CREATE TRIGGER taste_play_insert AFTER INSERT ON play_event WHEN NEW.outcome IS NOT NULL OR NEW.import_weight IS NOT NULL BEGIN
    INSERT INTO affinity_dirty VALUES (NEW.recording_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_play_update AFTER UPDATE OF recording_id, outcome, signal_factor, loved_skip, excluded, signal_ignore, reaction_skip ON play_event BEGIN
    INSERT INTO affinity_dirty VALUES (OLD.recording_id), (NEW.recording_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_play_delete AFTER DELETE ON play_event BEGIN
    INSERT INTO affinity_dirty VALUES (OLD.recording_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_like_insert AFTER INSERT ON feedback WHEN NEW.target_type = 'recording' AND NEW.kind = 'like' BEGIN
    INSERT INTO affinity_dirty VALUES (NEW.target_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_like_update AFTER UPDATE OF target_id, created_at_utc ON feedback WHEN NEW.target_type = 'recording' AND NEW.kind = 'like' BEGIN
    INSERT INTO affinity_dirty VALUES (OLD.target_id), (NEW.target_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_like_delete AFTER DELETE ON feedback WHEN OLD.target_type = 'recording' AND OLD.kind = 'like' BEGIN
    INSERT INTO affinity_dirty VALUES (OLD.target_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_signal_insert AFTER INSERT ON taste_signal WHEN NEW.target_type = 'recording' BEGIN
    INSERT INTO affinity_dirty VALUES (NEW.target_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_signal_delete AFTER DELETE ON taste_signal WHEN OLD.target_type = 'recording' BEGIN
    INSERT INTO affinity_dirty VALUES (OLD.target_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_item_insert AFTER INSERT ON playlist_item WHEN NEW.track_id IS NOT NULL BEGIN
    INSERT INTO affinity_dirty SELECT recording_id FROM track WHERE id = NEW.track_id ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_item_update AFTER UPDATE OF track_id ON playlist_item BEGIN
    INSERT INTO affinity_dirty SELECT recording_id FROM track WHERE id IN (OLD.track_id, NEW.track_id) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_item_delete AFTER DELETE ON playlist_item WHEN OLD.track_id IS NOT NULL BEGIN
    INSERT INTO affinity_dirty SELECT recording_id FROM track WHERE id = OLD.track_id ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER taste_playlist_update AFTER UPDATE OF exclude_from_recs ON playlist WHEN OLD.exclude_from_recs <> NEW.exclude_from_recs BEGIN
    INSERT INTO affinity_dirty
        SELECT t.recording_id FROM playlist_item i JOIN track t ON t.id = i.track_id WHERE i.playlist_id = NEW.id ON CONFLICT DO NOTHING;
    INSERT INTO affinity_dirty
        SELECT recording_id FROM play_event WHERE surface_type = 'playlist' AND surface_id = CAST(NEW.id AS TEXT) ON CONFLICT DO NOTHING;
    INSERT INTO graph_stale VALUES (1, 1) ON CONFLICT (id) DO UPDATE SET version = version + 1;
END;
CREATE TRIGGER taste_track_update AFTER UPDATE OF state, recording_id ON track BEGIN
    INSERT INTO affinity_dirty VALUES (OLD.recording_id), (NEW.recording_id) ON CONFLICT DO NOTHING;
END;

-- A track that turns out to be another recording (identification, edited tags) takes its reactions along, unless another track still
-- stands for the old one. Numbers of deleted rows can be given again: what was said about a deleted recording or artist goes with it.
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

-- The outcomes of a shown recommendation. A heart, a playlist or a reaction belongs to the last time the track was shown within
-- 7 days; taking it back clears the mark. The first way of saving stays: a ♥ that comes and goes does not undo a download.
--
-- An exposure belongs to one listen: the first that was not broken off by a call, a lost headset, a long pause or the end of the
-- process, or the first of those while there is no other. Playing the track again changes nothing.
CREATE TRIGGER exposure_played AFTER UPDATE OF outcome, excluded, exposure_id ON play_event WHEN NEW.exposure_id IS NOT NULL AND NEW.outcome IS NOT NULL BEGIN
    UPDATE exposure SET (outcome, played_at, excluded) = (
        SELECT e.outcome, e.started_at_utc, max(exposure.excluded, e.excluded) FROM play_event e
        WHERE e.exposure_id = NEW.exposure_id AND e.outcome IS NOT NULL ORDER BY e.signal_ignore IS NOT NULL, e.id LIMIT 1)
    WHERE id = NEW.exposure_id;
END;
CREATE TRIGGER exposure_liked AFTER INSERT ON feedback WHEN NEW.target_type = 'recording' AND NEW.kind = 'like' BEGIN
    UPDATE exposure SET saved_at = coalesce(saved_at, NEW.created_at_utc) WHERE id = (SELECT e.id FROM exposure e WHERE e.recording_id = NEW.target_id
        AND e.shown_at BETWEEN NEW.created_at_utc - 604800000 AND NEW.created_at_utc ORDER BY e.shown_at DESC, e.id DESC LIMIT 1);
END;
CREATE TRIGGER exposure_unliked AFTER DELETE ON feedback WHEN OLD.target_type = 'recording' AND OLD.kind = 'like' BEGIN
    UPDATE exposure SET saved_at = NULL WHERE recording_id = OLD.target_id AND saved_at = OLD.created_at_utc;
END;
CREATE TRIGGER exposure_never AFTER INSERT ON feedback WHEN NEW.kind = 'never' AND NEW.context_track_id IS NOT NULL BEGIN
    UPDATE exposure SET never_at = NEW.created_at_utc WHERE id = (SELECT e.id FROM exposure e WHERE e.track_id = NEW.context_track_id
        AND e.shown_at BETWEEN NEW.created_at_utc - 604800000 AND NEW.created_at_utc ORDER BY e.shown_at DESC, e.id DESC LIMIT 1);
END;
CREATE TRIGGER exposure_never_undone AFTER DELETE ON feedback WHEN OLD.kind = 'never' AND OLD.context_track_id IS NOT NULL BEGIN
    UPDATE exposure SET never_at = NULL WHERE track_id = OLD.context_track_id AND never_at = OLD.created_at_utc;
END;
CREATE TRIGGER exposure_listed AFTER INSERT ON playlist_item WHEN NEW.track_id IS NOT NULL AND NEW.added_at IS NOT NULL
    AND EXISTS (SELECT 1 FROM playlist p WHERE p.id = NEW.playlist_id AND p.kind IN ('manual', 'imported')) BEGIN
    UPDATE exposure SET saved_at = coalesce(saved_at, NEW.added_at) WHERE id = (SELECT e.id FROM exposure e
        WHERE e.recording_id = (SELECT recording_id FROM track WHERE id = NEW.track_id)
        AND e.shown_at BETWEEN NEW.added_at - 604800000 AND NEW.added_at ORDER BY e.shown_at DESC, e.id DESC LIMIT 1);
END;
CREATE TRIGGER exposure_reacted AFTER INSERT ON taste_signal WHEN NEW.target_type = 'recording' AND NEW.kind = 'less_like' BEGIN
    UPDATE exposure SET less_like_at = NEW.created_at_utc WHERE id = (SELECT e.id FROM exposure e WHERE e.recording_id = NEW.target_id
        AND e.shown_at BETWEEN NEW.created_at_utc - 604800000 AND NEW.created_at_utc ORDER BY e.shown_at DESC, e.id DESC LIMIT 1);
END;
CREATE TRIGGER exposure_reaction_undone AFTER DELETE ON taste_signal WHEN OLD.target_type = 'recording' AND OLD.kind = 'less_like'
    AND EXISTS (SELECT 1 FROM recording WHERE id = OLD.target_id) BEGIN
    UPDATE exposure SET less_like_at = NULL WHERE recording_id = OLD.target_id AND less_like_at = OLD.created_at_utc;
END;

-- What is already known counts from the first start of this version.
INSERT OR IGNORE INTO affinity_dirty SELECT DISTINCT recording_id FROM play_event;
INSERT OR IGNORE INTO affinity_dirty SELECT target_id FROM feedback WHERE target_type = 'recording' AND kind = 'like';
INSERT OR IGNORE INTO affinity_dirty SELECT t.recording_id FROM playlist_item i JOIN track t ON t.id = i.track_id;
INSERT OR IGNORE INTO affinity_dirty SELECT recording_id FROM track WHERE state <> 'active';
