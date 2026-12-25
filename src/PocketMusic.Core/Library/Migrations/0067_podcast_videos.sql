-- Channels and playlists of YouTube next to the feeds. When the owner last opened the page of the podcast: what arrived later is new.
ALTER TABLE podcast ADD COLUMN looked_at INTEGER NOT NULL DEFAULT 0;
-- When the first videos of the subscription were read: only what was published later can be new.
ALTER TABLE podcast ADD COLUMN new_after INTEGER NOT NULL DEFAULT 0;
-- The IDs of the videos that cannot be listened to yet, with a space between them; «+» marks the ones that will be new.
ALTER TABLE podcast ADD COLUMN waiting TEXT NOT NULL DEFAULT '';
-- Until when nothing asks about them by itself, and until when no list is read by itself after one could not be read.
ALTER TABLE podcast ADD COLUMN waits_until INTEGER NOT NULL DEFAULT 0;
ALTER TABLE podcast ADD COLUMN retry_at INTEGER NOT NULL DEFAULT 0;

-- When a video appeared after the subscription; NULL for a video that was there before it, and for the episodes of a feed.
ALTER TABLE podcast_episode ADD COLUMN arrived_at INTEGER;
-- The lists of YouTube tell the age of a video only roughly («2 years ago»).
ALTER TABLE podcast_episode ADD COLUMN approximate INTEGER NOT NULL DEFAULT 0;
-- The recording of a stream that is over: YouTube keeps it in a list of its own.
ALTER TABLE podcast_episode ADD COLUMN stream INTEGER NOT NULL DEFAULT 0;
-- The videos of a channel that follow one another in its list without a gap have one number, and the newer ones a higher; NULL when the place is
-- not known.
ALTER TABLE podcast_episode ADD COLUMN run INTEGER;

-- Why YouTube does not give the audio of a video.
ALTER TABLE podcast_download ADD COLUMN failure TEXT;
