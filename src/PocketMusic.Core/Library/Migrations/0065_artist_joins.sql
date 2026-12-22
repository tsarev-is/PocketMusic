-- When the owner said that the artist of this spelling and the artist that has it now are one. What the app joined by itself (another alphabet, an
-- alias of MusicBrainz) it takes apart again when it learns more; a spelling with this time stays, whatever identifier comes with it. Milliseconds.
ALTER TABLE artist_name ADD COLUMN joined_at INTEGER;
-- When the owner took this spelling out again: the app does not join it to another one by itself.
ALTER TABLE artist_name ADD COLUMN separated_at INTEGER;
