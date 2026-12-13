-- The outcome of identifying an imported file in MusicBrainz, and the cache of metadata answers.
-- Times are Unix milliseconds (UTC). Both tables are state of this phone: they are not copied into a backup (the identifiers
-- themselves live in recording, release, release_group and artist, and in the tags of the files).

-- One row per file that is enriched automatically: a file imported by a download, «Поделиться» or Inbox after this version was
-- installed (the row is made when the file is first indexed). A file without a row is never enriched on its own.
-- outcome: pending (waits for the next portion), found, unavailable (the service did not answer: retried), not_found,
--   needs_review (close candidates, the owner chooses), disabled (the service is switched off), kept (the owner keeps the tags).
-- file.enrichment_state mirrors the outcome in coarse form (done, partial, failed, pending), because a CHECK of an existing
--   table cannot be widened without rebuilding it.
-- summary: the album and year of the identified release, shown as «найдено · OK Computer (1997)».
-- known_release_mbid: the edition a discography download was made from: identification takes the tags from it without a search.
-- cover_pending: the cover step was skipped because Cover Art Archive is switched off; switching it on again queues the file.
-- write_*: the journal of the rewrite of the file (tags, new folder). write_state: pending (the tags wait, for example while the
--   track plays), copying (a copy with the new tags is being made), swapped (the copy is finished and is being put in its place). write_tags is the JSON of the tags to write, write_target the final path, write_part the copy, write_old the old
--   file, write_sha the SHA-256 of the finished copy (how a recovery recognises it), write_old_sha the SHA-256 of the file before the
--   rewrite (the old file is deleted only while it still has that content), write_failures the failed tries of the copy.
CREATE TABLE enrichment_item (
    file_id INTEGER PRIMARY KEY REFERENCES file (id) ON DELETE CASCADE,
    outcome TEXT NOT NULL DEFAULT 'pending' CHECK (outcome IN ('pending', 'found', 'unavailable', 'not_found', 'needs_review', 'disabled', 'kept')),
    attempts INTEGER NOT NULL DEFAULT 0,
    summary TEXT,
    known_release_mbid TEXT,
    cover_pending INTEGER NOT NULL DEFAULT 0 CHECK (cover_pending IN (0, 1)),
    write_state TEXT CHECK (write_state IN ('pending', 'copying', 'swapped')),
    write_tags TEXT,
    write_target TEXT,
    write_part TEXT,
    write_old TEXT,
    write_sha TEXT,
    write_old_sha TEXT,
    write_failures INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);
CREATE INDEX ix_enrichment_item_outcome ON enrichment_item (outcome, file_id);
CREATE INDEX ix_enrichment_item_write ON enrichment_item (write_state) WHERE write_state IS NOT NULL;

-- Answers of MusicBrainz and Cover Art Archive, and the candidates of an identification that needs a review (key 'candidates:<file>').
-- ttl is in seconds; NULL keeps the answer for good.
CREATE TABLE metadata_cache (
    provider TEXT NOT NULL,
    key TEXT NOT NULL,
    payload TEXT NOT NULL,
    fetched_at INTEGER NOT NULL,
    ttl INTEGER,
    PRIMARY KEY (provider, key)
);
