-- replaced_json: what the mixes of the same day held before the owner had them made again, a JSON object from the ID of a recording to whether it opened
-- a mix (0 or 1). An edition made again takes the place of the one before it, and what was in that one must not come back the next time as if nobody had
-- seen it. NULL for an edition made once.
ALTER TABLE generated_issue ADD COLUMN replaced_json TEXT;
