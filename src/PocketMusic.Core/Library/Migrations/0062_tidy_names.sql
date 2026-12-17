-- «Неаккуратные названия» and «Исправлено автоматически»: what the tidy pass decided about the names of a file and the cover of an album.
-- Times are Unix milliseconds (UTC).

-- state: waiting (an answer of AcoustID is awaited), offer (nothing sure was found: the owner decides), fixed (the names were changed),
-- undone («Вернуть как было»), kept («Оставить как есть»: the file is not offered again), accepted («Принять все»: the fix stays without its undo).
-- automatic: 1 when the pass made the fix by itself, 0 when the owner pressed «Исправить».
-- source: fingerprint (the names MusicBrainz has for the recording AcoustID recognized) or rules (the safe rules over the tags themselves).
-- reasons: the flags of TidyReason. fix_tags: the tags of the fix (JSON of TagEdit); fix_source: the SHA-256 of the file they were found for, and after the
-- fix of the file as the app left it (the undo is for those bytes alone); undo_tags: the tags that put back what was before it.
-- wrote_file: whether the fix goes into the file (its tags and its name), not only into the library. owns_item: whether the fix created the row of enrichment_item
-- that carries its write (its outcome «kept» is not the owner's then).
-- owner_revision: the revision of owner_edit the fix was made after; another one means that the owner edited the file since.
-- undo_pending: 1 while «Вернуть как было» is in the library and its write into the file waits; the record is kept until the file has it too.
-- before_*: the names the library showed before the fix; after_*: right after it, which tells whether the owner changed them since.
CREATE TABLE tidy_name (
    file_id INTEGER PRIMARY KEY REFERENCES file (id) ON DELETE CASCADE,
    state TEXT NOT NULL CHECK (state IN ('waiting', 'offer', 'fixed', 'undone', 'kept', 'accepted')),
    automatic INTEGER NOT NULL DEFAULT 0 CHECK (automatic IN (0, 1)),
    source TEXT CHECK (source IN ('fingerprint', 'rules')),
    reasons INTEGER NOT NULL DEFAULT 0,
    fix_tags TEXT,
    fix_source TEXT,
    undo_tags TEXT,
    wrote_file INTEGER NOT NULL DEFAULT 0 CHECK (wrote_file IN (0, 1)),
    owns_item INTEGER NOT NULL DEFAULT 0 CHECK (owns_item IN (0, 1)),
    before_title TEXT,
    before_artist TEXT,
    after_title TEXT,
    after_artist TEXT,
    after_album TEXT,
    owner_revision INTEGER NOT NULL DEFAULT 0,
    undo_pending INTEGER NOT NULL DEFAULT 0 CHECK (undo_pending IN (0, 1)),
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);
CREATE INDEX ix_tidy_name_state ON tidy_name (state, automatic);

-- The covers the pass replaced with the front cover of the identified release. reason: small (below 500 px on the short side), video (a frame
-- of a video, not a square), mixed (the tracks of the album carry different covers). state: checked (looked at, nothing to do), fixed, undone
-- («Вернуть как было»), accepted. artwork_id: the cover the fix put; previous_artwork_id: the cover the album showed before it.
CREATE TABLE tidy_cover (
    release_id INTEGER PRIMARY KEY REFERENCES release (id) ON DELETE CASCADE,
    state TEXT NOT NULL CHECK (state IN ('checked', 'fixed', 'undone', 'accepted')),
    reason TEXT NOT NULL CHECK (reason IN ('small', 'video', 'mixed', 'none')),
    artwork_id INTEGER REFERENCES artwork (id) ON DELETE SET NULL,
    previous_artwork_id INTEGER REFERENCES artwork (id) ON DELETE SET NULL,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);
CREATE INDEX ix_tidy_cover_state ON tidy_cover (state);

-- fact_watermark: whether the comment of the tags carries the name of a site («Скачано с zaycev.net»). The library keeps no comment, so the
-- facts pass reads every file once more for it.
ALTER TABLE file ADD COLUMN fact_watermark INTEGER NOT NULL DEFAULT 0 CHECK (fact_watermark IN (0, 1));
UPDATE file SET facts_read_at = NULL;

-- The edits the owner made by hand («Изменить теги»): nothing automatic changes such a file. A fix of untidy names leaves the same outcome in
-- enrichment_item, so the outcome alone cannot tell them apart; and a backup has this table, not the work of one phone.
-- cover: 1 when the owner chose the cover of the file too.
-- edit_tags: the words of the owner that are not in the file yet (JSON of TagEdit); edit_source: the SHA-256 of the file they are for, when it was
-- known. They outlive a fix of names they were to be written with, and go when the file has them.
CREATE TABLE owner_edit (
    file_id INTEGER PRIMARY KEY REFERENCES file (id) ON DELETE CASCADE,
    revision INTEGER NOT NULL,
    cover INTEGER NOT NULL DEFAULT 0 CHECK (cover IN (0, 1)),
    edit_tags TEXT,
    edit_source TEXT,
    updated_at INTEGER NOT NULL
);

-- Until now «kept» was set by an edit of the owner and by «Оставить как есть» alone.
INSERT INTO owner_edit (file_id, revision, edit_tags, updated_at)
SELECT file_id, 1, CASE WHEN write_state IS NOT NULL THEN write_tags END, updated_at FROM enrichment_item WHERE outcome = 'kept';

-- write_automatic: the write belongs to the automatic work and waits for its conditions (the switch, no music, the app off the screen).
-- write_source: the SHA-256 of the file the edit was made for; another file that came to the same path does not get it.
ALTER TABLE enrichment_item ADD COLUMN write_automatic INTEGER NOT NULL DEFAULT 0 CHECK (write_automatic IN (0, 1));
-- write_aside: the hidden name the file of before waits under until the new one was read in its place.
ALTER TABLE enrichment_item ADD COLUMN write_source TEXT;
ALTER TABLE enrichment_item ADD COLUMN write_aside TEXT;
-- write_whole: the copy was compared with the original: the same sound, and every tag and picture nobody asked to change. Only then the original may be
-- deleted; otherwise, and after every fix of names, it goes to the previous copies.
ALTER TABLE enrichment_item ADD COLUMN write_whole INTEGER NOT NULL DEFAULT 0 CHECK (write_whole IN (0, 1));

-- lookup_tidy: AcoustID is to be asked by the automatic pass, not by the owner: only with its own conditions (unmetered Wi-Fi, no music, the app
-- off the screen).
ALTER TABLE file_analysis ADD COLUMN lookup_tidy INTEGER NOT NULL DEFAULT 0 CHECK (lookup_tidy IN (0, 1));
