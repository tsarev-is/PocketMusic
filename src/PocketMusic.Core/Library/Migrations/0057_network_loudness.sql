-- «Выравнивание громкости» of network tracks: the loudness of a stream, measured once its whole file has come into the cache.
-- loudness_at: when it was measured (Unix milliseconds, UTC), NULL until then; a track is measured once.
-- loudness_lufs: the integrated loudness (EBU R128), NULL when the measurement found no sound.
-- loudness_peak: the true peak, linear, as file_analysis.true_peak.
ALTER TABLE network_track ADD COLUMN loudness_at INTEGER;
ALTER TABLE network_track ADD COLUMN loudness_lufs REAL;
ALTER TABLE network_track ADD COLUMN loudness_peak REAL;
