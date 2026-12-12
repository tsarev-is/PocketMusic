-- The pilot of the upgrades on a confirmed list, its traffic budget, and the marks «Искать лучше» for Soulseek.
-- Times are Unix milliseconds (UTC).

-- Both operations run without a press of the owner, so each has a consent of its own, off until it is given.
INSERT OR IGNORE INTO operation_grant VALUES ('QualityUpgrade', 0, 0), ('SoulseekWishlist', 0, 0);

-- The number of the permission an upgrade job was queued with (swap_kind = 'upgrade'): the journal switches the file only while it is current.
ALTER TABLE download_job ADD COLUMN grant_epoch INTEGER;

-- What the upgrades know of a track. pinned: the owner returned the previous copy or chose «Не улучшать». next_check_at, attempts and
-- first_failure_at: the next pass of the work after the pilot; the pilot keeps its own retries in upgrade_pilot_track.
CREATE TABLE upgrade_state (
    track_id INTEGER PRIMARY KEY REFERENCES track (id) ON DELETE CASCADE,
    state TEXT NOT NULL CHECK (state IN ('reached', 'undetermined', 'below', 'searching', 'review', 'none_better')),
    reason TEXT,
    next_check_at INTEGER,
    attempts INTEGER NOT NULL DEFAULT 0,
    first_failure_at INTEGER,
    verifier_version INTEGER,
    pinned INTEGER NOT NULL DEFAULT 0 CHECK (pinned IN (0, 1))
);

-- The traffic and the full downloads of the upgrades in one calendar day of the phone's time zone (yyyy-MM-dd).
CREATE TABLE upgrade_budget (
    day_local TEXT PRIMARY KEY,
    tracks INTEGER NOT NULL DEFAULT 0,
    bytes_total INTEGER NOT NULL DEFAULT 0,
    bytes_mobile INTEGER NOT NULL DEFAULT 0
);

-- «Отмеченные для улучшения»: a track of the library and the version of its primary file, apart from the wishlist.
CREATE TABLE upgrade_mark (
    track_id INTEGER PRIMARY KEY REFERENCES track (id) ON DELETE CASCADE,
    expected_file_id INTEGER NOT NULL,
    created_at INTEGER NOT NULL
);
-- The searches of the marks since the consent, by the version of the file they were made for: after 50 of them the share of the marked
-- tracks with a gain decides whether they go on. The rows of removed marks stay for the count of the searches only.
CREATE TABLE upgrade_mark_search (
    track_id INTEGER NOT NULL,
    file_id INTEGER NOT NULL,
    searches INTEGER NOT NULL DEFAULT 0,
    gain INTEGER NOT NULL DEFAULT 0 CHECK (gain IN (0, 1)),
    searched_at INTEGER NOT NULL,
    PRIMARY KEY (track_id, file_id)
);
-- The copy a search of a mark found (a SoulseekHit); it waits in «Нужна проверка» and is downloaded only by the owner's press.
CREATE TABLE upgrade_mark_find (
    track_id INTEGER PRIMARY KEY REFERENCES upgrade_mark (track_id) ON DELETE CASCADE,
    hit_json TEXT NOT NULL,
    found_at INTEGER NOT NULL
);

-- The pilot: the list the owner confirmed and what it measured. baseline: the 95th percentile of the time to the first playable copy of
-- the owner's downloads, written before the first request. paused_until: the source asked to slow down.
CREATE TABLE upgrade_pilot (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    confirmed_at INTEGER NOT NULL,
    baseline_p95_ms INTEGER,
    baseline_samples INTEGER,
    baseline_at INTEGER,
    first_request_at INTEGER,
    paused_until INTEGER,
    finished_at INTEGER,
    closed_at INTEGER
);
-- A track of the list on one route. state: pending, done (with its outcome), skipped (another route replaced the file first, or the track
-- no longer suits the route). searched: the candidates of the route are known. charged: the download took a track of a day. attempts,
-- first_failure_at and next_at: the retries after temporary failures of this route on this list.
CREATE TABLE upgrade_pilot_track (
    track_id INTEGER NOT NULL REFERENCES track (id) ON DELETE CASCADE,
    route TEXT NOT NULL CHECK (route IN ('album', 'format')),
    position INTEGER NOT NULL,
    expected_file_id INTEGER NOT NULL,
    state TEXT NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'done', 'skipped')),
    outcome TEXT,
    job_id INTEGER,
    searched INTEGER NOT NULL DEFAULT 0 CHECK (searched IN (0, 1)),
    attempts INTEGER NOT NULL DEFAULT 0,
    first_failure_at INTEGER,
    next_at INTEGER,
    charged INTEGER NOT NULL DEFAULT 0 CHECK (charged IN (0, 1)),
    available INTEGER NOT NULL DEFAULT 0 CHECK (available IN (0, 1)),
    same_version INTEGER NOT NULL DEFAULT 0 CHECK (same_version IN (0, 1)),
    applied INTEGER NOT NULL DEFAULT 0 CHECK (applied IN (0, 1)),
    bytes INTEGER NOT NULL DEFAULT 0,
    requests INTEGER NOT NULL DEFAULT 0,
    requests_on_target INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (track_id, route)
);
-- The candidates of a track on both routes, at most three, and what the looks at their streams found, at most two: a run that breaks off
-- asks for nothing it already knows. facts_json: the row of the search (NULL for the video the file came from). stream_json: the stream
-- of a finished look, NULL when the video has none that suits.
CREATE TABLE upgrade_pilot_candidate (
    track_id INTEGER NOT NULL REFERENCES track (id) ON DELETE CASCADE,
    route TEXT NOT NULL CHECK (route IN ('album', 'format')),
    position INTEGER NOT NULL,
    video_id TEXT NOT NULL,
    facts_json TEXT,
    looked INTEGER NOT NULL DEFAULT 0 CHECK (looked IN (0, 1)),
    stream_json TEXT,
    PRIMARY KEY (track_id, video_id)
);
-- The decision about each route at the end of the pilot: the thresholds it failed and those without evidence, by name.
CREATE TABLE upgrade_pilot_route (
    route TEXT PRIMARY KEY CHECK (route IN ('album', 'format')),
    passed INTEGER NOT NULL CHECK (passed IN (0, 1)),
    failed TEXT NOT NULL,
    missing TEXT NOT NULL,
    decided_at INTEGER NOT NULL
);

-- The time from the owner's press to the first playable copy of each download of the owner; millis is NULL when the download waited for
-- the network, for a choice or on a pause.
CREATE TABLE download_latency (
    job_id INTEGER PRIMARY KEY,
    millis INTEGER,
    finished_at INTEGER NOT NULL
);
