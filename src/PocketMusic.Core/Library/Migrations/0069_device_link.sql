-- The paired devices of the owner share what was listened to, the generated lists, the settings of the recommendations and the podcasts.
-- Where a listen that came from another device was made: the device and the moment by its own clock. One device never begins two at once.
CREATE TABLE sync_play (
    event_id INTEGER PRIMARY KEY REFERENCES play_event (id) ON DELETE CASCADE,
    origin TEXT NOT NULL,
    at INTEGER NOT NULL,
    UNIQUE (origin, at)
);
-- Listens of tracks that are not here. Some never come: their file is gone there too, or no music is copied.
CREATE TABLE sync_waiting (
    origin TEXT NOT NULL,
    at INTEGER NOT NULL,
    peer TEXT NOT NULL,
    uid TEXT NOT NULL,
    play TEXT NOT NULL,
    PRIMARY KEY (origin, at)
);
CREATE INDEX sync_waiting_uid ON sync_waiting (peer, uid);
-- The last listen of the journal there that is here too.
ALTER TABLE sync_peer ADD COLUMN plays INTEGER NOT NULL DEFAULT 0;

-- Which device made an edition and when; NULL is this one. All rows of one run have the same. An edition the owner had made anew wins over
-- one that was made in the ordinary way.
ALTER TABLE generated_issue ADD COLUMN made TEXT;
ALTER TABLE generated_issue ADD COLUMN remade INTEGER NOT NULL DEFAULT 0 CHECK (remade IN (0, 1));

-- When the owner changed a setting of the recommendations, also back to its default, which has no row of its own.
CREATE TABLE sync_setting (
    key TEXT PRIMARY KEY,
    at INTEGER NOT NULL
);
INSERT INTO sync_setting SELECT key, updated_at FROM app_setting WHERE key LIKE 'recommendations.%';
CREATE TRIGGER sync_setting_insert AFTER INSERT ON app_setting WHEN NEW.key LIKE 'recommendations.%' BEGIN
    INSERT OR REPLACE INTO sync_setting VALUES (NEW.key, NEW.updated_at);
END;
CREATE TRIGGER sync_setting_update AFTER UPDATE OF value ON app_setting WHEN NEW.key LIKE 'recommendations.%' BEGIN
    INSERT OR REPLACE INTO sync_setting VALUES (NEW.key, NEW.updated_at);
END;
CREATE TRIGGER sync_setting_delete AFTER DELETE ON app_setting WHEN OLD.key LIKE 'recommendations.%' BEGIN
    INSERT OR REPLACE INTO sync_setting VALUES (OLD.key, CAST(unixepoch('subsec') * 1000 AS INTEGER));
END;

-- The subscriptions, with a mark for one that was ended.
CREATE TABLE sync_podcast (
    feed TEXT PRIMARY KEY,
    at INTEGER NOT NULL,
    gone INTEGER NOT NULL DEFAULT 0 CHECK (gone IN (0, 1))
);
INSERT INTO sync_podcast SELECT feed_url, added_at, 0 FROM podcast;
CREATE TRIGGER sync_podcast_insert AFTER INSERT ON podcast BEGIN
    INSERT OR REPLACE INTO sync_podcast VALUES (NEW.feed_url, NEW.added_at, 0);
END;
-- A feed that moved is the same subscription: its former address must not come back from the other device.
CREATE TRIGGER sync_podcast_moved AFTER UPDATE OF feed_url ON podcast WHEN OLD.feed_url <> NEW.feed_url BEGIN
    INSERT OR REPLACE INTO sync_podcast VALUES (OLD.feed_url, CAST(unixepoch('subsec') * 1000 AS INTEGER), 1);
    INSERT OR REPLACE INTO sync_podcast VALUES (NEW.feed_url, CAST(unixepoch('subsec') * 1000 AS INTEGER), 0);
END;
CREATE TRIGGER sync_podcast_delete AFTER DELETE ON podcast BEGIN
    INSERT OR REPLACE INTO sync_podcast VALUES (OLD.feed_url, CAST(unixepoch('subsec') * 1000 AS INTEGER), 1);
END;

-- The same trigger without a short name for the changed table: with one the database cannot rename any other table.
DROP TRIGGER sync_track_recording;
CREATE TRIGGER sync_track_recording AFTER UPDATE OF recording_id ON track WHEN OLD.recording_id <> NEW.recording_id BEGIN
    UPDATE sync_change SET at = max(at, coalesce((SELECT o.at FROM sync_change o WHERE o.kind = 'feedback'
            AND o.key = replace(sync_change.key, ':' || NEW.recording_id, ':' || OLD.recording_id) AND (o.gone = 0 OR sync_change.gone = 1)), 0))
        WHERE kind = 'feedback' AND key IN ('recording:like:' || NEW.recording_id, 'recording:never:' || NEW.recording_id);
    INSERT INTO sync_change (kind, key, at, gone, origin)
        SELECT 'feedback', replace(o.key, ':' || OLD.recording_id, ':' || NEW.recording_id), o.at, o.gone, o.origin FROM sync_change o
        WHERE o.kind = 'feedback' AND o.key IN ('recording:like:' || OLD.recording_id, 'recording:never:' || OLD.recording_id)
            AND NOT EXISTS (SELECT 1 FROM sync_change n WHERE n.kind = 'feedback' AND n.key = replace(o.key, ':' || OLD.recording_id, ':' || NEW.recording_id));
END;
