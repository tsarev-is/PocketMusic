-- The kind of music a mix keeps to (GenreFamilies): the next day only a mix of the same family takes its number. NULL for the other lists and for the
-- mixes made before the families, which no longer stand in for a mix of the day once the mixes have families.
ALTER TABLE generated_issue ADD COLUMN family TEXT;

-- The styles the model heard in the fragment of a track outside the collection, as track_vec.styles_topk: its family by its own sound, before the one
-- of its artist's neighbours.
ALTER TABLE network_track ADD COLUMN sound_styles TEXT;

-- How many of the searches of a night went to each part of the taste, as a JSON object by the key of the part: a night of runs cut short goes on
-- sharing them where it stopped.
ALTER TABLE network_pool_night ADD COLUMN parts TEXT;
