-- Older YouTube album lookups could save the artist thumbnail as the album cover.
UPDATE release AS r SET download_cover_repair=r.artwork_id
WHERE r.artwork_id IS NOT NULL AND (
    (r.artwork_id=r.edition_artwork_id
        AND (r.source_edition GLOB 'YouTube*:MPREb_*' OR r.source_edition GLOB 'YouTube*:OLAK5uy*')
        AND NOT EXISTS (SELECT 1 FROM cover_origin o WHERE o.release_id=r.id AND o.artwork_id=r.artwork_id))
    OR EXISTS (
        SELECT 1 FROM cover_origin o WHERE o.release_id=r.id AND o.artwork_id=r.artwork_id
        AND o.app_managed=1 AND o.replaced_artwork_id IS NULL
        AND (o.provider='ytmusic' OR (o.provider='download-release'
            AND (o.ref GLOB 'YouTube*:MPREb_*' OR o.ref GLOB 'YouTube*:OLAK5uy*')))
    )
);
