using AsyncKeyedLock;

namespace MangaBox.Match;

using RIS;
using Services.Imaging;

/// <summary>
/// A service for indexing images in the RIS database
/// </summary>
public interface IRISIndexService
{
	/// <summary>
	/// Indexes the image by it's ID
	/// </summary>
	/// <param name="id">The ID of the image</param>
	/// <param name="force">Whether to force reindexing even if the image is already indexed</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The result of the indexing operation</returns>
	Task<Boxed> Index(Guid id, bool force, CancellationToken token);

	/// <summary>
	/// Indexes the given image
	/// </summary>
	/// <param name="image">The image to index</param>
	/// <param name="force">Whether to force reindexing even if the image is already indexed</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The result of the indexing operation</returns>
	Task<Boxed> Index(MangaBoxType<MbImage> image, bool force, CancellationToken token);
}

/// <inheritdoc cref="IRISIndexService" />
internal class RISIndexService(
	IDbService _db,
	IRISApiService _api,
	IImageService _image,
	ILogger<RISIndexService> _logger) : IRISIndexService
{
	/// <summary>
	/// The max image size that the reverse image search database allows (minus a buffer)
	/// </summary>
	private const int MAX_PIXELS = 178_956_970 - 50;
	private static readonly AsyncKeyedLocker<Guid> _indexLocks = new();

	/// <summary>
	/// Generate the metadata for the given image
	/// </summary>
	/// <param name="image">The image</param>
	/// <returns>The metadata</returns>
	public static MangaMetadata GenerateMetaData(MangaBoxType<MbImage> image)
	{
		var source = image.GetItem<MbSource>();
		var manga = image.GetItem<MbManga>();
		var chapter = image.GetItem<MbChapter>();

		return new()
		{
			Id = image.Entity.Url.MD5Hash(),
			Url = image.Entity.Url,
			Source = source?.Slug ?? "unknown",
			Type = image.Entity.ChapterId.HasValue ? MangaMetadataType.Page : MangaMetadataType.Cover,
			MangaId = manga?.OriginalSourceId ?? image.Entity.Id.ToString(),
			ChapterId = chapter?.SourceId ?? image.Entity.ChapterId?.ToString(),
			Page = image.Entity.Ordinal
		};
	}

	/// <summary>
	/// Generates the file ID for the given metadata
	/// </summary>
	/// <param name="metadata">The meta-data for the image</param>
	/// <returns>The file ID</returns>
	public static string GenerateId(MangaMetadata metadata)
	{
		var source = metadata.Source.EqualsIc("mangadex") ? "" : $"{metadata.Source}:";
		return metadata.Type switch
		{
			MangaMetadataType.Page => $"page:{source}{metadata.MangaId}:{metadata.ChapterId}:{metadata.Page}",
			MangaMetadataType.Cover => $"cover:{source}{metadata.MangaId}:{metadata.Id}",
			_ => $"unknown:{source}{metadata.Id}"
		};
	}

	/// <inheritdoc />
	public async Task<Boxed> Index(Guid id, bool force, CancellationToken token)
	{
		// A scheduled scan can enqueue an image while its first job is still running.
		using var indexLock = await _indexLocks.LockAsync(id, token);
		var image = await _db.Image.FetchWithRelationships(id);
		if (image is null) return Boxed.NotFound(nameof(MbImage), "Image not found");

		return await Index(image, force, token);
	}

	public async Task<MemoryStream> ToJpg(Stream stream, CancellationToken token)
	{
		try
		{
			using var image = await SkiaImageHelpers.LoadAsync(stream, token);
			if (image is null)
				throw new InvalidOperationException("Failed to decode image");

			SkiaSharp.SKBitmap outputImage = image;
			var totalPixels = (long)image.Width * image.Height;
			if (totalPixels > MAX_PIXELS)
			{
				var scale = Math.Sqrt((double)MAX_PIXELS / totalPixels);
				var newWidth = (int)(image.Width * scale);
				var newHeight = (int)(image.Height * scale);
				outputImage = image.Resize(
					new SkiaSharp.SKImageInfo(newWidth, newHeight, image.ColorType, image.AlphaType),
					SkiaSharp.SKSamplingOptions.Default) ?? throw new InvalidOperationException("Failed to resize image");
			}
			var output = new MemoryStream();
			await SkiaImageHelpers.SaveAsync(outputImage, output, SkiaSharp.SKEncodedImageFormat.Jpeg, token);
			if (!ReferenceEquals(outputImage, image))
				outputImage.Dispose();

			output.Position = 0;
			return output;
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to convert image to JPEG");
			throw;
		}
	}

	/// <inheritdoc />
	public async Task<Boxed> Index(MangaBoxType<MbImage> image, bool force, CancellationToken token)
	{
		if (image.Entity.Indexed && !force) return Boxed.Conflict("Image is already indexed");

		try
		{
			var source = image.GetItem<MbSource>();
			if (source is null || !source.Enabled)
				return Boxed.NotFound(nameof(MbSource), "The image's source was either not found or is not enabled");

			using var result = await _image.Get(image, token);
			if (!string.IsNullOrEmpty(result.Error) || result.Stream is null)
			{
				_logger.LogError("Failed to get image stream for image {Id}: {Error}", image.Entity.Id, result.Error);
				return Boxed.Exception(result.Error ?? "Unknown error");
			}

			var metadata = GenerateMetaData(image);
			var fileId = GenerateId(metadata);
			using var jpg = await ToJpg(result.Stream, token);
			var post = await _api.Add(jpg, "image.jpg", fileId, metadata);
			if (!post.Success)
			{
				_logger.LogWarning("Failed to index image {Id} in RIS: {Error}", image.Entity.Id, post.Error);
				return Boxed.Exception(post.Error != null ? string.Join("; ", post.Error) : "Unknown error");
			}

			await _db.Image.Indexed(image.Entity.Id);
			return Boxed.Ok(metadata);
		}
		catch(InvalidOperationException ex)
		{
			if (ex.Message.ContainsIc("Failed to decode image"))
				await _db.Image.Indexed(image.Entity.Id);

            _logger.LogError(ex, "Failed to index image {Id} in RIS - Invalid Op", image.Entity.Id);
            return Boxed.Exception(ex);
        }
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to index image {Id} in RIS", image.Entity.Id);
            return Boxed.Exception(ex);
        }
	}
}
