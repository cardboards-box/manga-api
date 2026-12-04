namespace MangaBox.Api.Controllers;

using Models.Composites.Reports;

/// <summary>
/// The controller for report endpoints
/// </summary>
public class ReportController(
    IReportService _report,
    ILogger<ReportController> logger) : BaseController(logger)
{
    /// <summary>
    /// Gets a list of all of the reports available to the current user
    /// </summary>
    /// <returns>The reports available to the current user</returns>
    [HttpGet, Route("report")]
    [ProducesArray<ReportMeta>]
    public Task<IActionResult> Reports() => Box(async () =>
    {
        var authed = this.GetProfileId().HasValue;
        var admin = this.IsAdmin();
        return _report.AvailableReports(authed, admin);
    });

    /// <summary>
    /// Executes the given report
    /// </summary>
    /// <param name="id">The ID of the report</param>
    /// <param name="payload">The body of the request</param>
    /// <param name="token">The cancellation token for the request</param>
    /// <returns>The results of executing the report</returns>
    [HttpPost, Route("report/{id}")]
    [ProducesBox<ReportResult>, ProducesError(500), ProducesError(404)]
    public Task<IActionResult> Execute([FromRoute] string id, [FromBody] JsonElement payload, CancellationToken token) => Box(async () =>
    {
        var pid = this.GetProfileId();
        var admin = this.IsAdmin();
        var result = await _report.Run(id, payload.GetRawText(), pid, admin, token);
        return result;
    });
}
