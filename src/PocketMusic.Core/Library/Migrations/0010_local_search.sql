-- FTS5 indexes of the collection, the search history and the change log that keeps the indexes current.
-- The FTS tables hold text normalised in C# (TextNormalizer, TranslitKey, stems); the triggers below only note which
-- entities changed, and the writer refreshes them just before the transaction commits (SearchIndexWriter.Flush).

CREATE VIRTUAL TABLE track_fts USING fts5(title, artist, album, aliases, translit, stems, tags, lyrics, tokenize = 'unicode61 remove_diacritics 2', prefix = '1 2');
CREATE VIRTUAL TABLE artist_fts USING fts5(name, aliases, translit, stems, tokenize = 'unicode61 remove_diacritics 2', prefix = '1 2');
CREATE VIRTUAL TABLE album_fts USING fts5(title, artist, translit, stems, tokenize = 'unicode61 remove_diacritics 2', prefix = '1 2');
CREATE VIRTUAL TABLE playlist_fts USING fts5(name, translit, stems, tokenize = 'unicode61 remove_diacritics 2', prefix = '1 2');
CREATE VIRTUAL TABLE folder_fts USING fts5(name, translit, stems, tokenize = 'unicode61 remove_diacritics 2', prefix = '1 2');
CREATE VIRTUAL TABLE name_tri USING fts5(kind UNINDEXED, ref_id UNINDEXED, name, tokenize = 'trigram');

-- The normalised name of every searched object, by id * 8 + kind: a plain table, because FTS5 is slow as a key-value lookup.
CREATE TABLE search_name (key INTEGER PRIMARY KEY, name TEXT NOT NULL);

-- Folders of the collection that have a search entry: the id is the rowid in folder_fts.
CREATE TABLE search_folder (id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE);

-- index_version, build_state (pending, building, ready, stale), build_progress, library_root, names_token.
CREATE TABLE search_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
INSERT INTO search_meta(key, value) VALUES ('index_version', '0'), ('build_state', 'pending'), ('names_token', '0');

-- Entities whose search entries must be refreshed before the current transaction commits.
CREATE TABLE search_dirty (
    kind TEXT NOT NULL, id INTEGER NOT NULL, extra TEXT NOT NULL DEFAULT '',
    PRIMARY KEY (kind, id, extra)
);

-- Search history stays on the phone and goes only into the private part of a backup.
-- The Debug backup fixture can already have a three-column search_history (id, query, at): its rows are kept, newest of each
-- query, with a provisional key that SearchIndexWriter.NormalizeHistory replaces by the real normal form.
CREATE TABLE IF NOT EXISTS search_history (id INTEGER PRIMARY KEY, query TEXT NOT NULL, at INTEGER);
ALTER TABLE search_history RENAME TO search_history_before;
CREATE TABLE search_history (
    id INTEGER PRIMARY KEY AUTOINCREMENT, query TEXT NOT NULL, query_norm TEXT UNIQUE,
    scope TEXT NOT NULL DEFAULT 'collection', at INTEGER
);
INSERT INTO search_history (query, query_norm, scope, at)
SELECT query, lower(trim(query)), 'collection', at FROM search_history_before
WHERE trim(query) <> '' AND id IN (SELECT max(id) FROM search_history_before GROUP BY lower(trim(query)))
ORDER BY id;
DROP TABLE search_history_before;
CREATE TABLE search_recent_object (
    object_type TEXT NOT NULL, object_id TEXT NOT NULL, at INTEGER NOT NULL,
    PRIMARY KEY (object_type, object_id)
);

CREATE TRIGGER search_track_insert AFTER INSERT ON track BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('track', NEW.id);
END;
CREATE TRIGGER search_track_update AFTER UPDATE OF recording_id, release_id, title_override, state ON track BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('track', NEW.id);
END;
CREATE TRIGGER search_track_delete AFTER DELETE ON track BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('track', OLD.id);
END;
CREATE TRIGGER search_recording_update AFTER UPDATE OF title ON recording BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) SELECT 'track', id FROM track WHERE recording_id = NEW.id;
END;
CREATE TRIGGER search_recording_artist_insert AFTER INSERT ON recording_artist BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) SELECT 'track', id FROM track WHERE recording_id = NEW.recording_id;
END;
CREATE TRIGGER search_recording_artist_delete AFTER DELETE ON recording_artist BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) SELECT 'track', id FROM track WHERE recording_id = OLD.recording_id;
END;
CREATE TRIGGER search_genre_insert AFTER INSERT ON track_genre BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('track', NEW.track_id);
END;
CREATE TRIGGER search_genre_delete AFTER DELETE ON track_genre BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('track', OLD.track_id);
END;
CREATE TRIGGER search_release_insert AFTER INSERT ON release BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('release', NEW.id);
END;
CREATE TRIGGER search_release_update AFTER UPDATE OF title, album_artist_id ON release BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('release', NEW.id);
    INSERT OR IGNORE INTO search_dirty(kind, id) SELECT 'track', id FROM track WHERE release_id = NEW.id;
END;
CREATE TRIGGER search_release_delete AFTER DELETE ON release BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('release', OLD.id);
END;
CREATE TRIGGER search_artist_insert AFTER INSERT ON artist BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('artist', NEW.id);
END;
CREATE TRIGGER search_artist_update AFTER UPDATE OF name ON artist BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('artist', NEW.id);
    INSERT OR IGNORE INTO search_dirty(kind, id) SELECT 'release', id FROM release WHERE album_artist_id = NEW.id;
    INSERT OR IGNORE INTO search_dirty(kind, id)
        SELECT 'track', t.id FROM recording_artist ra JOIN track t ON t.recording_id = ra.recording_id WHERE ra.artist_id = NEW.id;
END;
CREATE TRIGGER search_artist_delete AFTER DELETE ON artist BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('artist', OLD.id);
END;
CREATE TRIGGER search_playlist_insert AFTER INSERT ON playlist BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('playlist', NEW.id);
END;
CREATE TRIGGER search_playlist_update AFTER UPDATE OF name, kind ON playlist BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('playlist', NEW.id);
END;
CREATE TRIGGER search_playlist_delete AFTER DELETE ON playlist BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) VALUES ('playlist', OLD.id);
END;
CREATE TRIGGER search_file_insert AFTER INSERT ON file BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id, extra) VALUES ('folder', 0, NEW.path);
END;
CREATE TRIGGER search_file_update AFTER UPDATE OF path ON file BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id, extra) VALUES ('folder', 0, OLD.path);
    INSERT OR IGNORE INTO search_dirty(kind, id, extra) VALUES ('folder', 0, NEW.path);
END;
CREATE TRIGGER search_file_delete AFTER DELETE ON file BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id, extra) VALUES ('folder', 0, OLD.path);
END;
