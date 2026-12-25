-- The conflict clause of the statement that fires a trigger takes the place of the one inside it: with INSERT OR REPLACE in the triggers,
-- the second change of a setting, written as an upsert, failed. The former mark is deleted first instead.
DROP TRIGGER sync_setting_insert;
DROP TRIGGER sync_setting_update;
DROP TRIGGER sync_setting_delete;
CREATE TRIGGER sync_setting_insert AFTER INSERT ON app_setting WHEN NEW.key LIKE 'recommendations.%' BEGIN
    DELETE FROM sync_setting WHERE key = NEW.key;
    INSERT INTO sync_setting VALUES (NEW.key, NEW.updated_at);
END;
CREATE TRIGGER sync_setting_update AFTER UPDATE OF value ON app_setting WHEN NEW.key LIKE 'recommendations.%' BEGIN
    DELETE FROM sync_setting WHERE key = NEW.key;
    INSERT INTO sync_setting VALUES (NEW.key, NEW.updated_at);
END;
CREATE TRIGGER sync_setting_delete AFTER DELETE ON app_setting WHEN OLD.key LIKE 'recommendations.%' BEGIN
    DELETE FROM sync_setting WHERE key = OLD.key;
    INSERT INTO sync_setting VALUES (OLD.key, CAST(unixepoch('subsec') * 1000 AS INTEGER));
END;

DROP TRIGGER sync_podcast_insert;
DROP TRIGGER sync_podcast_moved;
DROP TRIGGER sync_podcast_delete;
CREATE TRIGGER sync_podcast_insert AFTER INSERT ON podcast BEGIN
    DELETE FROM sync_podcast WHERE feed = NEW.feed_url;
    INSERT INTO sync_podcast VALUES (NEW.feed_url, NEW.added_at, 0);
END;
-- A feed that moved is the same subscription: its former address must not come back from the other device.
CREATE TRIGGER sync_podcast_moved AFTER UPDATE OF feed_url ON podcast WHEN OLD.feed_url <> NEW.feed_url BEGIN
    DELETE FROM sync_podcast WHERE feed IN (OLD.feed_url, NEW.feed_url);
    INSERT INTO sync_podcast VALUES (OLD.feed_url, CAST(unixepoch('subsec') * 1000 AS INTEGER), 1);
    INSERT INTO sync_podcast VALUES (NEW.feed_url, CAST(unixepoch('subsec') * 1000 AS INTEGER), 0);
END;
CREATE TRIGGER sync_podcast_delete AFTER DELETE ON podcast BEGIN
    DELETE FROM sync_podcast WHERE feed = OLD.feed_url;
    INSERT INTO sync_podcast VALUES (OLD.feed_url, CAST(unixepoch('subsec') * 1000 AS INTEGER), 1);
END;
