-- The lyrics are looked for in the whole collection, not only for the files imported after 0023: a file without a row (imported before it,
-- found by the scanner, restored from a backup) gets one with the lyrics step alone. Its credits step is «off»: the credits of such a file
-- are asked for only by the owner, as before.
CREATE TABLE enrichment_step_new (
    file_id INTEGER PRIMARY KEY REFERENCES file (id) ON DELETE CASCADE,
    lyrics_step TEXT NOT NULL DEFAULT 'pending' CHECK (lyrics_step IN ('pending', 'done', 'waiting')),
    credits_step TEXT NOT NULL DEFAULT 'pending' CHECK (credits_step IN ('off', 'pending', 'done', 'waiting')),
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);
INSERT INTO enrichment_step_new (file_id, lyrics_step, credits_step, created_at, updated_at)
SELECT file_id, lyrics_step, credits_step, created_at, updated_at FROM enrichment_step;
DROP TABLE enrichment_step;
ALTER TABLE enrichment_step_new RENAME TO enrichment_step;
CREATE INDEX ix_enrichment_step_lyrics ON enrichment_step (lyrics_step, file_id);
CREATE INDEX ix_enrichment_step_credits ON enrichment_step (credits_step, file_id);
