-- The outcome of looking for the lyrics of a recording, the lyrics and credits steps of the enrichment,
-- and the lyrics in the search index. Times are Unix milliseconds (UTC).

-- lyrics is rebuilt: its CHECK required a text in every row, and a recording that was looked up and has no text («текста нет»,
-- «инструментальный трек», «сервис недоступен») needs a row as well. The rows of M1 (texts read from the tags) are kept.
-- outcome: synced, plain (a text is stored), instrumental, none (LRCLIB does not know the recording), unavailable (LRCLIB did not
--   answer: it is asked again), unchecked. A recording without a row is «не проверено».
-- source: tag (read from the tags of a file; it wins over LRCLIB) or lrclib.
-- checked_at: when LRCLIB was last asked. attempts: the answers «сервис недоступен» in a row (the pause grows with them).
-- retry_at: the recording is not asked for again on its own before this time: 30 days after «текста нет», the pause after
--   «сервис недоступен».
-- query: what LRCLIB was asked (normalised artist, title, album and seconds); other tags mean the recording is asked again.
CREATE TABLE lyrics_new (
    recording_id INTEGER PRIMARY KEY REFERENCES recording (id) ON DELETE CASCADE,
    plain TEXT,
    synced_lrc TEXT,
    source TEXT NOT NULL,
    fetched_at INTEGER NOT NULL,
    outcome TEXT NOT NULL CHECK (outcome IN ('synced', 'plain', 'instrumental', 'none', 'unavailable', 'unchecked')),
    checked_at INTEGER,
    attempts INTEGER NOT NULL DEFAULT 0,
    retry_at INTEGER,
    query TEXT,
    CHECK ((outcome = 'synced') = (synced_lrc IS NOT NULL)),
    CHECK ((outcome = 'plain') = (synced_lrc IS NULL AND plain IS NOT NULL))
);
INSERT INTO lyrics_new (recording_id, plain, synced_lrc, source, fetched_at, outcome)
SELECT recording_id, plain, synced_lrc, source, fetched_at, CASE WHEN synced_lrc IS NOT NULL THEN 'synced' ELSE 'plain' END FROM lyrics;
DROP TABLE lyrics;
ALTER TABLE lyrics_new RENAME TO lyrics;
CREATE INDEX ix_lyrics_retry ON lyrics (outcome, retry_at) WHERE outcome IN ('none', 'unavailable');

-- The lyrics and credits steps of the enrichment of a file. 'off' is a file imported before this version: its lyrics and credits
-- are asked for only when the owner says so («Найти текст», «Загрузить кредиты»). A row made from now on starts at 'pending'.
-- pending: waits for the next portion. done: the step is over (the outcome is in lyrics, the credits in metadata_cache).
-- waiting: the step waits for something else than a portion: a service that is switched off, or one that did not answer.
ALTER TABLE enrichment_item ADD COLUMN lyrics_step TEXT NOT NULL DEFAULT 'off' CHECK (lyrics_step IN ('off', 'pending', 'done', 'waiting'));
ALTER TABLE enrichment_item ADD COLUMN credits_step TEXT NOT NULL DEFAULT 'off' CHECK (credits_step IN ('off', 'pending', 'done', 'waiting'));
CREATE INDEX ix_enrichment_item_lyrics ON enrichment_item (lyrics_step, file_id) WHERE lyrics_step <> 'off';
CREATE INDEX ix_enrichment_item_credits ON enrichment_item (credits_step, file_id) WHERE credits_step <> 'off';

-- The lyrics are a column of track_fts: a text that is stored, changed or removed refreshes the entries of the tracks of its
-- recording before the same transaction commits (SearchIndexWriter.Flush).
CREATE TRIGGER search_lyrics_insert AFTER INSERT ON lyrics BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) SELECT 'track', id FROM track WHERE recording_id = NEW.recording_id;
END;
CREATE TRIGGER search_lyrics_update AFTER UPDATE OF plain, synced_lrc ON lyrics BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) SELECT 'track', id FROM track WHERE recording_id = NEW.recording_id;
END;
CREATE TRIGGER search_lyrics_delete AFTER DELETE ON lyrics BEGIN
    INSERT OR IGNORE INTO search_dirty(kind, id) SELECT 'track', id FROM track WHERE recording_id = OLD.recording_id;
END;
