namespace MangaBox.Models.Composites.Reports;

/// <summary>
/// Indicates that the class represents a report the user can run
/// </summary>
/// <remarks>Do not use this interface directly in report definitions, use <see cref="IReport{TParameters, TOutput}"/> instead</remarks>
public interface IReport
{
    /// <summary>
    /// The ID of the report
    /// </summary>
    string Id { get; }

    /// <summary>
    /// The name of the report
    /// </summary>
    string Name { get; }

    /// <summary>
    /// The description of the report
    /// </summary>
    string Description { get; }

    /// <summary>
    /// Whether or not the user must be logged in to run the report
    /// </summary>
    bool RequiresAuth { get; }

    /// <summary>
    /// Whether or not the user must be an administrator to run the report
    /// </summary>
    bool RequiresAdmin { get; }
}

/// <summary>
/// Indicates that the class represents a report the user can run
/// </summary>
/// <typeparam name="TOutput">The output model for the report</typeparam>
/// <typeparam name="TParameters">The input parameters for the report</typeparam>
public interface IReport<TParameters, TOutput> : IReport
{
    /// <summary>
    /// Builds the query for the report
    /// </summary>
    /// <param name="input">The input parameters for the report</param>
    /// <param name="parameters">The dynamic parameters for the query</param>
    /// <returns>The query built for the report</returns>
    /// <remarks>The user's profile ID is added as the variable "profileId" by default if authentication is required.</remarks>
    string BuildQuery(TParameters input, DynamicParameters parameters);
}
