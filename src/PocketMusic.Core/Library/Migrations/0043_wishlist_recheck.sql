-- «Перепроверка желаемого», the nightly search of copies for the wishlist under a consent of its own.
-- Times are Unix milliseconds (UTC).

-- The operation runs without a press of the owner: its consent is off until it is given.
INSERT OR IGNORE INTO operation_grant VALUES ('WishlistRecheck', 0, 0);

-- recheck_mode: «Любая копия» or «Копия лучше». recheck_at: the last nightly check; a search by the owner keeps last_searched_at.
-- recheck_failures: the nights in a row in which a source did not answer, recheck_failed_on: the last of them (yyyy-MM-dd). found_below_target: the quality of the best sure copy that
-- «Копия лучше» did not take.
ALTER TABLE external_item ADD COLUMN recheck_mode TEXT NOT NULL DEFAULT 'any' CHECK (recheck_mode IN ('any', 'better'));
ALTER TABLE external_item ADD COLUMN recheck_at INTEGER;
ALTER TABLE external_item ADD COLUMN recheck_failures INTEGER NOT NULL DEFAULT 0;
ALTER TABLE external_item ADD COLUMN recheck_failed_on TEXT;
ALTER TABLE external_item ADD COLUMN found_below_target TEXT;

-- The track a download of the wish published, whatever the source called it: «Копия лучше» looks at its file until it reaches the target.
ALTER TABLE external_item ADD COLUMN owned_track_id INTEGER;
CREATE TRIGGER wish_published AFTER UPDATE OF track_id ON download_job WHEN NEW.track_id IS NOT NULL BEGIN
    UPDATE external_item SET owned_track_id = NEW.track_id WHERE active_download_id = NEW.id AND kind = 'recording';
END;

-- The copies the owner refused with «Ни один не подходит»: they are not offered for the item again.
CREATE TABLE wishlist_rejection (
    item_id INTEGER NOT NULL REFERENCES external_item (id) ON DELETE CASCADE,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    PRIMARY KEY (item_id, source, source_id)
);

-- The downloads started and the traffic of one calendar day of the phone's time zone (yyyy-MM-dd).
CREATE TABLE wishlist_recheck_budget (
    day_local TEXT PRIMARY KEY,
    items INTEGER NOT NULL DEFAULT 0,
    bytes INTEGER NOT NULL DEFAULT 0
);

-- The last 30 passes. A pass that music or the phone stopped goes on in its row the same night. run_id: its entry in the outbound journal.
-- finished_at: the last stop, NULL while the pass runs or when its process died.
CREATE TABLE wishlist_recheck_run (
    id INTEGER PRIMARY KEY,
    run_id TEXT NOT NULL,
    started_at INTEGER NOT NULL,
    finished_at INTEGER,
    checked INTEGER NOT NULL DEFAULT 0,
    queued INTEGER NOT NULL DEFAULT 0,
    choice INTEGER NOT NULL DEFAULT 0,
    below_target INTEGER NOT NULL DEFAULT 0,
    bytes INTEGER NOT NULL DEFAULT 0,
    stop_reason TEXT
);

-- Who asked for the download: NULL for the owner and the subscriptions, 'recheck' for a find of the nightly pass. While such a job has a
-- grant_epoch only the pass runs it; a press of the owner («Повторить», «Продолжить») takes the number away and makes it an ordinary one.
ALTER TABLE download_job ADD COLUMN origin TEXT CHECK (origin IN ('recheck'));
