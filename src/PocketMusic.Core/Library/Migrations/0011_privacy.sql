-- Only registry identifiers and result flags belong here. Times are UTC Unix milliseconds.
CREATE TABLE outbound_log (
    id TEXT PRIMARY KEY NOT NULL,
    operation TEXT NOT NULL,
    provider TEXT NOT NULL,
    at INTEGER NOT NULL,
    ok INTEGER NOT NULL CHECK (ok IN (0, 1)),
    blocked INTEGER NOT NULL CHECK (blocked IN (0, 1) AND (blocked = 0 OR ok = 0))
);
CREATE INDEX ix_outbound_log_at ON outbound_log(at);

CREATE TABLE source_account (
    source TEXT PRIMARY KEY NOT NULL,
    settings_json TEXT NOT NULL DEFAULT '{}',
    secret_ref TEXT
);
