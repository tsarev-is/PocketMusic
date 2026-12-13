-- Each copy has its own key and timing, even before it becomes playable.
CREATE TABLE track_transition (
    file_id INTEGER PRIMARY KEY REFERENCES file(id) ON DELETE CASCADE,
    key INTEGER NOT NULL CHECK (key BETWEEN 0 AND 11),
    mode TEXT NOT NULL CHECK (mode IN ('major', 'minor')),
    key_confidence REAL NOT NULL CHECK (key_confidence BETWEEN 0 AND 1),
    audible_start_ms INTEGER NOT NULL,
    audible_end_ms INTEGER NOT NULL,
    outro_start_ms INTEGER NOT NULL,
    analyzer_version INTEGER NOT NULL
);

-- The playback window reads the active model frequently. Avoid scanning the vector blobs.
CREATE INDEX ix_sound_active ON track_vec(model,analyzed_at) WHERE state='done';

-- Keep measurements usable during the upgrade. The collection job uses the
-- existing retry counters without changing generation or invalidating vectors.
ALTER TABLE file_analysis ADD COLUMN transition_pending INTEGER NOT NULL DEFAULT 0;
UPDATE file_analysis SET transition_pending=1 WHERE state='done';

CREATE TRIGGER transition_file_changed AFTER UPDATE OF generation ON file_analysis
WHEN new.generation <> old.generation BEGIN
    DELETE FROM track_transition WHERE file_id=new.file_id;
    UPDATE file_analysis SET transition_pending=0 WHERE file_id=new.file_id;
END;
