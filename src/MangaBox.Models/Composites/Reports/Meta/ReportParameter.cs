namespace MangaBox.Models.Composites.Reports;

/// <summary>
/// Represents a parameter on a report
/// </summary>
/// <param name="PropertyName">The name of the property</param>
/// <param name="DisplayName">The display name of the parameter</param>
/// <param name="Description">The description of the parameter</param>
/// <param name="JsonName">The JSON name of the parameter</param>
/// <param name="DataType">The data type of the parameter</param>
/// <param name="Nullable">Indicates if the parameter is nullable</param>
/// <param name="Property">The property info for the parameter</param>
public record class ReportParameter(
    [property: JsonPropertyName("propertyName")] string PropertyName,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("jsonName")] string JsonName,
    [property: JsonPropertyName("dataType")] string DataType,
    [property: JsonPropertyName("nullable")] bool Nullable,
    [property: JsonIgnore] PropertyInfo Property);
