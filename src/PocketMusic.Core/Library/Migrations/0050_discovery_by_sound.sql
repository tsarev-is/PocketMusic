-- The candidates of a week of «Можно скачать» with the sound of their fragments. They follow from the owner's taste, so they go only
-- to the encrypted part of a backup (TableClasses).

-- One row for an artist or a release outside the collection, written before its copy is looked for; the rows of a week go when the next one is listed.
-- prior: its place by the graph, the styles and the novelty, from 0 to 1. offer_json: the offer (ReleaseOffer), with its copy once one is found.
-- state: 'waiting' for a copy, 'missing' no source has one, 'found' the copy has not been heard, 'heard', 'unheard' no fragment could be had.
-- attempts: how often a fragment was asked for, counted before the request. model, preview_vec: the version of the models and the whole vector as
-- little endian half floats; the fragment itself is never kept.
CREATE TABLE discovery_candidate (
    week TEXT NOT NULL,
    key TEXT NOT NULL,
    prior REAL NOT NULL,
    offer_json TEXT NOT NULL,
    state TEXT NOT NULL DEFAULT 'waiting' CHECK (state IN ('waiting', 'missing', 'found', 'heard', 'unheard')),
    attempts INTEGER NOT NULL DEFAULT 0,
    model TEXT,
    preview_vec BLOB,
    analyzed_at INTEGER,
    PRIMARY KEY (week, key)
);

-- fragments: how many of the 100 fragments of the week are spent. listed_at: the candidates of the week are all in discovery_candidate.
ALTER TABLE discovery_shelf ADD COLUMN fragments INTEGER NOT NULL DEFAULT 0;
ALTER TABLE discovery_shelf ADD COLUMN listed_at INTEGER;
