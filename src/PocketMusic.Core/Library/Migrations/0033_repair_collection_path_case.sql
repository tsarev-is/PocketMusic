-- The repair reads the filenames from storage after the collection grant is available.
INSERT INTO app_state (key,value)
SELECT 'collection.path_case.pending','1'
WHERE EXISTS (SELECT 1 FROM file WHERE publish_state IN ('published','missing'));
