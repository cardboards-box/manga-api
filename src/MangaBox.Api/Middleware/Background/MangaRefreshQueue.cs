using System.Threading.Channels;

namespace MangaBox.Api.Middleware.Background;

/// <summary>Runs manual refreshes independently of the lifetime of an individual HTTP request.</summary>
public sealed class MangaRefreshQueue(
	IMangaLoaderService _loader,
	ILogger<MangaRefreshQueue> _logger) : BackgroundService
{
	private const int MAX_PENDING = 32;
	private const int MAX_CONCURRENT = 8;
	private static readonly TimeSpan _requestWindow = TimeSpan.FromSeconds(60);
	private static readonly TimeSpan _resultLifetime = TimeSpan.FromMinutes(2);
	private static readonly TimeSpan _refreshLimit = TimeSpan.FromMinutes(15);
	private readonly Channel<Refresh> _queue = Channel.CreateBounded<Refresh>(MAX_PENDING);
	private readonly Dictionary<Guid, Refresh> _jobs = [];
	private readonly Lock _lock = new();

	private sealed class Refresh(Guid profileId, Guid mangaId)
	{
		internal Guid Id { get; } = Guid.NewGuid();
		internal Guid ProfileId { get; } = profileId;
		internal Guid MangaId { get; } = mangaId;
		internal DateTimeOffset Deadline { get; } = DateTimeOffset.UtcNow + _refreshLimit;
		internal DateTimeOffset KeepUntil { get; set; }
		internal TaskCompletionSource<Boxed> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	/// <summary>Starts or rejoins a refresh and waits for one HTTP response window.</summary>
	/// <param name="profileId">The authenticated caller.</param>
	/// <param name="mangaId">The requested manga.</param>
	/// <param name="refreshId">The previous response's continuation ID, if any.</param>
	/// <param name="token">Cancels this wait while the hosted worker owns the refresh.</param>
	/// <returns>The final response, or a continuation ID while the refresh is running.</returns>
	public async Task<(Boxed? Result, Guid? Continuation)> Wait(
		Guid profileId,
		Guid mangaId,
		Guid? refreshId,
		CancellationToken token)
	{
		if (token.IsCancellationRequested) return (new Boxed(StatusCodes.Status499ClientClosedRequest), null);
		var job = FindOrStart(profileId, mangaId, refreshId);
		if (job is null)
		{
			var error = refreshId.HasValue
				? Boxed.NotFound("Refresh", "Refresh expired or unavailable. Please refresh again.")
				: new Boxed(503) { Errors = ["The refresh queue is full. Please try again later."] };
			return (error, null);
		}

		try
		{
			var result = await job.Completion.Task.WaitAsync(_requestWindow, token);
			// The controller stamps each response with its own request ID and elapsed time.
			if (result is Boxed<MangaBoxType<MbManga>> { Data: { } manga })
				return (Boxed.Ok(manga), null);

			return (new Boxed(result.Code, result.Type) { Description = result.Description, Errors = result.Errors }, null);
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			return (new Boxed(StatusCodes.Status499ClientClosedRequest), null);
		}
		catch (TimeoutException)
		{
			if (job.Deadline <= DateTimeOffset.UtcNow) return (Interrupted(), null);

			// Only redirected requests need a result after the worker finishes. Completion
			// may race with this timeout and cleanup, so restore the entry under the lock.
			lock (_lock)
			{
				job.KeepUntil = DateTimeOffset.UtcNow + _resultLifetime;
				_jobs[job.Id] = job;
			}
			return (null, job.Id);
		}
	}

	private Refresh? FindOrStart(Guid profileId, Guid mangaId, Guid? refreshId)
	{
		lock (_lock)
		{
			var now = DateTimeOffset.UtcNow;
			foreach (var expired in _jobs.Values.Where(job => job.Completion.Task.IsCompleted && job.KeepUntil <= now).ToArray())
				_jobs.Remove(expired.Id);

			if (refreshId.HasValue)
			{
				var job = _jobs.GetValueOrDefault(refreshId.Value);
				return job?.ProfileId == profileId && job.MangaId == mangaId ? job : null;
			}

			var active = _jobs.Values.FirstOrDefault(job =>
				job.ProfileId == profileId && job.MangaId == mangaId && !job.Completion.Task.IsCompleted);
			if (active is not null) return active;

			var refresh = new Refresh(profileId, mangaId);
			if (!_queue.Writer.TryWrite(refresh)) return null;
			_jobs.Add(refresh.Id, refresh);
			return refresh;
		}
	}

	/// <inheritdoc />
	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		var options = new ParallelOptions { MaxDegreeOfParallelism = MAX_CONCURRENT, CancellationToken = stoppingToken };
		try
		{
			await Parallel.ForEachAsync(_queue.Reader.ReadAllAsync(stoppingToken), options, RunRefresh);
		}
		finally
		{
			_queue.Writer.TryComplete();
			while (_queue.Reader.TryRead(out var job))
				job.Completion.TrySetCanceled(stoppingToken);
		}
	}

	private async ValueTask RunRefresh(Refresh job, CancellationToken stoppingToken)
	{
		var remaining = job.Deadline - DateTimeOffset.UtcNow;
		if (remaining <= TimeSpan.Zero)
		{
			job.Completion.SetResult(Interrupted());
			return;
		}

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
		timeout.CancelAfter(remaining);
		try
		{
			var result = await _loader.Refresh(job.ProfileId, job.MangaId, timeout.Token);
			job.Completion.SetResult(result);
		}
		catch (OperationCanceledException) when (timeout.IsCancellationRequested)
		{
			job.Completion.SetResult(Interrupted());
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Manual refresh {RefreshId} failed for manga {MangaId}", job.Id, job.MangaId);
			job.Completion.SetResult(Boxed.Exception(ex));
		}
	}

	private static Boxed Interrupted() => new(StatusCodes.Status503ServiceUnavailable)
	{
		Errors = ["Refresh interrupted. Please try again."]
	};
}
