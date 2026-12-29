namespace MangaBox.Api.Middleware.Background;

using Match;

/// <summary>
/// The background service for indexing images
/// </summary>
public class RISBackgroundService(
	IRISIndexService _index,
	IMangaPublishService _service,
	ILogger<RISBackgroundService> _logger) : BackgroundService
{
	/// <inheritdoc />
	protected override Task ExecuteAsync(CancellationToken stoppingToken)
	{
		_logger.LogInformation("[RIS Indexing] Starting RIS indexing background service");
		return _service.NewImages.Process(async (image) =>
		{
			try
			{
				var force = image.Force ?? false;
				var response = await _index.Index(image.Id, force, stoppingToken);
				if (response.Success) return;
				if (!force && response.Code == StatusCodes.Status409Conflict) return;

				var errors = string.Join("; ", response.Errors ?? []).ForceNull() ?? "Unknown error";
				_logger.LogWarning("[RIS Indexing] Failed to index image {Id} in RIS: {Error}", image.Id, errors);
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "[RIS Indexing] Error occurred while indexing image: {id}", image.Id);
			}
		}, stoppingToken);
	}
}
