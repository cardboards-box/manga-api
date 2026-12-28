namespace MangaBox.Providers.Sources;

using Services.Imaging;
using Utilities.Comix;

/// <summary>Serializes direct Comix cover requests across readers and background indexers.</summary>
internal sealed class ComixCoverService(IHttpService _http, ComixOptions _options) : IDisposable
{
	private static readonly TimeSpan _spacing = TimeSpan.FromSeconds(10);
	private readonly SemaphoreSlim _gate = new(1, 1);
	private DateTimeOffset _nextRequest;

	internal bool CanDownload(string url, Dictionary<string, string>? headers) =>
		_options.DirectCovers &&
		headers?.ContainsKey(IDownloadService.CHAPTER_URL_HEADER) != true &&
		Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
		ComixSite.IsReader(uri) && uri.IdnHost == ComixSite.DOMAIN &&
		uri.AbsolutePath.StartsWith("/images/covers/", StringComparison.Ordinal);

	internal async Task<DownloadResult> Download(string url, Dictionary<string, string> headers, CancellationToken token)
	{
		await _gate.WaitAsync(token);
		try
		{
			var delay = _nextRequest - DateTimeOffset.UtcNow;
			if (delay > TimeSpan.Zero)
				await Task.Delay(delay, token);

			var result = await _http.Download(url, headers, token);
			_nextRequest = DateTimeOffset.UtcNow + Pause(result.Response);
			return result;
		}
		finally
		{
			_gate.Release();
		}
	}

	private static TimeSpan Pause(HttpResponseMessage? response)
	{
		if (response?.StatusCode != HttpStatusCode.TooManyRequests)
			return _spacing;

		var retry = response.Headers.RetryAfter;
		var pause = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromMinutes(1);
		return pause > _spacing ? pause : _spacing;
	}

	/// <inheritdoc />
	public void Dispose() => _gate.Dispose();
}
