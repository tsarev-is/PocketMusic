-- The artists of a joint credit. The credit as it is written («A, B feat. C») keeps its row in artist, with the albums, the pins and the
-- reactions it had, so nothing is lost and the decision can be taken back. The tracks belong to the artists it names.

-- credit_id: the joint credit the artist is named in; NULL when the artist is credited alone. credit_lead: the first row of its credit.
ALTER TABLE recording_artist ADD COLUMN credit_id INTEGER REFERENCES artist (id);
ALTER TABLE recording_artist ADD COLUMN credit_lead INTEGER NOT NULL DEFAULT 1 CHECK (credit_lead IN (0, 1));
CREATE INDEX ix_recording_artist_credit ON recording_artist (credit_id);

-- The credits of a recording as they are written, for the rows of the tracks and for the searches by the written name.
CREATE VIEW recording_credit AS
    SELECT recording_id, coalesce(credit_id, artist_id) AS artist_id, role, position, credit_norm FROM recording_artist WHERE credit_lead = 1;

-- The artists of a credit, only while it counts as a joint one. basis: 'marker' (the credit says «feat.»), 'structured' (the tags or the
-- source name the artists separately), 'collection' (some of them are artists of the collection).
CREATE TABLE credit_part (
    credit_id INTEGER NOT NULL REFERENCES artist (id) ON DELETE CASCADE,
    position INTEGER NOT NULL,
    artist_id INTEGER NOT NULL REFERENCES artist (id),
    name_norm TEXT NOT NULL,
    guest INTEGER NOT NULL DEFAULT 0 CHECK (guest IN (0, 1)),
    basis TEXT NOT NULL CHECK (basis IN ('marker', 'structured', 'collection')),
    PRIMARY KEY (credit_id, position)
);
CREATE INDEX ix_credit_part_artist ON credit_part (artist_id);

-- Every name a written credit may hold, whatever was decided about it: when an artist of that name appears, the credit is looked at again.
CREATE TABLE credit_name (
    name_norm TEXT NOT NULL,
    credit_id INTEGER NOT NULL REFERENCES artist (id) ON DELETE CASCADE,
    PRIMARY KEY (name_norm, credit_id)
);
CREATE INDEX ix_credit_name_credit ON credit_name (credit_id);

-- The artists of the library from before this version, taken in portions in the background.
CREATE TABLE credit_pending (artist_id INTEGER PRIMARY KEY);
INSERT INTO credit_pending SELECT id FROM artist WHERE kind = 'normal';

-- When «Никогда» was said about the artist of a spelling before a tentative match joined it with another one: the match can be undone.
ALTER TABLE artist_name ADD COLUMN never_at INTEGER;

-- What can change a decision, put together until the end of the writer's transaction.
CREATE TRIGGER joint_credit_artist AFTER INSERT ON artist WHEN NEW.kind = 'normal' BEGIN
    INSERT OR IGNORE INTO search_dirty (kind, id) VALUES ('artist-credit', NEW.id);
END;
CREATE TRIGGER joint_credit_mbid AFTER UPDATE OF mbid ON artist WHEN NEW.kind = 'normal' AND NEW.mbid IS NOT OLD.mbid BEGIN
    INSERT OR IGNORE INTO search_dirty (kind, id) VALUES ('artist-credit', NEW.id);
END;
CREATE TRIGGER joint_credit_recording AFTER INSERT ON recording_artist WHEN NEW.credit_id IS NULL BEGIN
    INSERT OR IGNORE INTO search_dirty (kind, id) VALUES ('artist-credit', NEW.artist_id);
END;
CREATE TRIGGER joint_credit_recording_removed AFTER DELETE ON recording_artist WHEN OLD.credit_id IS NULL BEGIN
    INSERT OR IGNORE INTO search_dirty (kind, id) VALUES ('artist-credit', OLD.artist_id);
END;
CREATE TRIGGER joint_credit_release AFTER INSERT ON release BEGIN
    INSERT OR IGNORE INTO search_dirty (kind, id) VALUES ('artist-credit', NEW.album_artist_id);
END;
CREATE TRIGGER joint_credit_release_moved AFTER UPDATE OF album_artist_id ON release BEGIN
    INSERT OR IGNORE INTO search_dirty (kind, id) VALUES ('artist-credit', NEW.album_artist_id), ('artist-credit', OLD.album_artist_id);
END;
CREATE TRIGGER joint_credit_release_removed AFTER DELETE ON release BEGIN
    INSERT OR IGNORE INTO search_dirty (kind, id) VALUES ('artist-credit', OLD.album_artist_id);
END;
-- The number of tracks on its own albums tells a group from a joint credit.
CREATE TRIGGER joint_credit_track AFTER INSERT ON track WHEN NEW.release_id IS NOT NULL BEGIN
    INSERT OR IGNORE INTO search_dirty (kind, id) SELECT 'artist-credit', album_artist_id FROM release
        WHERE id = NEW.release_id AND album_artist_id IN (SELECT credit_id FROM credit_name);
END;
CREATE TRIGGER joint_credit_track_changed AFTER UPDATE OF release_id, state ON track WHEN NEW.release_id IS NOT OLD.release_id OR NEW.state <> OLD.state BEGIN
    INSERT OR IGNORE INTO search_dirty (kind, id) SELECT 'artist-credit', album_artist_id FROM release
        WHERE id IN (NEW.release_id, OLD.release_id) AND album_artist_id IN (SELECT credit_id FROM credit_name);
END;
CREATE TRIGGER joint_credit_track_removed AFTER DELETE ON track WHEN OLD.release_id IS NOT NULL BEGIN
    INSERT OR IGNORE INTO search_dirty (kind, id) SELECT 'artist-credit', album_artist_id FROM release
        WHERE id = OLD.release_id AND album_artist_id IN (SELECT credit_id FROM credit_name);
END;
CREATE TRIGGER joint_credit_alias AFTER INSERT ON artist_alias BEGIN
    INSERT OR IGNORE INTO search_dirty (kind, id) SELECT 'artist-credit', id FROM artist WHERE mbid = NEW.mbid;
END;
