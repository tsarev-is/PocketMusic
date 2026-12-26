-- A merge of two copies of a song the app was sure of. accepted: the owner left it, and it is shown no more.
ALTER TABLE duplicate_merge ADD COLUMN automatic INTEGER NOT NULL DEFAULT 0 CHECK (automatic IN (0, 1));
ALTER TABLE duplicate_merge ADD COLUMN accepted INTEGER NOT NULL DEFAULT 0 CHECK (accepted IN (0, 1));

-- The groups of possible duplicates the last look found: Home asks the owner about them without comparing the library anew.
CREATE TABLE duplicate_offer (
    track_id INTEGER PRIMARY KEY REFERENCES track (id) ON DELETE CASCADE,
    group_id INTEGER NOT NULL
);
CREATE INDEX ix_duplicate_offer_group ON duplicate_offer (group_id);

-- A track somebody took back from the trash, here or on a paired device: the app does not put it there again by itself.
CREATE TABLE restored_track (
    track_id INTEGER PRIMARY KEY REFERENCES track (id) ON DELETE CASCADE
);
CREATE TRIGGER track_restored AFTER UPDATE OF state ON track WHEN OLD.state = 'trashed' AND NEW.state = 'active' BEGIN
    INSERT OR IGNORE INTO restored_track (track_id) VALUES (NEW.id);
END;
