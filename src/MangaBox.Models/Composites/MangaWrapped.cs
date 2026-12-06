namespace MangaBox.Models.Composites;

/// <summary>
/// Represents a user's manga-wrapped data
/// </summary>
public class MangaWrapped
{
    /// <summary>
    /// The query for fetching Manga Wrapped. 
    /// </summary>
    /// <remarks>
    /// Input parameters: 
    /// - :profileId - Required - The UUID of the user's profile
    /// - :currentYear - Optional - The integer representation of the year to target the wrapped for 
    /// </remarks>
    public const string QUERY = """
        WITH input AS (
            SELECT
                :profileId AS profile_id,
                COALESCE(:currentYear, EXTRACT(YEAR FROM CURRENT_TIMESTAMP)::integer) AS report_year
        ), years AS (
            SELECT
                y.year_offset,
                make_date(i.report_year + y.year_offset, 1, 1) AS starts_at,
                make_date(i.report_year + y.year_offset + 1, 1, 1) AS ends_at
            FROM input i
            CROSS JOIN (VALUES (0), (-1)) AS y(year_offset)
        ), profiles AS (
            SELECT p.id
            FROM mb_profiles p
            JOIN input i ON i.profile_id = p.id
            WHERE p.deleted_at IS NULL
        ), progress AS (
            SELECT
                mp.id,
                mp.manga_id,
                mp.last_read_at,
                mp.is_completed
            FROM profiles p
            JOIN mb_manga_progress mp ON mp.profile_id = p.id
            JOIN mb_manga m ON m.id = mp.manga_id
            WHERE
                mp.deleted_at IS NULL AND
                m.deleted_at IS NULL
        ), chapter_reads AS (
            SELECT DISTINCT
                y.year_offset,
                p.manga_id,
                cp.chapter_id
            FROM progress p
            JOIN mb_chapter_progress cp ON cp.progress_id = p.id
            JOIN mb_chapters c ON c.id = cp.chapter_id
            JOIN years y ON
                cp.last_read >= y.starts_at AND
                cp.last_read < y.ends_at
            WHERE
                cp.deleted_at IS NULL AND
                c.deleted_at IS NULL
        ), manga_reads AS (
            SELECT
                y.year_offset,
                p.manga_id
            FROM progress p
            JOIN years y ON
                p.last_read_at >= y.starts_at AND
                p.last_read_at < y.ends_at

            UNION

            SELECT
                c.year_offset,
                c.manga_id
            FROM chapter_reads c
        ), tag_counts AS (
            SELECT
                t.id,
                t.name,
                COUNT(*) FILTER (WHERE r.year_offset = 0) AS this_year,
                COUNT(*) FILTER (WHERE r.year_offset = -1) AS last_year
            FROM manga_reads r
            JOIN mb_manga_tags mt ON mt.manga_id = r.manga_id
            JOIN mb_tags t ON t.id = mt.tag_id
            WHERE
                mt.deleted_at IS NULL AND
                t.deleted_at IS NULL
            GROUP BY
                t.id,
                t.name
        ), creator_counts AS (
            SELECT
                p.id,
                p.name,
                COUNT(DISTINCT r.manga_id) AS manga_count
            FROM manga_reads r
            JOIN mb_manga_relationships mr ON mr.manga_id = r.manga_id
            JOIN mb_people p ON p.id = mr.person_id
            WHERE
                r.year_offset = 0 AND
                mr.type IN (0, 1) AND
                mr.deleted_at IS NULL AND
                p.deleted_at IS NULL AND
                NULLIF(BTRIM(p.name), '') IS NOT NULL
            GROUP BY
                p.id,
                p.name
        ), list_adds AS (
            SELECT
                y.year_offset,
                COUNT(DISTINCT li.manga_id) AS manga_count
            FROM profiles p
            JOIN mb_lists l ON l.profile_id = p.id
            JOIN mb_list_items li ON li.list_id = l.id
            JOIN years y ON
                li.created_at >= y.starts_at AND
                li.created_at < y.ends_at
            GROUP BY y.year_offset
        ), manga_status AS (
            SELECT
                COUNT(DISTINCT p.manga_id) FILTER (
                    WHERE p.is_completed
                ) AS finished,
                COUNT(DISTINCT p.manga_id) FILTER (
                    WHERE
                        NOT p.is_completed AND
                        p.last_read_at <= LEAST(LOCALTIMESTAMP, y.ends_at::timestamp) - INTERVAL '90 days'
                ) AS dropped
            FROM progress p
            JOIN years y ON
                y.year_offset = 0 AND
                p.last_read_at >= y.starts_at AND
                p.last_read_at < y.ends_at
        ), totals AS (
            SELECT
                v.tag,
                NULL::bigint AS index,
                NULL::text AS value,
                v.num_value
            FROM manga_status s
            CROSS JOIN LATERAL (VALUES
                ('chapters_read_this_year', (SELECT COUNT(*) FROM chapter_reads WHERE year_offset = 0)),
                ('chapters_read_last_year', (SELECT COUNT(*) FROM chapter_reads WHERE year_offset = -1)),
                ('manga_read_this_year', (SELECT COUNT(*) FROM manga_reads WHERE year_offset = 0)),
                ('manga_read_last_year', (SELECT COUNT(*) FROM manga_reads WHERE year_offset = -1)),
                ('new_tags_explored', (SELECT COUNT(*) FROM tag_counts WHERE this_year > 0 AND last_year = 0)),
                ('total_tags_explored', (SELECT COUNT(*) FROM tag_counts WHERE this_year > 0)),
                ('manga_added_to_lists_this_year', COALESCE((SELECT manga_count FROM list_adds WHERE year_offset = 0), 0)),
                ('manga_added_to_lists_last_year', COALESCE((SELECT manga_count FROM list_adds WHERE year_offset = -1), 0)),
                ('manga_dropped_this_year', s.dropped),
                ('manga_finished_this_year', s.finished)
            ) AS v(tag, num_value)
        ), ranked AS (
            SELECT
                'top_read_tag' AS tag,
                t.id as reference_id,
                ROW_NUMBER() OVER (ORDER BY t.this_year DESC, t.name, t.id) - 1 AS index,
                t.name AS value,
                t.this_year AS num_value
            FROM tag_counts t
            WHERE t.this_year > 0

            UNION ALL

            SELECT
                'top_read_creator' AS tag,
                c.id as reference_id,
                ROW_NUMBER() OVER (ORDER BY c.manga_count DESC, c.name, c.id) - 1 AS index,
                c.name AS value,
                c.manga_count AS num_value
            FROM creator_counts c
        ), wrapped AS (
            SELECT
                tag,
                NULL::UUID as reference_id,
                COALESCE(index, 0) as index,
                COALESCE(value, CAST(num_value as TEXT)) as value,
                num_value
            FROM totals
            UNION ALL
            SELECT
                tag,
                reference_id,
                index,
                value,
                num_value
            FROM ranked
            WHERE index < 5
        )
        SELECT
            tag,
            reference_id,
            index,
            value,
            num_value
        FROM wrapped
        ORDER BY tag, index;
        """;

    /// <summary>
    /// The various tag labels for the data records
    /// </summary>
    public required string Tag { get; set; }

    /// <summary>
    /// The UUID of the primary key of the column the tag is referencing
    /// </summary>
    /// <remarks>This only comes into play for things like top 5 artists or top 5 tags</remarks>
    public Guid? ReferenceId { get; set; }

    /// <summary>
    /// The index for ordering the data records if multiple come back for the same tag
    /// </summary>
    public int Index { get; set; }

    /// <summary>
    /// The string representation for the tag's value
    /// </summary>
    public required string Value { get; set; }

    /// <summary>
    /// The numeric representation for the tag's value
    /// </summary>
    public double? NumValue { get; set; }
}
