namespace MangaBox.Api.Controllers;

using Models.Composites;
using Models.Composites.Import;

/// <summary>
/// The controller for manga endpoints
/// </summary>
public class MangaController(
	IDbService _db,
	IVolumeService _volume,
	IBulkImportService _bulk,
	IRelatingService _relating,
	IMangaLoaderService _loader,
	MangaRefreshQueue _refreshes,
	ILogger<MangaController> logger) : BaseController(logger)
{
	/// <summary>
	/// Searches for manga based on the given filter
	/// </summary>
	/// <param name="filter">The filter to search for</param>
	/// <returns>The paginated search results</returns>
	[HttpPost, Route("manga")]
	[ProducesPaged<MangaBoxType<MbManga>>, ProducesError(400)]
	public Task<IActionResult> Search([FromBody] MangaSearchFilter filter) => Box(async () =>
	{
		if (filter.Page <= 0)
			return Boxed.Bad("Page must be greater than 0.");
		if (filter.Size <= 0 || filter.Size > 100)
			return Boxed.Bad("Size must be between 1 and 100.");

		filter.ProfileId = this.GetProfileId();
		if (!filter.ProfileId.HasValue && 
			(filter.States.Length != 0 ||
			filter.Order == MangaOrderBy.LastRead))
			return Boxed.Unauthorized("You need to be logged in to use states or last read ordering.");

		var results = await _db.Manga.Search(filter);
		return Boxed.Ok(results.Pages, results.Count, results.Results);
	});

	/// <summary>
	/// Searches for manga based on the given filter
	/// </summary>
	/// <param name="filter">The filter to search for</param>
	/// <returns>The paginated search results</returns>
	[HttpGet, Route("manga")]
	[ProducesPaged<MangaBoxType<MbManga>>, ProducesError(400)]
	public Task<IActionResult> SearchQuery([FromQuery] MangaSearchFilter filter) => Search(filter);

	/// <summary>
	/// Fetches a manga by it's ID
	/// </summary>
	/// <param name="id">The ID of the manga</param>
	/// <returns>The manga or the error</returns>
	[HttpGet, Route("manga/{id}")]
	[ProducesBox<MangaBoxType<MbManga>>, ProducesError(400), ProducesError(404)]
	public Task<IActionResult> Fetch([FromRoute] string id) => Box(async () =>
	{
		if (!Guid.TryParse(id, out var mid))
			return Boxed.Bad("Manga ID is not a valid GUID.");

		var manga = await _db.Manga.FetchWithRelationships(mid);
		if (manga is null)
			return Boxed.NotFound(nameof(MbManga), "Manga was not found.");

		return Boxed.Ok(manga);
	});

	/// <summary>
	/// Finds the recommended manga
	/// </summary>
	/// <param name="id">The ID of the manga to compare to</param>
	/// <param name="filter">The filter to apply</param>
	/// <returns>The recommended manga</returns>
	[HttpGet, Route("manga/{id}/recommended")]
	[ProducesArray<MangaBoxType<MbManga>>, ProducesError(400), ProducesError(404)]
	public Task<IActionResult> Recommended(
		[FromRoute] string id, 
		[FromQuery] RecommendedFilter filter) => Box(async () =>
	{
		if (!Guid.TryParse(id, out var mid))
			return Boxed.Bad("Manga ID is not a valid GUID.");

		var manga = await _db.Manga.Recommended(mid, filter);
		return Boxed.Ok(manga);
	});

	/// <summary>
	/// Finds the recommended manga
	/// </summary>
	/// <param name="filter">The filter to apply</param>
	/// <returns>The recommended manga</returns>
	[HttpGet, Route("manga/recommended")]
	[ProducesArray<MangaBoxType<MbManga>>, ProducesError(400), ProducesError(404)]
	public Task<IActionResult> RecommendedProfile([FromQuery] RecommendedFilter filter) => Box(async () =>
	{
		var pid = this.GetProfileId();
		if (!pid.HasValue)
			return Boxed.Unauthorized("You must be logged in to use this!");

		var manga = await _db.Manga.RecommendedByProfile(pid.Value, filter);
		return Boxed.Ok(manga);
	});

	/// <summary>
	/// Deletes a manga by it's ID
	/// </summary>
	/// <param name="id">The ID of the manga</param>
	/// <returns>The number of records deleted</returns>
	[HttpDelete, Route("manga/{id}")]
	[ProducesBox<int>, ProducesError(400), ProducesError(404), ProducesError(401)]
	public Task<IActionResult> Delete([FromRoute] string id) => Box(async () =>
	{
		if (!this.IsAdmin())
			return Boxed.Unauthorized("You cannot perform this action");

		if (!Guid.TryParse(id, out var mid))
			return Boxed.Bad("Manga ID is not a valid GUID.");
		var deleted = await _db.Manga.Delete(mid);
		return Boxed.Ok(deleted);
	});

	/// <summary>
	/// Fetches all of the chapters of the given manga
	/// </summary>
	/// <param name="id">The ID of the manga</param>
	/// <param name="order">The order to sort the chapters by</param>
	/// <param name="asc">Whether to sort in ascending order</param>
	/// <returns>The chapters or the error</returns>
	[HttpGet, Route("manga/{id}/chapters")]
	[ProducesBox<MangaVolumes>, ProducesError(400)]
	public Task<IActionResult> Chapters(
		[FromRoute] string id,
		[FromQuery] ChapterOrderBy order = ChapterOrderBy.Ordinal,
		[FromQuery] bool asc = true) => Box(async () =>
	{
		if (!Guid.TryParse(id, out var mid))
			return Boxed.Bad("Manga ID is not a valid GUID.");

		return await _volume.Get(new()
		{
			MangaId = mid,
			Order = order,
			Asc = asc,
		}, this.GetProfileId());
	});

	/// <summary>
	/// Refreshes a manga from its source. Follow temporary redirects for long-running refreshes.
	/// </summary>
	/// <param name="id">The ID of the manga</param>
	/// <param name="refreshId">Continuation ID supplied by a previous redirect.</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The manga or the error</returns>
	[HttpGet, Route("manga/{id}/refresh")]
	[ProducesResponseType(StatusCodes.Status307TemporaryRedirect)]
	[ProducesError(503)]
	[ProducesBox<MangaBoxType<MbManga>>, ProducesError(400), ProducesError(404), ProducesError(401)]
	public Task<IActionResult> Refresh(
		[FromRoute] string id,
		[FromQuery] Guid? refreshId,
		CancellationToken token) => Box(async () =>
	{
		var pid = this.GetProfileId();
		if (!pid.HasValue) return Boxed.Unauthorized("User is not authenticated.");

		if (!Guid.TryParse(id, out var mid))
			return Boxed.Bad("Manga ID is not a valid GUID.");

		Response.Headers.CacheControl = "no-store";
		var (result, continuation) = await _refreshes.Wait(pid.Value, mid, refreshId, token);
		if (result is not null) return result;

		Response.Headers.Location = $"?refreshId={continuation}";
		return new Boxed(StatusCodes.Status307TemporaryRedirect);
	});

	/// <summary>
	/// Loads a manga from it's source
	/// </summary>
	/// <param name="request">The request to load a manga</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The manga or the error</returns>
	[HttpPost, Route("manga/load")]
	[ProducesBox<MangaBoxType<MbManga>>, ProducesError(400), ProducesError(404), ProducesError(401)]
	public Task<IActionResult> Load([FromBody] LoadRequest request, CancellationToken token) => Box(async () =>
	{
		var pid = this.GetProfileId();
		if (!pid.HasValue) return Boxed.Unauthorized("User is not authenticated.");

		return await _loader.Load(this.GetProfileId(), request.Url, request.Force, token);
	});

	/// <summary>
	/// Bulk loads manga from their sources
	/// </summary>
	/// <param name="urls">The URLs of the manga to load</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The results of the bulk load operation</returns>
	[HttpPost, Route("manga/load/bulk")]
	[ProducesArray<BulkImportResult>, ProducesError(400), ProducesError(404), ProducesError(401)]
	public Task<IActionResult> LoadBulk([FromBody] string[] urls, CancellationToken token) => Box(async () =>
	{
		var pid = this.GetProfileId();
		if (!pid.HasValue || !this.IsAdmin()) 
			return Boxed.Unauthorized("User is not authenticated.");

		return await _bulk.Import(pid.Value, token, urls);
	});

	/// <summary>
	/// Imports a manga from the given request
	/// </summary>
	/// <param name="request">The request to import a manga</param>
	/// <returns>The manga or the error</returns>
	[HttpPost, Route("manga/import")]
	[ProducesBox<MangaBoxType<MbManga>>, ProducesError(400), ProducesError(404), ProducesError(401)]
	public Task<IActionResult> Import([FromBody] ImportRequest request) => Box(async () =>
	{
		if (!this.IsAdmin())
			return Boxed.NotFound(nameof(MbProfile));

		return await _loader.Load(request.Manga, request.SourceId, request.ProfileId, null);
	});

	/// <summary>
	/// Favourites the given manga
	/// </summary>
	/// <param name="id">The ID of the manga to favorite</param>
	/// <returns>The manga progress</returns>
	[HttpGet, Route("manga/{id}/favorite")]
	[ProducesBox<MangaBoxType<MbMangaProgress>>, ProducesError(400), ProducesError(401)]
	public Task<IActionResult> Favorite([FromRoute] string id) => Box(async () =>
	{
		if (!Guid.TryParse(id, out var mid))
			return Boxed.Bad("Manga ID is not a valid GUID.");

		var profileId = this.GetProfileId();
		if (!profileId.HasValue)
			return Boxed.Unauthorized("You need to be logged in to favorite manga.");

		var progress = await _db.MangaProgress.Favourite(profileId.Value, mid, true);
		return Boxed.Ok(progress);
	});

	/// <summary>
	/// Unfavourites the given manga
	/// </summary>
	/// <param name="id">The ID of the manga to unfavorite</param>
	/// <returns>The manga progress</returns>
	[HttpDelete, Route("manga/{id}/favorite")]
	[ProducesBox<MangaBoxType<MbMangaProgress>>, ProducesError(400), ProducesError(401)]
	public Task<IActionResult> Unfavorite([FromRoute] string id) => Box(async () =>
	{
		if (!Guid.TryParse(id, out var mid))
			return Boxed.Bad("Manga ID is not a valid GUID.");

		var profileId = this.GetProfileId();
		if (!profileId.HasValue)
			return Boxed.Unauthorized("You need to be logged in to favorite manga.");

		var progress = await _db.MangaProgress.Favourite(profileId.Value, mid, false);
		return Boxed.Ok(progress);
	});

	/// <summary>
	/// Refreshes all of the chapter pages of the given manga
	/// </summary>
	/// <param name="id">The ID of the manga</param>
	/// <param name="token">The cancellation token</param>
	/// <returns>The chapters or the error</returns>
	[HttpGet, Route("manga/{id}/chapters/refresh")]
	[ProducesBox<MangaVolumes>, ProducesError(400)]
	public Task<IActionResult> RefreshAllChapters([FromRoute] string id, CancellationToken token) => Box(async () =>
	{
		if (!Guid.TryParse(id, out var mid))
			return Boxed.Bad("Manga ID is not a valid GUID.");

		if (!this.IsAdmin())
			return Boxed.Unauthorized("You cannot perform this action");

		var opts = new ParallelOptions
		{
			MaxDegreeOfParallelism = 5,
			CancellationToken = token
		};
		var chapters = await _db.Chapter.ByManga(mid);
		if (chapters.Length == 0)
			return Boxed.NotFound("No chapters found");

		int progress = 0;
		await Parallel.ForEachAsync(chapters, opts, async (c, t) =>
		{
			Logger.LogInformation("Force reloading chapter: {Id}", c.Id);
			await _loader.Pages(c.Id, true, t);
			Interlocked.Increment(ref progress);
			Logger.LogInformation("Reload complete for: {Id}. Progress: {Progress}/{Total} ({Percent})", 
				c.Id, progress, chapters.Length, (double)progress / chapters.Length * 100);
		});

		return await _volume.Get(new()
		{
			MangaId = mid,
			Order = ChapterOrderBy.Ordinal,
			Asc = true,
		}, this.GetProfileId());
	});

	/// <summary>
	/// Relates one manga with another
	/// </summary>
	/// <param name="first">The ID of the first manga</param>
	/// <param name="second">The ID of the second manga</param>
	/// <returns>The manga</returns>
	[HttpGet, Route("manga/{first}/relate/{second}")]
	[ProducesBox<MangaBoxType<MbManga>>, ProducesError(400), ProducesError(401)]
	public Task<IActionResult> RelateManga(
		[FromRoute] string first,
		[FromRoute] string second) => Box(async () =>
	{
		if (!Guid.TryParse(first, out var fid) ||
			!Guid.TryParse(second, out var sid))
			return Boxed.Bad("Manga ID is not a valid GUID.");

		if (!this.IsAdmin())
			return Boxed.Unauthorized("You cannot perform this action");

		return await _relating.Relate(fid, sid);
	});

	/// <summary>
	/// Relates one manga with another
	/// </summary>
	/// <param name="first">The ID of the first manga</param>
	/// <param name="second">The ID of the second manga</param>
	/// <returns>The manga</returns>
	[HttpDelete, Route("manga/{first}/relate/{second}")]
	[ProducesBox<MangaBoxType<MbManga>>, ProducesError(400), ProducesError(401)]
	public Task<IActionResult> UnrelateManga(
		[FromRoute] string first,
		[FromRoute] string second) => Box(async () =>
	{
		if (!Guid.TryParse(first, out var fid) ||
			!Guid.TryParse(second, out var sid))
			return Boxed.Bad("Manga ID is not a valid GUID.");

		if (!this.IsAdmin())
			return Boxed.Unauthorized("You cannot perform this action");

		return await _relating.Unrelate(fid, sid);
	});

	/// <summary>
	/// Recomputes the extension data for the given manga
	/// </summary>
	/// <param name="ids">The IDs of the manga to recompute</param>
	/// <param name="since">The number of days old the manga data should be to be updated</param>
	/// <returns>The updated records</returns>
	[HttpGet, Route("manga/recompute")]
	[ProducesArray<MbMangaExt[]>, ProducesError(400), ProducesError(401)]
	public Task<IActionResult> Recompute([FromQuery] Guid[]? ids = null, [FromQuery] double? since = null) => Box(async () =>
	{
		if (!this.IsAdmin())
			return Boxed.Unauthorized("You cannot perform this action");

		List<MbMangaExt> output = [];
		if (ids is not null && ids.Length > 0)
			output.AddRange(await _db.MangaExt.Update(ids));
		if (since.HasValue)
			output.AddRange(await _db.MangaExt.Update(since.Value));

		if ((ids is null || ids.Length == 0) && !since.HasValue)
			output.AddRange(await _db.MangaExt.MassUpdate());

		return Boxed.Ok(output.ToArray());
	});

	/// <summary>
	/// Sets the display title of the given manga
	/// </summary>
	/// <param name="request">The body of the request</param>
	/// <returns>The response</returns>
	[HttpPut, Route("manga/display-title")]
	[ProducesBox<MbMangaExt>, ProducesError(400), ProducesError(404), ProducesError(401)]
	public Task<IActionResult> Set([FromBody] SetDisplayRequest request) => Box(async () =>
	{
		if (!this.IsAdmin())
			return Boxed.Unauthorized("You cannot perform this action");

		var updated = await _db.MangaExt.SetDisplayTitle(request.MangaId, request.Title);
		return Boxed.Ok(updated);
	});

	/// <summary>
	/// The request body to load a manga
	/// </summary>
	/// <param name="Url">The url of the manga to load</param>
	/// <param name="Force">Whether to force the load even if the manga already exists</param>
	public record class LoadRequest(
		[property: JsonPropertyName("url")] string Url,
		[property: JsonPropertyName("force")] bool Force = false);

	/// <summary>
	/// The request to set the display title for the manga
	/// </summary>
	/// <param name="MangaId">The ID of the manga</param>
	/// <param name="Title">The display title to set</param>
	public record class SetDisplayRequest(
		[property: JsonPropertyName("mangaId")] Guid MangaId,
		[property: JsonPropertyName("display")] string? Title);
}
