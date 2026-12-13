ALTER TABLE file_analysis ADD COLUMN effective_bitrate_kbps INTEGER;
ALTER TABLE file_analysis ADD COLUMN nominal_codec TEXT;
ALTER TABLE file_analysis ADD COLUMN nominal_bitrate_kbps INTEGER;
ALTER TABLE file_analysis ADD COLUMN bitrate_mode TEXT;
ALTER TABLE file_analysis ADD COLUMN transcode_cutoff_hz INTEGER;
ALTER TABLE file_analysis ADD COLUMN transcode_confidence TEXT;
ALTER TABLE file_analysis ADD COLUMN transcode_reference_cutoff_hz INTEGER;
ALTER TABLE file_analysis ADD COLUMN local_replacement INTEGER NOT NULL DEFAULT 0 CHECK(local_replacement IN (0,1));

CREATE TABLE lyrics_offset (
    file_id INTEGER PRIMARY KEY REFERENCES file(id) ON DELETE CASCADE,
    offset_ms INTEGER NOT NULL
);
ALTER TABLE file_swap ADD COLUMN alignment_ms INTEGER;
ALTER TABLE file_swap ADD COLUMN verifier_version INTEGER;
ALTER TABLE file_swap ADD COLUMN candidate_cutoff_hz INTEGER;
ALTER TABLE file_swap ADD COLUMN candidate_transcode_confidence TEXT;

-- Existing measurements stay ready. Quality reads and copy verification fill missing packet counts on demand.

CREATE TRIGGER copy_measurement_stale AFTER UPDATE OF generation ON file_analysis
WHEN new.generation<>old.generation BEGIN
    UPDATE file_analysis SET effective_bitrate_kbps=NULL,nominal_codec=NULL,
        nominal_bitrate_kbps=NULL,bitrate_mode=NULL,transcode_cutoff_hz=NULL,transcode_confidence=NULL,transcode_reference_cutoff_hz=NULL
    WHERE file_id=new.file_id;
END;
