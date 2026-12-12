-- The facets of the taste, found at night among the vectors of what the owner likes. They follow from the taste, so
-- they go only to the encrypted part of a backup (TableClasses). Without rows everything works by the rules of v1.

-- One facet. id: 1 for the heaviest. model: the version of the models whose vectors it was found in. center_f16: its middle as little endian
-- half floats, in the form the vectors had then. weight: its share of the taste, all rows add up to 1. label: one or two styles.
-- examples_json: the recordings that stand for it. contexts_json: the listens of its tracks by the four hours, the kind of day and the output.
CREATE TABLE taste_facet (
    id INTEGER PRIMARY KEY,
    model TEXT NOT NULL,
    center_f16 BLOB NOT NULL,
    weight REAL NOT NULL,
    label TEXT NOT NULL,
    examples_json TEXT NOT NULL,
    contexts_json TEXT NOT NULL
);

-- The facet a mix was made of: the next day the facet nearest to it keeps the number. first_by_sound: the mixes of the day they began to be
-- made by the sound, with a line about it.
ALTER TABLE generated_issue ADD COLUMN facet_model TEXT;
ALTER TABLE generated_issue ADD COLUMN facet_f16 BLOB;
ALTER TABLE generated_issue ADD COLUMN first_by_sound INTEGER NOT NULL DEFAULT 0 CHECK (first_by_sound IN (0, 1));
