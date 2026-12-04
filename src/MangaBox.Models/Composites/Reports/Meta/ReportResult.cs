namespace MangaBox.Models.Composites.Reports;

/// <summary>
/// The results of a report run
/// </summary>
/// <param name="Report">The report's meta-data</param>
/// <param name="Data">The report's data</param>
public record class ReportResult(
    [property: JsonPropertyName("report")] ReportMeta? Report,
    [property: JsonPropertyName("data")] string[][] Data);
