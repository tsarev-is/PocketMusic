-- The facts of a file's tags the rule «Сборник без признака» needs, written when the file is indexed
-- or published, so that the rule is a query and no file is opened again for it.
-- facts_read_at NULL: not read yet (files indexed before this version); the scanner reads them once in the background.
-- fact_album: the album tag as written (no folder name); fact_artist: the first track artist as written, guests included.
-- fact_album_artist, fact_compilation, fact_release_mbid: 1 when the tags carry an album artist, a compilation flag, a release MBID.
ALTER TABLE file ADD COLUMN fact_album TEXT;
ALTER TABLE file ADD COLUMN fact_album_norm TEXT;
ALTER TABLE file ADD COLUMN fact_year INTEGER;
ALTER TABLE file ADD COLUMN fact_disc INTEGER;
ALTER TABLE file ADD COLUMN fact_track INTEGER;
ALTER TABLE file ADD COLUMN fact_artist TEXT;
ALTER TABLE file ADD COLUMN fact_album_artist INTEGER NOT NULL DEFAULT 0 CHECK (fact_album_artist IN (0, 1));
ALTER TABLE file ADD COLUMN fact_compilation INTEGER NOT NULL DEFAULT 0 CHECK (fact_compilation IN (0, 1));
ALTER TABLE file ADD COLUMN fact_release_mbid INTEGER NOT NULL DEFAULT 0 CHECK (fact_release_mbid IN (0, 1));
ALTER TABLE file ADD COLUMN facts_read_at INTEGER;
CREATE INDEX ix_file_fact_album ON file (fact_album_norm) WHERE fact_album_norm IS NOT NULL;
CREATE INDEX ix_file_facts_pending ON file (id) WHERE facts_read_at IS NULL;
