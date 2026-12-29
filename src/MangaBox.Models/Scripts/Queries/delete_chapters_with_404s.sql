WITH chapters_404 AS (
    SELECT
        DISTINCT
        TRIM(substring(message FROM 'Fetch: (.*?)"')) as chapterId
    FROM mb_logs
    WHERE
        source = 'MangaBox.Utilities.MangaDex.MangaDexService' AND
        message LIKE 'Manga Dex Error: "Pages Fetch: %" - "not_found_http_exception%' AND
        -- Allow the scheduled page retry to finish before removing a new chapter.
        created_at BETWEEN CURRENT_TIMESTAMP - INTERVAL '1 day' AND CURRENT_TIMESTAMP - INTERVAL '2 minutes'
), chapters_no_pages AS (
    SELECT
        DISTINCT
        TRIM(SUBSTRING(message, 24, 36))::uuid as chapterId
    FROM mb_logs
    WHERE
        category = 'New Chapter Indexing' AND
        log_level = 4 AND
        message LIKE '%No pages were found for chapter.%' AND
        created_at BETWEEN CURRENT_TIMESTAMP - INTERVAL '1 day' AND CURRENT_TIMESTAMP - INTERVAL '2 minutes'
), chapters_to_delete AS (
    SELECT
        c.id as chapter_id
    FROM mb_chapters c
    JOIN chapters_404 l ON l.chapterId = c.source_id
    JOIN mb_manga m ON m.id = c.manga_id
    JOIN mb_sources s ON s.id = m.source_id
    WHERE
        c.deleted_at IS NULL AND
        m.deleted_at IS NULL AND
        s.slug = 'mangadex'
    UNION
    SELECT
        c.id as chapter_id
    FROM mb_chapters c
    JOIN chapters_no_pages l ON l.chapterId = c.id
    JOIN mb_manga m ON m.id = c.manga_id
    JOIN mb_sources s ON s.id = m.source_id
    WHERE
        c.deleted_at IS NULL AND
        m.deleted_at IS NULL AND
        s.slug = 'mangadex'
)
UPDATE mb_chapters c
SET deleted_at = CURRENT_TIMESTAMP
FROM chapters_to_delete d
WHERE c.id = d.chapter_id
    AND c.deleted_at IS NULL
    -- The log covers a full day. A later successful fetch supersedes the failure.
    AND NOT EXISTS (
        SELECT 1
        FROM mb_images i
        WHERE i.chapter_id = c.id AND i.deleted_at IS NULL
    )
RETURNING c.manga_id;
