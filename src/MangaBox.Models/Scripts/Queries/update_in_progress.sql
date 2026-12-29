WITH numbered AS (
    SELECT n.manga_id, n.ordinal, n.number,
        MAX(n.number) OVER (PARTITION BY n.manga_id) AS total
    FROM mb_vw_chapter_numbers n
    WHERE cardinality(:ids) = 0 OR n.manga_id = ANY(:ids)
), positions AS (
    SELECT
        p.id, p.last_read_chapter_id, p.last_read_ordinal,
        n.ordinal, n.number = n.total AS completed,
        n.number::numeric * 100 / n.total AS percentage
    FROM mb_manga_progress p
    LEFT JOIN mb_chapters c ON c.id = p.last_read_chapter_id
        AND c.manga_id = p.manga_id AND c.deleted_at IS NULL
    JOIN numbered n ON n.manga_id = p.manga_id
        AND n.ordinal = COALESCE(c.ordinal, p.last_read_ordinal)
    WHERE p.deleted_at IS NULL AND p.last_read_ordinal IS NOT NULL
        AND (cardinality(:ids) = 0 OR p.manga_id = ANY(:ids))
)
UPDATE mb_manga_progress p
SET progress_percentage = r.percentage,
    is_completed = r.completed,
    last_read_ordinal = r.ordinal,
    updated_at = CURRENT_TIMESTAMP
FROM positions r
WHERE p.id = r.id AND p.deleted_at IS NULL
    -- Do not overwrite a newer reader position saved during the refresh.
    AND p.last_read_chapter_id IS NOT DISTINCT FROM r.last_read_chapter_id
    AND p.last_read_ordinal = r.last_read_ordinal
    AND (p.progress_percentage, p.is_completed, p.last_read_ordinal)
        IS DISTINCT FROM (r.percentage, r.completed, r.ordinal)
RETURNING p.*;
