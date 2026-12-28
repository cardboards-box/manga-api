namespace MangaBox.Utilities.Comix;

using Flare;
using Flare.Models;
using MangaBox.Services.Imaging;

/// <summary>Controls which Comix resources may use the server's own connection.</summary>
public class ComixOptions
{
	/// <summary>Use the solver's own connection for Comix HTML.</summary>
	public bool DirectHtml { get; set; } = true;

	/// <summary>Fetch first-party covers directly. Chapter images use the proxy pool.</summary>
	public bool DirectCovers { get; set; } = true;
}

/// <summary>
/// A service for getting HTML documents from Comix
/// </summary>
public interface IComixHtmlService : IAsyncDisposable, IDisposable
{
    /// <summary>
    /// Fetches HTML from Comix
    /// </summary>
    /// <param name="url">The URL of the document to request</param>
    /// <param name="token">The cancellation token</param>
    /// <returns>The returned HTML</returns>
    Task<FlareHtmlDocument> GetHtml(string url, CancellationToken token);
}

internal class ComixHtmlService(
	IApiService _api,
	IComixWAFService _waf,
	IFlareSolverService _flare,
	IProxiedHttpService _proxies,
	ILogger<ComixHtmlService> _logger,
	ComixOptions _comix) : IComixHtmlService
{
    private const int WAF_RETRY_MAX = 3;
    private const int WAF_RETRY_MIN_WAIT = 10;
    private const int WAF_RETRY_MAX_WAIT = 30;
	private const int HTML_REQUEST_MAX = 4;
	private const int HTML_RETRY_BASE_SECONDS = 2;
    private const string DEBUG_DIR = "comix-html";
	private static readonly TimeSpan _directSpacing = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan _rateLimitPause = TimeSpan.FromMinutes(1);

#if DEBUG
    public static bool DEBUG { get; set; } = true;
#else
    public static bool DEBUG { get; set; } = false;
#endif

    private static readonly JsonSerializerOptions _options = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
    };

	private DateTimeOffset _nextRequest;
    private ComixWAFVerify? _wafResult;
    private SolverSolution? _flareResult;
    private FlareSolverInstance? _instance;
    private SolverSession? _session;
    private ProxyEndpoint? _proxyEndpoint;
    private readonly SemaphoreSlim _instanceLock = new(1, 1);
	private readonly SemaphoreSlim _requestLock = new(1, 1);

    private SolverCookie? _flareCookie => _flareResult?.Cookies.FirstOrDefault(t => t.Name.EqualsIc("cf_clearance"));

    public static async Task Debug(string tag, CancellationToken token, params object?[] states)
    {
        if (!DEBUG) return;

        if (!Directory.Exists(DEBUG_DIR))
            Directory.CreateDirectory(DEBUG_DIR);

        var path = Path.Combine(DEBUG_DIR, $"{DateTimeOffset.UtcNow:yyyy-MM-dd_HH-mm-ss-fff}_{tag}");

        for(var i = 0; i < states.Length; i++)
        {
            var state = states[i];
            if (state is null) continue;

            if (state is FlareHtmlDocument doc)
            {
                await File.WriteAllTextAsync($"{path}-state-{i + 1}.html", doc.FlareSolution.Response, token);
                state = doc.FlareSolution;
            }

            var result = JsonSerializer.Serialize(state, state.GetType(), _options);
            await File.WriteAllTextAsync($"{path}-state-{i + 1}.json", result, token);
        }
    }

    public async Task<FlareSolverInstance> Instance(CancellationToken token)
    {
        if (_instance is not null)
            return _instance;

        await _instanceLock.WaitAsync(token);
        try
        {
            if (_instance is not null)
                return _instance;

			_session = await CreateSession(token);

            _instance = new FlareSolverInstance(_session, _logger)
            {
				// Comix owns retries so a failed session can move to another proxy.
				MaxRetries = 0,
                MaxRequestsBeforePauseMin = 5,
                MaxRequestsBeforePauseMax = 15,
                ResponseWait = TimeSpan.FromSeconds(2),
                DisableMedia = false
            };
            return _instance;
        }
        finally
        {
            _instanceLock.Release();
        }
    }

	private async Task<SolverSession> CreateSession(CancellationToken token)
	{
		if (_comix.DirectHtml)
		{
			_logger.LogInformation("Creating a direct, rate-limited Comix FlareSolverr session");
			return await _flare.CreateSession(null, token);
		}

		var (endpoint, lease) = await _proxies.Aquire(token);
		using (lease)
		{
			_logger.LogInformation("Creating Comix FlareSolverr session through proxy {ProxyUrl}", endpoint.Url);
			var session = await _flare.CreateSession(endpoint.CreateSolverProxy(), token);
			_proxyEndpoint = endpoint;
			return session;
		}
	}

    public async Task<bool> GetWaf(string url, CancellationToken token, bool forceRefresh = false)
    {
        if (forceRefresh)
            _wafResult = null;

        if (_wafResult is not null && _wafResult.Valid)
            return true;

        if (_flareResult is null || _flareCookie is null)
            return false;

        for (var i = 0; i < WAF_RETRY_MAX; i++)
        {
            _wafResult = await _waf.GetCookie(
                new(url, _flareResult.UserAgent, _flareCookie.Value),
                _proxyEndpoint,
                token);
            await Debug(nameof(GetWaf), token, _wafResult);
            if (_wafResult.Success)
                return true;

            var wait = Random.Shared.Next(WAF_RETRY_MIN_WAIT, WAF_RETRY_MAX_WAIT);
            _logger.LogInformation("WAF Fetch failed, retrying in {Wait} seconds (attempt {Attempt}/{MaxAttempts}): {State}",
                wait, i + 1, WAF_RETRY_MAX, JsonSerializer.Serialize(_wafResult, _options));
            await Task.Delay(TimeSpan.FromSeconds(wait), token);
        }

        return false;
    }

    public bool CanRawDog([MaybeNullWhen(false)] out string cf, [MaybeNullWhen(false)] out string waf, [MaybeNullWhen(false)] out string ua)
    {
        cf = waf = ua = null;

        _ = Debug(nameof(CanRawDog), 
            default, 
            _flareResult, 
            _wafResult,
            _wafResult?.Valid ?? false,
            (_flareResult?.Cookies
                .FirstOrDefault(t => t.Name.EqualsIc("cf_clearance"))?
                .Expires.EpochSeconds() ?? DateTime.MinValue).ToString("yyyy-MM-dd_HH-mm-ss-fff"));

        if (_flareResult is null ||
            _wafResult is null ||
            !_wafResult.Valid ||
            string.IsNullOrEmpty(_wafResult.Cookie))
            return false;

        var cfCookie = _flareResult.Cookies.FirstOrDefault(t => t.Name.EqualsIc("cf_clearance"));
        if (cfCookie is null) return false;

        var expires = cfCookie.Expires.EpochSeconds();
        if (expires < DateTimeOffset.UtcNow)
            return false;

        cf = cfCookie.Value;
        waf = _wafResult.Cookie;
        ua = _flareResult.UserAgent;
        return true;
    }

    public async Task<FlareHtmlDocument?> RawDog(string url, CancellationToken token)
    {
        if (!CanRawDog(out var cf, out var waf, out var ua))
            return null;

        var headers = DiExtensions.ComixBaseHeaders(url, ua);
        headers.Add("cookie", [$"cf_clearance={cf}; {waf}"]);

        var request = _api.Create(url, null, "GET", token: token)
            .Message(c =>
            {
                foreach (var (key, value) in headers)
                    c.Headers.Add(key, value);
            });
        if (_proxyEndpoint is not null)
            request.ClientFactory(_ => _proxyEndpoint.CreateClient());

        using var result = await request.Result();
        if (result is null) return null;

        var content = await result.Content.ReadAsStringAsync(token);
        var doc = new FlareHtmlDocument()
        { 
            FlareSolution = _flareResult! 
        };
        doc.LoadHtml(content);
        await Debug(nameof(RawDog), token, doc, _wafResult, headers);
        return doc;
    }

    public async Task<FlareHtmlDocument> Flared(string url, CancellationToken token)
    {
        var instance = await Instance(token);
        if (_wafResult is not null &&
            _wafResult.Valid &&
            !string.IsNullOrWhiteSpace(_wafResult.Cookie))
        {
            var parts = _wafResult.Cookie.Split('=', 2);
            if (parts.Length == 2 && parts[0].EqualsIc("waf_pass"))
            {
                instance.SetCookie(parts[0], parts[1]);
                var cookie = instance.Cookies.First(t => t.Name.EqualsIc(parts[0]));
                cookie.Domain = "." + ComixSite.LEGACY_DOMAIN;
                cookie.Path = "/";
                cookie.Secure = true;
                cookie.HttpOnly = true;
                cookie.SameSite = "Lax";
            }
        }

        // FlareSolverr ignores request-level proxies when a session is supplied. The
        // proxy is therefore bound when the session is created in Instance().
        var result = await instance.GetHtml(url, token);
        if (IsBrowserError(result, out var error))
            throw new HttpRequestException($"FlareSolverr browser failed to load {url}: {error}");

        _flareResult = result.FlareSolution;
        await Debug(nameof(Flared), token, result);
        return result;
    }

    private static bool IsSecurityCheck(FlareHtmlDocument document)
    {
        var title = document.DocumentNode.SelectSingleNode("//title")?.InnerText ?? string.Empty;
        return title.ContainsIc("Security check");
    }

    private static bool IsBrowserError(FlareHtmlDocument document, [MaybeNullWhen(false)] out string error)
    {
        error = document.DocumentNode
            .SelectSingleNode("//*[@id='error-debugging-info']")?
            .InnerText?
            .Trim();

        if (!string.IsNullOrWhiteSpace(error))
            return true;

        var response = document.FlareSolution.Response;
        var match = Regex.Match(response, @"&quot;errorCode&quot;:&quot;(?<code>ERR_[A-Z0-9_]+)&quot;");
        if (!match.Success)
            match = Regex.Match(response, "\\\"errorCode\\\"\\s*:\\s*\\\"(?<code>ERR_[A-Z0-9_]+)\\\"");

        error = match.Success ? match.Groups["code"].Value : null;
        return error is not null;
    }

	public async Task<FlareHtmlDocument> GetHtml(string url, CancellationToken token)
	{
		// Serialize access to the session, its cookies and the direct request timer.
		await _requestLock.WaitAsync(token);
		try
		{
			if (_comix.DirectHtml)
				return await GetDirectHtml(url, token);

			return await GetHtmlWithRecovery(url, token);
		}
		finally
		{
			_requestLock.Release();
		}
	}

	private async Task<FlareHtmlDocument> GetDirectHtml(string url, CancellationToken token)
	{
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !ComixSite.IsReader(uri) ||
			uri.IdnHost != ComixSite.DOMAIN || !uri.AbsolutePath.StartsWith("/title/", StringComparison.Ordinal))
			throw new ArgumentException("Direct Comix requests require a Comix title or chapter URL.", nameof(url));

		var delay = _nextRequest - DateTimeOffset.UtcNow;
		if (delay > TimeSpan.Zero)
			await Task.Delay(delay, token);

		var spacing = _directSpacing;
		try
		{
			return await GetHtmlCore(url, token);
		}
		catch (HttpRequestException ex)
		{
			if (ex.StatusCode == HttpStatusCode.TooManyRequests)
				spacing = _rateLimitPause;
			await ResetSession();
			throw;
		}
		finally
		{
			_nextRequest = DateTimeOffset.UtcNow + spacing;
		}
	}

	private async Task<FlareHtmlDocument> GetHtmlWithRecovery(string url, CancellationToken token)
	{
		for (var attempt = 1; attempt <= HTML_REQUEST_MAX; attempt++)
		{
			try
			{
				return await GetHtmlCore(url, token);
			}
			catch (HttpRequestException ex) when (!token.IsCancellationRequested)
			{
				var proxyUrl = _proxyEndpoint?.Url;
				await ResetSession();
				if (attempt == HTML_REQUEST_MAX || ex.StatusCode == HttpStatusCode.TooManyRequests)
					throw;

				var delay = TimeSpan.FromSeconds(HTML_RETRY_BASE_SECONDS * Math.Pow(2, attempt - 1));
				_logger.LogWarning(ex,
					"Comix HTML failed through proxy {ProxyUrl}; creating a new session after {DelaySeconds} seconds ({Attempt}/{MaxAttempts}): {Url}",
					proxyUrl, delay.TotalSeconds, attempt, HTML_REQUEST_MAX, url);
				await Task.Delay(delay, token);
			}
		}

		throw new InvalidOperationException("Comix HTML retry loop exited unexpectedly.");
	}

	private async Task ResetSession()
	{
		var session = _session;
		_wafResult = null;
		_flareResult = null;
		_instance = null;
		_proxyEndpoint = null;
		_session = null;
		if (session is null)
			return;

		try
		{
			await session.DisposeAsync();
		}
		catch (Exception ex)
		{
			// A restarted solver may already have lost this session. Cleanup must
			// not prevent recovery or hide the original browser/proxy failure.
			_logger.LogWarning(ex, "Could not remove the discarded Comix FlareSolverr session");
		}
	}

	private async Task<FlareHtmlDocument> GetHtmlCore(string url, CancellationToken token)
	{
		var result = await Flared(url, token);
		if (!IsSecurityCheck(result))
			return result;

		if (new Uri(url).IdnHost != ComixSite.LEGACY_DOMAIN)
			throw new InvalidOperationException($"Comix returned a security check for {url}.");

		// A locally unexpired waf_pass can still be rejected by Comix. If that
		// happens, solve a fresh challenge instead of returning the HTTP 200
		// security page to callers as though it were the requested document.
		_logger.LogWarning("Comix returned a security check for {Url}; refreshing the WAF pass", url);
		if (!await GetWaf(url, token, forceRefresh: true))
			throw new HttpRequestException($"Failed to solve the Comix security check for {url}.");

		result = await Flared(url, token);
		if (IsSecurityCheck(result))
			throw new HttpRequestException(
				$"Comix continued to return a security check for {url} after refreshing the WAF pass.");

		return result;
	}

    public void Dispose()
    {
        DisposeAsync().AsTask().Wait();
    }

	public async ValueTask DisposeAsync()
	{
		await _requestLock.WaitAsync();
		try
		{
			await ResetSession();
		}
		finally
		{
			_requestLock.Release();
		}
	}
}
