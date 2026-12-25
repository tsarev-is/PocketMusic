-- A playlist a sync removed comes back whole: with its picture, its folder, its rules and where it was imported from.
ALTER TABLE sync_removed ADD COLUMN cover_path TEXT;
ALTER TABLE sync_removed ADD COLUMN kind TEXT;
ALTER TABLE sync_removed ADD COLUMN source TEXT;
ALTER TABLE sync_removed ADD COLUMN history_import_id INTEGER;
ALTER TABLE sync_removed ADD COLUMN import_batch TEXT;
ALTER TABLE sync_removed ADD COLUMN import_origin TEXT;
ALTER TABLE sync_removed ADD COLUMN source_title TEXT;
ALTER TABLE sync_removed ADD COLUMN composition_hash TEXT;
ALTER TABLE sync_removed ADD COLUMN origin_label TEXT;
ALTER TABLE sync_removed ADD COLUMN exclude_from_recs INTEGER NOT NULL DEFAULT 0;
ALTER TABLE sync_removed ADD COLUMN rules_json TEXT;
ALTER TABLE sync_removed ADD COLUMN folder_id INTEGER;

-- What the last sync with a device left undone although it ended: 1 something failed, 2 files stayed away because no music was copied.
ALTER TABLE sync_peer ADD COLUMN unfinished INTEGER NOT NULL DEFAULT 0;

-- Up to where the places in the episodes of a device are known here. An episode that comes later may have had its place told already.
ALTER TABLE sync_peer ADD COLUMN progress TEXT;
CREATE TRIGGER sync_episode_insert AFTER INSERT ON podcast_episode BEGIN
    UPDATE sync_peer SET progress = NULL WHERE progress IS NOT NULL;
END;

-- What a device has said last about a setting or a subscription, with the time by its own clock. The difference of the clocks is measured
-- anew in every talk: what is known already must not become a later word by that.
CREATE TABLE sync_heard (
    peer TEXT NOT NULL,
    key TEXT NOT NULL,
    at INTEGER NOT NULL,
    gone INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (peer, key)
);

-- A restored backup has the settings without the times of their changes.
INSERT OR IGNORE INTO sync_setting SELECT key, updated_at FROM app_setting WHERE key LIKE 'recommendations.%'
    OR key IN ('playback.autoplay', 'playback.crossfade.seconds', 'playback.smooth', 'playback.softfades', 'playback.loudness_mode');
