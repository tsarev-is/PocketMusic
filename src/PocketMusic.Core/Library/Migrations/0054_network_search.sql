-- Older choices saved by name have no known source page.
ALTER TABLE discography_preference ADD COLUMN network_name TEXT;
CREATE INDEX ix_discography_network_name ON discography_preference(network_name) WHERE network_name IS NOT NULL;

CREATE INDEX ix_track_active_title ON track(title_norm) WHERE state='active';
CREATE INDEX ix_track_active_title_translit ON track(pm_translit(title_norm)) WHERE state='active';
CREATE INDEX ix_provenance_download_source ON provenance(source_id) WHERE source='download';
