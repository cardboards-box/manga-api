using System.Web;

namespace MangaBox.Services;

using Database;
using Models;
using Models.Composites;
using Models.Composites.Import;
using Models.Types;

/// <summary>
/// A service for loading manga from various sources
/// </summary>
public interface IMangaLoaderService
{
	/// <summary>
	/// Attempts to load a manga from the source
	/// </summary>
	/// <param name="profileId">The ID of the user making the request</param>
	/// <param name="url">The URL of the manga's home page</param>
	/// <param name="force">Whether or not to force the refresh to happen</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>A boxed result of <see cref="MangaBoxType{MbManga}"/></returns>
	Task<Boxed> Load(Guid? profileId, string url, bool force, CancellationToken token);

	/// <summary>
	/// Attempts to load a manga from the given data
	/// </summary>
	/// <param name="input">The input data</param>
	/// <param name="sourceId">The ID of the source the manga is from</param>
	/// <param name="profileId">The ID of the user making the request</param>
	/// <param name="ids">Legacy IDs associated with the manga</param>
	/// <returns>A boxed result of <see cref="MangaBoxType{MbManga}"/></returns>
	Task<Boxed> Load(ImportManga input, Guid sourceId, Guid? profileId, LegacyIds? ids);

	/// <summary>
	/// Attempts to refresh a manga from it's source
	/// </summary>
	/// <param name="profileId">The ID of the user making the request</param>
	/// <param name="mangaId">The ID of the manga to refresh</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>A boxed result of <see cref="MangaBoxType{MbManga}"/></returns>
	Task<Boxed> Refresh(Guid? profileId, Guid mangaId, CancellationToken token);

	/// <summary>
	/// Gets the pages for the given chapter ID
	/// </summary>
	/// <param name="chapterId">The ID of the chapter to get pages for</param>
	/// <param name="force">Whether or not to force the refresh to happen</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>A boxed result of <see cref="MangaBoxType{MbChapter}"/></returns>
	Task<Boxed> Pages(Guid chapterId, bool force, CancellationToken token);

	/// <summary>
	/// Runs the <see cref="IMangaSource.Index(LoaderSource, CancellationToken)"/> function for all applicable sources
	/// </summary>
	/// <param name="token">The cancellation token for the request</param>
	Task RunIndex(CancellationToken token);

	/// <summary>
	/// Runs the <see cref="IMangaSource.Index(LoaderSource, CancellationToken)"/> function for a specific source
	/// </summary>
	/// <param name="source">The source to run the indexer for</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>A task representing the asynchronous operation</returns>
	Task RunIndexer(LoaderSource source, CancellationToken token);

	/// <summary>
	/// Gets all of the indexable sources and their index frequencies
	/// </summary>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>An array of tuples containing the indexable source, its index frequency, and its name</returns>
	Task<(LoaderSource, TimeSpan, string)[]> GetIndexableSources(CancellationToken token);
}

internal class MangaLoaderService(
	IDbService _db,
	ISourceService _sources,
	IMangaPublishService _publish) : IMangaLoaderService
{
	public async Task<Boxed> Refresh(Guid? profileId, Guid mangaId, CancellationToken token)
	{
		var manga = await _db.Manga.Fetch(mangaId);
		if (manga is null) 
			return Boxed.NotFound(nameof(MbManga), "Manga was not found.");

		var source = await _sources.FindById(manga.SourceId, token);
		if (source is null)
			return Boxed.NotFound(nameof(MbSource), "Manga's source was not found.");

		return await Load(new(manga.OriginalSourceId, source), profileId, token);
	}

	public async Task<Boxed> Load(Guid? profileId, string url, bool force, CancellationToken token)
	{
		var source = await _sources.FindByUrl(url, token);
		if (source is null)
			return Boxed.NotFound(nameof(MbSource), "Manga source was not found.");

		if (!force)
		{
			var existing = await _db.Manga.FetchWithRelationships(source.Id, source.Info.Id);
			if (existing is not null) return Boxed.Ok(existing);
		}

		return await Load(source, profileId, token);
	}

	public async Task<Boxed> Pages(Guid chapterId, bool force, CancellationToken token)
	{
		var result = await _db.Chapter.FetchWithRelationships(chapterId);
		var chapter = result?.Entity;
		if (result is null || chapter is null)
			return Boxed.NotFound(nameof(MbChapter), "Chapter was not found.");

		if (!force && result.Any<MbImage>())
			return Boxed.Ok(result);

		var manga = result.GetItem<MbManga>();
		if (manga is null)
			return Boxed.NotFound(nameof(MbManga), "Manga was not found for chapter.");

		var source = await _sources.FindByUrl(manga.Url, token);
		if (source is null)	
			return Boxed.NotFound(nameof(MbSource), "Manga source was not found.");

		ImportPage[] pages;
		if (source.Service is IMangaUrlSource url)
		{
			if (string.IsNullOrEmpty(chapter.Url))
				return Boxed.NotFound(nameof(MbChapter), "Chapter URL is empty.");

			pages = await url.ChapterPages(chapter.Url, token);
		}
		else
			pages = await source.Service.ChapterPages(manga.OriginalSourceId, chapter.SourceId, token);

		if (pages.Length == 0)
			return Boxed.NotFound(nameof(MbChapter), "No pages were found for chapter.");

		var existingImages = result
			.GetItems<MbImage>()
			.ToDictionary(x => x.Ordinal);
		for(var i = 0; i < pages.Length; i++)
		{
			token.ThrowIfCancellationRequested();
			var page = pages[i];
			var ordinal = i + 1;
			var urlChanged = existingImages.TryGetValue(ordinal, out var existing) &&
				!string.Equals(existing.Url, page.Page, StringComparison.OrdinalIgnoreCase);
			var id = await _db.Image.Upsert(new()
			{
				Url = page.Page,
				MangaId = manga.Id,
				ChapterId = chapter.Id,
				Ordinal = ordinal,
				ImageWidth = page.Width,
				ImageHeight = page.Height,
				Headers = [..page.Headers.Select(t => new MbHeader { Key = t.Name, Value = t.Value })]
			});

			if (force || urlChanged)
			{
				var replacement = await _db.Image.Bust(id);
				if (replacement is null)
					return Boxed.Exception($"Failed to replace changed image {id}.");
				id = replacement.Id;
			}

			await _publish.NewImages.Publish(new(id, DateTime.UtcNow, force || urlChanged));
		}

		var staleImages = result
			.GetItems<MbImage>()
			.Where(x => x.Ordinal > pages.Length);
		foreach (var image in staleImages)
		{
			token.ThrowIfCancellationRequested();
			await _db.Image.Delete(image.Id);
		}

		if (chapter.PageCount != pages.Length && pages.Length > 0)
		{
			chapter.PageCount = pages.Length;
			await _db.Chapter.Update(chapter);
		}

		result = await _db.Chapter.FetchWithRelationships(chapterId);
		if (result is null)
			return Boxed.NotFound(nameof(MbChapter), "Chapter was not found after updating pages.");
		return Boxed.Ok(result);
	}

	public static void Clean(ImportManga manga, LegacyIds? ids)
	{
		static string? Decode(string? text)
		{
			if (string.IsNullOrEmpty(text)) return text;
			return HttpUtility.HtmlDecode(text).Trim('\n');
		}

		int? defaultId = null;

		manga.Title = Decode(manga.Title.Trim())!;
		manga.Description = Decode(manga.Description?.Trim().ForceNull());
		manga.AltDescriptions = manga.AltDescriptions
			.Select(d => Decode(d.Trim()))
			.Where(d => !string.IsNullOrEmpty(d))
			.Distinct()
			.ToArray()!;
		manga.AltTitles = manga.AltTitles
			.Select(t => Decode(t.Trim()))
			.Where(t => !string.IsNullOrEmpty(t))
			.Distinct()
			.ToArray()!;
		manga.Cover = manga.Cover
			.Select(t => Decode(t.Trim()))
			.Where(t => !string.IsNullOrEmpty(t))
			.Distinct()
			.ToArray()!;
		manga.Artists = manga.Artists
			.Select(d => Decode(d.Trim()))
			.Where(d => !string.IsNullOrEmpty(d))
			.Distinct()
			.ToArray()!;
		manga.Authors = manga.Authors
			.Select(d => Decode(d.Trim()))
			.Where(d => !string.IsNullOrEmpty(d))
			.Distinct()
			.ToArray()!;
		manga.Tags = manga.Tags
			.Select(d => Decode(d.Trim()))
			.Where(d => !string.IsNullOrEmpty(d))
			.Distinct()
			.ToArray()!;
		manga.Uploaders = manga.Uploaders
			.Select(d => Decode(d.Trim()))
			.Where(d => !string.IsNullOrEmpty(d))
			.Distinct()
			.ToArray()!;
		manga.Chapters = [.. manga.Chapters
			.GroupBy(c => c.Id)
			.Select(g => g.First())];
		manga.LegacyId ??= ids?.ParentId ?? defaultId;

		foreach (var chapter in manga.Chapters)
		{
			chapter.LegacyId ??= (ids?.ChildIds ?? []).TryGetValue(chapter.Id, out var childId) ? childId : defaultId;
			chapter.Title = Decode(chapter.Title?.Trim().ForceNull());
			chapter.Language = chapter.Language?.Trim().ForceNull() ?? "en";
		}

		var cr = manga.Attributes.FirstOrDefault(t => t.Name.EqualsIc("Content Rating"))?.Value;
		if (Enum.TryParse<ContentRating>(cr, true, out var rating))
			manga.Rating = rating;
	
		manga.Rating ??= ContentRating.Safe;
	}

	public async Task<Boxed> Load(ImportManga input, Guid sourceId, Guid? profileId, LegacyIds? ids)
	{
		Clean(input, ids);
		var json = JsonSerializer.Serialize(input);
		var result = await _db.Manga.UpsertJson(sourceId, profileId, json);
		if (result is null)
			return Boxed.Exception("An unknown error occurred while upserting the manga.");

		await _db.MangaExt.Update(result.Manga.Id);
		await _db.MangaProgress.UpdateInProgress(result.Manga.Id);

		var manga = await _db.Manga.FetchWithRelationships(result.Manga.Id);
		if (manga is null)
			return Boxed.Exception("An unknown error occurred while fetching the manga after upsert.");

		if (result.MangaIsNew)
			await _publish.NewManga.Publish(manga);

		//var source = manga.GetItem<MbSource>();
		foreach (var chapter in result.ChaptersNew)
			await _publish.NewChapters.Publish(chapter);
		return Boxed.Ok(manga);
	}

	public static void ApplySourceChanges(IMangaSource found, ImportManga manga)
	{
		if (found.DefaultRating is null) return;

		manga.Rating ??= found.DefaultRating;
	}

	public async Task<Boxed> Load(IdedSource found, Guid? profileId, CancellationToken token)
	{
		if (!found.Source.Info.Enabled ||
			!found.Service.Enabled)
			return Boxed.NotFound(nameof(MbSource), "Manga source is not enabled.");
	
		var before = await found.Service.Manga(found.Id, token);
		if (before is null)
			return Boxed.NotFound(nameof(MbManga), "Could not load manga from source");

		ApplySourceChanges(found.Service, before);

		return await Load(before, found.Info.Id, profileId, null);
	}

	public Task RunIndex(CancellationToken token)
	{
		var opts = new ParallelOptions
		{
			MaxDegreeOfParallelism = 4,
			CancellationToken = token
		};

		var services = _sources.All(token)
			.Where(t => t.Info.Enabled && t.Service.Enabled && t.Service.IndexEnabled);

		return Parallel.ForEachAsync(services, opts, async (source, ct) =>
		{
			await RunIndexer(source, ct);
		});
	}

	public async Task RunIndexer(LoaderSource source, CancellationToken token)
	{
		await foreach (var manga in source.Service.Index(source, token))
		{
			ApplySourceChanges(source.Service, manga);
			await Load(manga, source.Info.Id, null, null);
		}
	}

	public async Task<(LoaderSource, TimeSpan, string)[]> GetIndexableSources(CancellationToken token)
	{
		return await _sources.All(token)
			.Where(t => t.Info.Enabled && t.Service.Enabled && t.Service.IndexEnabled)
			.Select(t => (t, t.Service.IndexFrequency, t.Service.GetType().Name))
			.ToArrayAsync(token);
	}
}
