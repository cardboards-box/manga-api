namespace MangaBox.Models.Composites.Reports;

/// <summary>
/// A report for touched manga
/// </summary>
public class ReportTouchedAdmin : IReport<ReportTouchedAdmin.Parameters, ReportTouchedAdmin.Output>
{
    /// <inheritdoc />
    public string Id { get; } = "report-manga-touched-admin";

    /// <inheritdoc />
    public string Name { get; } = "Touched Manga Report - Admin";

    /// <inheritdoc />
    public string Description { get; } = "A report of all of the manga the given user has touched in some way (read, favourited, etc.)";

    /// <inheritdoc />
    public bool RequiresAuth { get; } = true;

    /// <inheritdoc />
    public bool RequiresAdmin { get; } = true;

    /// <inheritdoc />
    public string BuildQuery(Parameters input, DynamicParameters parameters)
    {
        var bob = new StringBuilder();
        bob.AppendLine("""
        SELECT
            m.id,
            COALESCE(e.display_title, m.title) as title,
            m.title as original_title,
            m.url as source_url,
            s.name as source_name,
            mp.favorited = TRUE as favourited,
            mp.progress_percentage >= 100 as completed,
            (mp.progress_percentage > 0 AND mp.progress_percentage < 100) as in_progress,
            mp.progress_percentage as progress_percentage,
            (
                CASE
                    WHEN mp.progress_percentage > 0 AND mp.progress_percentage < 100 THEN 'in-progress'
                    WHEN mp.progress_percentage >= 100 THEN 'completed'
                    WHEN mp.favorited = TRUE THEN 'favourited'
                    ELSE 'unknown - probably dropped'
                END
            ) as state,
            mp.updated_at as last_touched_at,
            e.last_chapter_created as latest_chapter,
            e.last_chapter_id as latest_chapter_id
        FROM mb_profiles p
        JOIN mb_manga_progress mp ON mp.profile_id = p.id
        JOIN mb_manga m ON m.id = mp.manga_id
        JOIN mb_manga_ext e ON e.manga_id = m.id
        JOIN mb_sources s ON s.id = m.source_id
        WHERE 
            p.provider_id = :providerId
        """);

        parameters.Add("providerId", input.ProviderId);

        if (!string.IsNullOrWhiteSpace(input.Source))
        {
            bob.AppendLine("\tAND s.name = :source");
            parameters.Add("source", input.Source);
        }

        return bob.ToString();
    }

    /// <summary>
    /// The parameters for the report
    /// </summary>
    public class Parameters
    {
        /// <summary>
        /// The source of the manga to filter by
        /// </summary>
        [JsonPropertyName("source")]
        [Display(Name = "Manga Source")]
        [Description("The source of the manga to filter by")]
        public string? Source { get; set; } = null;

        /// <summary>
        /// The provider ID of the user to get the report for
        /// </summary>
        [JsonPropertyName("providerId")]
        [Display(Name = "Provider Id")]
        [Description("The provider ID of the user to get the report for")]
        public string? ProviderId { get; set; } = null;
    }

    /// <summary>
    /// The output parameters for the report
    /// </summary>
    public class Output
    {
        /// <summary>
        /// The Id of the manga
        /// </summary>
        [JsonPropertyName("id")]
        [Display(Name = "Manga Id")]
        [Description("The Id of the manga")]
        public Guid Id { get; set; }

        /// <summary>
        /// The title of the manga
        /// </summary>
        [JsonPropertyName("title")]
        [Display(Name = "Manga Title")]
        [Description("The title of the manga (preferably in English)")]
        public required string Title { get; set; }

        /// <summary>
        /// The URL to the manga on MangaBox
        /// </summary>
        [JsonPropertyName("mbUrl")]
        [Display(Name = "MangaBox URL")]
        [Description("The URL to the manga on MangaBox")]
        public string MbUrl => $"https://mangabox.app/manga/{Id}";

        /// <summary>
        /// The URL to the source for the manga
        /// </summary>
        [JsonPropertyName("sourceUrl")]
        [Display(Name = "Source URL")]
        [Description("The URL to the source for the manga")]
        public required string SourceUrl { get; set; }

        /// <summary>
        /// The name of the source for the manga
        /// </summary>
        [JsonPropertyName("sourceName")]
        [Display(Name = "Source Name")]
        [Description("The name of the source for the manga")]
        public required string SourceName { get; set; }

        /// <summary>
        /// Indicates if the manga is favourited
        /// </summary>
        [JsonPropertyName("favourited")]
        [Display(Name = "Favourited")]
        [Description("Indicates if the manga is favourited")]
        public bool Favourited { get; set; }

        /// <summary>
        /// Indicates if the user has fully read the manga
        /// </summary>
        [JsonPropertyName("completed")]
        [Display(Name = "Completed")]
        [Description("Indicates if the user has fully read the manga")]
        public bool Completed { get; set; }

        /// <summary>
        /// Indicates if the user is currently reading the manga
        /// </summary>
        [JsonPropertyName("inProgress")]
        [Display(Name = "In Progress")]
        [Description("Indicates if the user is currently reading the manga")]
        public bool InProgress { get; set; }

        /// <summary>
        /// The percent of the way through the chapter the user has read
        /// </summary>
        [JsonPropertyName("progressPrecentage")]
        [Display(Name = "Progress Percentage")]
        [Description("The percent of the way through the chapter the user has read")]
        public double? ProgressPercentage { get; set; }

        /// <summary>
        /// Indicates the state of the manga for the user
        /// </summary>
        [JsonPropertyName("state")]
        [Display(Name = "Read State")]
        [Description("Indicates the state of the manga for the user")]
        public required string State { get; set; }

        /// <summary>
        /// The date and time when the manga was last touched by the user
        /// </summary>
        [JsonPropertyName("lastTouchedAt")]
        [Display(Name = "Last Touched At")]
        [Description("The date and time when the manga was last touched by the user")]
        public DateTime? LastTouchedAt { get; set; }

        /// <summary>
        /// The date and time the latest chapter for the manga was released
        /// </summary>
        [JsonPropertyName("latestChapter")]
        [Display(Name = "Latest Chapter Released At")]
        [Description("The date and time the latest chapter for the manga was released")]
        public DateTime? LatestChapter { get; set; }

        /// <summary>
        /// The ID of the latest chapter released for the manga
        /// </summary>
        [JsonPropertyName("latestChapterId")]
        [Display(Name = "Latest Chapter Id")]
        [Description("The ID of the latest chapter released for the manga")]
        public Guid? LatestChapterId { get; set; }
    }
}
