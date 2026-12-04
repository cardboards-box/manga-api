namespace MangaBox.Models.Composites.Reports;

/// <summary>
/// The metadata for a report
/// </summary>
/// <param name="Id">The ID of the report</param>
/// <param name="Name">The name of the report</param>
/// <param name="Description">The description of the report</param>
/// <param name="Authenticated">Indicates if the report requires authentication</param>
/// <param name="Administrator">Indicates if the report requires administrator privileges</param>
/// <param name="Input">The input parameters for the report</param>
/// <param name="Output">The output parameters for the report</param>
/// <param name="InputParameter">The input parameter type for the report</param>
/// <param name="OutputParameter">The output parameter type for the report</param>
public record class ReportMeta(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("authenticated")] bool Authenticated,
    [property: JsonPropertyName("administrator")] bool Administrator,
    [property: JsonPropertyName("input")] ReportParameter[] Input,
    [property: JsonPropertyName("output")] ReportParameter[] Output,
    [property: JsonIgnore] Type InputParameter,
    [property: JsonIgnore] Type OutputParameter);
