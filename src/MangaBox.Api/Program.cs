using MangaBox.All;

// Disable reload before the host registers recursive file watches under the mounted image caches.
var builder = WebApplication.CreateBuilder(["--hostBuilder:reloadConfigOnChange=false", .. args]);

#if DEBUG
var appFile = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
builder.Configuration.AddJsonFile(appFile, optional: false, reloadOnChange: false);
#endif

builder.Configuration.AddUserSecrets<Program>();

builder.Services.AddControllers()
	.AddJsonOptions(opts =>
	{
		opts.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
		opts.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
		opts.JsonSerializerOptions.AllowTrailingCommas = true;
		opts.JsonSerializerOptions.NumberHandling = JsonNumberHandling.AllowReadingFromString;
	});
builder.Services.AddOpenApi();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddCustomSwaggerGen();
builder.Services
	.AddAuthMiddleware()
	.AddTelemetry();

builder.Services.AddScheduledTasks();

await builder.Services.AddMangaBox(builder.Configuration);

builder.Services.AddSingleton<MangaRefreshQueue>();
builder.Services.AddHostedService(services => services.GetRequiredService<MangaRefreshQueue>());
builder.Services.AddHostedService<LogLoaderBackgroundService>();
builder.Services.AddHostedService<NewMangaBackgroundService>();

#if !DEBUG
builder.Services.AddHostedService<RISBackgroundService>();
builder.Services.AddHostedService<NewChapterBackgroundService>();
#endif

var app = builder.Build();

app.UseCors(c => c
   .AllowAnyHeader()
   .AllowAnyMethod()
   .AllowAnyOrigin()
   .WithExposedHeaders("Content-Disposition", "Content-Length"));

var logger = app.Services.GetRequiredService<ILogger<Program>>();
var pub = app.Services.GetRequiredService<IMangaPublishService>();

logger.LogInformation("Starting publish queues...");
await pub.Init();
logger.LogInformation("Finished starting publish queues. Starting web server...");

app.RegisterBoxing();
await app.AddScheduledTasks();

if (app.Environment.IsDevelopment() ||
	builder.Configuration[Constants.APPLICATION_NAME + ":EnableSwagger"]?.ToLower() == "true")
{
	app.MapOpenApi();
	app.UseSwagger();
	app.UseSwaggerUI(c =>
	{
		c.SwaggerEndpoint("/swagger/v1/swagger.json", "MangaBox V1");
	});
}

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapPrometheusScrapingEndpoint();
app.MapControllers();

app.Run();
