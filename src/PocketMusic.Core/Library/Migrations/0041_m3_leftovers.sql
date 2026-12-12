ALTER TABLE file ADD COLUMN tech_recheck INTEGER NOT NULL DEFAULT 0;
UPDATE file SET tech_recheck = 1 WHERE codec = 'mp3';
CREATE TRIGGER mp3_tech_refreshed AFTER UPDATE OF tags_read_at ON file WHEN NEW.tech_recheck=1 BEGIN
    UPDATE file SET tech_recheck=0 WHERE id=NEW.id;
END;

CREATE TABLE artist_name (
    name_norm TEXT PRIMARY KEY,
    artist_id INTEGER NOT NULL REFERENCES artist(id) ON DELETE CASCADE,
    name TEXT NOT NULL,
    basis TEXT NOT NULL CHECK (basis IN ('own','mbid','alias','translit')),
    translit_key TEXT NOT NULL
);
CREATE INDEX ix_artist_name_artist ON artist_name(artist_id);
CREATE INDEX ix_artist_name_key ON artist_name(translit_key);

CREATE TABLE artist_alias (
    mbid TEXT NOT NULL,
    name TEXT NOT NULL,
    name_norm TEXT NOT NULL,
    locale TEXT,
    kind TEXT,
    PRIMARY KEY (mbid, name_norm)
);
CREATE INDEX ix_artist_alias_name ON artist_alias(name_norm);

-- Canonical names include special artists and homonyms with different identifiers.
CREATE VIEW artist_spelling AS
    SELECT id AS artist_id,name_norm FROM artist
    UNION ALL SELECT n.artist_id,n.name_norm FROM artist_name n JOIN artist a ON a.id=n.artist_id
        WHERE n.name_norm<>a.name_norm;

CREATE VIEW artist_search_alias AS
    SELECT n.artist_id,n.name FROM artist_name n JOIN artist a ON a.id=n.artist_id WHERE n.name_norm<>a.name_norm
    UNION ALL SELECT a.id,al.name FROM artist a JOIN artist_alias al ON al.mbid=a.mbid;

CREATE TRIGGER artist_spelling_added AFTER INSERT ON artist_name BEGIN
    INSERT OR IGNORE INTO search_dirty(kind,id) VALUES('artist',NEW.artist_id);
END;
CREATE TRIGGER artist_spelling_removed AFTER DELETE ON artist_name BEGIN
    INSERT OR IGNORE INTO search_dirty(kind,id) VALUES('artist',OLD.artist_id);
END;

-- Preserve the spelling of each credit so a tentative match can be undone without reading audio again.
ALTER TABLE recording_artist ADD COLUMN credit_norm TEXT;
ALTER TABLE release ADD COLUMN album_credit_norm TEXT;
ALTER TABLE track ADD COLUMN album_credit_norm TEXT;
UPDATE recording_artist SET credit_norm = (SELECT name_norm FROM artist WHERE id = artist_id);
UPDATE release SET album_credit_norm = (SELECT name_norm FROM artist WHERE id = album_artist_id);
UPDATE track SET album_credit_norm = (SELECT album_credit_norm FROM release WHERE id=release_id);

-- The migration runner computes the keys in C# using the same folding rules as local search.
INSERT OR IGNORE INTO artist_name(name_norm,artist_id,name,basis,translit_key)
SELECT name_norm,id,name,'own','' FROM artist WHERE kind='normal' ORDER BY mbid IS NULL,id;

-- Coalesce changes until the end of a writer transaction. All candidates of an import are then visible together.
INSERT OR IGNORE INTO search_dirty(kind,id) SELECT 'artist-match',id FROM artist WHERE kind='normal';
CREATE TRIGGER artist_match_insert AFTER INSERT ON artist WHEN NEW.kind='normal' BEGIN
    INSERT OR IGNORE INTO artist_name(name_norm,artist_id,name,basis,translit_key)
    VALUES(NEW.name_norm,NEW.id,NEW.name,'own','');
    INSERT OR IGNORE INTO search_dirty(kind,id) VALUES('artist-match',NEW.id);
END;
CREATE TRIGGER artist_match_mbid AFTER UPDATE OF mbid ON artist WHEN NEW.mbid IS NOT OLD.mbid BEGIN
    INSERT OR IGNORE INTO search_dirty(kind,id) VALUES('artist-match',NEW.id),('artist',NEW.id);
END;
CREATE TRIGGER artist_match_alias AFTER INSERT ON artist_alias BEGIN
    INSERT OR IGNORE INTO search_dirty(kind,id) SELECT 'artist-match',id FROM artist WHERE mbid=NEW.mbid;
    INSERT OR IGNORE INTO search_dirty(kind,id) SELECT 'artist',id FROM artist WHERE mbid=NEW.mbid;
    INSERT OR IGNORE INTO search_dirty(kind,id) SELECT 'artist-match',artist_id FROM artist_name WHERE name_norm=NEW.name_norm;
END;
CREATE TRIGGER artist_match_credit AFTER INSERT ON recording_artist
WHEN EXISTS(SELECT 1 FROM artist_name WHERE artist_id=NEW.artist_id AND basis='translit') BEGIN
    INSERT OR IGNORE INTO search_dirty(kind,id) VALUES('artist-match',NEW.artist_id);
END;
CREATE TRIGGER artist_match_removed AFTER DELETE ON recording_artist
WHEN EXISTS(SELECT 1 FROM artist_name WHERE artist_id=OLD.artist_id AND basis='translit') BEGIN
    INSERT OR IGNORE INTO search_dirty(kind,id) VALUES('artist-match',OLD.artist_id);
END;
