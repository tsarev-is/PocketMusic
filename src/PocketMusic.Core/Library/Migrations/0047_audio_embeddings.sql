-- How a recording sounds, computed on the phone. Everything here follows from the owner's music, so it goes only to the
-- encrypted part of a backup (TableClasses) and into no request.

-- One row for a recording and a version of the set of models: rows of a new version are written beside the rows of the previous one, and the
-- previous ones go when the new version has seen the whole collection. state 'pending' is a row between two attempts. stale: the file has
-- changed since; the old description serves until the new one is ready. emb_f16: the vector as little endian half floats, whole or in the
-- basis of sound_basis. emb_spread: the standard deviation of the windows of the track around the vector. styles_topk: [[name, score]].
-- moods: five probabilities by name. voice, dance: probabilities. arousal, valence: 1 to 9. bpm: NULL when no beat was found.
CREATE TABLE track_vec (
    recording_id INTEGER NOT NULL,
    model TEXT NOT NULL,
    state TEXT NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'done', 'too_short', 'failed', 'unsupported')),
    stale INTEGER NOT NULL DEFAULT 0 CHECK (stale IN (0, 1)),
    attempts INTEGER NOT NULL DEFAULT 0,
    failures INTEGER NOT NULL DEFAULT 0,
    retry_at INTEGER NOT NULL DEFAULT 0,
    error_code TEXT,
    emb_f16 BLOB,
    emb_spread REAL,
    styles_topk TEXT,
    moods TEXT,
    voice REAL,
    dance REAL,
    arousal REAL,
    valence REAL,
    bpm REAL,
    analyzed_at INTEGER,
    PRIMARY KEY (recording_id, model)
);

-- The 128 directions the vectors of a model are kept in, found on the first 1 000 recordings of this library. Without them the rows that
-- were packed cannot be compared with anything, so they travel together.
CREATE TABLE sound_basis (
    model TEXT PRIMARY KEY,
    dims INTEGER NOT NULL,
    basis_f16 BLOB NOT NULL,
    fitted_at INTEGER NOT NULL
);

-- Another sound under the same file («Проверить снова» counts too): the recording is heard again.
CREATE TRIGGER sound_file_changed AFTER UPDATE OF generation ON file_analysis WHEN new.generation <> old.generation BEGIN
    UPDATE track_vec SET stale = 1, attempts = 0, failures = 0, retry_at = 0
    WHERE recording_id IN (SELECT t.recording_id FROM track t JOIN track_file tf ON tf.track_id = t.id WHERE tf.file_id = new.file_id);
END;

-- MusicBrainz names the recording of a track anew, its sound stays the same.
CREATE TRIGGER sound_recording_renamed AFTER UPDATE OF recording_id ON track WHEN new.recording_id <> old.recording_id BEGIN
    INSERT OR IGNORE INTO track_vec (recording_id, model, state, stale, attempts, failures, retry_at, error_code, emb_f16, emb_spread, styles_topk,
        moods, voice, dance, arousal, valence, bpm, analyzed_at)
    SELECT new.recording_id, model, state, stale, attempts, failures, retry_at, error_code, emb_f16, emb_spread, styles_topk,
        moods, voice, dance, arousal, valence, bpm, analyzed_at
    FROM track_vec WHERE recording_id = old.recording_id;
END;
CREATE TRIGGER sound_recording_removed AFTER DELETE ON recording BEGIN
    DELETE FROM track_vec WHERE recording_id = old.id;
END;
