using MangaBox.Models.Composites.Import;
using MangaBox.Providers.Sources;
using MangaBox.Services.Imaging;
using SkiaSharp;

namespace MangaBox.Cli.Verbs.Tests;

/// <summary>Read-only live checks for the reported Comix webtoon and the working manga control.</summary>
internal static class ComixSeriesHarness
{
	/// <summary>Loads both series and verifies sample images through the production download path.</summary>
	/// <param name="source">The configured Comix provider.</param>
	/// <param name="proxies">The rotating proxy pool used for image downloads.</param>
	/// <param name="logger">The diagnostic logger.</param>
	/// <param name="token">The cancellation token for requests and retries.</param>
	/// <returns>A task that completes when every live check passes.</returns>
	public static async Task Run(
		IComixSource source,
		IProxiedHttpService proxies,
		ILogger logger,
		CancellationToken token)
	{
		var webtoon = await source.Manga("53q1m", token)
			?? throw new InvalidDataException("The reported webtoon did not load.");
		if (webtoon.Chapters.Count < 222 || !webtoon.Tags.Contains("Long Strip"))
			throw new InvalidDataException("The webtoon is missing releases or its Long Strip tag.");
		LogSeries(webtoon, logger);
		await CheckChapter(source, proxies, webtoon.Chapters.Single(x => x.Id == "11884535"),
			113, [1, 2, 3, 4, 10, 99, 100, 113], logger, token);
		await CheckChapter(source, proxies, webtoon.Chapters.Single(x => x.Id == "11884625"),
			99, [4, 10, 99], logger, token);

		var manga = await source.Manga("xkrjm", token)
			?? throw new InvalidDataException("The working manga control did not load.");
		if (manga.Tags.Contains("Long Strip"))
			throw new InvalidDataException("The manga control was incorrectly tagged Long Strip.");
		LogSeries(manga, logger);
		await CheckChapter(source, proxies, manga.Chapters.Last(), null, [1, 4], logger, token);
		logger.LogInformation("Live Comix series checks passed without database or image-cache writes");
	}

	private static void LogSeries(ImportManga manga, ILogger logger)
	{
		logger.LogInformation("Comix {SourceId}: {Releases} releases, {Numbers} chapter numbers, tags: {Tags}",
			manga.Id, manga.Chapters.Count, manga.Chapters.DistinctBy(x => x.Number).Count(), string.Join(", ", manga.Tags));
	}

	private static async Task CheckChapter(
		IComixSource source,
		IProxiedHttpService proxies,
		ImportChapter chapter,
		int? expectedCount,
		int[] samples,
		ILogger logger,
		CancellationToken token)
	{
		var pages = await source.ChapterPages(chapter.Url, token);
		if (pages.Length == 0 || (expectedCount is not null && pages.Length != expectedCount))
			throw new InvalidDataException($"Chapter {chapter.Id} returned {pages.Length} pages; expected {expectedCount}.");
		logger.LogInformation("Comix chapter {SourceId} returned {Count} reader pages", chapter.Id, pages.Length);
		foreach (var ordinal in samples.Where(x => x <= pages.Length))
		{
			var page = pages[ordinal - 1];
			var headers = page.Headers.ToDictionary(x => x.Name, x => x.Value);
			headers[IDownloadService.CHAPTER_URL_HEADER] = chapter.Url;
			using var result = await source.DownloadImage(proxies, page.Page, headers, token);
			if (!string.IsNullOrEmpty(result.Error) || result.Stream is null)
				throw new InvalidDataException($"Chapter {chapter.Id} page {ordinal} failed: {result.Error}.");
			using var bitmap = SKBitmap.Decode(result.Stream);
			if (bitmap is null)
				throw new InvalidDataException($"Chapter {chapter.Id} page {ordinal} did not decode as an image.");
			logger.LogInformation("Comix chapter {SourceId} page {Ordinal} decoded: {Width}x{Height}",
				chapter.Id, ordinal, bitmap.Width, bitmap.Height);
		}
	}
}
