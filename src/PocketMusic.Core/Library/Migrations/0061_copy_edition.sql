-- The verified edition a copy of an album was queued for, for the copy check: the MusicBrainz release of the album (edition_release),
-- the disc and number of the track on it, and its title and duration (milliseconds) in the release's tracklist. NULL when the album
-- had no verified edition. «то же издание» holds only when the copy's own tags name the same release and the same position.
ALTER TABLE better_copy_job ADD COLUMN edition_release TEXT;
ALTER TABLE better_copy_job ADD COLUMN edition_disc INTEGER;
ALTER TABLE better_copy_job ADD COLUMN edition_track INTEGER;
ALTER TABLE better_copy_job ADD COLUMN edition_title TEXT;
ALTER TABLE better_copy_job ADD COLUMN edition_duration_ms INTEGER;

-- What the copy check confirmed a copy by (copy_evidence: sameedition, samemaster, youtubecounterpart), and whether nobody pressed for the
-- replacement (unattended). Such a group takes the files only while every copy has evidence the current version of the check trusts; a group
-- an older version left unfinished has none and goes to «Нужна проверка».
ALTER TABLE file_swap ADD COLUMN copy_evidence TEXT;
ALTER TABLE file_swap ADD COLUMN unattended INTEGER NOT NULL DEFAULT 0;
UPDATE file_swap SET unattended = 1
WHERE state IN ('review', 'pending') AND undo_of IS NULL
    AND (kind = 'upgrade' OR operation = 'QualityReplacement'
        OR download_job_id IN (SELECT id FROM download_job WHERE origin = 'recheck'));
