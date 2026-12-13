-- The subscription to an artist, the daily check of its new releases and the automatic downloads of them.
-- Times are Unix milliseconds (UTC); dates of releases are the first release dates of MusicBrainz («2024», «2024-05», «2024-05-17»).

-- followed and follow_auto_download (0001) are the subscription and its mode. follow_types: the release types the automatic downloads
-- take (ReleaseTypes: 1 albums, 2 EP, 4 singles, 8 live, 16 compilations), albums and EP by default. follow_since_date and
-- follow_since_title: the last release known when the automatic downloads were switched on; only later releases are downloaded.
-- follow_source and follow_source_id: the artist on its source (a YouTube Music channel, a Bandcamp page) for an artist MusicBrainz
-- does not know. follow_last_check_at, follow_last_check_ok, follow_last_ok_at: the last check of new releases and its outcome
-- (1 checked, 0 failed, 2 MusicBrainz has no single artist of the name and none was chosen).
ALTER TABLE artist ADD COLUMN follow_types INTEGER NOT NULL DEFAULT 3;
ALTER TABLE artist ADD COLUMN follow_since_date TEXT;
ALTER TABLE artist ADD COLUMN follow_since_title TEXT;
ALTER TABLE artist ADD COLUMN followed_at INTEGER;
ALTER TABLE artist ADD COLUMN follow_source TEXT;
ALTER TABLE artist ADD COLUMN follow_source_id TEXT;
ALTER TABLE artist ADD COLUMN follow_last_check_at INTEGER;
ALTER TABLE artist ADD COLUMN follow_last_check_ok INTEGER;
ALTER TABLE artist ADD COLUMN follow_last_ok_at INTEGER;

-- A follow of the account transfer (M3) keeps its YouTube Music channel as the source of the artist.
UPDATE artist SET follow_source = 'YouTubeMusic',
    follow_source_id = (SELECT channel_id FROM transfer_follow_channel c WHERE c.artist_id = artist.id)
WHERE EXISTS (SELECT 1 FROM transfer_follow_channel c WHERE c.artist_id = artist.id);

-- The snapshot of the catalog of a followed artist: a release group of MusicBrainz (its MBID) or a release of the source (its ID).
-- is_new: a check found it with a first release date of at most 14 days ago (the first check only for one out since the subscription).
-- notified: the notification of new releases told it (a run cut short tells it in the next one). auto_state: what the automatic
-- download did with it (NULL: nothing yet, or a failure the next run repeats; queued, owned, wishlist, skipped). job_id: the album job.
CREATE TABLE follow_release (
    artist_id INTEGER NOT NULL REFERENCES artist (id) ON DELETE CASCADE,
    release_key TEXT NOT NULL,
    title TEXT NOT NULL,
    types INTEGER NOT NULL DEFAULT 0,
    first_release_date TEXT,
    found_at INTEGER NOT NULL,
    is_new INTEGER NOT NULL DEFAULT 0 CHECK (is_new IN (0, 1)),
    notified INTEGER NOT NULL DEFAULT 0 CHECK (notified IN (0, 1)),
    auto_state TEXT CHECK (auto_state IN ('queued', 'owned', 'wishlist', 'skipped')),
    job_id INTEGER,
    PRIMARY KEY (artist_id, release_key)
);
CREATE INDEX ix_follow_release_new ON follow_release (found_at) WHERE is_new = 1;

-- A release the automatic download found no source for goes to the wishlist «из подписки».
ALTER TABLE external_item ADD COLUMN added_from TEXT NOT NULL DEFAULT 'search'
    CHECK (added_from IN ('search', 'discography', 'import', 'playlist', 'subscription'));
UPDATE external_item SET added_from = origin;
ALTER TABLE external_item DROP COLUMN origin;
ALTER TABLE external_item RENAME COLUMN added_from TO origin;

-- 0030 meant an index of the replacement candidates by their track, but 0013 already had an index of its name: the script left it
-- out. It is made here under a name of its own (0030 now makes it too, for a new library).
CREATE INDEX IF NOT EXISTS ix_download_job_replacement ON download_job (target_track_id) WHERE target_kind = 'replacement';
