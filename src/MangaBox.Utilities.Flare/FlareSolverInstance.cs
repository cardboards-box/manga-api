using System.Collections.Specialized;

namespace MangaBox.Utilities.Flare;

using Models;
using RateLimits;

/// <summary>
/// A rate-limited instance of the Flare solver
/// </summary>
/// <param name="_flare">The solver to use for requests</param>
/// <param name="_logger">The logger for operations</param>
public class FlareSolverInstance(
	IFlareSolverBase _flare,
	ILogger _logger)
{
	private SolverCookie[]? _cookies = null;
	private string? _userAgent = null;
	private RateLimiterBase? _rateLimiter = null;
	private (int limit, int timeout)? _limiter = null;
	private readonly Dictionary<string, FlareHtmlDocument> _pageCache = new(StringComparer.InvariantCultureIgnoreCase);

	/// <summary>
	/// The minimum number of requests to make before pausing
	/// </summary>
	public int MaxRequestsBeforePauseMin
	{
		get;
		set { field = value; _rateLimiter = null; }
	} = 2;

	/// <summary>
	/// The maximum number of requests to make before pausing
	/// </summary>
	public int MaxRequestsBeforePauseMax
	{
		get;
		set { field = value; _rateLimiter = null; }
	} = 6;

	/// <summary>
	/// The minimum number of seconds to pause for
	/// </summary>
	public int PauseDurationSecondsMin
	{
		get;
		set { field = value; _rateLimiter = null; }
	} = 15;

	/// <summary>
	/// The maximum number of seconds to pause for
	/// </summary>
	public int PauseDurationSecondsMax
	{
		get;
		set { field = value; _rateLimiter = null; }
	} = 35;

	/// <summary>
	/// The maximum number of additional retries after the initial request. Zero makes exactly one attempt.
	/// </summary>
	public int MaxRetries { get; set; } = 4;

	/// <summary>
	/// How long to wait between the turnstile being solved and the request being made.
	/// </summary>
	public TimeSpan? ResponseWait { get; set; } = null;

	/// <summary>
	/// How long to wait (in seconds) between the turnstile being solved and the request being made.
	/// </summary>
	public double? ResponseWaitSeconds
	{
		get => ResponseWait?.TotalSeconds;
		set => ResponseWait = value.HasValue ? TimeSpan.FromSeconds(value.Value) : null;
	}

	/// <summary>
	/// Whether or not to return a screenshot of the page
	/// </summary>
	public bool ReturnScreenshot { get; set; } = false;

	/// <summary>
	/// Whether or not to disable media requests
	/// </summary>
	public bool DisableMedia { get; set; } = false;

	/// <summary>
	/// The rate limiter to use
	/// </summary>
	public virtual RateLimiterBase Limiter => _rateLimiter ??= new(
		new(MaxRequestsBeforePauseMin, MaxRequestsBeforePauseMax),
		new(PauseDurationSecondsMin, PauseDurationSecondsMax));

	/// <summary>
	/// The cookies to use for requests
	/// </summary>
	public string Cookie => _cookies is null
		? string.Empty
		: string.Join("; ", _cookies.Select(c => $"{c.Name}={c.Value}"));

	/// <summary>
	/// All of the cookies to use for requests
	/// </summary>
	public IEnumerable<SolverCookie> Cookies => _cookies ?? [];

	/// <summary>
	/// The user-agent for the request
	/// </summary>
	public string? UserAgent => _userAgent;

	/// <summary>
	/// Clears the current cookie
	/// </summary>
	public void ClearCookies()
	{
		_cookies = null;
	}

	/// <summary>
	/// Sets the cookie value
	/// </summary>
	/// <param name="key">The key of the cookie to set</param>
	/// <param name="value">The value of the cookie to set</param>
	public void SetCookie(string key, string value)
	{
		_cookies ??= [];

		var cookie = _cookies.FirstOrDefault(c => c.Name == key);
		if (cookie is not null)
		{
			cookie.Value = value;
			return;
		}

		_cookies = [.. _cookies.Append(new SolverCookie(key, value))];
	}

	/// <summary>
	/// Clears the page cache
	/// </summary>
	public void ClearCache()
	{
		_pageCache.Clear();
	}

	/// <summary>
	/// Checks to see if the limits have been reached and pauses if necessary
	/// </summary>
	/// <param name="token">The cancellation token for the request</param>
	public async Task LimitCheck(CancellationToken token = default)
	{
		if (!Limiter.Enabled || token.IsCancellationRequested) return;

		var (limit, timeout) = _limiter ??= Limiter.GetRateLimit();

		if (Limiter.Rate < limit)
		{
			_logger.LogInformation("Below rate limit. Count: {count} - {rate}/{limit} - {timeout}ms",
				Limiter.Count, Limiter.Rate, limit, timeout);
			Limiter.Count++;
			Limiter.Rate++;
			return;
		}

		_logger.LogInformation("Rate limit reached. Pausing for {timeout}ms. Count: {count} - {rate}/{limit}",
			timeout, Limiter.Count, Limiter.Rate, limit);

		await Task.Delay(timeout, token);
		Limiter.Rate = 0;
		ClearCookies();
		_limiter = Limiter.GetRateLimit();
		_logger.LogInformation("Resuming after pause. New Limits {limit} - {timeout}ms", limit, timeout);
	}

	/// <summary>
	/// Makes the request a certain number of times until it succeeds
	/// </summary>
	/// <param name="url">The URL to fetch</param>
	/// <param name="get">Whether or not it's a get or post request</param>
	/// <param name="body">The optional body for the request</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <param name="count">The number of retry attempts</param>
	/// <param name="proxy">The optional proxy to use for the request</param>
	/// <returns>The raw response from the URL</returns>
	private async Task<SolverResponse> DoRequest(
		string url,
		bool get,
		NameValueCollection? body,
		SolverProxy? proxy,
		int count,
		CancellationToken token)
	{
		for (var attempt = count; ; attempt++)
		{
			token.ThrowIfCancellationRequested();
			try
			{
				return await RequestOnce(url, get, body, proxy, token);
			}
			catch (Exception ex) when (ex is not OperationCanceledException &&
				!token.IsCancellationRequested && attempt < MaxRetries)
			{
				ClearCookies();
				var delay = Random.Shared.Next(PauseDurationSecondsMin, PauseDurationSecondsMax);
				_logger.LogWarning(ex,
					"Failed to get data for url {Attempt}/{MaxRetries}, retrying after {DelaySeconds} seconds: {Url}",
					attempt + 1, MaxRetries, delay, url);
				await Task.Delay(TimeSpan.FromSeconds(delay), token);
			}
		}
	}

	private async Task<SolverResponse> RequestOnce(
		string url,
		bool get,
		NameValueCollection? body,
		SolverProxy? proxy,
		CancellationToken token)
	{
		_logger.LogInformation("Getting data from {Url}", url);
		var data = get
			? await _flare.Get(url, _cookies, timeout: 30_000,
				waitInSeconds: ResponseWaitSeconds,
				returnScreenshot: ReturnScreenshot,
				disableMedia: DisableMedia,
				token: token,
				proxy: proxy)
			: await _flare.Post(url, body ?? [], _cookies, timeout: 30_000,
				waitInSeconds: ResponseWaitSeconds,
				returnScreenshot: ReturnScreenshot,
				disableMedia: DisableMedia,
				token: token,
				proxy: proxy);
		if (data?.Solution is null)
			throw new HttpRequestException("FlareSolverr returned no solution.");

		if (data.Solution.Status < 200 || data.Solution.Status >= 300)
			throw new HttpRequestException($"FlareSolverr returned upstream HTTP {data.Solution.Status} for {url}.",
				statusCode: (HttpStatusCode)data.Solution.Status, inner: null);

		_cookies = data.Solution.Cookies;
		_userAgent = data.Solution.UserAgent;
		_logger.LogInformation("Got data from {Url}", url);
		return data;
	}

	/// <summary>
	/// Converts a response from flaresolverr to an HTML doc
	/// </summary>
	/// <param name="response">The response from flaresolverr</param>
	/// <returns>The HTML document generated from the response</returns>
	private static FlareHtmlDocument FromResponse(SolverResponse response)
	{
		var doc = new FlareHtmlDocument
		{
			FlareSolution = response.Solution
		};
		doc.LoadHtml(response.Solution.Response);
		return doc;
	}

	/// <summary>
	/// Requests data from the given URL and returns the raw response
	/// </summary>
	/// <param name="url">The URL to fetch</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <param name="count">The number of retry attempts</param>
	/// <param name="proxy">The optional proxy to use for the request</param>
	/// <returns>The raw response from the URL</returns>
	public virtual Task<SolverResponse> Get(string url, CancellationToken token, SolverProxy? proxy = null, int count = 0)
	{
		return DoRequest(url, true, null, proxy, count, token);
	}

	/// <summary>
	/// Requests data from the given URL and returns the raw response
	/// </summary>
	/// <param name="url">The URL to fetch</param>
	/// <param name="body">The body of the request</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <param name="count">The number of retry attempts</param>
	/// <param name="proxy">The optional proxy to use for the request</param>
	/// <returns>The raw response from the URL</returns>
	public virtual Task<SolverResponse> Post(string url, NameValueCollection body, CancellationToken token, SolverProxy? proxy = null, int count = 0)
	{
		return DoRequest(url, false, body, proxy, count, token);
	}

	/// <summary>
	/// Requests HTML from the given URL
	/// </summary>
	/// <param name="url">The URL to fetch</param>
	/// <param name="cache">Whether or not to cache the page</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <param name="proxy">The optional proxy to use for the request</param>
	/// <returns>The HTML document retrieved from the URL</returns>
	/// <remarks>This does not use <see cref="LimitCheck(CancellationToken)"/></remarks>
	public virtual async Task<FlareHtmlDocument> GetHtml(string url, CancellationToken token, bool cache = false, SolverProxy? proxy = null)
	{
		if (_pageCache.TryGetValue(url, out var doc))
			return doc;

		var resp = await DoRequest(url, true, null, proxy, 0, token);
		var page = FromResponse(resp);
		if (cache) _pageCache[url] = page;
		return page;
	}

	/// <summary>
	/// Requests HTML from the given URL
	/// </summary>
	/// <param name="url">The URL to fetch</param>
	/// <param name="body">The body of the request</param>
	/// <param name="cache">Whether or not to cache the page</param>
	/// <param name="token">The cancellation token for the request</param>
	/// <param name="proxy">The optional proxy to use for the request</param>
	/// <returns>The HTML document retrieved from the URL</returns>
	/// <remarks>This does not use <see cref="LimitCheck(CancellationToken)"/></remarks>
	public virtual async Task<FlareHtmlDocument> PostHtml(string url, CancellationToken token, NameValueCollection? body = null, bool cache = false, SolverProxy? proxy = null)
	{
		if (_pageCache.TryGetValue(url, out var doc))
			return doc;

		var resp = await DoRequest(url, false, body, proxy, 0, token);
		var page = FromResponse(resp);
		if (cache) _pageCache[url] = page;
		return page;
	}
}
