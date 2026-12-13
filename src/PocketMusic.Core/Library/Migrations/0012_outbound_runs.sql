-- One row per action and service. An unfinished request counts as a failure even after a crash.
ALTER TABLE outbound_log ADD COLUMN run_id TEXT;
CREATE UNIQUE INDEX ix_outbound_log_run_provider ON outbound_log(run_id,provider);
ALTER TABLE outbound_log ADD COLUMN attempts INTEGER NOT NULL DEFAULT 1;
ALTER TABLE outbound_log ADD COLUMN unsuccessful INTEGER NOT NULL DEFAULT 0;
UPDATE outbound_log SET unsuccessful = 1 WHERE ok = 0;
