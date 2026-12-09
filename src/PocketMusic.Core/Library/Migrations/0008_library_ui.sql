-- The debug backup fixture on older installations could already contain these two tables.
CREATE TABLE IF NOT EXISTS playlist (
    id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, name_norm TEXT,
    kind TEXT NOT NULL DEFAULT 'manual', created_at INTEGER
);
CREATE TABLE IF NOT EXISTS playlist_item (
    playlist_id INTEGER NOT NULL REFERENCES playlist(id) ON DELETE CASCADE,
    pos INTEGER NOT NULL, track_id INTEGER NOT NULL REFERENCES track(id) ON DELETE CASCADE, added_at INTEGER,
    PRIMARY KEY (playlist_id, pos)
);
DELETE FROM playlist_item WHERE rowid NOT IN (
    SELECT min(rowid) FROM playlist_item GROUP BY playlist_id, track_id
);
CREATE UNIQUE INDEX ux_playlist_track ON playlist_item(playlist_id, track_id);
ALTER TABLE playlist ADD COLUMN description TEXT;
ALTER TABLE playlist ADD COLUMN cover_path TEXT;
ALTER TABLE playlist ADD COLUMN modified_at INTEGER NOT NULL DEFAULT 0;
UPDATE playlist SET modified_at = coalesce(created_at, 0), name_norm = coalesce(name_norm, lower(name));
CREATE INDEX ix_playlist_modified ON playlist(modified_at);

CREATE TABLE pin (
    position INTEGER PRIMARY KEY CHECK(position BETWEEN 0 AND 8),
    target_type TEXT NOT NULL CHECK(target_type IN ('artist','release','playlist','favorites')),
    target_id INTEGER NOT NULL,
    tap_action TEXT NOT NULL CHECK(tap_action IN ('open','play','shuffle')),
    UNIQUE(target_type, target_id)
);
CREATE TABLE ui_list_state (
    screen_key TEXT PRIMARY KEY, sort TEXT NOT NULL, descending INTEGER NOT NULL,
    filters_json TEXT NOT NULL, view TEXT NOT NULL
);

-- Keep generated columns portable to standalone SQLite tools. The trim set covers ASCII,
-- common typographic marks and music symbols. Other leading Unicode symbols fall in class 2.
-- The input stems have already undergone NFKC, including the numero and ordinal signs.
ALTER TABLE track ADD COLUMN sort_stem TEXT GENERATED ALWAYS AS (
    CASE WHEN title_norm GLOB 'the ?*' THEN substr(title_norm, 5)
         WHEN title_norm GLOB 'an ?*' THEN substr(title_norm, 4)
         WHEN title_norm GLOB 'a ?*' THEN substr(title_norm, 3)
         ELSE title_norm END
) VIRTUAL;
ALTER TABLE track ADD COLUMN sort_initial TEXT GENERATED ALWAYS AS (
    substr(ltrim(sort_stem, ' !"#$%&''()*+,-./:;<=>?@[\]^_`{|}~¡¿•…·×÷©®™♪♫♥★☆—–→🎵🎶🎧🎸🎤🔥💿🎼'), 1, 1)
) VIRTUAL;
ALTER TABLE track ADD COLUMN sort_key TEXT GENERATED ALWAYS AS (
    CASE WHEN sort_initial BETWEEN 'Ѐ' AND 'ԯ' THEN '0'
         WHEN sort_initial BETWEEN 'a' AND 'z' OR sort_initial BETWEEN 'À' AND 'ɏ' THEN '1'
         ELSE '2' END || sort_stem
) VIRTUAL;
ALTER TABLE track ADD COLUMN alpha_bucket TEXT GENERATED ALWAYS AS (
    CASE WHEN sort_initial BETWEEN 'а' AND 'я' THEN char(unicode(sort_initial) - 32)
         WHEN sort_initial BETWEEN 'a' AND 'z' THEN upper(sort_initial) ELSE '#' END
) VIRTUAL;
CREATE INDEX ix_track_sort ON track(sort_key, id);
CREATE INDEX ix_track_bucket ON track(alpha_bucket, sort_key, id);

ALTER TABLE release ADD COLUMN label TEXT;
ALTER TABLE release ADD COLUMN sort_stem TEXT GENERATED ALWAYS AS (
    CASE WHEN title_norm GLOB 'the ?*' THEN substr(title_norm, 5)
         WHEN title_norm GLOB 'an ?*' THEN substr(title_norm, 4)
         WHEN title_norm GLOB 'a ?*' THEN substr(title_norm, 3)
         ELSE title_norm END
) VIRTUAL;
ALTER TABLE release ADD COLUMN sort_initial TEXT GENERATED ALWAYS AS (
    substr(ltrim(sort_stem, ' !"#$%&''()*+,-./:;<=>?@[\]^_`{|}~¡¿•…·×÷©®™♪♫♥★☆—–→🎵🎶🎧🎸🎤🔥💿🎼'), 1, 1)
) VIRTUAL;
ALTER TABLE release ADD COLUMN sort_key TEXT GENERATED ALWAYS AS (
    CASE WHEN sort_initial BETWEEN 'Ѐ' AND 'ԯ' THEN '0'
         WHEN sort_initial BETWEEN 'a' AND 'z' OR sort_initial BETWEEN 'À' AND 'ɏ' THEN '1'
         ELSE '2' END || sort_stem
) VIRTUAL;
ALTER TABLE release ADD COLUMN alpha_bucket TEXT GENERATED ALWAYS AS (
    CASE WHEN sort_initial BETWEEN 'а' AND 'я' THEN char(unicode(sort_initial) - 32)
         WHEN sort_initial BETWEEN 'a' AND 'z' THEN upper(sort_initial) ELSE '#' END
) VIRTUAL;
CREATE INDEX ix_release_sort ON release(sort_key, id);
CREATE INDEX ix_release_bucket ON release(alpha_bucket, sort_key, id);

ALTER TABLE playlist ADD COLUMN sort_stem TEXT GENERATED ALWAYS AS (
    CASE WHEN name_norm GLOB 'the ?*' THEN substr(name_norm, 5)
         WHEN name_norm GLOB 'an ?*' THEN substr(name_norm, 4)
         WHEN name_norm GLOB 'a ?*' THEN substr(name_norm, 3)
         ELSE name_norm END
) VIRTUAL;
ALTER TABLE playlist ADD COLUMN sort_initial TEXT GENERATED ALWAYS AS (
    substr(ltrim(sort_stem, ' !"#$%&''()*+,-./:;<=>?@[\]^_`{|}~¡¿•…·×÷©®™♪♫♥★☆—–→🎵🎶🎧🎸🎤🔥💿🎼'), 1, 1)
) VIRTUAL;
ALTER TABLE playlist ADD COLUMN sort_key TEXT GENERATED ALWAYS AS (
    CASE WHEN sort_initial BETWEEN 'Ѐ' AND 'ԯ' THEN '0'
         WHEN sort_initial BETWEEN 'a' AND 'z' OR sort_initial BETWEEN 'À' AND 'ɏ' THEN '1'
         ELSE '2' END || sort_stem
) VIRTUAL;
ALTER TABLE playlist ADD COLUMN alpha_bucket TEXT GENERATED ALWAYS AS (
    CASE WHEN sort_initial BETWEEN 'а' AND 'я' THEN char(unicode(sort_initial) - 32)
         WHEN sort_initial BETWEEN 'a' AND 'z' THEN upper(sort_initial) ELSE '#' END
) VIRTUAL;
CREATE INDEX ix_playlist_sort ON playlist(sort_key, id);
CREATE INDEX ix_playlist_bucket ON playlist(alpha_bucket, sort_key, id);

-- The unfiltered track list can seek over lightweight index entries before reading tags and files for its page.
CREATE INDEX ix_track_visible_name ON track(sort_key, id, release_id, alpha_bucket)
WHERE state='active' AND hidden_at IS NULL;
