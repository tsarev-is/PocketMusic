-- The favourite stations go with the library (the open part); the recent stations tell what was listened to, so they
-- stay in the encrypted part; the station of the player belongs to this phone.
CREATE TABLE radio_station (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source TEXT NOT NULL CHECK (source IN ('radio_browser', 'url')),
    source_id TEXT,
    name TEXT NOT NULL,
    stream_url TEXT NOT NULL,
    homepage TEXT,
    favicon_url TEXT,
    tags TEXT NOT NULL DEFAULT '',
    country_code TEXT,
    codec TEXT,
    bitrate INTEGER,
    hls INTEGER NOT NULL DEFAULT 0,
    favorite_pos INTEGER,
    added_at INTEGER NOT NULL
);
CREATE UNIQUE INDEX ux_radio_station_key ON radio_station(source, coalesce(source_id, stream_url));
CREATE INDEX ix_radio_station_favorite ON radio_station(favorite_pos) WHERE favorite_pos IS NOT NULL;
CREATE TABLE radio_recent (
    station_key TEXT PRIMARY KEY,
    source TEXT NOT NULL CHECK (source IN ('radio_browser', 'url')),
    source_id TEXT,
    name TEXT NOT NULL,
    stream_url TEXT NOT NULL,
    homepage TEXT,
    favicon_url TEXT,
    tags TEXT NOT NULL DEFAULT '',
    country_code TEXT,
    codec TEXT,
    bitrate INTEGER,
    hls INTEGER NOT NULL DEFAULT 0,
    last_played_at INTEGER NOT NULL
);
CREATE INDEX ix_radio_recent_played ON radio_recent(last_played_at DESC);
CREATE TABLE radio_session (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    station_key TEXT NOT NULL,
    updated_at INTEGER NOT NULL
);

-- «В желаемое» of the song on air: the wishlist knows the origin «из радио».
ALTER TABLE external_item ADD COLUMN added_from TEXT NOT NULL DEFAULT 'search'
    CHECK (added_from IN ('search', 'discography', 'import', 'playlist', 'subscription', 'radio'));
UPDATE external_item SET added_from = origin;
ALTER TABLE external_item DROP COLUMN origin;
ALTER TABLE external_item RENAME COLUMN added_from TO origin;
