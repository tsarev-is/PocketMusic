CREATE TABLE playlist_item_transfer (
    entry_id INTEGER PRIMARY KEY AUTOINCREMENT,
    playlist_id INTEGER NOT NULL REFERENCES playlist(id) ON DELETE CASCADE,
    pos INTEGER NOT NULL,
    track_id INTEGER REFERENCES track(id) ON DELETE CASCADE,
    added_at INTEGER,
    artist TEXT,
    title TEXT,
    album TEXT,
    video_id TEXT,
    legacy_batch TEXT,
    UNIQUE (playlist_id, pos)
);
INSERT INTO playlist_item_transfer(playlist_id,pos,track_id,added_at,artist,title,album,video_id,legacy_batch)
SELECT pi.playlist_id,pi.pos,pi.track_id,pi.added_at,pi.artist,pi.title,pi.album,pi.video_id,CASE WHEN pi.added_at=p.created_at THEN p.import_batch END
FROM playlist_item pi JOIN playlist p ON p.id=pi.playlist_id ORDER BY pi.playlist_id,pi.pos;
DROP TABLE playlist_item;
ALTER TABLE playlist_item_transfer RENAME TO playlist_item;

CREATE TABLE transfer_batch (
    batch_key TEXT PRIMARY KEY,
    source TEXT NOT NULL,
    file_hash TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    state TEXT NOT NULL CHECK(state IN ('started','applied')),
    counts_json TEXT NOT NULL DEFAULT '{}'
);

CREATE TABLE transfer_playlist (
    id INTEGER PRIMARY KEY,
    source TEXT NOT NULL,
    source_key TEXT,
    playlist_id INTEGER REFERENCES playlist(id) ON DELETE SET NULL,
    created_batch TEXT,
    state TEXT NOT NULL DEFAULT 'live' CHECK(state IN ('live','removed')),
    UNIQUE (source,source_key)
);
CREATE UNIQUE INDEX ux_transfer_playlist_local ON transfer_playlist(playlist_id);

CREATE TABLE transfer_playlist_alias (
    transfer_playlist_id INTEGER NOT NULL REFERENCES transfer_playlist(id) ON DELETE CASCADE,
    source_title TEXT NOT NULL,
    composition_hash TEXT NOT NULL,
    occurrence_keys TEXT NOT NULL DEFAULT '[]',
    PRIMARY KEY (transfer_playlist_id,source_title,composition_hash)
);

CREATE TABLE transfer_entry (
    id INTEGER PRIMARY KEY,
    transfer_playlist_id INTEGER NOT NULL REFERENCES transfer_playlist(id) ON DELETE CASCADE,
    occurrence_key TEXT NOT NULL,
    pair_key TEXT NOT NULL,
    batch_key TEXT NOT NULL,
    entry_id INTEGER,
    state TEXT NOT NULL CHECK(state IN ('applied','removed_by_owner','undone','skipped'))
);
CREATE INDEX ix_transfer_entry_binding ON transfer_entry(transfer_playlist_id);
CREATE INDEX ix_transfer_entry_batch ON transfer_entry(batch_key,state);
CREATE INDEX ix_transfer_entry_row ON transfer_entry(entry_id);

CREATE TABLE transfer_item (
    id INTEGER PRIMARY KEY,
    source TEXT NOT NULL,
    kind TEXT NOT NULL CHECK(kind IN ('saved_track','album','artist')),
    item_key TEXT NOT NULL,
    local_ref INTEGER,
    name TEXT NOT NULL,
    batch_key TEXT NOT NULL,
    state TEXT NOT NULL CHECK(state IN ('applied','observed','skipped','removed_by_owner','undone')),
    source_id TEXT,
    wishlist_id INTEGER,
    related_artist_id INTEGER,
    heart INTEGER NOT NULL DEFAULT 0,
    UNIQUE (batch_key,kind,item_key)
);
CREATE INDEX ix_transfer_item_identity ON transfer_item(source,kind,item_key);
CREATE INDEX ix_transfer_item_local ON transfer_item(kind,local_ref,state);
CREATE INDEX ix_transfer_item_wishlist ON transfer_item(wishlist_id);

ALTER TABLE external_item ADD COLUMN release_key TEXT;
ALTER TABLE external_item ADD COLUMN active_download_id INTEGER;
CREATE INDEX ix_external_item_release_key ON external_item(release_key);

CREATE TABLE transfer_removed_batch (
    batch_key TEXT PRIMARY KEY REFERENCES transfer_batch(batch_key) ON DELETE CASCADE
);

CREATE TABLE transfer_follow_channel (
    artist_id INTEGER PRIMARY KEY REFERENCES artist(id) ON DELETE CASCADE,
    channel_id TEXT NOT NULL UNIQUE
);
