-- Peak values are linear amplitude. Histogram v1 contains 1000 absolute-gated
-- counts in 0.1 LU bins starting at -70 LUFS (little endian, Brotli).
CREATE TABLE file_analysis (
    file_id INTEGER PRIMARY KEY REFERENCES file(id) ON DELETE CASCADE,
    state TEXT NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','done','failed','unsupported')),
    generation INTEGER NOT NULL DEFAULT 0, analyzer_version INTEGER, loudness_lufs REAL, true_peak REAL, rg_track_gain_calc REAL,
    r128_hist BLOB, fingerprint TEXT, fp_duration_ms INTEGER, band_limit_hz INTEGER,
    acoustid_state TEXT NOT NULL DEFAULT 'none' CHECK(acoustid_state IN
        ('none','confirmed','unrecognized','other_recording','deferred','key_required','disabled')),
    target_mbid TEXT, acoustid_recording_mbid TEXT, identity_by_fingerprint INTEGER NOT NULL DEFAULT 0,
    lookup_requested INTEGER NOT NULL DEFAULT 0, priority INTEGER NOT NULL DEFAULT 0,
    attempts INTEGER NOT NULL DEFAULT 0, retry_at INTEGER NOT NULL DEFAULT 0,
    decode_attempts INTEGER NOT NULL DEFAULT 0, transient_failures INTEGER NOT NULL DEFAULT 0,
    decode_after INTEGER NOT NULL DEFAULT 0, content_sha TEXT,
    waiting_file INTEGER NOT NULL DEFAULT 0, error_code TEXT, analyzed_at INTEGER
);
CREATE INDEX ix_analysis_pending ON file_analysis(priority,state,file_id);
CREATE INDEX ix_analysis_lookup ON file_analysis(lookup_requested,acoustid_state,retry_at);
INSERT INTO file_analysis(file_id,content_sha) SELECT id,sha256 FROM file;
CREATE TRIGGER analysis_new_file AFTER INSERT ON file BEGIN
    INSERT INTO file_analysis(file_id,content_sha) VALUES(new.id,new.sha256);
END;
CREATE TRIGGER analysis_import AFTER INSERT ON provenance WHEN new.source <> 'local_scan' BEGIN
    UPDATE file_analysis SET lookup_requested=1,priority=1 WHERE file_id=new.file_id;
END;

ALTER TABLE download_job ADD COLUMN target_recording_mbid TEXT;
-- An edition download queued before this upgrade already has its target in the saved track plan.
UPDATE download_job
SET target_recording_mbid = coalesce(json_extract(discography_json, '$.track.recordingMbid'),
    CASE WHEN json_extract(discography_json, '$.position') IS NOT NULL
         THEN json_extract(discography_json, '$.edition.tracks[0].recordingMbid') END)
WHERE kind = 'track' AND json_valid(discography_json);
ALTER TABLE release ADD COLUMN rg_album_gain_calc REAL;
ALTER TABLE release ADD COLUMN rg_album_peak_calc REAL;
ALTER TABLE release ADD COLUMN analysis_dirty INTEGER NOT NULL DEFAULT 0;
CREATE INDEX ix_album_analysis_dirty ON release(id) WHERE analysis_dirty=1;

CREATE TRIGGER analysis_measurement AFTER UPDATE OF state ON file_analysis BEGIN
    UPDATE release SET analysis_dirty=1 WHERE id IN (SELECT t.release_id FROM track t
        JOIN track_file tf ON tf.track_id=t.id WHERE tf.file_id=new.file_id);
END;
CREATE TRIGGER analysis_link_add AFTER INSERT ON track_file BEGIN
    UPDATE release SET analysis_dirty=1 WHERE id=(SELECT release_id FROM track WHERE id=new.track_id);
END;
CREATE TRIGGER analysis_link_remove BEFORE DELETE ON track_file BEGIN
    UPDATE release SET analysis_dirty=1 WHERE id=(SELECT release_id FROM track WHERE id=old.track_id);
END;
CREATE TRIGGER analysis_link_change AFTER UPDATE ON track_file BEGIN
    UPDATE release SET analysis_dirty=1 WHERE id IN (SELECT release_id FROM track WHERE id IN (new.track_id,old.track_id));
END;
CREATE TRIGGER analysis_membership AFTER UPDATE OF release_id,state ON track BEGIN
    UPDATE release SET analysis_dirty=1 WHERE id IN (new.release_id,old.release_id);
END;
CREATE TRIGGER analysis_member_removed BEFORE DELETE ON track BEGIN
    UPDATE release SET analysis_dirty=1 WHERE id=old.release_id;
END;
CREATE TRIGGER analysis_availability AFTER UPDATE OF publish_state ON file WHEN new.publish_state<>old.publish_state BEGIN
    UPDATE release SET analysis_dirty=1 WHERE id IN (SELECT t.release_id FROM track t
        JOIN track_file tf ON tf.track_id=t.id WHERE tf.file_id=new.id);
END;

-- The scanner can clear sha256 before the hash pass. Keep the last known digest
-- across that interval. Only the exact bytes in a journalled tag rewrite are exempt.
CREATE TRIGGER analysis_replaced AFTER UPDATE OF sha256,container,codec,sample_rate,channels,duration_ms,bitrate ON file
BEGIN
    UPDATE file_analysis SET state='pending',generation=generation+1,waiting_file=0,analyzer_version=NULL,
        loudness_lufs=NULL,true_peak=NULL,rg_track_gain_calc=NULL,r128_hist=NULL,fingerprint=NULL,fp_duration_ms=NULL,
        band_limit_hz=NULL,analyzed_at=NULL,error_code=NULL,acoustid_state='none',acoustid_recording_mbid=NULL,
        identity_by_fingerprint=0,attempts=0,retry_at=0,decode_attempts=0,transient_failures=0,decode_after=0
    WHERE file_id=new.id AND (new.sha256<>content_sha OR new.container<>old.container OR new.codec<>old.codec
        OR new.sample_rate IS NOT old.sample_rate OR new.channels IS NOT old.channels OR new.bitrate IS NOT old.bitrate
        OR new.duration_ms IS NOT old.duration_ms)
      AND NOT EXISTS(SELECT 1 FROM enrichment_item e WHERE e.file_id=new.id
          AND e.write_state='swapped' AND e.write_sha=new.sha256);
    UPDATE file_analysis SET content_sha=new.sha256 WHERE file_id=new.id AND new.sha256 IS NOT NULL AND content_sha IS NOT new.sha256;
END;

CREATE TRIGGER analysis_rediscovered AFTER UPDATE OF path,publish_state,tags_read_at ON file WHEN new.publish_state='published' BEGIN
    UPDATE file_analysis SET waiting_file=0 WHERE file_id=new.id AND waiting_file=1;
END;
