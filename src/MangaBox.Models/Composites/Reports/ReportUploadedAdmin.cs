namespace MangaBox.Models.Composites.Reports;

/// <summary>
/// A report for the manga a person has uploaded
/// </summary>
public class ReportUploadedAdmin : IReport<ReportUploadedAdmin.Parameters, ReportUploadedAdmin.Output>
{
    /// <inheritdoc />
    public string Id { get; } = "report-manga-uploaded";

    /// <inheritdoc />
    public string Name { get; } = "Uploaded Manga Report";

    /// <inheritdoc />
    public string Description { get; } = "A report of all of the manga the current user has uploaded to MangaBox";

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
            DISTINCT
            m.id,
            m.title,
            m.url as source_url,
            s.name as source_name,
            m.created_at as manga_loaded_at
        FROM mb_profiles p
        JOIN mb_people pe ON pe.profile_id = p.id
        JOIN mb_manga_relationships r ON r.person_id = pe.id
        JOIN mb_manga m ON r.manga_id = m.id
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
        /// The date/time the manga was loaded into the database
        /// </summary>
        [JsonPropertyName("mangaLoadedAt")]
        [Display(Name = "Manga Loaded At")]
        [Description("The date/time the manga was loaded into the database")]
        public DateTime MangaLoadedAt { get; set; }
    }
}
