-- The account must keep its secret reference until startup removes the device secret.
DROP TABLE IF EXISTS telegram_feed_item;
DROP TABLE IF EXISTS telegram_feed_state;
DELETE FROM app_setting WHERE key = 'privacy.telegram-feed';

-- Only a copy's source invalidates the search. A title, query or status can also say Telegram.
DELETE FROM search_session
WHERE EXISTS (
    SELECT 1 FROM json_tree(CASE WHEN json_valid(results_json) THEN results_json END)
    WHERE key = 'source' AND value = 'Telegram'
);

-- A source that returned no copies may still have a status in the saved result.
UPDATE search_session SET results_json = json_remove(results_json, retired.fullkey)
FROM (
    SELECT s.id, item.fullkey
    FROM search_session s, json_each(CASE WHEN json_valid(s.results_json) THEN s.results_json END, '$.sources') item
    WHERE item.type = 'object' AND (item.value ->> 'id' = 'Telegram' OR item.value ->> 'name' = 'Telegram')
) AS retired
WHERE search_session.id = retired.id;

-- Keep history readable after retiring the source-specific download reasons.
UPDATE download_job SET reason = 'other',
    error_detail = CASE WHEN reason = 'archive_rejected' THEN 'archive_rejected' || coalesce('/' || error_detail, '')
                        ELSE error_detail END
WHERE source = 'Telegram' AND reason IN ('source_wait', 'archive_rejected');
