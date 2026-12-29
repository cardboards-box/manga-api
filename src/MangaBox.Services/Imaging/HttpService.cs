using CardboardBox.Json;
using System.Buffers;
using System.Net.Http.Headers;

namespace MangaBox.Services.Imaging;

using Image = SkiaSharp.SKBitmap;
using Headers = Dictionary<string, string>;

/// <summary>
/// A service for HTTP request helpers
/// </summary>
public interface IHttpService : IDownloadService
{
	/// <summary>
	/// Generates the headers from the given items
	/// </summary>
	/// <param name="url">The URL of the thing being downloaded</param>
	/// <param name="source">The source of a manga</param>
	/// <param name="manga">The manga itself</param>
	/// <param name="image">The image</param>
	/// <returns>The generated headers</returns>
	Headers HeadersFrom(string url, MbSource? source, MbManga? manga, MbImage? image);

	/// <summary>
	/// Triggers the download
	/// </summary>
	/// <param name="url">The URL to download</param>
	/// <param name="headers">The headers to include in the request</param>
	/// <param name="config">The configuration action for the HTTP request</param>
	/// <param name="token">The cancellation token</param>
	/// <returns>The HTTP response message</returns>
	Task<HttpResponseMessage?> GetResponse(string url, Headers? headers, Action<IHttpBuilder> config, CancellationToken token);

	/// <summary>
	/// Attempts to download the given file
	/// </summary>
	/// <param name="url">The URL to download</param>
	/// <param name="headers">Any headers to use for the request</param>
	/// <param name="config">The configuration action for the HTTP request</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <returns>The result of the download attempt</returns>
	Task<DownloadResult> Download(string url, Headers? headers, Action<IHttpBuilder> config, CancellationToken token);

	/// <summary>
	/// Determines the file extension for the given MIME type
	/// </summary>
	/// <param name="mimeType">The MIME type to determine the extension for</param>
	/// <returns>The file extension associated with the MIME type, or a default if unknown</returns>
	string DetermineExtension(string? mimeType);

	/// <summary>
	/// Determines the mimetype for the given file name
	/// </summary>
	/// <param name="filename">The file name</param>
	/// <returns>The mime type</returns>
	string DetermineMimeType(string filename);

	/// <summary>
	/// Determine the size of the images in pixels
	/// </summary>
	/// <param name="path">The path to the image file</param>
	/// <returns>A tuple containing the width and height of the image and the image itself, or null if it cannot be determined</returns>
	Task<(int? width, int? height, Image? image)> DetermineImageSize(string path);

	/// <summary>
	/// Copys the input stream to the output stream, tracking the number of bytes
	/// </summary>
	/// <param name="input">The input stream</param>
	/// <param name="output">The output stream</param>
	/// <param name="token">The cancellation token</param>
	/// <returns>The total number of bytes copied</returns>
	Task<long> CopyTo(Stream input, Stream output, CancellationToken token);
}

internal class HttpService(
	IApiService _api,
	IJsonService _json,
	ILogger<HttpService> _logger) : IHttpService
{
	public const string EXT_DAT = "dat";

	/// <inheritdoc />
	public Headers HeadersFrom(string url, MbSource? source, MbManga? manga, MbImage? image)
	{
		var headers = new Headers(StringComparer.InvariantCultureIgnoreCase);

		var ua = manga?.UserAgent ?? source?.UserAgent ?? 
			(url.ContainsIc("mangadex") ? "MangaBox" : Constants.USER_AGENT);
		if (!string.IsNullOrEmpty(ua))
			headers["User-Agent"] = ua;

		var referer = manga?.Referer ?? source?.Referer;
		if (!string.IsNullOrEmpty(referer))
			headers["Referer"] = referer;

		foreach (var header in source?.Headers ?? [])
			if (!string.IsNullOrEmpty(header.Key) && !string.IsNullOrEmpty(header.Value))
				headers[header.Key] = header.Value;

		foreach (var header in image?.Headers ?? [])
			if (!string.IsNullOrEmpty(header.Key) && !string.IsNullOrEmpty(header.Value))
				headers[header.Key] = header.Value;

		return headers;
	}

	/// <inheritdoc />
	public Task<HttpResponseMessage?> GetResponse(string url, Headers? headers, Action<IHttpBuilder> config, CancellationToken token)
	{
		headers ??= HeadersFrom(url, null, null, null);
		var request = _api.Create(url, _json, "GET");
		request.Message(c =>
		{
			foreach (var header in headers)
				c.Headers.TryAddWithoutValidation(header.Key, header.Value);
		}).CancelWith(token);

		config.Invoke(request);

		return request.Result();
	}

	/// <inheritdoc />
	public Task<DownloadResult> Download(string url, Headers? headers, CancellationToken token) => Download(url, headers, _ => { }, token);

	/// <inheritdoc />
	public async Task<DownloadResult> Download(string url, Headers? headers, Action<IHttpBuilder> config, CancellationToken token)
	{
		var disposables = new List<IDisposable>();
		try
		{
			var response = await GetResponse(url, headers, config, token);
			if (response is null)
				return new(disposables, url, headers, "Stream came back empty");
			disposables.Add(response);

			var mimeType = MimeType(response.Content.Headers);
			var challenge = response.Headers.TryGetValues("cf-mitigated", out var values) &&
				values.Contains("challenge", StringComparer.OrdinalIgnoreCase);
			if (!response.IsSuccessStatusCode || challenge || mimeType.EqualsIc("text/html"))
			{
				// Error strings also reach the database and downstream indexing logs.
				var detail = challenge ? "Cloudflare verification required" : mimeType;
				var error = $"Failed to download stream (HTTP {(int)response.StatusCode}, {detail})";
				_logger.LogWarning("Failed to download external stream from {Url} >> {Error}", url, error);
				return new(disposables, url, headers, error, response) { IsChallenge = challenge };
			}

			var fileName = FileName(response.Content.Headers, url, mimeType);
			var length = response.Content.Headers.ContentLength;
			var stream = await response.Content.ReadAsStreamAsync(token);
			disposables.Add(stream);

			return new(disposables, url, headers, null, response, stream, fileName, mimeType, length);
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			foreach (var disposable in disposables)
				disposable.Dispose();
			throw;
		}
		catch (OperationCanceledException ex) when (ex.InnerException is TimeoutException)
		{
			return new(disposables, url, headers, "Image download timed out") { TimedOut = true };
		}
		catch (Exception ex)
		{
			if (ex is HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError or HttpRequestError.ConnectionError })
				_logger.LogWarning("Temporary proxy/connection failure >> {URL} >> {Error}", url, ex.Message);
			else
				_logger.LogError(ex, "Failed to download external stream >> {URL}", url);
			return new(disposables, url, headers, ex.Message)
			{
				RequestError = (ex as HttpRequestException)?.HttpRequestError
			};
		}
	}

	/// <inheritdoc />
	public string DetermineExtension(string? mimeType)
	{
		if (string.IsNullOrEmpty(mimeType))
			return EXT_DAT;

		return MimeTypes.GetMimeTypeExtensions(mimeType).FirstOrDefault() ?? EXT_DAT;
	}

	/// <inheritdoc />
	public string DetermineMimeType(string filename)
	{
		return MimeTypes.TryGetMimeType(filename, out var mimeType) ? mimeType : "application/octet-stream";
	}

	/// <inheritdoc />
	public async Task<(int? width, int? height, Image? image)> DetermineImageSize(string path)
	{
		try
		{
			var image = await SkiaImageHelpers.LoadAsync(path);
			if (image is null)
				return (null, null, null);
			return (image.Width, image.Height, image);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to determine image size for >> {Path}", path);
			return (null, null, null);
		}
	}

	/// <summary>
	/// Gets the file name from the content disposition
	/// </summary>
	/// <param name="headers">The headers of the response</param>
	/// <param name="url">The URL of the image</param>
	/// <param name="mimeType">The MIME type of the image</param>
	/// <returns>The file name of the image</returns>
	public string? FileName(HttpContentHeaders? headers, string url, string? mimeType)
	{
		var path = headers?.ContentDisposition?.FileName
			?? headers?.ContentDisposition?.Parameters?.FirstOrDefault()?.Value;
		if (!string.IsNullOrEmpty(path)) return path;

		path = url.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Split('?').FirstOrDefault();
		if (!string.IsNullOrEmpty(path)) return path;

		var ext = DetermineExtension(mimeType);
		return $"file.{ext}";
	}

	/// <summary>
	/// Gets the mime-type from the content type
	/// </summary>
	/// <param name="headers">The content headers</param>
	/// <returns>The mime-type</returns>
	public static string MimeType(HttpContentHeaders? headers)
	{
		return headers?.ContentType?.MediaType
			?? headers?.ContentType?.ToString().Split(';').First()
			?? "application/octet-stream";
	}

	/// <inheritdoc />
	public async Task<long> CopyTo(Stream input, Stream output, CancellationToken token)
	{
		var buffer = ArrayPool<byte>.Shared.Rent(81920);
		try
		{
			long total = 0;
			int read;
			while ((read = await input.ReadAsync(buffer, token)) > 0)
			{
				await output.WriteAsync(buffer.AsMemory(0, read), token);
				total += read;
			}
			return total;
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(buffer);
		}
	}
}
