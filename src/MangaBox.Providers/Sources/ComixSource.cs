using SkiaSharp;
using System.Text.Json.Nodes;

namespace MangaBox.Providers.Sources;

using Models.Types;
using Services.Imaging;
using Utilities.Comix;
using Utilities.Flare;

public interface IComixSource : IMangaUrlSource
{

}

internal class ComixSource(
	IComixHtmlService _api,
	ILogger<ComixSource> _logger,
	ComixCoverService? _covers = null) : BaseMangaSource<ComixSource>, IComixSource
{
	private const string COMIX_REMOVE_ORIGIN_HEADER = "comix-remove-origin";
	private const string COMIX_FALLBACK_HEADER = "comix-fallback";
	private const string COMIX_PROXY_WORKLOAD = "Comix";
	private const string COMIX_IMAGE_PROXY_WORKLOAD = "ComixImages";
	private const int CHAPTER_PAGE_RETRY_MAX = 3;
	private const int IMAGE_RETRY_MAX = 4;
	private const int IMAGE_RETRY_BASE_SECONDS = 5;
	private readonly SemaphoreSlim _imageRefreshLock = new(1, 1);
	private readonly Dictionary<string, (DateTime RefreshedAt, ImportPage[] Pages)> _imageRefreshes = new();

	private static readonly JsonSerializerOptions _options = new()
	{
		WriteIndented = true,
		AllowTrailingCommas = true,
	};

	public override string HomeUrl => ComixSite.ORIGIN;

	public override string Provider => "comix-to";

	public override string Name => "Comix";

	public override bool UseFlareImages => false;

	public override bool UseFlareImagesCover => false;

	public override bool UseProxiedImages => true;

	public Task<FlareHtmlDocument> GetHtml(string url, CancellationToken token)
	{
		return _api.GetHtml(ComixSite.CanonicalUrl(url), token);
    }

    public override async Task<DownloadResult> DownloadImage(
		IDownloadService downloader,
		string url,
		Dictionary<string, string>? headers,
		CancellationToken token)
	{
		url = ComixSite.CanonicalUrl(url);
		var requestHeaders = PrepareComixHeaders(headers, url);
		if (_covers is not null && _covers.CanDownload(url, headers))
			return await _covers.Download(url, requestHeaders, token);

		var fallbackEnabled = headers?.ContainsKey(COMIX_FALLBACK_HEADER) == true;
		var affinity = ImageProxyAffinity(headers, url);
		var requestUrl = url;
		var alternatives = new Queue<string>();
		var refreshed = false;
		var chapterUrl = headers?.GetValueOrDefault(IDownloadService.CHAPTER_URL_HEADER);
		var plainImage = IsPlainComixImageUrl(url);
		var canRefresh = plainImage &&
			Uri.TryCreate(chapterUrl, UriKind.Absolute, out var chapterUri) &&
			ComixSite.IsReader(chapterUri) &&
			chapterUri.AbsolutePath.StartsWith("/title/", StringComparison.Ordinal) &&
			int.TryParse(headers?.GetValueOrDefault("ordinal"), out var ordinal) && ordinal > 0;

		for (var attempt = 1; attempt <= IMAGE_RETRY_MAX; attempt++)
		{
			var result = await DownloadWithFallback(
				downloader,
				requestUrl,
				requestHeaders,
				fallbackEnabled,
				affinity,
				token);
			var status = result.Response?.StatusCode;
			// Cloudflare can block one proxy IP while the same plain image works
			// through the rest of the rotating pool. Fresh reader links do not fix it.
			var blockedProxy = plainImage && status == HttpStatusCode.Forbidden;
			var retryable = status is not null
				? blockedProxy || ShouldRetryImageResponse(status.Value) || (canRefresh && status == HttpStatusCode.NotFound)
				: !string.IsNullOrEmpty(result.Error);
			if (!retryable || attempt == IMAGE_RETRY_MAX)
				return result;

			var delay = RetryDelay(result.Response, attempt);
			_logger.LogWarning(
				"Comix image download failed ({Failure}) for {Url}; retrying in {DelaySeconds:F1} seconds ({Attempt}/{MaxAttempts})",
				status is not null ? ((int)status.Value).ToString(CultureInfo.InvariantCulture) : result.Error,
				requestUrl,
				delay.TotalSeconds,
				attempt,
				IMAGE_RETRY_MAX);
			result.Dispose();
			// Give a transient proxy/CDN failure one ordinary retry before making
			// image recovery depend on the browser. A 404 still refreshes immediately.
			if (canRefresh && !refreshed && !blockedProxy && (status == HttpStatusCode.NotFound || attempt > 1))
			{
				refreshed = true;
				try
				{
					var pages = await RefreshImagePages(chapterUrl!, token);
					var pageNumber = int.Parse(headers!["ordinal"], CultureInfo.InvariantCulture);
					if (pageNumber <= pages.Length && IsPlainComixImageUrl(pages[pageNumber - 1].Page))
					{
						var freshUri = new Uri(pages[pageNumber - 1].Page);
						var mirrors = pages.Where(x => IsPlainComixImageUrl(x.Page))
							.Select(x => new Uri(x.Page).GetLeftPart(UriPartial.Authority))
							.Distinct(StringComparer.OrdinalIgnoreCase)
							.Select(origin => origin + freshUri.PathAndQuery);
						alternatives = new Queue<string>(mirrors.Prepend(freshUri.AbsoluteUri)
							.Distinct(StringComparer.OrdinalIgnoreCase)
							.Where(candidate => !candidate.Equals(url, StringComparison.OrdinalIgnoreCase)));
					}
				}
				catch (OperationCanceledException) when (token.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					_logger.LogWarning(ex, "Could not refresh Comix image URLs for {ChapterUrl}", chapterUrl);
				}
			}
			if (alternatives.TryDequeue(out var alternative))
				requestUrl = alternative;
			await Task.Delay(delay, token);
		}

		throw new InvalidOperationException("Comix image retry loop exited unexpectedly.");
	}

	private async Task<ImportPage[]> RefreshImagePages(string chapterUrl, CancellationToken token)
	{
		await _imageRefreshLock.WaitAsync(token);
		try
		{
			var cutoff = DateTime.UtcNow.AddMinutes(-1);
			foreach (var expired in _imageRefreshes.Where(x => x.Value.RefreshedAt < cutoff).Select(x => x.Key).ToArray())
				_imageRefreshes.Remove(expired);
			if (_imageRefreshes.TryGetValue(chapterUrl, out var cached))
				return cached.Pages;

			var pages = await ChapterPages(chapterUrl, token);
			_imageRefreshes[chapterUrl] = (DateTime.UtcNow, pages);
			return pages;
		}
		finally
		{
			_imageRefreshLock.Release();
		}
	}

	internal static bool ShouldRetryImageResponse(HttpStatusCode status)
	{
		// The CDN also uses Cloudflare's 520-524 responses for temporary origin
		// failures. Retry server errors before putting an image into cooldown.
		return status == HttpStatusCode.TooManyRequests || (int)status is >= 500 and <= 599;
	}

	private static async Task<DownloadResult> DownloadWithFallback(
		IDownloadService downloader,
		string url,
		Dictionary<string, string> headers,
		bool fallbackEnabled,
		string affinity,
		CancellationToken token)
	{
		var result = await DownloadImageRequest(downloader, url, headers, affinity, token);
		if (result.Response?.StatusCode != HttpStatusCode.NotFound || !fallbackEnabled)
			return result;

		foreach (var fallbackUrl in ComixFallbackUrls(url))
		{
			result.Dispose();
			result = await DownloadImageRequest(downloader, fallbackUrl, headers, affinity, token);
			if (result.Response?.StatusCode != HttpStatusCode.NotFound)
				break;
		}

		return result;
	}

	private static Task<DownloadResult> DownloadImageRequest(
		IDownloadService downloader,
		string url,
		Dictionary<string, string> headers,
		string affinity,
		CancellationToken token)
	{
		if (downloader is not IProxiedHttpService proxy)
			return downloader.Download(url, headers, token);

		// Plain images can rotate freely. Keep blocked-IP health across CDN
		// domains without imposing the legacy reader's affinity batches.
		return IsPlainComixImageUrl(url)
			? proxy.DownloadRotating(COMIX_IMAGE_PROXY_WORKLOAD, url, headers, token)
			: proxy.DownloadAffinitized(COMIX_PROXY_WORKLOAD, affinity, url, headers, token);
	}

	private static string ImageProxyAffinity(Dictionary<string, string>? headers, string url)
	{
		if (headers?.GetValueOrDefault(IProxiedHttpService.AFFINITY_HEADER) is { Length: > 0 } affinity)
			return affinity;

		var fragmentIndex = url.IndexOf('#');
		var normalizedUrl = fragmentIndex >= 0 ? url[..fragmentIndex] : url;
		var encoded = TryParseEncodedComixImageUrl(normalizedUrl);
		return encoded is null
			? normalizedUrl
			: $"{encoded.Prefix}{encoded.Suffix}";
	}

	private static TimeSpan RetryDelay(HttpResponseMessage? response, int attempt)
	{
		var exponential = TimeSpan.FromSeconds(IMAGE_RETRY_BASE_SECONDS * Math.Pow(2, attempt - 1));
		var retryAfter = response?.Headers.RetryAfter;
		var requested = retryAfter?.Delta ??
			(retryAfter?.Date - DateTimeOffset.UtcNow);

		return requested.HasValue && requested.Value > exponential
			? requested.Value
			: exponential;
	}

	public override async Task<ImportPage[]> ChapterPages(string mangaId, string chapterId, CancellationToken token)
	{
		var url = $"{HomeUrl}/title/{mangaId}-mangatitle/{chapterId}-chapter-1";
		return await ChapterPages(url, token);
	}

	public async Task<ImportPage[]> ChapterPages(string url, CancellationToken token)
	{
		var doc = await GetHtml(url, token);
		if (doc is null)
		{
			_logger.LogWarning("Could not find page for {Url}", url);
			return [];
		}

		var pages = ParseChapterPages(doc, doc.FlareSolution.Url);
		await DebugLog(ParseChapterId(url), 0, doc, pages, token);
		return pages;
	}

	public static async Task DebugLog<T>(string id, int page, FlareHtmlDocument doc, T value, CancellationToken token)
	{
#if DEBUG
		const string DIR = "debug";
		if (!Directory.Exists(DIR))
			Directory.CreateDirectory(DIR);

		await File.WriteAllTextAsync($"{DIR}/debug-comix-{id}-{page}.html", doc.FlareSolution.Response, token);
		var result = JsonSerializer.Serialize(doc.FlareSolution, _options);
		await File.WriteAllTextAsync($"{DIR}/debug-comix-{id}-{page}.json", result, token);
		result = JsonSerializer.Serialize(value, _options);
		await File.WriteAllTextAsync($"{DIR}/debug-comix-{id}-{page}-data.json", result, token);
#endif
	}

	public override async Task<ImportManga?> Manga(string id, CancellationToken token)
	{
		var baseUrl = $"{HomeUrl}/title/{id}";
		var doc = await GetHtml(baseUrl, token);
		if (doc is null)
		{
			_logger.LogWarning("Failed to retrieve manga page for id: {MangaId}", id);
			return null;
		}

		var manga = ParseManga(doc, id, baseUrl);
		var pagination = ParseChapterPagination(doc);
		if (pagination is null || manga.Chapters.Count == 0)
			CheckVerification(doc);

		if (pagination is null)
		{
			_logger.LogWarning("Failed to parse manga page for id: {MangaId}", id);
			return null;
		}

		await DebugLog(id, 1, doc, manga, token);

		for (var page = 2; page <= pagination.TotalPages; page++)
		{
			var chapters = await FetchChapterPage(baseUrl, id, page, token);
			if (chapters is null)
			{
				_logger.LogError(
					"Aborting Comix import for manga {MangaId}; chapter page {Page} could not be loaded after {Attempts} attempts",
					id,
					page,
					CHAPTER_PAGE_RETRY_MAX);
				return null;
			}

			manga.Chapters.AddRange(chapters);
		}

		var fetchedChapterCount = manga.Chapters
			.Select(x => x.Id)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.Count();

		if (fetchedChapterCount < pagination.TotalItems)
		{
			_logger.LogError(
				"Aborting incomplete Comix import for manga {MangaId}; fetched {Fetched} of {Expected} chapter entries",
				id,
				fetchedChapterCount,
				pagination.TotalItems);
			return null;
		}

		manga.Chapters = [..manga.Chapters
			.DistinctBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
			.OrderBy(t => t.Number)];
		return manga;
	}

	private async Task<List<ImportChapter>?> FetchChapterPage(
		string baseUrl,
		string mangaId,
		int page,
		CancellationToken token)
	{
		var pageUrl = $"{baseUrl}?page={page}";

		for (var attempt = 1; attempt <= CHAPTER_PAGE_RETRY_MAX; attempt++)
		{
			try
			{
				var document = await GetHtml(pageUrl, token);
				var chapters = ParseChapters(document.DocumentNode);
				await DebugLog(mangaId, page, document, chapters, token);

				if (chapters.Count > 0)
					return chapters;

				CheckVerification(document);
				_logger.LogWarning(
					"Comix chapter page {Page} for manga {MangaId} contained no chapters (attempt {Attempt}/{MaxAttempts})",
					page,
					mangaId,
					attempt,
					CHAPTER_PAGE_RETRY_MAX);
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex) when (ex is not InvalidDataException &&
				ex is not HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests })
			{
				_logger.LogWarning(
					ex,
					"Failed to load Comix chapter page {Page} for manga {MangaId} (attempt {Attempt}/{MaxAttempts})",
					page,
					mangaId,
					attempt,
					CHAPTER_PAGE_RETRY_MAX);
			}

			if (attempt < CHAPTER_PAGE_RETRY_MAX)
				await Task.Delay(TimeSpan.FromSeconds(attempt), token);
		}

		return null;
	}

	private static void CheckVerification(HtmlDocument document)
	{
		var prompt = document.DocumentNode.SelectSingleNode(
			"//body//*[normalize-space(text())=\"Verify you're human\"]");
		if (prompt is not null)
			throw new InvalidDataException("Comix requires human verification before it will load the chapter list.");
	}

	public override (bool matches, string? part) MatchesProvider(string url)
	{
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !ComixSite.IsReader(uri) ||
			!uri.AbsolutePath.StartsWith("/title/", StringComparison.OrdinalIgnoreCase))
			return (false, null);

		var id = uri.AbsolutePath["/title/".Length..].Split('-', '/')[0];
		return id.Length == 0 ? (false, null) : (true, id);
	}

	public override async Task PostProcessDownload(DownloadResult result, string path, CancellationToken token)
	{
		if (result?.Response is null)
			return;

		var seed = HeaderValue(result.Response, ComixImageDecryptor.ENC_SEED_HEADER);
		var length = HeaderValue(result.Response, ComixImageDecryptor.ENC_LEN_HEADER);
		var algorithm = HeaderValue(result.Response, ComixImageDecryptor.ENC_ALGO_HEADER);

		if (string.IsNullOrWhiteSpace(seed) || string.IsNullOrWhiteSpace(length))
			return;

		await ComixImageDecryptor.DecryptFilePrefixAsync(path, seed, length, algorithm, token);
	}

	public override async Task<SKBitmap?> PostProcessing(DownloadResult result, SKBitmap? image, CancellationToken token)
	{
		if (image is null) return image;

		const string SCRAMBLE_SEED_HEADER = "X-Scramble-Seed";
		const string SCRAMBLE_GRID_HEADER = "X-Scramble-Grid";
		const string SCRAMBLE_ALGO_HEADER = "X-Scramble-Algo";
		const string SCRAMBLE_HASH_HEADER = "X-Scramble-Hash";
		if (result?.Response is null) return null;

		var encrypted = HeaderValue(result.Response, ComixImageDecryptor.ENC_SEED_HEADER) is not null &&
			HeaderValue(result.Response, ComixImageDecryptor.ENC_LEN_HEADER) is not null;
		var seed = HeaderValue(result.Response, SCRAMBLE_SEED_HEADER);
		var grid = HeaderValue(result.Response, SCRAMBLE_GRID_HEADER);
		var algorithm = HeaderValue(result.Response, SCRAMBLE_ALGO_HEADER);
		var hash = HeaderValue(result.Response, SCRAMBLE_HASH_HEADER);
		if (string.IsNullOrWhiteSpace(seed) || string.IsNullOrWhiteSpace(grid))
			return encrypted ? image : null;

		_logger.LogInformation("Unscrambling image with seed: {Seed}, grid: {Grid}, algorithm: {Algorithm}, hash: {Hash} >> {Url}", seed, grid, algorithm, hash, result.Response.RequestMessage?.RequestUri);

		return ImageUnscrambler.Unscramble(image, seed, grid, algorithm, hash);
	}

	private static string? HeaderValue(HttpResponseMessage response, string name)
	{
		return response.Headers.TryGetValues(name, out var values)
			? values.FirstOrDefault()
			: response.Content.Headers.TryGetValues(name, out values)
				? values.FirstOrDefault()
				: null;
	}

	#region Manga Page Parsing
	private ImportManga ParseManga(HtmlDocument doc, string requestedId, string baseUrl)
	{
		var root = doc.DocumentNode;
		var initialData = GetInitialData(root);
		var detail = GetQuery(initialData, "manga", "detail", requestedId);

		var title = Text(detail?["title"]) ??
			Clean(root.SelectSingleNode("//h1[contains(@class,'mpage__title')]")?.InnerText) ??
			string.Empty;

		var sourceId = Text(detail?["hid"]) ??
			Text(initialData?["manga"]?["hid"]) ??
			requestedId;

		var homePage = AbsoluteUrl(Text(detail?["url"]), HomeUrl) ?? baseUrl;
		var cover = Text(detail?["poster"]?["large"]) ??
			Text(detail?["poster"]?["medium"]) ??
			root.SelectSingleNode("//div[contains(@class,'poster')]//img")?.GetAttributeValue("src", string.Empty) ??
			string.Empty;

		var description = Text(detail?["synopsis"]) ??
			Clean(root.SelectSingleNode("//*[contains(@class,'mpage__desc')]")?.InnerText);

		var authors = Titles(detail?["authors"]);
		var artists = Titles(detail?["artists"]);
		var groups = GetQuery(initialData, "manga", "groups", requestedId)?
			.AsArray()
			.Select(x => Text(x?["name"]))
			.Where(x => !string.IsNullOrWhiteSpace(x))
			.Cast<string>()
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToArray() ?? [];

		var tags = BuildTags(detail);
		var attributes = BuildMangaAttributes(detail);

		var manga = new ImportManga
		{
			Title = title,
			Id = sourceId,
			Provider = Provider,
			HomePage = homePage,
			Cover = [AbsoluteUrl(cover, HomeUrl) ?? string.Empty],
			Description = description,
			AltDescriptions = [],
			AltTitles = Strings(detail?["altTitles"])
				.Append(title)
				.Where(x => !string.IsNullOrWhiteSpace(x))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToArray(),
			Authors = authors,
			Artists = artists,
			Uploaders = groups,
			Rating = ParseContentRating(Text(detail?["contentRating"])),
			Chapters = ParseChapters(root),
			Attributes = attributes,
			Tags = tags,
			Referer = Referer,
			SourceCreated = Date(detail?["createdAt"]),
			OrdinalVolumeReset = false
		};

		manga.Nsfw = manga.Rating is not null && manga.Rating != ContentRating.Safe;

		return manga;
	}

	private static JsonNode? GetInitialData(HtmlNode root)
	{
		var node = root.SelectSingleNode("//script[@id='initial-data']");
		var json = HtmlEntity.DeEntitize(node?.InnerText ?? string.Empty);

		return string.IsNullOrWhiteSpace(json)
			? null
			: JsonNode.Parse(json);
	}

	private static JsonNode? GetQuery(JsonNode? initialData, params string[] parts)
	{
		var queries = initialData?["queries"]?.AsObject();
		if (queries is null)
			return null;

		var key = JsonSerializer.Serialize(parts);
		return queries.TryGetPropertyValue(key, out var value) ? value : null;
	}

	private List<ImportChapter> ParseChapters(HtmlNode root)
	{
		return root
			.SelectNodes("//li[contains(@class,'mchap-item')]")
			?.Select(ParseChapter)
			.Where(x => x is not null)
			.Cast<ImportChapter>()
			.GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
			.Select(x => x.First())
			.OrderByDescending(x => x.Number)
			.ToList() ?? [];
	}

	private ImportChapter? ParseChapter(HtmlNode node, int index)
	{
		var primary = node.SelectSingleNode(".//a[contains(@class,'mchap-row__primary')]");
		var href = primary?.GetAttributeValue("href", null!);

		if (string.IsNullOrWhiteSpace(href))
			return null;

		var url = AbsoluteUrl(href, HomeUrl)!;
		var primaryText = NodeText(primary) ?? string.Empty;
		var chapterId = ParseChapterId(url);
		var number = ParseChapterNumber(primaryText, url) ?? 0d;
		var groupNode = node.SelectSingleNode(".//a[contains(@class,'mchap-row__group')]");
		var group = NodeText(groupNode);
		var groupUrl = AbsoluteUrl(groupNode?.GetAttributeValue("href", null!), HomeUrl);
		var likes = NodeText(node.SelectSingleNode(".//*[contains(@class,'mchap-row__likes')]"));
		var time = NodeText(node.SelectSingleNode(".//*[contains(@class,'mchap-row__time')]"));

		var attributes = new List<ImportAttribute>
		{
			new("source", ComixSite.DOMAIN),
			new("ordinal", index.ToString(CultureInfo.InvariantCulture))
		};

		Add(attributes, "chapterText", primaryText);
		Add(attributes, "group", group);
		Add(attributes, "groupUrl", groupUrl);
		Add(attributes, "likes", likes);
		Add(attributes, "time", time);

		return new ImportChapter
		{
			Title = primaryText,
			Url = url,
			Id = chapterId,
			Number = number,
			Volume = ParseVolume(primaryText, url),
			ExternalUrl = null,
			Language = "en",
			Attributes = attributes,
			LegacyId = int.TryParse(chapterId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var legacyId)
				? legacyId
				: null,
			Pages = []
		};
	}

	private static string[] BuildTags(JsonNode? detail)
	{
		// Match Comix's webtoon reader profile, including titles without format tags.
		var type = Text(detail?["type"]);
		string[] readerTags = type is "manhwa" or "manhua" ? ["Long Strip"] : [];

		return Titles(detail?["genres"])
			.Concat(Titles(detail?["demographics"]))
			.Concat(Titles(detail?["formats"]))
			.Concat(Titles(detail?["tags"]))
			.Concat(readerTags)
			.Where(x => !string.IsNullOrWhiteSpace(x))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToArray();
	}

	private static List<ImportAttribute> BuildMangaAttributes(JsonNode? detail)
	{
		var attributes = new List<ImportAttribute>();

		Add(attributes, "type", Text(detail?["type"]));
		Add(attributes, "status", Text(detail?["status"]));
		Add(attributes, "originalLanguage", Text(detail?["originalLanguage"]));
		Add(attributes, "latestChapter", Text(detail?["latestChapter"]));
		Add(attributes, "finalChapter", Text(detail?["finalChapter"]));
		Add(attributes, "finalVolume", Text(detail?["finalVolume"]));
		Add(attributes, "hasChapters", Text(detail?["hasChapters"]));
		Add(attributes, "chapterUpdatedAtFormatted", Text(detail?["chapterUpdatedAtFormatted"]));
		Add(attributes, "createdAtFormatted", Text(detail?["createdAtFormatted"]));
		Add(attributes, "updatedAtFormatted", Text(detail?["updatedAtFormatted"]));
		Add(attributes, "startDate", Text(detail?["startDate"]));
		Add(attributes, "endDate", Text(detail?["endDate"]));
		Add(attributes, "year", Text(detail?["year"]));
		Add(attributes, "rank", Text(detail?["rank"]));
		Add(attributes, "followsTotal", Text(detail?["followsTotal"]));
		Add(attributes, "ratedAvg", Text(detail?["ratedAvg"]));
		Add(attributes, "ratedCount", Text(detail?["ratedCount"]));
		Add(attributes, "contentRating", Text(detail?["contentRating"]));
		Add(attributes, "uploadUrl", Text(detail?["uploadUrl"]));
		Add(attributes, "editUrl", Text(detail?["editUrl"]));
		Add(attributes, "firstChapterUrl", Text(detail?["firstChapterUrl"]));
		Add(attributes, "latestChapterUrl", Text(detail?["latestChapterUrl"]));

		AddLinks(attributes, detail?["links"]);
		AddTagAttributes(attributes, "publisher", detail?["publishers"]);
		AddTagAttributes(attributes, "sourceEntry", detail?["sources"]);

		return attributes;
	}

	private static void AddLinks(List<ImportAttribute> attributes, JsonNode? links)
	{
		if (links is not JsonObject obj)
			return;

		foreach (var item in obj)
			Add(attributes, $"link:{item.Key}", Text(item.Value));
	}

	private static void AddTagAttributes(List<ImportAttribute> attributes, string prefix, JsonNode? values)
	{
		if (values is not JsonArray array)
			return;

		foreach (var item in array)
		{
			var id = Text(item?["id"]);
			var title = Text(item?["title"]);
			var slug = Text(item?["slug"]);

			if (!string.IsNullOrWhiteSpace(id))
				Add(attributes, $"{prefix}:id:{title ?? slug ?? id}", id);

			if (!string.IsNullOrWhiteSpace(slug))
				Add(attributes, $"{prefix}:slug:{title ?? id ?? slug}", slug);
		}
	}

	private static ContentRating? ParseContentRating(string? rating)
	{
		return rating?.Trim().ToLowerInvariant() switch
		{
			"safe" => ContentRating.Safe,
			"suggestive" => ContentRating.Suggestive,
			"erotica" => ContentRating.Erotica,
			"pornographic" => ContentRating.Pornographic,
			_ => null
		};
	}

	private static string ParseChapterId(string url)
	{
		var last = url.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? url;
		var match = Regex.Match(last, @"^(?<id>\d+)(?:-|$)", RegexOptions.IgnoreCase);

		return match.Success
			? match.Groups["id"].Value
			: last;
	}

	private static double? ParseChapterNumber(string text, string url)
	{
		var combined = $"{text} {url}";

		var match = Regex.Match(
			combined,
			@"(?:ch(?:apter)?\.?\s*|chapter-)(?<num>\d+(?:\.\d+)?)",
			RegexOptions.IgnoreCase);

		return match.Success &&
			double.TryParse(match.Groups["num"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
				? number
				: null;
	}

	private static double? ParseVolume(string text, string url)
	{
		var combined = $"{text} {url}";

		var match = Regex.Match(
			combined,
			@"(?:vol(?:ume)?\.?\s*|volume-)(?<num>\d+(?:\.\d+)?)",
			RegexOptions.IgnoreCase);

		return match.Success &&
			double.TryParse(match.Groups["num"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var volume)
				? volume
				: null;
	}

	private static string[] Titles(JsonNode? node)
	{
		return node is JsonArray array
			? array
				.Select(x => Text(x?["title"]) ?? Text(x?["name"]))
				.Where(x => !string.IsNullOrWhiteSpace(x))
				.Cast<string>()
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToArray()
			: [];
	}

	private static string[] Strings(JsonNode? node)
	{
		return node is JsonArray array
			? array
				.Select(Text)
				.Where(x => !string.IsNullOrWhiteSpace(x))
				.Cast<string>()
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToArray()
			: [];
	}

	private static int? Int(JsonNode? node)
	{
		var text = Text(node);

		return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
			? value
			: null;
	}

	private static DateTime? Date(JsonNode? node)
	{
		var text = Text(node);

		return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
			? value
			: null;
	}

	private static string? Text(JsonNode? node)
	{
		if (node is null)
			return null;

		var value = node.GetValueKind() switch
		{
			JsonValueKind.String => node.GetValue<string>(),
			JsonValueKind.Number => node.ToJsonString(),
			JsonValueKind.True => "true",
			JsonValueKind.False => "false",
			_ => null
		};

		return Clean(value);
	}

	private static string? Clean(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
			return null;

		return HtmlEntity.DeEntitize(value).Trim();
	}

	private static string? NodeText(HtmlNode? node)
	{
		if (node is null)
			return null;

		var parts = node
			.Descendants()
			.Where(x => x.NodeType == HtmlNodeType.Text)
			.Select(x => HtmlEntity.DeEntitize(x.InnerText).Trim())
			.Where(x => !string.IsNullOrWhiteSpace(x));

		return Clean(string.Join(" ", parts));
	}

	private static void Add(List<ImportAttribute> attributes, string name, string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
			return;

		attributes.Add(new ImportAttribute(name, value));
	}

	private static string? AbsoluteUrl(string? url, string baseUrl)
	{
		if (string.IsNullOrWhiteSpace(url))
			return null;

		if (url.StartsWithIc("http"))
			return ComixSite.CanonicalUrl(url);

		return $"{baseUrl.TrimEnd('/')}/{url.TrimStart('/')}";
	}

	private sealed record ComixChapterPagination(
		int Start,
		int End,
		int TotalItems,
		int PageSize,
		int TotalPages);

	private static ComixChapterPagination? ParseChapterPagination(HtmlDocument doc)
	{
		var text = Clean(doc.DocumentNode
			.SelectSingleNode("//span[contains(@class,'mchap-foot__hint')]")
			?.InnerText);

		if (string.IsNullOrWhiteSpace(text))
			return null;

		var match = Regex.Match(
			text,
			@"Showing\s+(?<start>\d+)\s+to\s+(?<end>\d+)\s+of\s+(?<total>\d+)\s+items",
			RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

		if (!match.Success)
			return null;

		var start = int.Parse(match.Groups["start"].Value, CultureInfo.InvariantCulture);
		var end = int.Parse(match.Groups["end"].Value, CultureInfo.InvariantCulture);
		var total = int.Parse(match.Groups["total"].Value, CultureInfo.InvariantCulture);
		var pageSize = Math.Max(1, end - start + 1);
		var totalPages = (int)Math.Ceiling(total / (double)pageSize);

		return new ComixChapterPagination(
			Start: start,
			End: end,
			TotalItems: total,
			PageSize: pageSize,
			TotalPages: totalPages);
	}
	#endregion

	#region Chapter Page Parsing
	private ImportPage[] ParseChapterPages(HtmlDocument doc, string chapterUrl)
	{
		var domPages = doc.DocumentNode
			.SelectNodes("//*[contains(concat(' ', normalize-space(@class), ' '), ' rpage-page ')][@data-page]")
			?.Select(x => ParseReaderPage(x, chapterUrl))
			.Where(x => x is not null)
			.Cast<ImportPage>()
			.ToArray() ?? [];

		// The reader DOM is authoritative. The document also contains unrelated manga
		// artwork (including cover thumbnails), so the broad parsers must only be used
		// when no reader pages were rendered at all.
		var candidates = domPages.Length > 0
			? domPages
			: ParseInitialDataPages(doc, chapterUrl);

		if (candidates.Length == 0)
			candidates = ParseEmbeddedImagePages(doc, chapterUrl);

		var pages = candidates
			.Where(x => !string.IsNullOrWhiteSpace(x.Page))
			.GroupBy(x => x.Page, StringComparer.OrdinalIgnoreCase)
			.Select(x => x
				.OrderBy(GetOrdinal)
				.ThenByDescending(p => p.Width.HasValue && p.Height.HasValue)
				.First())
			.OrderBy(GetOrdinal)
			.ThenBy(GetPageNumber)
			.ToArray();

		var expanded = ExpandLazyPatternPages(
			doc,
			ExpandLazyEncodedPages(doc, ExpandLazyNumericPages(doc, pages)));
		var expected = ParseReaderPageCount(doc);
		if (expected is > 0 &&
			!expanded.Select(GetOrdinal).Order().SequenceEqual(Enumerable.Range(1, expected.Value)))
		{
			throw new InvalidOperationException(
				$"Incomplete Comix chapter {chapterUrl}: parsed {expanded.Length} of {expected} reader pages.");
		}

		return expanded;
	}

	private ImportPage? ParseReaderPage(HtmlNode pageNode, string chapterUrl)
	{
		var ordinal = IntAttr(pageNode, "data-page");
		if (ordinal is null or <= 0)
			return null;

		var imageNode = pageNode.SelectSingleNode(".//img[contains(concat(' ', normalize-space(@class), ' '), ' rpage-page__img ')]");

		var pageUrl = BestImageUrl(
			[
				imageNode?.GetAttributeValue("src", null!),
				imageNode?.GetAttributeValue("data-src", null!),
				BestSrcSetUrl(imageNode?.GetAttributeValue("srcset", null!)),
				BestSrcSetUrl(imageNode?.GetAttributeValue("data-srcset", null!))
			],
			chapterUrl);

		var width = IntAttr(imageNode, "width");
		var height = IntAttr(imageNode, "height");

		if (width is null || height is null)
		{
			var dimensions = ParseAspectRatio(pageNode.GetAttributeValue("style", null!));
			width ??= dimensions.width;
			height ??= dimensions.height;
		}

		if (string.IsNullOrWhiteSpace(pageUrl))
		{
			pageUrl = GuessLazyPageUrl(pageNode, ordinal.Value, chapterUrl);
		}

		if (string.IsNullOrWhiteSpace(pageUrl))
			return null;

		var page = new ImportPage(pageUrl, width, height);
		page.Headers.Add(new("ordinal", ordinal.Value.ToString(CultureInfo.InvariantCulture)));
		ApplyComixImageRequestFlags(page, ordinal.Value, isV3: HasQueryParameter(page.Page, "v3"));
		return page;
	}

	private ImportPage[] ParseInitialDataPages(HtmlDocument doc, string chapterUrl)
	{
		var initialData = GetInitialData(doc.DocumentNode);
		if (initialData is null)
			return [];

		return EnumerateArrays(initialData)
			.Select(x => ParseJsonPageArray(x, chapterUrl))
			.Where(x => x.Length > 0)
			.OrderByDescending(x => x.Length)
			.FirstOrDefault() ?? [];
	}

	private static IEnumerable<JsonArray> EnumerateArrays(JsonNode node)
	{
		if (node is JsonArray array)
			yield return array;

		if (node is JsonObject obj)
		{
			foreach (var item in obj)
			{
				if (item.Value is null)
					continue;

				foreach (var childArray in EnumerateArrays(item.Value))
					yield return childArray;
			}
		}
		else if (node is JsonArray children)
		{
			foreach (var item in children)
			{
				if (item is null)
					continue;

				foreach (var childArray in EnumerateArrays(item))
					yield return childArray;
			}
		}
	}

	private static ImportPage[] ParseJsonPageArray(JsonArray array, string chapterUrl)
	{
		var pages = new List<ImportPage>();

		for (var i = 0; i < array.Count; i++)
		{
			var page = ParseJsonPage(array[i], i + 1, chapterUrl);
			if (page is not null)
				pages.Add(page);
		}

		var distinct = pages
			.Where(x => IsComixImageUrl(x.Page))
			.GroupBy(x => x.Page, StringComparer.OrdinalIgnoreCase)
			.Select(x => x.OrderBy(GetOrdinal).First())
			.OrderBy(GetOrdinal)
			.ToArray();

		return distinct.Length >= 2
			? distinct
			: [];
	}

	private static ImportPage? ParseJsonPage(JsonNode? node, int fallbackOrdinal, string chapterUrl)
	{
		if (node is null)
			return null;

		var imageUrl = FindImageUrl(node);
		if (string.IsNullOrWhiteSpace(imageUrl))
			return null;

		var pageUrl = AbsoluteUrl(UnescapeUrl(imageUrl), chapterUrl);
		if (string.IsNullOrWhiteSpace(pageUrl) || !IsImageUrl(pageUrl))
			return null;

		var ordinal = FindIntValue(node, "page", "pageNumber", "number", "order", "ordinal", "index") ?? fallbackOrdinal;
		var width = FindIntValue(node, "width", "w");
		var height = FindIntValue(node, "height", "h");
		var isV3 = FindIntValue(node, "s") == 1 || HasQueryParameter(pageUrl, "v3");

		var page = new ImportPage(pageUrl, width, height);
		page.Headers.Add(new("ordinal", ordinal.ToString(CultureInfo.InvariantCulture)));
		ApplyComixImageRequestFlags(page, ordinal, isV3);
		return page;
	}

	private static string? FindImageUrl(JsonNode node)
	{
		if (node is JsonValue)
		{
			var value = Text(node);
			return IsImageUrl(value) ? value : null;
		}

		if (node is JsonObject obj)
		{
			foreach (var key in new[] { "url", "src", "source", "image", "imageUrl", "page", "file", "filename" })
			{
				if (obj.TryGetPropertyValue(key, out var value) && value is not null)
				{
					var image = FindImageUrl(value);
					if (!string.IsNullOrWhiteSpace(image))
						return image;
				}
			}

			foreach (var item in obj)
			{
				if (item.Value is null)
					continue;

				var image = FindImageUrl(item.Value);
				if (!string.IsNullOrWhiteSpace(image))
					return image;
			}
		}
		else if (node is JsonArray array)
		{
			foreach (var item in array)
			{
				if (item is null)
					continue;

				var image = FindImageUrl(item);
				if (!string.IsNullOrWhiteSpace(image))
					return image;
			}
		}

		return null;
	}

	private static int? FindIntValue(JsonNode node, params string[] names)
	{
		if (node is JsonObject obj)
		{
			foreach (var name in names)
			{
				if (obj.TryGetPropertyValue(name, out var value))
				{
					var number = Int(value);
					if (number is not null)
						return number;
				}
			}

			foreach (var item in obj)
			{
				if (item.Value is null)
					continue;

				var number = FindIntValue(item.Value, names);
				if (number is not null)
					return number;
			}
		}

		return null;
	}

	private static ImportPage[] ParseEmbeddedImagePages(HtmlDocument doc, string chapterUrl)
	{
		var html = doc.DocumentNode.InnerHtml;
		if (string.IsNullOrWhiteSpace(html))
			return [];

		var matches = Regex.Matches(
			html,
			@"(?<url>https?:\\?/\\?/(?:\\.|[^'""<>\s])+?\.(?:avif|webp|jpe?g|png)(?:\?(?:\\.|[^'""<>\s])*)?)",
			RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

		var urls = matches
			.Select(x => AbsoluteUrl(UnescapeUrl(x.Groups["url"].Value), chapterUrl))
			.Where(x => !string.IsNullOrWhiteSpace(x) && IsComixImageUrl(x))
			.Cast<string>()
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.GroupBy(ImageSeriesKey, StringComparer.OrdinalIgnoreCase)
			.OrderByDescending(x => x.Count())
			.FirstOrDefault();

		if (urls is null || urls.Count() < 2)
			return [];

		var index = 1;
		return [..urls
			.Select(x =>
			{
				var page = new ImportPage(x);
				page.Headers.Add(new("ordinal", (GetPageNumber(page) ?? index++).ToString(CultureInfo.InvariantCulture)));
				ApplyComixImageRequestFlags(page, GetOrdinal(page), isV3: HasQueryParameter(page.Page, "v3"));
				return page;
			})];
	}

	private static string UnescapeUrl(string url)
	{
		return url
			.Replace("\\/", "/", StringComparison.Ordinal)
			.Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase);
	}

	private static string? BestImageUrl(IEnumerable<string?> urls, string baseUrl)
	{
		foreach (var url in urls)
		{
			if (IsUnsupportedImageSource(url))
				continue;

			var absoluteUrl = AbsoluteUrl(UnescapeUrl(url!), baseUrl);
			if (IsImageUrl(absoluteUrl))
				return absoluteUrl;
		}

		return null;
	}

	private static bool IsUnsupportedImageSource(string? url)
	{
		if (string.IsNullOrWhiteSpace(url))
			return true;

		return url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) ||
			url.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
	}

	private static bool IsImageUrl(string? url)
	{
		if (string.IsNullOrWhiteSpace(url))
			return false;

		if (IsComixImageUrl(url))
			return true;

		return Regex.IsMatch(
			url,
			@"\.(?:avif|webp|jpe?g|png)(?:[?#].*)?$",
			RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
	}

	private static bool IsComixImageUrl(string? url)
	{
		return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
			(IsPlainComixImageUrl(url) ||
				Regex.IsMatch(uri.Host, @"(^|\.)wowpic\d+\.store$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
				Regex.IsMatch(uri.AbsolutePath, @"/i\d+/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
	}

	private static bool IsPlainComixImageUrl(string? url)
	{
		// The current reader rotates CDN domains and serves extensionless, unencrypted
		// images under /hi/. Recognize the path instead of maintaining a host list.
		return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
			uri.Scheme is "https" or "http" &&
			Regex.IsMatch(uri.AbsolutePath, @"^/hi/[A-Za-z0-9_-]{16,}$", RegexOptions.CultureInvariant);
	}

	private static string ImageSeriesKey(string url)
	{
		var numeric = TryParseNumericImageUrl(url);
		if (numeric is not null)
			return $"{numeric.Prefix}|{numeric.Extension}";

		if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
		{
			var path = uri.AbsolutePath;
			var slash = path.LastIndexOf('/');
			var directory = slash >= 0 ? path[..slash] : path;
			var extension = Path.GetExtension(path);
			return $"{uri.Host}|{directory}|{extension}";
		}

		var lastSlash = url.LastIndexOf('/');
		return lastSlash >= 0 ? url[..lastSlash] : url;
	}

	private static ImportPage[] ExpandLazyNumericPages(HtmlDocument doc, ImportPage[] pages)
	{
		var pageCount = ParseReaderPageCount(doc);
		if (pageCount is null || pageCount <= pages.Length)
			return pages;

		var known = pages
			.Select(x => (Page: x, Numeric: TryParseNumericImageUrl(x.Page)))
			.Where(x => x.Numeric is not null)
			.Select(x => (x.Page, Numeric: x.Numeric!))
			.GroupBy(x => $"{x.Numeric.Prefix}|{x.Numeric.Extension}|{x.Numeric.Query}", StringComparer.OrdinalIgnoreCase)
			.OrderByDescending(x => x.Count())
			.FirstOrDefault();

		if (known is null || !known.Any())
			return pages;

		var template = known
			.OrderBy(x => x.Numeric.PageNumber)
			.First()
			.Numeric;

		var output = pages
			.GroupBy(x => GetOrdinal(x))
			.ToDictionary(x => x.Key, x => x.First());

		for (var pageNumber = 1; pageNumber <= pageCount; pageNumber++)
		{
			if (output.ContainsKey(pageNumber))
				continue;

			var padded = template.Padding > 0
				? pageNumber.ToString($"D{template.Padding}", CultureInfo.InvariantCulture)
				: pageNumber.ToString(CultureInfo.InvariantCulture);

			var page = new ImportPage($"{template.Prefix}{padded}{template.Extension}{template.Query}");
			page.Headers.Add(new("ordinal", pageNumber.ToString(CultureInfo.InvariantCulture)));
			ApplyComixImageRequestFlags(page, pageNumber, isV3: HasQueryParameter(page.Page, "v3"));
			output[pageNumber] = page;
		}

		return [..output
			.OrderBy(x => x.Key)
			.Select(x => x.Value)];
	}

	private static ImportPage[] ExpandLazyEncodedPages(HtmlDocument doc, ImportPage[] pages)
	{
		var pageCount = ParseReaderPageCount(doc);
		if (pageCount is null || pageCount <= pages.Length)
			return pages;

		var template = ComixImageUrlTemplate.Find(pages
			.Where(x => IsComixImageUrl(x.Page))
			.Select(x => (Url: x.Page, Ordinal: GetOrdinal(x))), pageCount.Value);
		if (template is null)
			return pages;

		var output = pages
			.GroupBy(x => GetOrdinal(x))
			.ToDictionary(x => x.Key, x => x.First());

		for (var pageNumber = 1; pageNumber <= pageCount; pageNumber++)
		{
			if (output.ContainsKey(pageNumber))
				continue;

			var node = doc.DocumentNode.SelectSingleNode($"//*[@data-page='{pageNumber}']");
			var dimensions = ParseAspectRatio(node?.GetAttributeValue("style", null!));
			var page = new ImportPage(template.PageUrl(pageNumber), dimensions.width, dimensions.height);
			page.Headers.Add(new("ordinal", pageNumber.ToString(CultureInfo.InvariantCulture)));
			ApplyComixImageRequestFlags(page, pageNumber, isV3: HasQueryParameter(page.Page, "v3"));
			output[pageNumber] = page;
		}

		return [..output
			.OrderBy(x => x.Key)
			.Select(x => x.Value)];
	}

	private static ImportPage[] ExpandLazyPatternPages(HtmlDocument doc, ImportPage[] pages)
	{
		var pageCount = ParseReaderPageCount(doc);
		if (pageCount is null || pageCount <= pages.Length)
			return pages;

		var sequence = TryFindEncodedPageSequence(pages);
		if (sequence is null)
			return pages;

		var output = pages
			.GroupBy(GetOrdinal)
			.ToDictionary(x => x.Key, x => x.First());

		for (var pageNumber = 1; pageNumber <= pageCount; pageNumber++)
		{
			if (output.ContainsKey(pageNumber))
				continue;

			var characterIndex = sequence.Offset + (sequence.Step * pageNumber);
			if (characterIndex < 0 || characterIndex >= ComixUrlAlphabet.Length)
				continue;

			var url = sequence.Template.ToCharArray();
			url[sequence.CharacterPosition] = ComixUrlAlphabet[characterIndex];

			var page = new ImportPage(new string(url));
			page.Headers.Add(new("ordinal", pageNumber.ToString(CultureInfo.InvariantCulture)));
			ApplyComixImageRequestFlags(page, pageNumber, sequence.IsV3);
			output[pageNumber] = page;
		}

		return [..output
			.Where(x => x.Key <= pageCount)
			.OrderBy(x => x.Key)
			.Select(x => x.Value)];
	}

	private const string ComixUrlAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

	private sealed record EncodedPageSequence(
		string Template,
		int CharacterPosition,
		int Step,
		int Offset,
		bool IsV3);

	private static EncodedPageSequence? TryFindEncodedPageSequence(ImportPage[] pages)
	{
		var known = pages
			.Where(x => IsComixImageUrl(x.Page))
			.Select(x =>
			{
				var uri = new Uri(x.Page);
				return (
					Ordinal: GetOrdinal(x),
					Url: uri.GetLeftPart(UriPartial.Path),
					IsV3: HasQueryParameter(x.Page, "v3"));
			})
			.Where(x => x.Ordinal is > 0 and < int.MaxValue)
			.GroupBy(x => x.Ordinal)
			.Select(x => x.First())
			.OrderBy(x => x.Ordinal)
			.ToArray();

		if (known.Length < 3 || known.Any(x => x.Url.Length != known[0].Url.Length))
			return null;

		var template = known[0].Url;
		var varyingPositions = Enumerable.Range(0, template.Length)
			.Where(position => known.Skip(1).Any(x => x.Url[position] != template[position]))
			.ToArray();

		// Current Comix reader URLs encode the page number in one base64url character.
		// Only extrapolate when every known page proves one consistent linear sequence.
		if (varyingPositions.Length != 1)
			return null;

		var position = varyingPositions[0];
		var firstCharacterIndex = ComixUrlAlphabet.IndexOf(template[position], StringComparison.Ordinal);
		var comparison = known
			.Skip(1)
			.Select(x => (Page: x, CharacterIndex: ComixUrlAlphabet.IndexOf(x.Url[position], StringComparison.Ordinal)))
			.FirstOrDefault(x => x.CharacterIndex >= 0 && x.CharacterIndex != firstCharacterIndex);

		if (firstCharacterIndex < 0 || comparison.Page.Url is null)
			return null;

		var ordinalDelta = comparison.Page.Ordinal - known[0].Ordinal;
		var characterDelta = comparison.CharacterIndex - firstCharacterIndex;
		if (ordinalDelta == 0 || characterDelta % ordinalDelta != 0)
			return null;

		var step = characterDelta / ordinalDelta;
		if (step == 0)
			return null;

		var offset = firstCharacterIndex - (step * known[0].Ordinal);
		if (known.Any(x =>
		{
			var actual = ComixUrlAlphabet.IndexOf(x.Url[position], StringComparison.Ordinal);
			return actual < 0 || actual != offset + (step * x.Ordinal);
		}))
		{
			return null;
		}

		return new EncodedPageSequence(
			Template: template,
			CharacterPosition: position,
			Step: step,
			Offset: offset,
			IsV3: known.Any(x => x.IsV3));
	}

	private sealed record EncodedComixImageUrl(
		string Prefix,
		string Token,
		string Suffix);

	private static EncodedComixImageUrl? TryParseEncodedComixImageUrl(string url)
	{
		if (!IsComixImageUrl(url))
			return null;

		var queryIndex = url.IndexOf('?');
		var cleanUrl = queryIndex >= 0 ? url[..queryIndex] : url;
		var match = Regex.Match(
			cleanUrl,
			@"^(?<prefix>.*?y4)(?<token>[A-Za-z0-9_-]{2})(?<suffix>S5.+)$",
			RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

		if (!match.Success)
			return null;

		return new EncodedComixImageUrl(
			Prefix: match.Groups["prefix"].Value,
			Token: match.Groups["token"].Value,
			Suffix: match.Groups["suffix"].Value);
	}

	private static void ApplyComixImageRequestFlags(ImportPage page, int ordinal, bool isV3)
	{
		if (!IsComixImageUrl(page.Page) || IsPlainComixImageUrl(page.Page))
			return;

		page.Headers.Add(new(COMIX_FALLBACK_HEADER, "1"));

		if (isV3)
		{
			page.Page = AddQueryFlag(page.Page, "v3");
			page.Headers.Add(new(COMIX_REMOVE_ORIGIN_HEADER, "1"));
			return;
		}

		if (ordinal % 4 != 0)
			return;

		page.Headers.Add(new("Origin", ComixSite.ORIGIN));
		if (!page.Page.Contains('#'))
			page.Page += "#scrambled";
	}

	private static bool HasQueryParameter(string url, string name)
	{
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
			return false;

		var query = uri.Query.TrimStart('?');
		if (string.IsNullOrWhiteSpace(query))
			return false;

		return query
			.Split('&', StringSplitOptions.RemoveEmptyEntries)
			.Select(x => Uri.UnescapeDataString(x.Split('=', 2)[0]))
			.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
	}

	private static string AddQueryFlag(string url, string name)
	{
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || HasQueryParameter(url, name))
			return url;

		var builder = new UriBuilder(uri);
		var query = builder.Query.TrimStart('?');
		builder.Query = string.IsNullOrWhiteSpace(query)
			? name
			: $"{query}&{name}";
		return builder.Uri.ToString();
	}

	private static Dictionary<string, string> PrepareComixHeaders(Dictionary<string, string>? headers, string url)
	{
		var output = new Dictionary<string, string>(headers ?? [], StringComparer.InvariantCultureIgnoreCase);
		foreach (var key in new[] { "Origin", "Referer" })
		{
			if (output.TryGetValue(key, out var value))
				output[key] = ComixSite.CanonicalUrl(value);
		}
		output.TryAdd("Referer", ComixSite.ORIGIN);
		output.TryAdd("User-Agent", PolyfillExtensions.USER_AGENT);
		foreach (var (key, value) in PolyfillExtensions.HEADERS_FOR_REFERS)
			output.TryAdd(key, value);

		if (output.Remove(COMIX_REMOVE_ORIGIN_HEADER) || IsPlainComixImageUrl(url))
			output.Remove("Origin");

		// Match the reader's referrerpolicy="no-referrer" for the new CDN.
		if (IsPlainComixImageUrl(url))
			output.Remove("Referer");

		output.Remove(COMIX_FALLBACK_HEADER);
		output.Remove(IProxiedHttpService.AFFINITY_HEADER);
		output.Remove(IDownloadService.CHAPTER_URL_HEADER);
		return output;
	}

	private static IEnumerable<string> ComixFallbackUrls(string url)
	{
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
			!IsComixImageUrl(url) ||
			!Regex.IsMatch(uri.AbsolutePath, @"/(?:i5|s?i+)/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
			yield break;

		foreach (var path in new[] { "/i5/", "/si/", "/i/", "/sii/", "/ii/" })
		{
			var fallback = Regex.Replace(uri.AbsolutePath, @"/(?:i5|s?i+)/", path, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
			if (string.Equals(fallback, uri.AbsolutePath, StringComparison.OrdinalIgnoreCase))
				continue;

			yield return new UriBuilder(uri)
			{
				Path = fallback
			}.Uri.ToString();
		}
	}

	private static int? ParseReaderPageCount(HtmlDocument doc)
	{
		var progressCount = doc.DocumentNode
			.SelectNodes("//*[contains(concat(' ', normalize-space(@class), ' '), ' rpage-progress__seg ')]")
			?.Select(x =>
				ParsePageNumber(x.GetAttributeValue("title", null!)) ??
				ParsePageNumber(x.GetAttributeValue("aria-label", null!)))
			.Where(x => x is not null)
			.Cast<int>()
			.DefaultIfEmpty(0)
			.Max();

		var slideCount = doc.DocumentNode
			.SelectNodes("//*[contains(concat(' ', normalize-space(@class), ' '), ' rpage-slide ')]")
			?.Count;

		var count = progressCount is > 0
			? progressCount.Value
			: slideCount ?? 0;

		return count switch
		{
			> 0 => count,
			_ => null
		};
	}

	private static int? ParsePageNumber(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
			return null;

		var match = Regex.Match(
			value,
			@"\bpage\s+(?<page>\d+)\b",
			RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

		return match.Success &&
			int.TryParse(match.Groups["page"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var page)
				? page
				: null;
	}

	private static string? GuessLazyPageUrl(HtmlNode pageNode, int pageNumber, string chapterUrl)
	{
		var root = pageNode.OwnerDocument.DocumentNode;

		var knownImageUrls = root
			.SelectNodes("//*[contains(concat(' ', normalize-space(@class), ' '), ' rpage-page ')][@data-page]//img[@src]")
			?.Select(x => x.GetAttributeValue("src", null!))
			.Where(x => !string.IsNullOrWhiteSpace(x))
			.Select(x => AbsoluteUrl(x, chapterUrl))
			.Where(x => !string.IsNullOrWhiteSpace(x))
			.Cast<string>()
			.ToArray() ?? [];

		if (knownImageUrls.Length == 0)
			return null;

		var first = knownImageUrls
			.Select(x => TryParseNumericImageUrl(x))
			.Where(x => x is not null)
			.Cast<NumericImageUrl>()
			.OrderBy(x => x.PageNumber)
			.FirstOrDefault();

		if (first is null)
			return null;

		var padded = first.Padding > 0
			? pageNumber.ToString($"D{first.Padding}", CultureInfo.InvariantCulture)
			: pageNumber.ToString(CultureInfo.InvariantCulture);

		return $"{first.Prefix}{padded}{first.Extension}{first.Query}";
	}

	private sealed record NumericImageUrl(
		string Prefix,
		int PageNumber,
		int Padding,
		string Extension,
		string Query);

	private static NumericImageUrl? TryParseNumericImageUrl(string url)
	{
		var match = Regex.Match(
			url,
			@"^(?<prefix>.*\/)(?<page>\d+)(?<ext>\.(?:avif|webp|jpe?g|png))(?<query>\?.*)?$",
			RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

		if (!match.Success)
			return null;

		var pageText = match.Groups["page"].Value;

		if (!int.TryParse(pageText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pageNumber))
			return null;

		var padding = pageText.StartsWith('0') ? pageText.Length : 0;

		return new NumericImageUrl(
			Prefix: match.Groups["prefix"].Value,
			PageNumber: pageNumber,
			Padding: padding,
			Extension: match.Groups["ext"].Value,
			Query: match.Groups["query"].Success ? match.Groups["query"].Value : string.Empty);
	}

	private static int? GetPageNumber(ImportPage page)
	{
		return TryParseNumericImageUrl(page.Page)?.PageNumber;
	}

	private static (int? width, int? height) ParseAspectRatio(string? style)
	{
		if (string.IsNullOrWhiteSpace(style))
			return (null, null);

		var match = Regex.Match(
			style,
			@"aspect-ratio\s*:\s*(?<width>\d+)\s*/\s*(?<height>\d+)",
			RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

		if (!match.Success)
			return (null, null);

		var width = int.TryParse(match.Groups["width"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w)
			? w
			: (int?)null;

		var height = int.TryParse(match.Groups["height"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
			? h
			: (int?)null;

		return (width, height);
	}

	private static int GetOrdinal(ImportPage page)
	{
		var ordinal = page.Headers
			.FirstOrDefault(x => string.Equals(x.Name, "ordinal", StringComparison.OrdinalIgnoreCase))
			?.Value;

		return int.TryParse(ordinal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
			? value
			: int.MaxValue;
	}

	private static int? IntAttr(HtmlNode? node, string attribute)
	{
		if (node is null)
			return null;

		var value = node.GetAttributeValue(attribute, null!);

		return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
			? result
			: null;
	}

	private static string? BestSrcSetUrl(string? srcset)
	{
		if (string.IsNullOrWhiteSpace(srcset))
			return null;

		return srcset
			.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Select(x => x.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			.Where(x => x.Length > 0)
			.Select(x => new
			{
				Url = x[0],
				Width = x.Length > 1 &&
					x[1].EndsWith("w", StringComparison.OrdinalIgnoreCase) &&
					int.TryParse(x[1][..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
						? width
						: 0
			})
			.OrderByDescending(x => x.Width)
			.Select(x => x.Url)
			.FirstOrDefault();
	}
	#endregion
}
