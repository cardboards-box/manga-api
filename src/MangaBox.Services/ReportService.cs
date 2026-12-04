using System.Text.Json.Nodes;

namespace MangaBox.Services;

using Models.Composites.Reports;
using ReportData = (Models.Composites.Reports.IReport report, Models.Composites.Reports.ReportMeta meta);

/// <summary>
/// A service for handling reports
/// </summary>
public interface IReportService
{
    /// <summary>
    /// The metadata for all reports
    /// </summary>
    ReportMeta[] Reports { get; }

	/// <summary>
	/// Gets the registered reports that implement exactly one <see cref="IReport{TParameters, TOutput}"/> contract.
	/// </summary>
	/// <returns>The reports and their input and output metadata.</returns>
	IEnumerable<ReportData> ValidReports();

    /// <summary>
    /// Gets the reports available for the given user
    /// </summary>
    /// <param name="authed">Whether or not the user is authenticated</param>
    /// <param name="admin">Whether or not the user is an administrator</param>
    /// <returns>The reports available to the user</returns>
    ReportMeta[] AvailableReports(bool authed, bool admin);

    /// <summary>
    /// Executes a report and returns the results
    /// </summary>
    /// <param name="id">The ID of the report to execute</param>
    /// <param name="input">The input parameters for the report</param>
    /// <param name="profileId">The ID of the profile executing the report</param>
    /// <param name="admin">Indicates if the user is an administrator</param>
    /// <param name="token">The cancellation token for the request</param>
    /// <returns>The results of the report execution</returns>
    Task<Boxed<ReportResult>> Run(string id, string? input, Guid? profileId, bool admin, CancellationToken token);
}

internal class ReportService(
	ISqlService _sql,
	IEnumerable<IReport> _reports,
	ILogger<ReportService> _logger) : IReportService
{
	private ReportData[]? _reportCache;

    public ReportMeta[] Reports => [..ValidReports().Select(t => t.meta)];

    public IEnumerable<ReportData> ValidReports()
	{
        IEnumerable<ReportParameter> GetParameters(Type type)
        {
            var nullability = new NullabilityInfoContext();
            foreach (var property in type.GetProperties())
            {
                var name = property.Name;
                var display = property.GetCustomAttribute<DisplayAttribute>()?.Name ?? name;
                var description = property.GetCustomAttribute<DescriptionAttribute>()?.Description ?? string.Empty;
                var json = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? name;
                var propertyType = property.PropertyType;
                var underlyingType = Nullable.GetUnderlyingType(propertyType);
                var allowsNull = underlyingType is not null ||
                    (!propertyType.IsValueType && nullability.Create(property).ReadState == NullabilityState.Nullable);
                var nullable = allowsNull && property.GetCustomAttribute<RequiredAttribute>() is null;

                yield return new ReportParameter(
                    name,
                    display,
                    description,
                    json,
                    (underlyingType ?? propertyType).Name,
                    nullable,
                    property);
            }
        }

        IEnumerable<ReportData> GetValidReports()
		{
            foreach (var report in _reports)
            {
                var type = report.GetType();
                var reportInterfaces = type.GetInterfaces()
                    .Where(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IReport<,>))
                    .ToArray();
                if (reportInterfaces is not [var reportInterface])
                {
                    _logger.LogWarning(
                        "Skipping report {ReportType} because it must implement exactly one generic report contract",
                        type);
                    continue;
                }

                var typeArguments = reportInterface.GetGenericArguments();
                var input = typeArguments[0];
                var output = typeArguments[1];

                yield return (report, new ReportMeta(
                    report.Id,
                    report.Name,
                    report.Description,
                    report.RequiresAuth,
                    report.RequiresAdmin,
                    [.. GetParameters(input)],
                    [.. GetParameters(output)],
                    input,
                    output));
            }
        }

        return _reportCache ??= [..GetValidReports().DistinctBy(t => t.meta.Id)];
    }

    public async Task<Boxed<ReportResult>> Run(string id, string? input, Guid? profileId, bool admin, CancellationToken token)
    {
        try
        {
            var reports = ValidReports().Where(t => t.meta.Id == id).ToArray();
            if (reports.Length == 0) return Boxed.NotFound<ReportResult>("Report");

            var report = reports.First();
            if (report.meta.Authenticated && !profileId.HasValue)
                return Boxed.NotFound<ReportResult>("Report", "Unauthenticated");

            if (report.meta.Administrator && (!admin || !profileId.HasValue))
                return Boxed.NotFound<ReportResult>("Report", "Missing permissions");

            using var con = await _sql.CreateConnection();

            var parameters = new DynamicParameters();
            parameters.Add("profileId", profileId ?? Guid.Empty, DbType.Guid);

			token.ThrowIfCancellationRequested();
			var inputType = report.meta.InputParameter;
			var outputType = report.meta.OutputParameter;

            var json = JsonNode.Parse(string.IsNullOrWhiteSpace(input) ? "{}" : input);
            var arguments = json.Deserialize(inputType, JsonSerializerOptions.Web);
			var contract = typeof(IReport<,>).MakeGenericType(inputType, outputType);
			var buildQuery = contract.GetMethod(nameof(IReport<,>.BuildQuery));
			var query = buildQuery?.Invoke(report.report, [arguments, parameters]) as string
				?? throw new InvalidOperationException($"Report '{id}' did not produce a query.");

			var command = new CommandDefinition(query, parameters, cancellationToken: token);
			var rows = await con.QueryAsync(outputType, command);
			var results = new List<string[]>();
			foreach (var row in rows)
			{
				token.ThrowIfCancellationRequested();
				var cells = report.meta.Output
                    .Select(column => 
                        column.Property.GetValue(row) switch
				        {
					        DateTime value => value.ToString("O", CultureInfo.InvariantCulture),
					        DateTimeOffset value => value.ToString("O", CultureInfo.InvariantCulture),
					        var value => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
				        }
                    );
				results.Add([.. cells]);
			}
			string[][] data = [.. results];

            return Boxed.Ok(new ReportResult(report.meta, data));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            _logger.LogError(ex, "Error running report {ReportId}", id);
            return Boxed.Exception<ReportResult>("An error occurred while running the report.", ex.Message);
        }
    }

    public ReportMeta[] AvailableReports(bool authed, bool admin)
    {
        return [..Reports.Where(t => (!t.Authenticated || authed) && (!t.Administrator || admin))];
    }
}
