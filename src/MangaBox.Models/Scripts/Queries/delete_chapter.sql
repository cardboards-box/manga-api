-- Only explicit deletions should survive reindexing. Automatic cleanup can still recover.
UPDATE mb_chapters
SET deleted_at = CURRENT_TIMESTAMP,
    attributes = array_append(attributes, ('mangabox:admin-deleted', 'true')::mb_attribute)
WHERE id = :id
    AND (deleted_at IS NULL OR NOT COALESCE(
        ('mangabox:admin-deleted', 'true')::mb_attribute = ANY(attributes), false
    ))
RETURNING manga_id;
