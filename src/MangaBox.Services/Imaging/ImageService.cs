using AsyncKeyedLock;
using SkiaSharp;
using System.IO.Compression;
using System.Threading.RateLimiting;
using Image = SkiaSharp.SKBitmap;

namespace MangaBox.Services.Imaging;

using CBZModels;

/// <summary>
/// A service for interacting with images
/// </summary>
public interface IImageService
{
	/// <summary>
	/// How long to wait between requesting failed images
	/// </summary>
	TimeSpan ErrorWaitPeriod { get; }

	/// <summary>
	/// Clears the cache for the given image
	/// </summary>
	/// <param name="id">The ID of the image to clear from the cache</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The result of the cache clear operation</returns>
	Task<Boxed> Bust(Guid id, CancellationToken token);

	/// <summary>
	/// Clears the cache for the given image
	/// </summary>
	/// <param name="image">The image to clear from the cache</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The result of the cache clear operation</returns>
	Task<Boxed> Bust(MangaBoxType<MbImage> image, CancellationToken token);

	/// <summary>
	/// Get the image by it's ID
	/// </summary>
	/// <param name="id">The ID of the image</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The resulting image or null if not found</returns>
	Task<ImageResult> Get(Guid id, CancellationToken token);

	/// <summary>
	/// Gets the image data
	/// </summary>
	/// <param name="image">The image to fetch</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The resulting image or null if not found</returns>
	Task<ImageResult> Get(MangaBoxType<MbImage> image, CancellationToken token);

	/// <summary>
	/// Download an external image by it's URL
	/// </summary>
	/// <param name="url">The URL of the image</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The download result</returns>
	Task<SingleFileResult> Download(string url, CancellationToken token);

	/// <summary>
	/// Download the chapter as a zip
	/// </summary>
	/// <param name="chapterId">The ID of the chapter</param>
	/// <param name="format">The format to download</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The zip download result</returns>
	Task<SingleFileResult> Download(Guid chapterId, ComicFormat format, CancellationToken token);

	/// <summary>
	/// Download the chapter as a zip
	/// </summary>
	/// <param name="chapter">The chapter to download</param>
	/// <param name="format">The format to download</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The zip download result</returns>
	Task<SingleFileResult> Download(MangaBoxType<MbChapter> chapter, ComicFormat format, CancellationToken token);

	/// <summary>
	/// Combines the given images into a single file
	/// </summary>
	/// <param name="ids">The IDs of the images to combine</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The image result</returns>
	Task<SingleFileResult> Combine(Guid[] ids, CancellationToken token);
}

/// <inheritdoc cref="IImageService" />
internal class ImageService(
	IDbService _db,
	IZipService _zip,
	IHttpService _http,
    ICacheService _cache,
	IConfiguration _config,
	ISourceService _sources,
    IFlareImageService _flare,
    IProxiedHttpService _proxy,
	IMangaLoaderService _loader,
    IRestitcherService _stitcher,
    IProxiedFlareImageService _fp,
    ILogger<ImageService> _logger) : IImageService
{
	private const int BUFFER_SIZE = 81920;
	private const string SOURCE_UNAVAILABLE = "Could not find source provider for image";
	private int? _failures;
	private TimeSpan? _waitPeriod;

	private static readonly AsyncKeyedLocker<string> _cacheLocks = new();
	private static readonly AsyncKeyedLocker<string> _readLocks = new();

	/// <summary>
	/// The number of times to wait before the image gets deleted
	/// </summary>
	public int FailuresBeforeDelete => _failures ??= int.TryParse(_config["Imaging:FailuresBeforeDelete"], out var f) ? f : 4;

	/// <summary>
	/// How long to wait between requesting failed images in seconds
	/// </summary>
	public double ErrorWaitPeriodSeconds => double.TryParse(_config["Imaging:ErrorWaitPeriod"], out var sec) ? sec : 60 * 60 * 24;

	/// <summary>
	/// Whether or not to use image compression for caching
	/// </summary>
	public bool UseCompression => !bool.TryParse(_config["Imaging:UseCompression"], out var c) || c;

	/// <summary>
	/// Whether or not to ignore previously failed images and attempt to redownload the image
	/// </summary>
	public bool IgnoreFailures => bool.TryParse(_config["Imaging:IgnoreFailures"], out var i) && i;

	/// <summary>
	/// How long to wait between requesting failed images
	/// </summary>
	public TimeSpan ErrorWaitPeriod => _waitPeriod ??= TimeSpan.FromSeconds(ErrorWaitPeriodSeconds);

	/// <summary>Clears stale failure metadata after source recovery or a successful image download.</summary>
	/// <param name="image">The image that can be retried or was downloaded successfully.</param>
	private static void ClearFailures(MbImage image)
	{
		image.LastFailedAt = null;
		image.FailedCount = 0;
		image.FailedReason = null;
	}

	/// <summary>
	/// Handles image errors
	/// </summary>
	/// <param name="image">The image that errored</param>
	/// <param name="reason">The reason the image failed</param>
	/// <param name="overrideOrdinal">The optional override ordinal for the images</param>
	/// <returns>The result of the image error handling</returns>
	public async Task<ImageResult> HandleImageError(MbImage image, string reason, int? overrideOrdinal)
	{
		image.LastFailedAt = DateTime.UtcNow;

		if (!string.IsNullOrEmpty(image.FailedReason))
			image.FailedReason += "\n" + reason;
		else image.FailedReason = reason;

		image.FailedCount += 1;
		try
		{
			await _db.Image.Update(image);
		}
		catch(Npgsql.PostgresException)
		{
			image.FailedReason = Convert.ToBase64String(image.FailedReason.GetBytes());
			await _db.Image.Update(image);
		}

		if (image.FailedCount > FailuresBeforeDelete)
			await _db.Image.Delete(image.Id);

		_logger.LogWarning("Image failed to load: {Id} ({Count}) >> {Url} >> {Reason}", image.Id, image.FailedCount, image.Url, reason);
		return new(reason, image, OverrideOrdinal: overrideOrdinal);
	}

	/// <summary>
	/// Ensures the given download is a valid image
	/// </summary>
	/// <param name="path">The path to store the cached file</param>
	/// <param name="expected">The expected length of the file</param>
	/// <param name="result">The download result</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The error message if the download is invalid</returns>
	public async Task<(string?, long? written)> EnsureDownload(string path, long? expected, DownloadResult result, CancellationToken token)
	{
		if (result.Stream is null)
			return ("Stream came back empty", null);

		var tmp = Path.ChangeExtension(path, ".tmp");

		try
		{
			long written;
			await using (var output = new FileStream(tmp,
				FileMode.Create, FileAccess.Write, FileShare.None,
				bufferSize: BUFFER_SIZE,
				options: FileOptions.Asynchronous | FileOptions.SequentialScan))
			{
				written = await _http.CopyTo(result.Stream, output, token);
				await output.FlushAsync(token);
			}

			if (written <= 0)
			{
				TryDelete(tmp);
				return ("Downloaded file was empty", written);
			}

			if (expected.HasValue && written != expected.Value)
			{
				TryDelete(tmp);
				return ($"Downloaded file size mismatch: expected {expected.Value}, got {written}", written);
			}

			File.Move(tmp, path, true);
			return (null, written);
		}
		finally
		{
			TryDelete(tmp);
		}
	}

	/// <summary>
	/// Checks to see if the image exists
	/// </summary>
	/// <param name="image">The image to check for</param>
	/// <param name="path">The path to the image</param>
	/// <param name="zipPath">The path to the zipped version of the image</param>
	/// <param name="zipped">Whether the image is zipped</param>
	/// <param name="hash">The hash of the image</param>
	/// <returns>Whether it exists, the path, and whether it's zipped</returns>
	public bool ImageExists(MbImage image, out string path, out string zipPath, out bool zipped, out string hash)
	{
		var valid = !string.IsNullOrEmpty(image.FileName) &&
			!string.IsNullOrEmpty(image.MimeType);
		path = _cache.GetCachePath(image, out hash, false);
		zipPath = _cache.GetCachePath(image, out _, true);
		zipped = false;
		if (!valid) return false;
		foreach (var candidate in _cache.GetImageCachePaths(image))
		{
			if (!File.Exists(candidate)) continue;
			zipped = Path.GetExtension(candidate) == ".gz";
			if (zipped) zipPath = candidate;
			else path = candidate;
			return true;
		}
		return false;
	}

	private async Task<MbImage> RefreshCacheMetadata(MbImage image)
	{
		// Another request may have filled this entry while we waited for the cache lock.
		if (!string.IsNullOrEmpty(image.FileName) && !string.IsNullOrEmpty(image.MimeType))
			return image;
		if (!_cache.GetImageCachePaths(image).Any(File.Exists)) return image;

		var current = await _db.Image.Fetch(image.Id);
		return current is { DeletedAt: null } && current.Url == image.Url ? current : image;
	}

	private static async Task WriteCompressed(string path, string temporary, CancellationToken token)
	{
		await using var input = File.OpenRead(path);
		await using var output = File.Create(temporary);
		await using var gzip = new GZipStream(output, CompressionLevel.SmallestSize);
		await input.CopyToAsync(gzip, token);
	}

	private async Task Compress(string path, string zipPath, CancellationToken token)
	{
		// Publish only a complete gzip file, leaving the raw cache usable on cancellation.
		var temporary = $"{zipPath}.{Guid.NewGuid():N}.tmp";
		try
		{
			await WriteCompressed(path, temporary, token);
			File.Move(temporary, zipPath, true);
			TryDelete(path);
		}
		finally
		{
			TryDelete(temporary);
		}
	}

	private static async Task<ImageResult> OpenCached(
		MbImage image,
		string path,
		bool compressed,
		bool fromCache,
		int? overrideOrdinal,
		CancellationToken token)
	{
		var readLock = await _readLocks.LockAsync(path, token);
		try
		{
			// A replacement can be published while this response reads the previous file.
			Stream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
			if (compressed) stream = new GZipStream(stream, CompressionMode.Decompress);
			return new(null, image, stream, fromCache, overrideOrdinal, [readLock]);
		}
		catch
		{
			readLock.Dispose();
			throw;
		}
	}

	/// <summary>
	/// Handles the post processing for the image if the source provider supports it
	/// </summary>
	/// <param name="source">The source provider</param>
	/// <param name="result">The download result</param>
	/// <param name="image">The image to process</param>
	/// <param name="path">The path to the image</param>
	/// <param name="token">The cancellation token for the request</param>
	public async Task HandlePostProcessing(IMangaSource source, DownloadResult result, Image? image, string path, CancellationToken token)
	{
		try
		{
			if (image is null ||
				result?.Response is null)
				return;

			var ext = Path.GetExtension(path)?.TrimStart('.');
			var scramPath = Path.ChangeExtension(path, $".pp.{ext}");
			using var _ = image;
			using var ppi = await source.PostProcessing(result, image, token);
			if (ppi is null)
				return;

			using var io = File.Create(scramPath);
			var format = SkiaImageHelpers.DetermineFormat(path, result.MimeType);
			await SkiaImageHelpers.SaveAsync(ppi, io, format, token);
			await io.FlushAsync(token);
			io.Dispose();
			image.Dispose();
			File.Move(scramPath, path, true);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Error occurred while handling image post processing");
		}
	}

	/// <summary>
	/// Determines which image download to use for the given source and image
	/// </summary>
	/// <param name="source">The source provider</param>
	/// <param name="image">The image to download</param>
	/// <returns>The appropriate download service</returns>
	public IDownloadService DetermineDownloader(LoaderSource source, MbImage image)
	{
		var useFlare = (source.Service.UseFlareImages && image.ChapterId is not null) ||
			(source.Service.UseFlareImagesCover && image.ChapterId is null);
		var useProxy = source.Service.UseProxiedImages;

        //Check to see if we should use the proxied FlareSolverr service to download images with headers
		//if (useFlare && useProxy) return _fp;
        //Check to see if we should use FlareSolverr to download images with headers
        if (useFlare) return _flare;
		//Check to see if we should use the proxied http service to download the image
		if (useProxy) return _proxy;
		//Return the standard http service by default
		return _http;
	}

	/// <summary>
	/// Fetches the image result
	/// </summary>
	/// <param name="source">The source of the manga</param>
	/// <param name="manga">The manga the image belongs to</param>
	/// <param name="image">The image to download</param>
	/// <param name="overrideOrdinal">The optional override ordinal for the images</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The result of the image</returns>
	public async Task<ImageResult> Get(MbSource source, MbManga manga, MbImage image, int? overrideOrdinal, CancellationToken token)
	{
		Task<ImageResult> HandleError(string reason) => HandleImageError(image, reason, overrideOrdinal);
		Task<ImageResult> ForwardError(ImageResult result)
		{
			if (result.Stream is not null && string.IsNullOrEmpty(result.Error))
				return Task.FromResult(result);

			var error = result.Error ?? "Image steam is empty";
			result.Dispose();
			return HandleError(error);
		}

		try
		{
			// Lock the stable primary key, then recheck every root so concurrent
			// misses cannot redownload or overwrite a file that was just cached.
			var primaryPath = _cache.GetCachePath(image, out _, false);
			using var cacheLock = await _cacheLocks.LockAsync(primaryPath, token);
			image = await RefreshCacheMetadata(image);
			var exists = ImageExists(image, out var path, out var zipPath, out var zipped, out var hash);
			if (exists)
				return await OpenCached(image, zipped ? zipPath : path, zipped, true, overrideOrdinal, token);

			// Provider availability is an application/deployment condition, not
			// evidence of a broken image. Do not poison image cooldowns or delete
			// covers when their source has not been deployed/enabled yet.
			var loader = await _sources.FindById(source.Id, token);
			if (loader is null)
				return new(SOURCE_UNAVAILABLE, image, OverrideOrdinal: overrideOrdinal);
			if (image.FailedReason?.EndsWith(SOURCE_UNAVAILABLE, StringComparison.Ordinal) == true)
			{
				_logger.LogInformation("Retrying image {Id} after its source became available", image.Id);
				ClearFailures(image);
			}

			// Actual image/network failures retain the ordinary cooldown.
			if (!IgnoreFailures && image.LastFailedAt is not null && image.LastFailedAt.Value + ErrorWaitPeriod > DateTime.UtcNow)
			{
				var waitTime = (image.LastFailedAt.Value + ErrorWaitPeriod) - DateTime.UtcNow;
				return new($"Image is in cooldown period. Retry after {waitTime.TotalSeconds:F0} seconds", image, OverrideOrdinal: overrideOrdinal);
			}

			//If the image is a slicer image, stitch it together and return it
			if (image.Slices.Length > 0)
			{
				var set = await _db.Image.FetchSlicerSet(image.Id);
				if (set.Images.Length == 0)
					return await HandleError("Image is a slicer image but no slices were found");

				var stream = Stream(set, token);
				var stitch = await _stitcher.Restitch(image, stream, token);
				return await ForwardError(stitch);
			}

			//Rate limit the request to the source provider
			var limiter = loader.Service.GetRateLimiter(image.Url);
			using var lease = await limiter.AcquireAsync(1, token);
			//If we failed to get a lease, return an error (though this shouldn't happen)
			if (!lease.IsAcquired)
			{
				var after = lease.TryGetMetadata(MetadataName.RetryAfter, out var val) ? val : TimeSpan.FromSeconds(5);
				return await HandleError("Rate Limits Reached - Retry after " + after);
			}

			//If the image source returns a zip of the entire chapter, extract the image we want
			var zipResult = await _zip.Get(source, manga, image, path, hash, overrideOrdinal, token);
			if (zipResult is not null)
			{
				if (string.IsNullOrEmpty(zipResult.Error) && zipResult.Stream is not null) ClearFailures(image);
				await _db.Image.Update(image);
				return await ForwardError(zipResult);
			}

			//Determine the headers to use for the image request
			var headers = _http.HeadersFrom(image.Url, source, manga, image);
			//Determine which downloader to use for the image
			var downloader = DetermineDownloader(loader, image);
			if (downloader is IProxiedHttpService &&
				loader.Service.Provider.Equals("comix-to", StringComparison.OrdinalIgnoreCase))
			{
				headers[IProxiedHttpService.AFFINITY_HEADER] = manga.Id.ToString("N");
				if (image.ChapterId is Guid chapterId)
				{
					var chapter = await _db.Chapter.Fetch(chapterId);
					// Keep chapter requests on the proxy even when their reader URL is missing.
					headers[IDownloadService.CHAPTER_URL_HEADER] = chapter?.Url ?? string.Empty;
				}
			}
			//Download the image from the source
			using var download = await loader.Service.DownloadImage(downloader, image.Url, headers, token);
			if (download.IsChallenge || download.TimedOut)
			{
				// Timeouts and verification pages warrant a cooldown without counting toward deletion.
				image.LastFailedAt = DateTime.UtcNow;
				image.FailedReason = download.Error;
				await _db.Image.Update(image);
				return new(download.Error, image, OverrideOrdinal: overrideOrdinal);
			}

			//If the image failed, forward the error
			if (!string.IsNullOrEmpty(download.Error) || download.Stream is null)
				return await HandleError(download.Error ?? "Stream came back empty!");

			//Assign the various properties of the image 
			var expectedLength = download.Length;
			if (!string.IsNullOrWhiteSpace(download.MimeType))
				image.MimeType = download.MimeType;
			if (!string.IsNullOrWhiteSpace(download.FileName))
				image.FileName = download.FileName;
			image.UrlHash = hash;

			//Ensure the download completed correctly and write it to the cache
			var (error, written) = await EnsureDownload(path, expectedLength, download, token);
			if (!string.IsNullOrEmpty(error))
				return await HandleError(error);

			await loader.Service.PostProcessDownload(download, path, token);

			//Get more image properties
			image.ImageSize = written;
			var (width, height, img) = await _http.DetermineImageSize(path);
			using (var _ = img)
			{
				image.ImageWidth = width ?? image.ImageWidth;
				image.ImageHeight = height ?? image.ImageHeight;
				await HandlePostProcessing(loader.Service, download, img, path, token);
			}

			//Update the image's metadata in the database
			ClearFailures(image);
			await _db.Image.Update(image);
			var compress = UseCompression;
			if (compress) await Compress(path, zipPath, token);
			return await OpenCached(image, compress ? zipPath : path, compress, false, overrideOrdinal, token);
		}
		catch (OperationCanceledException)
		{
			//Skip error handling if the operation was cancelled
			return new("Request cancelled", image);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			// Local I/O failures must never increment the source image's deletion counter.
			_logger.LogError(ex, "Image I/O failed for {ImageId}", image.Id);
			return new("Image I/O failed. Please retry.", image, OverrideOrdinal: overrideOrdinal);
		}
		catch (Exception ex)
		{
			//Return the error message after handling it
			_logger.LogError(ex, "Failed to fetch image >> {URL}", image.Url);
			return await HandleError("Image not found (4) - " + ex.Message);
		}
	}

	/// <summary>
	/// Stream the images in the set
	/// </summary>
	/// <param name="set">The set of images to download</param>
	/// <param name="token">The cancellation token to cancel the operation</param>
	/// <returns>The stream of images</returns>
	public IAsyncEnumerable<ImageResult> Stream(MangaImageSet set, CancellationToken token)
	{
		var indexes = Enumerable.Range(0, set.Images.Length);
		return indexes.ParallelForeach(async (i, ct) =>
		{
			var image = set.Images[i];

			var manga = set.Manga.FirstOrDefault(m => m.Id == image.MangaId);
			if (manga is null) return new(
				$"Could not find manga for image {image.Id} >> {image.Url}", 
				image, null, false, i + 1);

			var source = set.Sources.FirstOrDefault(s => s.Id == manga.SourceId);
			if (source is null) return new(
				$"Could not find source for image {image.Id} >> {image.Url}", 
				image, null, false, i + 1);

			var result = await Get(source, manga, image, i + 1, token);
			if (!string.IsNullOrEmpty(result.Error) || result.Stream is null)
				return new(
					$"Failed to fetch image {image.Id} ({i + 1}/{set.Images.Length}): " +
					(result.Error ?? "Image stream came back empty"),
					image, null, false, i + 1);

			return result;
		}, null, token).OrderBy(t => t.Ordinal);
	}

	/// <inheritdoc />
	public async Task<Boxed> Bust(Guid id, CancellationToken token)
	{
		var image = await _db.Image.FetchWithRelationships(id);
		if (image is null) return Boxed.NotFound(nameof(MbImage), "Could not find that image");

		return await Bust(image, token);
	}

	/// <inheritdoc />
	public async Task<Boxed> Bust(MangaBoxType<MbImage> image, CancellationToken token)
	{
		var path = _cache.GetCachePath(image.Entity, out _, false);
		using var cacheLock = await _cacheLocks.LockAsync(path, token);
		await RemoveCachedFiles(image.Entity, token);

		var updated = await _db.Image.Bust(image.Entity.Id);
		if (updated is null)
			return Boxed.NotFound(nameof(MbImage), "Could not find that image");

		var full = await _db.Image.FetchWithRelationships(updated.Id);
		if (full is null)
            return Boxed.NotFound(nameof(MbImage), "Could not find that image - Full");

        return Boxed.Ok(full);
	}

	/// <summary>
	/// Removes every raw/compressed copy, including secondary roots and incomplete
	/// downloads without metadata. The caller holds the primary cache lock. Waits
	/// for open response streams before deleting; deletion failures propagate so a
	/// successful bust cannot silently serve an old secondary copy afterward.
	/// </summary>
	/// <param name="image">The image whose cache key is invalidated.</param>
	/// <param name="token">Cancellation while waiting for readers.</param>
	internal async Task RemoveCachedFiles(MbImage image, CancellationToken token)
	{
		foreach (var path in _cache.GetImageCachePaths(image))
		{
			token.ThrowIfCancellationRequested();
			using var readLock = await _readLocks.LockAsync(path, token);
			if (File.Exists(path)) File.Delete(path);
		}
	}

	/// <inheritdoc />
	public async Task<ImageResult> Get(Guid id, CancellationToken token)
	{
		var image = await _db.Image.FetchWithRelationships(id);
		if (image is null) return new("Could not find image with that ID", new() { Id = id });

		return await Get(image, token);
	}

	/// <inheritdoc />
	public async Task<ImageResult> Get(MangaBoxType<MbImage> entity, CancellationToken token)
	{
		var image = entity.Entity;
		if (image.DeletedAt is not null) return new("Image not found (1)", image);

		var source = entity.GetItem<MbSource>();
		if (source is null) return new("Could not find source provider for image", image);
		var manga = entity.GetItem<MbManga>();
		if (manga is null) return new("Could not find manga for image", image);

		return await Get(source, manga, image, null, token);
	}

	/// <inheritdoc />
	public async Task<SingleFileResult> Download(Guid chapterId, ComicFormat format, CancellationToken token)
	{
		var result = await _loader.Pages(chapterId, false, token);
		if (result is null || result is not Boxed<MangaBoxType<MbChapter>> chapData) 
			return new("Could not find chapter with that ID");

		if (!chapData.Success || chapData.Data is null) 
			return new(chapData.Description ?? "Chapter came back empty");

		return await Download(chapData.Data, format, token);
	}

	/// <inheritdoc />
	public async Task<SingleFileResult> Download(MangaBoxType<MbChapter> data, ComicFormat format, CancellationToken token)
	{
		var chapter = data?.Entity;
		if (data is null || chapter is null) return new("Chapter does not exist");

		var source = data.GetItem<MbSource>();
		if (source is null) return new("Could not find source provider for the chapter");
		var manga = data.GetItem<MbManga>();
		if (manga is null) return new("Could not find manga for chapter");

		var images = data.GetItems<MbImage>().ToArray();
		if (images.Length == 0)
			return new(string.IsNullOrEmpty(chapter.ExternalUrl)
				? "Chapter has no images."
				: "Chapter is an external chapter");

		if (images.Length == 1)
		{
			var single = await Get(source, manga, images.First(), null, token);
			if (!string.IsNullOrEmpty(single.Error) || single.Stream is null)
				return new(single.Error ?? "Image not found");

			return new(null, single.Stream, single.FileName, single.MimeType);
		}

		var set = new MangaImageSet([manga], [source], images);
		var issues = new StringBuilder();
		var ms = new MemoryStream();
		using var zip = new ZipArchive(ms, ZipArchiveMode.Create, true);
		var pages = new List<ComicInfoPage>();
		await foreach(var image in Stream(set, token))
		{
			if (!string.IsNullOrEmpty(image.Error))
				issues.AppendLine(image.Error);

			if (image.Stream is null) continue;

			var pageExt = Path.GetExtension(image.FileName ?? "").Trim('.').ForceNull() 
				?? _http.DetermineExtension(image.MimeType);
			var filename = $"{image.Ordinal:0000}.{pageExt}";
			var entry = zip.CreateEntry(filename);
			pages.Add(new ComicInfoPage
			{
				Image = image.Ordinal,
				ImageSize = image.Image.ImageSize,
				ImageWidth = image.Width,
				ImageHeight = image.Height,
				PageType = ComicPageType.Story
			});
			using var eio = entry.Open();
			await image.Stream.CopyToAsync(eio, token);
			await eio.FlushAsync(token);
			image.Dispose();
		}

		if (format == ComicFormat.Cbz)
		{
			var cbzMeta = new ComicInfo
			{
				Title = chapter.Title ?? manga.Title,
				Summary = manga.Description,
				Number = chapter.Ordinal,
				Manga = true,
				Pages = pages
			};
			var metaEntry = zip.CreateEntry("ComicInfo.xml");
			using var metaIo = metaEntry.Open();
			ComicInfoXmlHelpers.SerializeToStream(cbzMeta, metaIo, true);
			await metaIo.FlushAsync(token);
		}

		await zip.DisposeAsync();
		ms.Position = 0;

		var ext = format == ComicFormat.Cbz ? "cbz" : "zip";
		var mime = format == ComicFormat.Cbz ? "application/vnd.comicbook+zip" : "application/zip";

		return new(null, ms, 
			$"{manga.Id}_{chapter.Title?.ForceNull()?.PurgePathChars() ?? chapter.Ordinal.ToString()}.{ext}",
			mime);
	}

	/// <inheritdoc />
	public async Task<SingleFileResult> Combine(Guid[] ids, CancellationToken token)
	{
		var set = await _db.Image.FetchSet(ids);
		if (set.Images.Length == 0)
			return new("No images found for the given IDs");

		var results = await Stream(set, token).ToList(token);
		var errors = results
			.Where(r => !string.IsNullOrEmpty(r.Error))
			.Select(r => r.Error!)
			.ToList();
		var images = results
			.Where(t => t.Stream is not null)
			.OrderBy(t => ids.IndexOf(t.Image.Id))
			.Select(t =>
			{
				try
				{
					return SkiaImageHelpers.LoadAsync(t.Stream!, token).GetAwaiter().GetResult();
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "Failed to load image >> {FileId}", t.FileId);
					errors.Add($"Failed to load image >> {t.FileId}: {ex.Message}");
					return null!;
				}
			})
			.OfType<SKBitmap>()
			.ToArray();

		if (images.Length == 0)
			return new("No images could be fetched: " + string.Join("; ", errors));

		int width = images.Max(t => t.Width),
			height = images.Sum(t => t.Height);

		using var image = SkiaImageHelpers.CreateBitmap(width, height);
		image.Erase(SKColors.Transparent);

		int y = 0;
		foreach (var img in images)
		{
			int x = (width / 2) - (img.Width / 2);
			using var canvas = new SKCanvas(image);
			canvas.DrawBitmap(img, x, y, SKSamplingOptions.Default);
			canvas.Flush();
			y += img.Height;
		}

		var output = new MemoryStream();
		await SkiaImageHelpers.SaveAsync(image, output, SKEncodedImageFormat.Png, token);
		output.Position = 0;

		images.Each(t => t.Dispose());
		results.ForEach(t =>
		{
			try
			{
				t.Dispose();
			}
			catch { }
		});
		return new(string.Join("; ", errors), output, "strip.png", "image/png");
	}

	/// <inheritdoc />
	public async Task<SingleFileResult> Download(string url, CancellationToken token)
	{
		try
		{
			var cachePath = _cache.GetCachePath(url, out _);
			using var cacheLock = await _cacheLocks.LockAsync(cachePath, token);
			ExternalMeta? meta;
			foreach (var candidate in _cache.GetExternalCachePaths(url))
			{
				if (!File.Exists(candidate) || (meta = await _cache.FetchMeta(candidate, token)) is null) continue;
				var stream = File.OpenRead(candidate);
				return new(null, stream, meta.Name, meta.MimeType);
			}

			using var download = await _http.Download(url, null, token);
			if (!string.IsNullOrEmpty(download.Error) || download.Stream is null)
				return new(download.Error ?? "Stream came back empty!");

			meta = new(download.FileName ?? "image.webp", download.MimeType, DateTime.UtcNow);

			using var io = File.Create(cachePath);
			await download.Stream.CopyToAsync(io, token);
			await io.FlushAsync(token);
			await io.DisposeAsync();

			await _cache.SaveMeta(meta, cachePath, token);
			return new(null, File.OpenRead(cachePath), download.FileName, download.MimeType);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Error occurred while loading external image: {URL}", url);
			return new(ex.Message);
		}
	}

	/// <summary>
	/// Attempt to delete a path, ignoring errors
	/// </summary>
	/// <param name="path">The path to delete</param>
	public void TryDelete(string path)
	{
		try
		{
			if (File.Exists(path))
				File.Delete(path);
		}
		catch (Exception ex)
		{
#if DEBUG
			_logger.LogError(ex, "Error occurred while deleting path: {Path}", path);
#endif
		}
	}
}
