CREATE TABLE podcast (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    feed_url TEXT UNIQUE NOT NULL, title TEXT NOT NULL, author TEXT NOT NULL,
    image_url TEXT, loaded_image_url TEXT, description TEXT NOT NULL, etag TEXT, last_modified TEXT,
    attempted_at INTEGER NOT NULL DEFAULT 0, last_failed INTEGER NOT NULL DEFAULT 0,
    refreshed_at INTEGER NOT NULL, added_at INTEGER NOT NULL,
    auto_download INTEGER NOT NULL DEFAULT 0,
    speed INTEGER NOT NULL DEFAULT 10 CHECK(speed BETWEEN 8 AND 20),
    failures INTEGER NOT NULL DEFAULT 0
);

-- The id is derived from the subscription id and RSS guid. Rebuilding the cache
-- after a restore must reconnect the same episode to its private progress.
CREATE TABLE podcast_episode (
    id TEXT PRIMARY KEY, podcast_id INTEGER NOT NULL REFERENCES podcast(id) ON DELETE CASCADE,
    guid TEXT NOT NULL, title TEXT NOT NULL, published_at INTEGER NOT NULL,
    duration_ms INTEGER NOT NULL, enclosure_url TEXT NOT NULL, mime TEXT NOT NULL,
    size INTEGER NOT NULL, description TEXT NOT NULL,
    season INTEGER, episode INTEGER, explicit INTEGER NOT NULL,
    wanted INTEGER NOT NULL DEFAULT 0, night INTEGER, measured_ms INTEGER
);
CREATE INDEX ix_podcast_date ON podcast_episode(podcast_id,published_at DESC);
CREATE INDEX ix_podcast_night ON podcast_episode(podcast_id,night) WHERE night IS NOT NULL;
CREATE TABLE podcast_progress (
    episode_id TEXT PRIMARY KEY, podcast_id INTEGER NOT NULL REFERENCES podcast(id) ON DELETE CASCADE,
    position_ms INTEGER NOT NULL, played INTEGER NOT NULL, updated_at INTEGER NOT NULL
);
CREATE TABLE podcast_download (
    episode_id TEXT PRIMARY KEY REFERENCES podcast_episode(id) ON DELETE CASCADE,
    path TEXT NOT NULL, size INTEGER NOT NULL, state TEXT NOT NULL, downloaded_at INTEGER,
    grant_epoch INTEGER NOT NULL, validator TEXT
);
CREATE TABLE podcast_session (
    id INTEGER PRIMARY KEY CHECK(id=1), episode_id TEXT NOT NULL REFERENCES podcast_episode(id) ON DELETE CASCADE
);
