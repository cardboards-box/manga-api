namespace MangaBox.Cli.Verbs.Tests;

/// <summary>Exercises the deployed progress queries against temporary tables in a rolled-back transaction.</summary>
internal static class ChapterProgressTests
{
	private const string SETUP = """
		CREATE TEMP TABLE mb_manga_progress (LIKE public.mb_manga_progress INCLUDING ALL);
		CREATE TEMP TABLE mb_chapter_progress (LIKE public.mb_chapter_progress INCLUDING ALL);
		CREATE TEMP TABLE mb_manga_ext (LIKE public.mb_manga_ext INCLUDING ALL);
		CREATE TEMP TABLE mb_chapters (LIKE public.mb_chapters INCLUDING ALL);
		CREATE TEMP TABLE mb_profiles (id uuid, deleted_at timestamp);
		CREATE TEMP TABLE mb_manga (id uuid, source_id uuid, created_at timestamp, deleted_at timestamp);
		CREATE TEMP TABLE mb_sources (id uuid, slug text);
		CREATE TEMP TABLE mb_images (chapter_id uuid, deleted_at timestamp);
		CREATE TEMP TABLE mb_logs (source text, category text, log_level int, message text, created_at timestamp);
		SET LOCAL search_path = pg_temp;
		INSERT INTO mb_profiles VALUES (:profileId, NULL);
		INSERT INTO mb_sources VALUES (:sourceId, 'mangadex');
		INSERT INTO mb_manga VALUES (:mangaId, :sourceId, CURRENT_TIMESTAMP, NULL);
		INSERT INTO mb_chapters (manga_id, source_id, ordinal)
		SELECT :mangaId, n::text, n FROM generate_series(1, 21) n;
		INSERT INTO mb_chapters (manga_id, source_id, ordinal, id)
		VALUES (:mangaId, 'extra', 5.5, gen_random_uuid()), (:mangaId, 'alternate', 5, gen_random_uuid()),
			(:mangaId, '22', 22, :chapterId), (:mangaId, '23', 23, :latest);
		INSERT INTO mb_logs VALUES (NULL, 'New Chapter Indexing', 4,
			'Failed to load chapter ' || :latest::text || ': No pages were found for chapter.', CURRENT_TIMESTAMP);
		""";

	/// <summary>Verifies recovery, removal, stale summaries and reappearance of a final chapter.</summary>
	/// <param name="sql">PostgreSQL connection provider.</param>
	/// <param name="logger">Test output.</param>
	/// <param name="token">Cancellation for file and database operations.</param>
	/// <returns>A task that fails if the stored position or chapter counts diverge.</returns>
	public static async Task Run(ISqlService sql, ILogger logger, CancellationToken token)
	{
		var root = Path.Combine(AppContext.BaseDirectory, "Scripts");
		var view = await File.ReadAllTextAsync(Path.Combine(root, "Views", "mb_vw_chapter_numbers.sql"), token);
		var mangaId = Guid.NewGuid();
		var parameters = new
		{
			mangaId, ids = new[] { mangaId }, sourceId = Guid.NewGuid(), profileId = Guid.NewGuid(),
			chapterId = Guid.NewGuid(), latest = Guid.NewGuid(), pageOrdinal = 20, completed = true
		};
		using var connection = await sql.CreateConnection();
		using var transaction = connection.BeginTransaction();
		CommandDefinition Command(string query) => new(query, parameters, transaction, cancellationToken: token);
		async Task<CommandDefinition> Script(string name) =>
			Command(await File.ReadAllTextAsync(Path.Combine(root, "Queries", name + ".sql"), token));

		try
		{
			await connection.ExecuteAsync(Command(SETUP));
			var select = view.IndexOf("SELECT", StringComparison.OrdinalIgnoreCase);
			await connection.ExecuteAsync(Command("CREATE TEMP VIEW mb_vw_chapter_numbers AS " + view[select..]));
			var summary = await Script("update_manga_ext");
			var progress = await Script("update_in_progress");
			var save = await Script("upsert_chapter_progress");
			var cleanup = await Script("delete_chapters_with_404s");
			await connection.ExecuteAsync(summary);
			await connection.ExecuteAsync(save);
			if ((await connection.QueryAsync<Guid>(cleanup)).Any())
				throw new InvalidDataException("Cleanup removed a new chapter before it could retry.");
			await connection.ExecuteAsync(Command("""
				UPDATE mb_logs SET created_at = CURRENT_TIMESTAMP - INTERVAL '5 minutes';
				INSERT INTO mb_images VALUES (:latest, NULL);
				"""));
			if ((await connection.QueryAsync<Guid>(cleanup)).Any())
				throw new InvalidDataException("Cleanup removed a recovered chapter.");

			await connection.ExecuteAsync(Command("UPDATE mb_images SET deleted_at = CURRENT_TIMESTAMP"));
			if (await connection.QuerySingleAsync<Guid>(cleanup) != mangaId)
				throw new InvalidDataException("The empty chapter was not removed.");
			await connection.ExecuteAsync(progress);
			const string COMPLETE = """
				SELECT is_completed AND progress_percentage = 100 AND last_read_chapter_id = :chapterId
				FROM mb_manga_progress
				""";
			if (!await connection.QuerySingleAsync<bool>(Command(COMPLETE)))
				throw new InvalidDataException("Removing the empty chapter did not restore completion.");
			await connection.ExecuteAsync(save);
			if (!await connection.QuerySingleAsync<bool>(Command(COMPLETE)))
				throw new InvalidDataException("A stale final ordinal reset the reader's progress.");
			await connection.ExecuteAsync(await Script("upsert_progress"));
			if (!await connection.QuerySingleAsync<bool>(Command(COMPLETE)))
				throw new InvalidDataException("Mark-all selected a removed chapter.");

			await connection.ExecuteAsync(summary);
			if (!await connection.QuerySingleAsync<bool>(Command("""
				SELECT last_chapter_id = :chapterId AND chapter_count = 24 AND unique_chapter_count = 23
				FROM mb_manga_ext
				""")))
				throw new InvalidDataException("The chapter summary retained the removed release.");
			await connection.ExecuteAsync(Command("UPDATE mb_chapters SET deleted_at = NULL WHERE id = :latest"));
			await connection.ExecuteAsync(progress);
			const string REOPENED = """
				SELECT NOT is_completed AND progress_percentage = 2300::numeric / 24
					AND last_read_chapter_id = :chapterId
				FROM mb_manga_progress
				""";
			if (!await connection.QuerySingleAsync<bool>(Command(REOPENED)))
				throw new InvalidDataException("Restoring the chapter did not reopen the title at 23 of 24.");
			logger.LogInformation("Chapter progress and cleanup regression checks passed");
		}
		finally
		{
			transaction.Rollback();
		}
	}
}
