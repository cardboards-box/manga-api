WITH input AS (
	SELECT
		@profileId::uuid AS profile_id,
		@chapterId::uuid AS chapter_id,
		@pageOrdinal::integer AS page_ordinal
), progresses AS (
	INSERT INTO mb_manga_progress (
		profile_id,
		manga_id,
		favorited,
		is_completed,
		progress_percentage,
		last_read_at,
		last_read_ordinal,
		last_read_chapter_id,
		updated_at,
		created_at
	)
	SELECT
		p.id as profile_id,
		c.manga_id,
		false as favorited,
		n.position = n.total as is_completed,
		n.position::numeric * 100 / n.total as progress_percentage,
		CURRENT_TIMESTAMP as last_read_at,
		c.ordinal as last_read_ordinal,
		c.id as last_read_chapter_id,
		CURRENT_TIMESTAMP as updated_at,
		CURRENT_TIMESTAMP as created_at
	FROM input i
	JOIN mb_chapters c ON c.id = i.chapter_id AND c.deleted_at IS NULL
	JOIN mb_profiles p ON p.id = i.profile_id AND p.deleted_at IS NULL
	-- Rank and total must come from the same active ordinals, even during a refresh.
	CROSS JOIN LATERAL (
		SELECT
			COUNT(*) FILTER (WHERE a.ordinal <= c.ordinal) AS position,
			COUNT(*) AS total
		FROM mb_vw_chapter_numbers a
		WHERE a.manga_id = c.manga_id
	) n
	ON CONFLICT (profile_id, manga_id) DO UPDATE SET
		is_completed = EXCLUDED.is_completed,
		progress_percentage = EXCLUDED.progress_percentage,
		last_read_at = CURRENT_TIMESTAMP,
	    last_read_ordinal = EXCLUDED.last_read_ordinal,
	    last_read_chapter_id = EXCLUDED.last_read_chapter_id,
	    updated_at = CURRENT_TIMESTAMP
	RETURNING *
)
INSERT INTO mb_chapter_progress (
	progress_id,
	chapter_id,
	page_ordinal,
	last_read,
	bookmarks,
	updated_at,
	created_at
)
SELECT
	p.id,
	i.chapter_id,
	i.page_ordinal,
	CURRENT_TIMESTAMP,
	'{}',
	CURRENT_TIMESTAMP,
	CURRENT_TIMESTAMP
FROM input i
JOIN progresses p ON p.profile_id = i.profile_id
ON CONFLICT (progress_id, chapter_id) DO UPDATE SET
	page_ordinal = EXCLUDED.page_ordinal,
	last_read = CURRENT_TIMESTAMP,
	updated_at = CURRENT_TIMESTAMP;

SELECT DISTINCT p.*
FROM mb_manga_progress p
JOIN mb_chapter_progress c ON c.progress_id = p.id
JOIN mb_chapters ch ON ch.id = c.chapter_id AND ch.deleted_at IS NULL
WHERE 
	p.profile_id = @profileId AND 
	c.chapter_id = @chapterId AND 
	p.deleted_at IS NULL AND
	c.deleted_at IS NULL;

WITH progresses AS (
	SELECT DISTINCT p.id
	FROM mb_manga_progress p
	JOIN mb_chapter_progress c ON c.progress_id = p.id
	JOIN mb_chapters ch ON ch.id = c.chapter_id AND ch.deleted_at IS NULL
	WHERE 
		p.profile_id = @profileId AND 
		c.chapter_id = @chapterId AND 
		p.deleted_at IS NULL AND
		c.deleted_at IS NULL
)
SELECT DISTINCT c.*
FROM mb_chapter_progress c
JOIN progresses p ON c.progress_id = p.id
WHERE c.deleted_at IS NULL;
