-- The saved FLOOD_WAIT term of a source (checked before every request, also after a restart), and the feed of
-- the selected Telegram channels cached on this phone (not more than 500 audio messages a channel; not part of any backup).
ALTER TABLE source_account ADD COLUMN retry_after_utc INTEGER;

CREATE TABLE telegram_feed_item (
    channel_id INTEGER NOT NULL,
    message_id INTEGER NOT NULL,
    date INTEGER NOT NULL,
    item_json TEXT NOT NULL,
    PRIMARY KEY (channel_id, message_id)
);

CREATE TABLE telegram_feed_state (
    channel_id INTEGER PRIMARY KEY NOT NULL,
    newest_id INTEGER NOT NULL DEFAULT 0,
    seen_id INTEGER NOT NULL DEFAULT 0,
    refreshed_at INTEGER
);
