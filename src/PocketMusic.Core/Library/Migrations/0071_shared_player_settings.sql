-- The paired devices are one player: how it goes on after the queue, passes from track to track and evens the loudness is the same on both.
-- What was chosen before counts from the time it was chosen, and the later choice wins.
DROP TRIGGER sync_setting_insert;
DROP TRIGGER sync_setting_update;
DROP TRIGGER sync_setting_delete;
INSERT OR REPLACE INTO sync_setting SELECT key, updated_at FROM app_setting
    WHERE key IN ('playback.autoplay', 'playback.crossfade.seconds', 'playback.smooth', 'playback.softfades', 'playback.loudness_mode');
CREATE TRIGGER sync_setting_insert AFTER INSERT ON app_setting WHEN NEW.key LIKE 'recommendations.%'
    OR NEW.key IN ('playback.autoplay', 'playback.crossfade.seconds', 'playback.smooth', 'playback.softfades', 'playback.loudness_mode') BEGIN
    DELETE FROM sync_setting WHERE key = NEW.key;
    INSERT INTO sync_setting VALUES (NEW.key, NEW.updated_at);
END;
CREATE TRIGGER sync_setting_update AFTER UPDATE OF value ON app_setting WHEN NEW.key LIKE 'recommendations.%'
    OR NEW.key IN ('playback.autoplay', 'playback.crossfade.seconds', 'playback.smooth', 'playback.softfades', 'playback.loudness_mode') BEGIN
    DELETE FROM sync_setting WHERE key = NEW.key;
    INSERT INTO sync_setting VALUES (NEW.key, NEW.updated_at);
END;
CREATE TRIGGER sync_setting_delete AFTER DELETE ON app_setting WHEN OLD.key LIKE 'recommendations.%'
    OR OLD.key IN ('playback.autoplay', 'playback.crossfade.seconds', 'playback.smooth', 'playback.softfades', 'playback.loudness_mode') BEGIN
    DELETE FROM sync_setting WHERE key = OLD.key;
    INSERT INTO sync_setting VALUES (OLD.key, CAST(unixepoch('subsec') * 1000 AS INTEGER));
END;
