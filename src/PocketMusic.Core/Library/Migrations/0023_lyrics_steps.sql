-- The lyrics and credits steps get a table of their own, and embedded lyrics remember the
-- file they came from. Times are Unix milliseconds (UTC).

-- One row per file imported after this version by any import path (download, «Поделиться», Inbox, the file picker, a folder that
-- was moved or copied in): its lyrics and credits are asked for in the portions of the enrichment. A file without a row (found by
-- the scanner, or imported before this version) is asked about only when the owner says so («Найти текст», «Загрузить кредиты»).
-- The steps do not live in enrichment_item, because that table holds only the files MusicBrainz identifies on their own.
-- pending: waits for the next portion. done: the step is over (the outcome is in lyrics, the credits in metadata_cache).
-- waiting: the step waits for something else than a portion: a service that is switched off or did not answer.
CREATE TABLE enrichment_step (
    file_id INTEGER PRIMARY KEY REFERENCES file (id) ON DELETE CASCADE,
    lyrics_step TEXT NOT NULL DEFAULT 'pending' CHECK (lyrics_step IN ('pending', 'done', 'waiting')),
    credits_step TEXT NOT NULL DEFAULT 'pending' CHECK (credits_step IN ('pending', 'done', 'waiting')),
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);
INSERT INTO enrichment_step (file_id, lyrics_step, credits_step, created_at, updated_at)
SELECT file_id, CASE lyrics_step WHEN 'off' THEN 'done' ELSE lyrics_step END, CASE credits_step WHEN 'off' THEN 'done' ELSE credits_step END, created_at, updated_at
FROM enrichment_item WHERE lyrics_step <> 'off' OR credits_step <> 'off';
CREATE INDEX ix_enrichment_step_lyrics ON enrichment_step (lyrics_step, file_id);
CREATE INDEX ix_enrichment_step_credits ON enrichment_step (credits_step, file_id);

DROP INDEX ix_enrichment_item_lyrics;
DROP INDEX ix_enrichment_item_credits;
ALTER TABLE enrichment_item DROP COLUMN lyrics_step;
ALTER TABLE enrichment_item DROP COLUMN credits_step;

-- The file whose tags gave the lyrics (source 'tag'). The text goes only when that same file loses its tag; a file that is
-- replaced by a copy without the tag, or deleted, leaves the text with the recording.
ALTER TABLE lyrics ADD COLUMN file_id INTEGER REFERENCES file (id) ON DELETE SET NULL;
UPDATE lyrics SET file_id = (
    SELECT min(tf.file_id) FROM track t JOIN track_file tf ON tf.track_id = t.id WHERE t.recording_id = lyrics.recording_id)
WHERE source = 'tag' AND (
    SELECT count(DISTINCT tf.file_id) FROM track t JOIN track_file tf ON tf.track_id = t.id WHERE t.recording_id = lyrics.recording_id) = 1;
CREATE INDEX ix_lyrics_file ON lyrics (file_id) WHERE file_id IS NOT NULL;

-- The triggers of 0020 marked the tracks of a recording with INSERT OR IGNORE. Lyrics are stored with an upsert, and a statement
-- with ON CONFLICT hands its own conflict policy to the triggers it fires: a track that the same transaction had marked already
-- (the file was just re-indexed) then raised a UNIQUE error. The triggers skip the tracks that are marked instead.
DROP TRIGGER search_lyrics_insert;
DROP TRIGGER search_lyrics_update;
DROP TRIGGER search_lyrics_delete;
CREATE TRIGGER search_lyrics_insert AFTER INSERT ON lyrics BEGIN
    INSERT INTO search_dirty(kind, id) SELECT 'track', t.id FROM track t WHERE t.recording_id = NEW.recording_id
        AND NOT EXISTS (SELECT 1 FROM search_dirty d WHERE d.kind = 'track' AND d.id = t.id AND d.extra = '');
END;
CREATE TRIGGER search_lyrics_update AFTER UPDATE OF plain, synced_lrc ON lyrics BEGIN
    INSERT INTO search_dirty(kind, id) SELECT 'track', t.id FROM track t WHERE t.recording_id = NEW.recording_id
        AND NOT EXISTS (SELECT 1 FROM search_dirty d WHERE d.kind = 'track' AND d.id = t.id AND d.extra = '');
END;
CREATE TRIGGER search_lyrics_delete AFTER DELETE ON lyrics BEGIN
    INSERT INTO search_dirty(kind, id) SELECT 'track', t.id FROM track t WHERE t.recording_id = OLD.recording_id
        AND NOT EXISTS (SELECT 1 FROM search_dirty d WHERE d.kind = 'track' AND d.id = t.id AND d.extra = '');
END;

-- The lines of lyrics for the local search, one entry per line, apart from the names in track_fts: BM25 takes its statistics over
-- a whole table, so lines among the names would change their order.
CREATE VIRTUAL TABLE lyrics_fts USING fts5(line, tokenize = 'unicode61 remove_diacritics 2');
