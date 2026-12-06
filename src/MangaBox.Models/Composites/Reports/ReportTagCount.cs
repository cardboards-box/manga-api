namespace MangaBox.Models.Composites.Reports;

/// <summary>
/// A report of all of the tags and their usage counts
/// </summary>
public class ReportTagCount : IReport<ReportTagCount.Parameters, ReportTagCount.Output>
{
    /// <inheritdoc />
    public string Id { get; } = "report-tag-count";

    /// <inheritdoc />
    public string Name { get; } = "Tag Count Report";

    /// <inheritdoc />
    public string Description { get; } = "A report of all of the tags and their usage counts per source";

    /// <inheritdoc />
    public bool RequiresAuth { get; } = false;

    /// <inheritdoc />
    public bool RequiresAdmin { get; } = false;

    /// <inheritdoc />
    public string BuildQuery(Parameters input, DynamicParameters parameters)
    {
        return """
        WITH tag_counts AS (
            SELECT
                t.tag_id,
                s.id as source_id,
                COUNT(*) as tag_counts
            FROM mb_manga_tags t
            JOIN mb_manga m ON m.id = t.manga_id
            JOIN mb_sources s ON s.id = m.source_id
            GROUP BY t.tag_id, s.id
        )
        SELECT
            t.id as tag_id,
            t.name as tag_name,
            t.slug as tag_slug,
            t.description as tag_description,
            array_to_string(t.aliases, ', ') as tag_aliases,
            s.id as source_id,
            s.name as source_name,
            (
                CASE
                    WHEN s.default_rating = 0 THEN 'Safe'
                    WHEN s.default_rating = 1 THEN 'Suggestive'
                    WHEN s.default_rating = 2 THEN 'Erotica'
                    WHEN s.default_rating = 3 THEN 'Pornographic'
                    ELSE 'Safe'
                END
            ) as source_rating,
            c.tag_counts as tag_counts
        FROM tag_counts c
        JOIN mb_tags t ON t.id = c.tag_id
        JOIN mb_sources s ON c.source_id = s.id
        ORDER BY s.id, c.tag_counts DESC;
        """;
    }

    /// <summary>
    /// The parameters for the report
    /// </summary>
    public class Parameters { }

    /// <summary>
    /// The output parameters for the report
    /// </summary>
    public class Output
    {
        /// <summary>
        /// The Id of the Tag
        /// </summary>
        [JsonPropertyName("tagId")]
        [Display(Name = "Tag Id")]
        [Description("The Id of the Tag")]
        public Guid TagId { get; set; }

        /// <summary>
        /// The name of the tag
        /// </summary>
        [JsonPropertyName("tagName")]
        [Display(Name = "Tag Name")]
        [Description("The name of the tag")]
        public required string TagName { get; set; }

        /// <summary>
        /// The slug of the tag
        /// </summary>
        [JsonPropertyName("tagSlug")]
        [Display(Name = "Tag Slug")]
        [Description("The slug of the tag")]
        public required string TagSlug { get; set; }

        /// <summary>
        /// The slug of the tag
        /// </summary>
        [JsonPropertyName("tagDescription")]
        [Display(Name = "Tag Description")]
        [Description("The description of the tag")]
        public string? TagDescription { get; set; }

        /// <summary>
        /// The slug of the tag
        /// </summary>
        [JsonPropertyName("tagAliases")]
        [Display(Name = "Tag Aliases")]
        [Description("The aliases of the tag")]
        public string? TagAliases { get; set; }

        /// <summary>
        /// The Id of the Source that is using the tag
        /// </summary>
        [JsonPropertyName("sourceId")]
        [Display(Name = "Source Id")]
        [Description("The Id of the Source that is using the tag")]
        public Guid SourceId { get; set; }

        /// <summary>
        /// The name of the Source that is using the tag
        /// </summary>
        [JsonPropertyName("sourceName")]
        [Display(Name = "Source Name")]
        [Description("The name of the Source that is using the tag")]
        public string? SourceName { get; set; }

        /// <summary>
        /// The content rating of the source that is using the tag
        /// </summary>
        [JsonPropertyName("sourceRating")]
        [Display(Name = "Source Rating")]
        [Description("The content rating of the source that is using the tag")]
        public string? SourceRating { get; set; }

        /// <summary>
        /// The number of manga using this tag with the given source
        /// </summary>
        [JsonPropertyName("tagCounts")]
        [Display(Name = "Tag Counts")]
        [Description("The number of manga using this tag with the given source")]
        public int TagCounts { get; set; }
    }
}
