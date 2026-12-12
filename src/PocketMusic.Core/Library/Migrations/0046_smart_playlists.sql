CREATE TABLE playlist_folder (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT NOT NULL,
    pos INTEGER NOT NULL,
    created_at INTEGER NOT NULL
);
ALTER TABLE playlist ADD COLUMN folder_id INTEGER REFERENCES playlist_folder(id) ON DELETE SET NULL;
ALTER TABLE playlist ADD COLUMN rules_json TEXT;
CREATE INDEX ix_playlist_folder ON playlist(folder_id, modified_at);
CREATE INDEX ix_playlist_membership ON playlist_item(playlist_id, track_id);
CREATE INDEX ix_smart_added ON track(added_at DESC, id) WHERE state='active' AND hidden_at IS NULL;
CREATE INDEX ix_smart_file ON track_file(track_id, is_primary DESC, file_id);
