namespace MangaBox.Cli.Verbs.Tests;

/// <summary>Exercises the deployed progress queries against temporary tables in a rolled-back transaction.</summary>
internal static class ChapterProgressTests
{
	private const string SETUP = """
		CREATE TEMP TABLE mb_manga_progress (LIKE public.mb_manga_progress INCLUDING ALL);
		CREATE TEMP TABLE mb_chapter_progress (LIKE public.mb_chapter_progress INCLUDING ALL);
		CREATE TEMP TABLE mb_manga_ext (LIKE public.mb_manga_ext INCLUDING ALL);
		CREATE TEMP TABLE mb_chapters (LIKE public.mb_chapters INCLUDING ALL);
		CREATE TEMP TABLE mb_profiles (id uuid, deleted_at timestamp, username text, avatar text);
		CREATE TEMP TABLE mb_manga (LIKE public.mb_manga INCLUDING ALL);
		CREATE TEMP TABLE mb_sources (id uuid, slug text);
		CREATE TEMP TABLE mb_images (LIKE public.mb_images INCLUDING ALL);
		CREATE TEMP TABLE mb_logs (source text, category text, log_level int, message text, created_at timestamp);
		SET LOCAL search_path = pg_temp;
		INSERT INTO mb_profiles (id) VALUES (:profileId);
		INSERT INTO mb_sources VALUES (:sourceId, 'mangadex');
		INSERT INTO mb_manga (id, source_id, original_source_id, url, content_rating, nsfw, is_hidden, ordinal_volume_reset)
		VALUES (:mangaId, :sourceId, 'test', 'test', 0, false, false, false);
		INSERT INTO mb_chapters (manga_id, source_id, ordinal)
		SELECT :mangaId, n::text, n FROM generate_series(1, 21) n;
		INSERT INTO mb_chapters (manga_id, source_id, ordinal, id)
		VALUES (:mangaId, 'extra', 5.5, gen_random_uuid()), (:mangaId, 'alternate', 5, gen_random_uuid()),
			(:mangaId, '22', 22, :chapterId), (:mangaId, '23', 23, :latest);
		INSERT INTO mb_logs VALUES (NULL, 'New Chapter Indexing', 4,
			'Failed to load chapter ' || :latest::text || ': No pages were found for chapter.', CURRENT_TIMESTAMP);
		""";

	/// <summary>Verifies progress and reindexing after automatic cleanup and explicit chapter deletion.</summary>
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
			chapterId = Guid.NewGuid(), latest = Guid.NewGuid(), pageOrdinal = 20, completed = true,
			id = Guid.NewGuid()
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
				INSERT INTO mb_images (chapter_id, manga_id, ordinal) VALUES (:latest, :mangaId, 1);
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

			await connection.ExecuteAsync(Command("""
				CREATE TEMP TABLE mb_people (LIKE public.mb_people INCLUDING ALL);
				CREATE TEMP TABLE mb_manga_relationships (LIKE public.mb_manga_relationships INCLUDING ALL);
				CREATE TEMP TABLE mb_tags (LIKE public.mb_tags INCLUDING ALL);
				CREATE TEMP TABLE mb_manga_tags (LIKE public.mb_manga_tags INCLUDING ALL);
				ALTER TABLE mb_manga_tags ADD CONSTRAINT mb_manga_tags_unique UNIQUE (manga_id, tag_id);
				SET LOCAL search_path = pg_temp, public;
				INSERT INTO mb_chapters (id, manga_id, source_id, ordinal, attributes)
				VALUES (:id, :mangaId, 'manual', 8.5, NULL);
				INSERT INTO mb_images (chapter_id, manga_id, ordinal, deleted_at)
				VALUES (:id, :mangaId, 1, CURRENT_TIMESTAMP);
				"""));
			var delete = await Script("delete_chapter");
			if (await connection.QuerySingleAsync<Guid>(delete) != mangaId)
				throw new InvalidDataException("Explicit deletion did not return the affected manga.");
			if ((await connection.QueryAsync<Guid>(delete)).Any())
				throw new InvalidDataException("Explicit chapter deletion was not idempotent.");

			var import = new CommandDefinition((await Script("upsert_manga")).CommandText, new
			{
				source_id = parameters.sourceId,
				profile_id = (Guid?)null,
				manga_json = """
					{"id":"test","homePage":"test","chapters":[
						{"id":"manual","number":8.5,"pages":[{"page":"one"},{"page":"two"}]},
						{"id":"23","number":23,"pages":[{"page":"recovered"}]}
					]}
					"""
			}, transaction, cancellationToken: token);
			await connection.ExecuteAsync(import);
			await connection.ExecuteAsync(import);
			if (!await connection.QuerySingleAsync<bool>(Command("""
				SELECT (SELECT deleted_at IS NOT NULL FROM mb_chapters WHERE id = :id)
					AND NOT EXISTS (SELECT FROM mb_images WHERE chapter_id = :id AND deleted_at IS NULL)
					AND EXISTS (SELECT FROM mb_images WHERE chapter_id = :latest AND deleted_at IS NULL)
				""")))
				throw new InvalidDataException("Reindexing did not respect explicit deletion and automatic recovery.");

			await connection.ExecuteAsync(progress);
			const string REOPENED = """
				SELECT NOT is_completed AND progress_percentage = 2300::numeric / 24
					AND last_read_chapter_id = :chapterId
				FROM mb_manga_progress
				""";
			if (!await connection.QuerySingleAsync<bool>(Command(REOPENED)))
				throw new InvalidDataException("Restoring the chapter did not reopen the title at 23 of 24.");
			logger.LogInformation("Chapter progress, deletion and reindexing regression checks passed");
		}
		finally
		{
			transaction.Rollback();
		}
	}
}
