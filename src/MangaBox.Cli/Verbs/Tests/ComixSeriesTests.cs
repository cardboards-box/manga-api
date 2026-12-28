using MangaBox.Models.Composites.Import;
using MangaBox.Providers.Sources;
using MangaBox.Utilities.Comix;
using MangaBox.Utilities.Flare;
using MangaBox.Utilities.Flare.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaBox.Cli.Verbs.Tests;

/// <summary>Regression checks for alternate releases, webtoon tags and lazy long chapters.</summary>
internal static class ComixSeriesTests
{
	private const string CHAPTER_URL = ComixSite.ORIGIN + "/title/53q1m-title/11884535-chapter-1";
	private const string IMAGE_PREFIX = "bEqPbYfoNT0GmknlFiqfrBpMyrktev6i3R0VvpbI6y4";
	private const string IMAGE_SUFFIX = "haGDNl";

	/// <summary>Checks provider parsing without network or database access.</summary>
	/// <param name="token">The cancellation token for provider operations.</param>
	/// <returns>A task that completes when every check passes.</returns>
	public static async Task Run(CancellationToken token)
	{
		using var html = new HtmlStub(_ => string.Empty);
		var source = new ComixSource(html, NullLogger<ComixSource>.Instance);
		const string PATH = "/title/53q1m-title/11884535-chapter-1?page=2#page-3";
		foreach (var host in new[] { "comix.to", "comix.li", "comix.st", "comix.ws" })
		{
			var url = $"https://{host}{PATH}";
			Require(source.MatchesProvider(url) == (true, "53q1m"), $"Unrecognized reader {host}.");
			var document = await source.GetHtml(url, token);
			Require(document.FlareSolution.Url == ComixSite.ORIGIN + PATH, $"Lost reader path for {host}.");
		}
		Require(!source.MatchesProvider("https://mycomix.info" + PATH).matches, "Directory matched as a reader.");
		Require(!source.MatchesProvider("https://comix.li.example.org" + PATH).matches, "Unrelated host matched.");

		await CheckReleases("manhwa", true, token);
		await CheckReleases("manhua", true, token);
		await CheckReleases("manga", false, token);
		await CheckVerificationPrompt(token);
		await CheckPages(token);
	}

	private static async Task CheckVerificationPrompt(CancellationToken token)
	{
		const string PROMPT = "<body><h2>Verify you're human</h2><p>Please complete the check below</p></body>";
		using var html = new HtmlStub(url => url.Contains("?page=") ? PROMPT : SeriesPage(url, "manga"));
		var source = new ComixSource(html, NullLogger<ComixSource>.Instance);
		try
		{
			await source.Manga("fixture", token);
			throw new InvalidOperationException("A blocked chapter list must report the verification prompt.");
		}
		catch (InvalidDataException ex) when (ex.Message.Contains("human verification"))
		{
			Require(html.RequestCount == 2, "A verification prompt must stop pagination immediately.");
		}
	}

	private static async Task CheckReleases(string type, bool longStrip, CancellationToken token)
	{
		using var html = new HtmlStub(url => SeriesPage(url, type));
		var source = new ComixSource(html, NullLogger<ComixSource>.Instance);
		var manga = await source.Manga("fixture", token)
			?? throw new InvalidOperationException("Series metadata did not parse.");
		Require(html.RequestCount == 12, "All 12 chapter listing pages must load.");
		Require(manga.Chapters.Count == 222 && manga.Chapters.DistinctBy(x => x.Id).Count() == 222,
			"The 222 alternate releases must survive deduplication by chapter ID.");
		Require(manga.Chapters.DistinctBy(x => x.Number).Count() == 22,
			"Alternate releases of the same chapter number were lost.");
		Require(manga.Chapters.All(x => x.Attributes.Any(a => a.Name == "group" && a.Value == "Fixture Group")),
			"Scanlation group metadata was lost.");
		Require(manga.Tags.Contains("Long Strip") == longStrip, "The webtoon reader tag does not match the manga type.");
		Require(manga.Tags.Contains("Fantasy"), "Existing genre tags were lost.");
	}

	private static async Task CheckPages(CancellationToken token)
	{
		var pages = await Parse(ReaderHtml(113), token);
		Require(pages.Length == 113 && pages.Select(x => x.Page).Distinct().Count() == 113,
			"All 113 unique reader pages must load from three rendered images.");
		Require(pages[0].Width == 1400 && pages[0].Height == 933 &&
			pages[112].Width == 720 && pages[112].Height == 1303, "Lazy page dimensions were lost.");
		Require(pages.Select(x => x.Headers.Single(h => h.Name == "ordinal").Value)
			.SequenceEqual(Enumerable.Range(1, 113).Select(x => x.ToString())), "Reader page ordering changed.");

		// These URLs were independently rendered by Comix when jumping to page 100.
		(int Ordinal, string Encoded)[] observed =
		[
			(97, "ArUs"), (98, "ArXc"), (99, "ArXM"),
			(100, "EiVc"), (101, "EiVM"), (102, "EiV8"),
			(110, "EjVc"), (111, "EjVM"), (112, "EjV8"), (113, "EjVs")
		];
		foreach (var (ordinal, encoded) in observed)
		{
			Require(new Uri(pages[ordinal - 1].Page).AbsolutePath == $"/hi/{IMAGE_PREFIX}{encoded}{IMAGE_SUFFIX}",
				$"Page {ordinal} does not match Comix's advertised URL.");
		}
		Require(new Uri(pages[0].Page).Host == "lov.olivawrites.site" &&
			new Uri(pages[1].Page).Host == "lov.coffeeandthoughts.site", "Advertised per-page hosts changed.");
		Require(pages.All(x => x.Headers.Count == 1), "Plain CDN images acquired legacy scrambling flags.");

		// An unrecognized path must fail instead of persisting a successful three-page chapter.
		var invalid = ReaderHtml(113).Replace(IMAGE_PREFIX, "unrecognized");
		try
		{
			await Parse(invalid, token);
		}
		catch (InvalidOperationException ex) when (ex.Message.Contains("parsed 3 of 113"))
		{
			return;
		}
		throw new InvalidOperationException("Incomplete reader metadata was accepted.");
	}

	private static string ReaderHtml(int count)
	{
		string[] hosts = ["lov.olivawrites.site", "lov.coffeeandthoughts.site", "lov.thestevieblog.site"];
		string[] encoded = ["AiVM", "AiV8", "AiVs"];
		var html = new StringBuilder($"<button class='rpage-progress__seg' title='Page {count}'></button>");
		for (var i = 0; i < count; i++)
		{
			var ratio = i == 0 ? "1400 / 933" : "720 / 1303";
			html.Append($"<div class='rpage-page' data-page='{i + 1}' style='aspect-ratio: {ratio}'>");
			if (i < encoded.Length)
				html.Append($"<img class='rpage-page__img' src='https://{hosts[i]}/hi/{IMAGE_PREFIX}{encoded[i]}{IMAGE_SUFFIX}'>");
			html.Append("</div>");
		}
		return html.ToString();
	}

	private static string SeriesPage(string url, string type)
	{
		var query = new Uri(url).Query;
		var page = string.IsNullOrEmpty(query) ? 1 : int.Parse(query[6..]);
		var start = (page - 1) * 20;
		var end = Math.Min(start + 20, 222);
		var data = JsonSerializer.Serialize(new
		{
			queries = new Dictionary<string, object>
			{
				[JsonSerializer.Serialize(new[] { "manga", "detail", "fixture" })] = new
				{
					title = "Fixture", hid = "fixture", type,
					genres = new[] { new { title = "Fantasy" } }
				}
			}
		});
		var html = new StringBuilder($"<script id='initial-data'>{data}</script>");
		html.Append($"<span class='mchap-foot__hint'>Showing {start + 1} to {end} of 222 items</span>");
		for (var i = start; i < end; i++)
		{
			var number = i % 22 + 1;
			html.Append($"<li class='mchap-item'><a class='mchap-row__primary' " +
				$"href='/title/fixture-title/{11800000 + i}-chapter-{number}'>Chapter {number}</a>" +
				"<a class='mchap-row__group' href='/groups/fixture'>Fixture Group</a></li>");
		}
		if (page > 1)
		{
			html.Append("<li class='mchap-item'><a class='mchap-row__primary' " +
				"href='/title/fixture-title/11800000-chapter-1'>Chapter 1</a>" +
				"<a class='mchap-row__group' href='/groups/fixture'>Fixture Group</a></li>");
		}
		return html.ToString();
	}

	private static async Task<ImportPage[]> Parse(string html, CancellationToken token)
	{
		using var stub = new HtmlStub(_ => html);
		return await new ComixSource(stub, NullLogger<ComixSource>.Instance).ChapterPages(CHAPTER_URL, token);
	}

	private static void Require(bool condition, string message)
	{
		if (!condition)
			throw new InvalidOperationException(message);
	}

	private sealed class HtmlStub(Func<string, string> _html) : IComixHtmlService
	{
		public int RequestCount { get; private set; }

		public Task<FlareHtmlDocument> GetHtml(string url, CancellationToken token)
		{
			RequestCount++;
			var html = _html(url);
			var document = new FlareHtmlDocument { FlareSolution = new SolverSolution { Url = url, Response = html } };
			document.LoadHtml(html);
			return Task.FromResult(document);
		}

		public void Dispose() { }
		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}
}
