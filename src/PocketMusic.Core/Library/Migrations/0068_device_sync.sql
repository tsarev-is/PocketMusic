-- The sync with the owner's other device. Every change of what is synced gets a number that only grows, the time the owner made it and, when it
-- came from a device, the ID of that device. A removal stays as a mark. The key is the ID of the row here, for a playlist its uid; a removed track
-- keeps the hashes of its files, because the files themselves are gone after the trash is emptied.
CREATE TABLE sync_change (
    seq INTEGER PRIMARY KEY AUTOINCREMENT,
    kind TEXT NOT NULL CHECK (kind IN ('track', 'feedback', 'thumb', 'tags', 'playlist')),
    key TEXT NOT NULL,
    at INTEGER NOT NULL,
    gone INTEGER NOT NULL DEFAULT 0 CHECK (gone IN (0, 1)),
    origin TEXT,
    files TEXT,
    sounds TEXT,
    UNIQUE (kind, key)
);

-- The last finished sync with a device and the one both had in common when it began: one side may have finished the last one while the other did
-- not hear of it. The difference of the clocks tells the next sync whether one of them was set anew.
CREATE TABLE sync_peer (
    id TEXT PRIMARY KEY,
    last_id TEXT,
    last_seq INTEGER NOT NULL DEFAULT 0,
    last_at INTEGER,
    before_id TEXT,
    before_seq INTEGER NOT NULL DEFAULT 0,
    clock INTEGER
);

-- Which track or playlist of a device is which one here, remembered after the first match. file is the hash of the own file the other side had too;
-- without one it never had this recording.
-- whole says that a sync ended after both had the track, so its place in the playlists is known to both.
CREATE TABLE sync_pair (
    peer TEXT NOT NULL,
    kind TEXT NOT NULL CHECK (kind IN ('track', 'playlist')),
    uid TEXT NOT NULL,
    there TEXT NOT NULL,
    file TEXT,
    whole INTEGER NOT NULL DEFAULT 0 CHECK (whole IN (0, 1)),
    PRIMARY KEY (peer, kind, uid)
);
CREATE INDEX ix_sync_pair_there ON sync_pair (peer, kind, there);
CREATE INDEX ix_sync_pair_file ON sync_pair (file);

-- The hash of the audio of a file without its tags, valid while the file is the one with this hash.
CREATE TABLE sync_sound (
    file_id INTEGER PRIMARY KEY REFERENCES file (id) ON DELETE CASCADE,
    sha256 TEXT NOT NULL,
    sound TEXT
);

-- A playlist that was deleted because the other device deleted it: the owner can bring it back.
CREATE TABLE sync_removed (
    uid TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    description TEXT,
    created_at INTEGER NOT NULL,
    removed_at INTEGER NOT NULL
);
CREATE TABLE sync_removed_item (
    uid TEXT NOT NULL REFERENCES sync_removed (uid) ON DELETE CASCADE,
    pos INTEGER NOT NULL,
    track_id INTEGER REFERENCES track (id) ON DELETE CASCADE,
    added_at INTEGER,
    artist TEXT,
    title TEXT,
    album TEXT,
    video_id TEXT,
    PRIMARY KEY (uid, pos)
);
CREATE INDEX ix_sync_removed_track ON sync_removed_item (track_id);

-- The words a track has to have again once its lost file came back from the other device, which kept other ones. They wait here until they are
-- written, so that a sync that breaks off in between does not leave the words of that file with the time of the correction.
CREATE TABLE sync_words (
    track_id INTEGER PRIMARY KEY REFERENCES track (id) ON DELETE CASCADE,
    title TEXT,
    artist TEXT,
    album TEXT,
    album_artist TEXT,
    at INTEGER NOT NULL,
    top INTEGER NOT NULL,
    origin TEXT NOT NULL
);

-- What a publication has to know when it goes on after the process has died: the lost file it takes the place of, and whether it is a song of its own.
ALTER TABLE publish_job ADD COLUMN into_file_id INTEGER;
ALTER TABLE publish_job ADD COLUMN is_own_track INTEGER NOT NULL DEFAULT 0;

-- The names of a track or a playlist are not its identity: the owner changes them.
ALTER TABLE track ADD COLUMN uid TEXT;
UPDATE track SET uid = lower(hex(randomblob(16)));
CREATE UNIQUE INDEX ux_track_uid ON track (uid) WHERE uid IS NOT NULL;
ALTER TABLE playlist ADD COLUMN uid TEXT;
UPDATE playlist SET uid = lower(hex(randomblob(16))) WHERE kind <> 'generated';
CREATE UNIQUE INDEX ux_playlist_uid ON playlist (uid) WHERE uid IS NOT NULL;

-- What the owner corrected in the tags before. A row with a cover may be a correction that is already in the file or a cover alone, and the edit that
-- waits may be about a cover or a year: then the time is not known, which the 1 stands for. The times of likes and playlists stand in their own rows.
INSERT INTO sync_change (kind, key, at) SELECT 'tags', file_id, CASE
    WHEN cover = 0 AND edit_tags IS NULL THEN updated_at
    WHEN json_valid(edit_tags) AND coalesce(json_extract(edit_tags, '$.title'), json_extract(edit_tags, '$.artist'), json_extract(edit_tags, '$.album'),
        json_extract(edit_tags, '$.albumArtist')) IS NOT NULL THEN updated_at
    ELSE 1 END FROM owner_edit;

-- The triggers write their changes through this view, so that the time of a change only grows whatever the clock does: a change the other device
-- knows is always followed by a later one. The several rows of one thumb are one change. A trigger takes over the conflict rule of the statement
-- that fires it («INSERT OR IGNORE»), so the former row steps aside and is deleted, not replaced.
CREATE VIEW sync_note AS SELECT kind, key, at, gone, files, sounds FROM sync_change;
CREATE TRIGGER sync_note_insert INSTEAD OF INSERT ON sync_note BEGIN
    UPDATE sync_change SET key = '~' WHERE kind = NEW.kind AND key = CAST(NEW.key AS TEXT);
    INSERT INTO sync_change (kind, key, at, gone, files, sounds) VALUES (NEW.kind, NEW.key,
        coalesce((SELECT max(NEW.at, at + iif(origin IS NULL AND seq > coalesce((SELECT max(last_seq) FROM sync_peer), 0) AND (at <= NEW.at OR kind = 'thumb' AND gone = NEW.gone), 0, 2000))
            FROM sync_change WHERE kind = NEW.kind AND key = '~'), NEW.at),
        NEW.gone, NEW.files, NEW.sounds);
    DELETE FROM sync_change WHERE kind = NEW.kind AND key = '~';
END;

CREATE TRIGGER sync_track_insert AFTER INSERT ON track BEGIN
    UPDATE track SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id AND uid IS NULL;
    DELETE FROM sync_change WHERE kind = 'track' AND key = CAST(NEW.id AS TEXT);
    INSERT INTO sync_note (kind, key, at, gone) VALUES ('track', NEW.id, NEW.added_at, NEW.state <> 'active');
END;
CREATE TRIGGER sync_track_state AFTER UPDATE OF state ON track WHEN (OLD.state = 'active') <> (NEW.state = 'active') BEGIN
    INSERT INTO sync_note (kind, key, at, gone, files, sounds) VALUES ('track', NEW.id, CAST(unixepoch('subsec') * 1000 AS INTEGER), NEW.state <> 'active',
        (SELECT group_concat(f.sha256, ' ') FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE tf.track_id = NEW.id),
        (SELECT group_concat(s.sound, ' ') FROM track_file tf JOIN file f ON f.id = tf.file_id JOIN sync_sound s ON s.file_id = f.id AND s.sha256 = f.sha256
            WHERE tf.track_id = NEW.id));
END;
-- A hidden track takes no part in a sync. Shown again it is wanted, whatever happened to it on the other device meanwhile.
CREATE TRIGGER sync_track_shown AFTER UPDATE OF hidden_at ON track WHEN OLD.hidden_at IS NOT NULL AND NEW.hidden_at IS NULL AND NEW.state = 'active' BEGIN
    INSERT INTO sync_note (kind, key, at, gone) VALUES ('track', NEW.id, CAST(unixepoch('subsec') * 1000 AS INTEGER), 0);
END;
CREATE TRIGGER sync_release_shown AFTER UPDATE OF hidden_at ON release WHEN OLD.hidden_at IS NOT NULL AND NEW.hidden_at IS NULL BEGIN
    INSERT INTO sync_note (kind, key, at, gone) SELECT 'track', id, CAST(unixepoch('subsec') * 1000 AS INTEGER), 0 FROM track
        WHERE release_id = NEW.id AND state = 'active' AND hidden_at IS NULL;
END;
CREATE TRIGGER sync_track_delete AFTER DELETE ON track BEGIN
    DELETE FROM sync_change WHERE kind IN ('track', 'thumb') AND key = CAST(OLD.id AS TEXT);
END;
-- A like goes along when a correction makes the track another recording, and so does one that was taken back, both with their times.
CREATE TRIGGER sync_track_recording AFTER UPDATE OF recording_id ON track WHEN OLD.recording_id <> NEW.recording_id BEGIN
    UPDATE sync_change AS n SET at = max(at, coalesce((SELECT o.at FROM sync_change o WHERE o.kind = 'feedback'
            AND o.key = replace(n.key, ':' || NEW.recording_id, ':' || OLD.recording_id) AND (o.gone = 0 OR n.gone = 1)), 0))
        WHERE n.kind = 'feedback' AND n.key IN ('recording:like:' || NEW.recording_id, 'recording:never:' || NEW.recording_id);
    INSERT INTO sync_change (kind, key, at, gone, origin)
        SELECT 'feedback', replace(o.key, ':' || OLD.recording_id, ':' || NEW.recording_id), o.at, o.gone, o.origin FROM sync_change o
        WHERE o.kind = 'feedback' AND o.key IN ('recording:like:' || OLD.recording_id, 'recording:never:' || OLD.recording_id)
            AND NOT EXISTS (SELECT 1 FROM sync_change n WHERE n.kind = 'feedback' AND n.key = replace(o.key, ':' || OLD.recording_id, ':' || NEW.recording_id));
END;
-- The number of a file that is gone may be given to another file.
CREATE TRIGGER sync_file_delete AFTER DELETE ON file BEGIN
    DELETE FROM sync_change WHERE kind = 'tags' AND key = CAST(OLD.id AS TEXT);
END;

-- So may the number of a recording, an album, an artist or a style: what was said about the one that is gone is not said about the next.
CREATE TRIGGER sync_recording_delete AFTER DELETE ON recording BEGIN
    DELETE FROM sync_change WHERE kind = 'feedback' AND key IN ('recording:like:' || OLD.id, 'recording:never:' || OLD.id);
END;
CREATE TRIGGER sync_release_group_delete AFTER DELETE ON release_group BEGIN
    DELETE FROM sync_change WHERE kind = 'feedback' AND key IN ('release_group:like:' || OLD.id, 'release_group:never:' || OLD.id);
END;
CREATE TRIGGER sync_artist_delete AFTER DELETE ON artist BEGIN
    DELETE FROM sync_change WHERE kind = 'feedback' AND key IN ('artist:like:' || OLD.id, 'artist:never:' || OLD.id);
END;
CREATE TRIGGER sync_style_delete AFTER DELETE ON style BEGIN
    DELETE FROM sync_change WHERE kind = 'feedback' AND key IN ('style:like:' || OLD.id, 'style:never:' || OLD.id);
END;

CREATE TRIGGER sync_feedback_insert AFTER INSERT ON feedback WHEN NEW.kind IN ('like', 'never') AND (NEW.target_id > 0 OR NEW.target_type = 'artist') BEGIN
    INSERT INTO sync_note (kind, key, at, gone) VALUES ('feedback', NEW.target_type || ':' || NEW.kind || ':' || NEW.target_id, NEW.created_at_utc, 0);
END;
CREATE TRIGGER sync_feedback_delete AFTER DELETE ON feedback WHEN OLD.kind IN ('like', 'never') AND (OLD.target_id > 0 OR OLD.target_type = 'artist') BEGIN
    INSERT INTO sync_note (kind, key, at, gone) VALUES ('feedback', OLD.target_type || ':' || OLD.kind || ':' || OLD.target_id,
        CAST(unixepoch('subsec') * 1000 AS INTEGER), 1);
END;
CREATE TRIGGER sync_feedback_moved AFTER UPDATE OF target_id ON feedback WHEN NEW.kind IN ('like', 'never') AND NEW.target_id <> OLD.target_id
    AND (NEW.target_id > 0 OR NEW.target_type = 'artist') BEGIN
    INSERT INTO sync_note (kind, key, at, gone) VALUES ('feedback', NEW.target_type || ':' || NEW.kind || ':' || NEW.target_id, coalesce((SELECT at FROM sync_change
        WHERE kind = 'feedback' AND gone = 0 AND key = OLD.target_type || ':' || OLD.kind || ':' || OLD.target_id), NEW.created_at_utc), 0);
    DELETE FROM sync_change WHERE kind = 'feedback' AND key = OLD.target_type || ':' || OLD.kind || ':' || OLD.target_id;
END;

CREATE TRIGGER sync_thumb_insert AFTER INSERT ON taste_signal WHEN NEW.kind IN ('more_like', 'less_like') AND NEW.context_track_id > 0 BEGIN
    INSERT INTO sync_note (kind, key, at, gone) VALUES ('thumb', NEW.context_track_id, NEW.created_at_utc, 0);
END;
CREATE TRIGGER sync_thumb_delete AFTER DELETE ON taste_signal WHEN OLD.kind IN ('more_like', 'less_like') AND OLD.context_track_id > 0 BEGIN
    INSERT INTO sync_note (kind, key, at, gone) VALUES ('thumb', OLD.context_track_id, CAST(unixepoch('subsec') * 1000 AS INTEGER), 1);
END;

-- A correction of the tags is noted by the app where it is made: a row of the edits does not say whether it was about the words or a cover alone.
CREATE TRIGGER sync_playlist_insert AFTER INSERT ON playlist WHEN NEW.kind <> 'generated' BEGIN
    UPDATE playlist SET uid = lower(hex(randomblob(16))) WHERE id = NEW.id AND uid IS NULL;
    INSERT INTO sync_note (kind, key, at, gone) SELECT 'playlist', uid, NEW.modified_at, 0 FROM playlist WHERE id = NEW.id;
END;
-- Its picture is not synced and does not move modified_at.
CREATE TRIGGER sync_playlist_update AFTER UPDATE OF name, description, modified_at ON playlist WHEN NEW.uid IS NOT NULL BEGIN
    INSERT INTO sync_note (kind, key, at, gone) VALUES ('playlist', NEW.uid, NEW.modified_at, 0);
END;
CREATE TRIGGER sync_playlist_delete AFTER DELETE ON playlist WHEN OLD.uid IS NOT NULL BEGIN
    INSERT INTO sync_note (kind, key, at, gone) VALUES ('playlist', OLD.uid, CAST(unixepoch('subsec') * 1000 AS INTEGER), 1);
END;
