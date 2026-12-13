-- Owner choices are part of the open library. The downloaded catalog itself lives in metadata_cache.
CREATE TABLE discography_preference (
    artist_key TEXT PRIMARY KEY,
    artist_mbid TEXT,
    sort_by_name INTEGER NOT NULL DEFAULT 0,
    include_unofficial INTEGER NOT NULL DEFAULT 0,
    types INTEGER NOT NULL DEFAULT 3
);

ALTER TABLE release_group ADD COLUMN selected_release_mbid TEXT;
ALTER TABLE download_job ADD COLUMN discography_json TEXT;
ALTER TABLE publish_job ADD COLUMN edition_tags_json TEXT;

-- Extend the open wishlist from 0016 in place, keeping IDs and the existing search actions.
ALTER TABLE wishlist_item RENAME TO external_item;
ALTER TABLE external_item ADD COLUMN status TEXT NOT NULL DEFAULT 'wishlist';
ALTER TABLE external_item ADD COLUMN kind TEXT NOT NULL DEFAULT 'recording' CHECK (kind IN ('recording', 'release'));
ALTER TABLE external_item ADD COLUMN origin TEXT NOT NULL DEFAULT 'search' CHECK (origin IN ('search', 'discography'));
ALTER TABLE external_item ADD COLUMN edition_json TEXT;
ALTER TABLE external_item ADD COLUMN last_searched_at INTEGER;
ALTER TABLE external_item ADD COLUMN search_state TEXT;
ALTER TABLE external_item ADD COLUMN copy_count INTEGER NOT NULL DEFAULT 0;
