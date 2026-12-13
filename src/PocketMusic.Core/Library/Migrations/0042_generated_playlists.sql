-- The editions of the generated lists, the candidates from outside the collection, the shelf «Можно скачать»,
-- and the section «Автопродолжение» of the queue. Times are Unix milliseconds (UTC); everything here follows from the owner's taste, so
-- it goes only to the encrypted part of a backup (TableClasses).

-- One edition of a generated list, written whole in one transaction. generator: a code of RecommendationSurfaces; slot: the number of a
-- mix, 0 for the others. issue_date: the day it belongs to by the clock of the phone («2026-12-14»): a list has one edition a day
-- wherever the phone is. visible_from: the local moment from which it is shown («2026-12-14T04:00»); visible_utc: the same moment by the
-- time zone the phone was in when it last looked; released: it was out when the phone changed the time zone, so it does not hide again
-- after a flight to the west. provisional: «Радар релизов» made before the common feed of its day arrived; it is replaced when the feed
-- comes before the edition is out.
-- state 'empty': there was nothing to choose from; hint tells why. subtitle, artists_json: the style and the artists of a mix.
-- playlist_id: playlist of the kind 'generated' for the queue and the reasons; only the last editions have one.
CREATE TABLE generated_issue (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    generator TEXT NOT NULL,
    slot INTEGER NOT NULL DEFAULT 0,
    issue_date TEXT NOT NULL,
    visible_from TEXT NOT NULL,
    visible_utc INTEGER NOT NULL,
    released INTEGER NOT NULL DEFAULT 0 CHECK (released IN (0, 1)),
    provisional INTEGER NOT NULL DEFAULT 0 CHECK (provisional IN (0, 1)),
    state TEXT NOT NULL CHECK (state IN ('ready', 'empty')),
    hint TEXT,
    playlist_id INTEGER,
    subtitle TEXT,
    artists_json TEXT,
    cold_start INTEGER NOT NULL DEFAULT 0 CHECK (cold_start IN (0, 1)),
    created_at INTEGER NOT NULL,
    UNIQUE (generator, slot, issue_date)
);
-- offer_json: the release as it stood in this edition (OfferSnapshot); what happened to it since is in release_offer, which the lists share.
CREATE TABLE generated_issue_item (
    issue_id INTEGER NOT NULL REFERENCES generated_issue (id) ON DELETE CASCADE,
    pos INTEGER NOT NULL,
    track_id INTEGER,
    recording_id INTEGER,
    offer_id INTEGER,
    reason_json TEXT,
    offer_json TEXT,
    PRIMARY KEY (issue_id, pos)
);
CREATE INDEX ix_generated_issue_item_recording ON generated_issue_item (recording_id) WHERE recording_id IS NOT NULL;

-- A link downloaded twice goes into one playlist; a generated list has a playlist for each of its last editions, all with the name of the
-- list in source.
DROP INDEX ux_playlist_source;
CREATE UNIQUE INDEX ux_playlist_source ON playlist (source) WHERE source IS NOT NULL AND kind <> 'generated';

-- An artist or a release outside the collection that a list offers. list: 'release_radar' or 'discoveries'. key: 'mbrg:<MBID>' of a
-- release group, 'mbid:<MBID>' of an artist, 'bandcamp:<ID>' of an album. week: the edition of the shelf it stands on.
-- copy_json: the copy the night search found (RawResult). status: 'missing' no source has it, 'dismissed' «Не интересно».
-- job_id: the download of the edition the owner asked for; owned_track_id: its first track, once that edition is in the collection whole.
CREATE TABLE release_offer (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    list TEXT NOT NULL,
    key TEXT NOT NULL,
    kind TEXT NOT NULL CHECK (kind IN ('release', 'artist')),
    artist TEXT NOT NULL,
    artist_mbid TEXT,
    artist_id INTEGER,
    title TEXT,
    release_date TEXT,
    url TEXT,
    copy_json TEXT,
    reason_json TEXT,
    score REAL NOT NULL DEFAULT 0,
    week TEXT,
    pos INTEGER NOT NULL DEFAULT 0,
    status TEXT NOT NULL DEFAULT 'offered' CHECK (status IN ('offered', 'missing', 'saved', 'queued', 'dismissed')),
    job_id INTEGER,
    owned_track_id INTEGER,
    exposure_id INTEGER,
    created_at INTEGER NOT NULL,
    UNIQUE (list, key)
);

CREATE INDEX ix_release_offer_job ON release_offer (job_id) WHERE job_id IS NOT NULL;

-- The search for a week of the shelf: how many of its 30 requests are spent, also when the run was cut short.
CREATE TABLE discovery_shelf (
    week TEXT PRIMARY KEY,
    searches INTEGER NOT NULL DEFAULT 0,
    done_at INTEGER
);

-- The requests spent on one candidate of a week, source by source: a run that goes on after an interruption keeps to three for each.
CREATE TABLE discovery_search (
    week TEXT NOT NULL,
    key TEXT NOT NULL,
    source TEXT NOT NULL,
    attempts INTEGER NOT NULL DEFAULT 0,
    answered INTEGER NOT NULL DEFAULT 0 CHECK (answered IN (0, 1)),
    PRIMARY KEY (week, key, source)
);

-- The common feed of new releases of ListenBrainz, left on the phone only for the artists of the collection and of the graph.
CREATE TABLE fresh_release (
    release_group TEXT NOT NULL,
    artist_mbid TEXT NOT NULL,
    artist TEXT NOT NULL,
    title TEXT NOT NULL,
    release_date TEXT NOT NULL,
    type TEXT,
    PRIMARY KEY (release_group, artist_mbid)
);

-- part 'autoplay': tracks the app puts after the end of the queue.
CREATE TABLE queue_entry_new (
    entry_id INTEGER PRIMARY KEY,
    seq INTEGER NOT NULL UNIQUE,
    track_id INTEGER NOT NULL,
    part TEXT NOT NULL CHECK (part IN ('manual', 'source', 'autoplay')),
    source_index INTEGER NOT NULL,
    origin_surface_type TEXT NOT NULL DEFAULT 'tracks',
    origin_surface_id TEXT,
    origin_initiated_by TEXT NOT NULL DEFAULT 'auto' CHECK (origin_initiated_by IN ('user', 'auto')),
    origin_exposure_id INTEGER,
    origin_list_id TEXT,
    origin_list_row INTEGER
);
INSERT INTO queue_entry_new SELECT entry_id, seq, track_id, part, source_index, origin_surface_type, origin_surface_id, origin_initiated_by,
    origin_exposure_id, origin_list_id, origin_list_row FROM queue_entry;
DROP TABLE queue_entry;
ALTER TABLE queue_entry_new RENAME TO queue_entry;
ALTER TABLE playback_state ADD COLUMN autoplay INTEGER NOT NULL DEFAULT 0 CHECK (autoplay IN (0, 1));
