using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using SQLite;
using Tunetastic.Common.Services.SettingsBackup;

namespace Tunetastic.Common.Services;

/// <summary>
/// Provides utility methods for managing database interactions within the Tunetastic application.
/// This class includes functionality to initialize the database, manage songs, playlists, and related entries.
/// It ensures efficient operations like insertion, query, update, and deletion of song and playlist data.
/// </summary>
public partial class DatabaseHelper
{
	[GeneratedRegex(@"\s+")]
	private static partial Regex WhitespaceRegex();

	[GeneratedRegex(@"(^\^)|(\$$)|\\b|\\B|\(\?[imnsux\-]")]
	private static partial Regex RegexMetaCharCheckRegex();

	[GeneratedRegex(@"^\w")]
	private static partial Regex StartsWordCharRegex();

	[GeneratedRegex(@"\w$")]
	private static partial Regex EndsWordCharRegex();

	[GeneratedRegex(@"^\d{4}$")]
	private static partial Regex FourDigitYearRegex();
	/// <summary>
	/// Legacy <c>YearMonth</c> bucket used in <c>SongActivity</c> to hold pre-update play counts (Option B).
	/// </summary>
	public const string LegacyMonthBucket = "0000-00";

	private static DatabaseHelper _instance = null!;
	private SQLiteAsyncConnection _database = null!;
	private readonly ConcurrentDictionary<string, SemaphoreSlim> _pendingTagWritePathLocks = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, long> _pathTagVersions = new(StringComparer.OrdinalIgnoreCase);

	private DatabaseHelper() { }

	/// <summary>
	/// A static property that provides a singleton instance of the `DatabaseHelper` class.
	/// This property ensures that only one instance of `DatabaseHelper` is created and shared across the application.
	/// </summary>
	public static DatabaseHelper Instance
	{
		get
		{
			return _instance ??= new DatabaseHelper();
		}
	}

	/// <summary>
	/// Opens (or creates) the app's local SQLite database and ensures the full schema exists.
	/// Creates the following tables:
	/// <list type="bullet">
	/// <item>
	/// <description><c>Library</c>
	/// <list type="bullet">
	/// <item><description><c>Name</c> (TEXT, NOT NULL) — Display name for the library entry.</description></item>
	/// <item><description><c>Path</c> (TEXT, NOT NULL, UNIQUE, COLLATE NOCASE) — Filesystem path to the library root.</description></item>
	/// </list>
	/// </description>
	/// </item>
	/// <item>
	/// <description><c>MusicFormats</c>
	/// <list type="bullet">
	/// <item><description><c>Extension</c> (TEXT, PRIMARY KEY, COLLATE NOCASE) — File extension, e.g. mp3, flac.</description></item>
	/// <item><description><c>Description</c> (TEXT, NOT NULL) — Human-readable format name.</description></item>
	/// <item><description><c>Enabled</c> (INTEGER, NOT NULL) — 0/1 flag for whether this format is scanned.</description></item>
	/// <item><description><c>Category</c> (TEXT, NOT NULL, DEFAULT '') — UI grouping category, e.g. Lossy, Lossless, Container, Game / Console.</description></item>
	/// <item><description><c>CategoryDescription</c> (TEXT, NOT NULL, DEFAULT '') — Human-readable description of the category.</description></item>
	/// <item><description><c>Codecs</c> (TEXT, NOT NULL, DEFAULT '') — Codecs/encodings carried by the format, e.g. G.711 (u-law).</description></item>
	/// <item><description><c>SortOrder</c> (INTEGER, NOT NULL, DEFAULT 0) — Display order used when listing formats (seeded with the format's index).</description></item>
	/// </list>
	/// </description>
	/// </item>
	/// <item>
	/// <description><c>Songs</c>
	/// <list type="bullet">
	/// <item><description><c>Id</c> (INTEGER, PRIMARY KEY AUTOINCREMENT) — Surrogate key.</description></item>
	/// <item><description><c>Path</c> (TEXT, UNIQUE) — Filesystem path to the audio file.</description></item>
	/// <item><description><c>Title</c> (TEXT) — Track title.</description></item>
	/// <item><description><c>Artists</c> (TEXT) — Raw/unsplit artist string as read from tags.</description></item>
	/// <item><description><c>Album</c> (TEXT) — Album name.</description></item>
	/// <item><description><c>Genre</c> (TEXT) — Genre tag.</description></item>
	/// <item><description><c>Year</c> (TEXT) — Release year.</description></item>
	/// <item><description><c>PlayCount</c> (INTEGER) — Number of times played.</description></item>
	/// <item><description><c>Cover</c> (TEXT) — Path or reference to cached cover art.</description></item>
	/// <item><description><c>Duration</c> (REAL) — Track length.</description></item>
	/// <item><description><c>DateAdded</c> (DATETIME) — Last modified/created time for the file.</description></item>
	/// <item><description><c>DateLastPlayed</c> (DATETIME, DEFAULT NULL) — Last played timestamp.</description></item>
	/// <item><description><c>Extension</c> (TEXT) — File extension.</description></item>
	/// <item><description><c>AudioBitrate</c> (TEXT, DEFAULT NULL) — Bitrate metadata.</description></item>
	/// <item><description><c>AudioChannels</c> (TEXT, DEFAULT NULL) — Channel count/layout metadata.</description></item>
	/// <item><description><c>AudioSampleRate</c> (TEXT, DEFAULT NULL) — Sample rate metadata.</description></item>
	/// <item><description><c>AudioCodecDescription</c> (TEXT, DEFAULT NULL) — Human-readable codec description.</description></item>
	/// <item><description><c>FileSize</c> (TEXT) — File size.</description></item>
	/// <item><description><c>Lyrics</c> (TEXT, DEFAULT NULL) — Cached lyrics text.</description></item>
	/// <item><description><c>PlayerType</c> (TEXT, NOT NULL, DEFAULT 'Flyleaf') — Playback engine for this file.</description></item>
	/// </list>
	/// </description>
	/// </item>
	/// <item>
	/// <description><c>Playlists</c>
	/// <list type="bullet">
	/// <item><description><c>Id</c> (INTEGER, PRIMARY KEY AUTOINCREMENT) — Surrogate key.</description></item>
	/// <item><description><c>Name</c> (TEXT) — Playlist name.</description></item>
	/// </list>
	/// </description>
	/// </item>
	/// <item>
	/// <description><c>PlaylistSongs</c>
	/// <list type="bullet">
	/// <item><description><c>PlaylistId</c> (INTEGER, PK composite, FK → Playlists.Id ON DELETE CASCADE) — Owning playlist.</description></item>
	/// <item><description><c>SongPath</c> (TEXT, PK composite, FK → Songs.Path ON DELETE CASCADE) — Referenced song.</description></item>
	/// <item><description><c>Position</c> (INTEGER, DEFAULT 0) — Sort order within the playlist.</description></item>
	/// </list>
	/// </description>
	/// </item>
	/// <item>
	/// <description><c>QueuedPlayingList</c>
	/// <list type="bullet">
	/// <item><description><c>Id</c> (INTEGER, PRIMARY KEY AUTOINCREMENT) — Surrogate key.</description></item>
	/// <item><description><c>Path</c> (TEXT, NOT NULL, FK → Songs.Path ON DELETE CASCADE) — Queued song.</description></item>
	/// <item><description><c>Position</c> (INTEGER) — Order within the queue.</description></item>
	/// </list>
	/// </description>
	/// </item>
	/// <item>
	/// <description><c>Artists</c>
	/// <list type="bullet">
	/// <item><description><c>Id</c> (INTEGER, PRIMARY KEY AUTOINCREMENT) — Surrogate key.</description></item>
	/// <item><description><c>Name</c> (TEXT, NOT NULL, UNIQUE, COLLATE NOCASE) — Artist name.</description></item>
	/// <item><description><c>ArtistImage</c> (TEXT) — Path or reference to cached artist image.</description></item>
	/// <item><description><c>ArtistDescription</c> (TEXT) — Bio/description text.</description></item>
	/// </list>
	/// </description>
	/// </item>
	/// <item>
	/// <description><c>SongArtists</c>
	/// <list type="bullet">
	/// <item><description><c>SongPath</c> (TEXT, PK composite, NOT NULL, FK → Songs.Path ON DELETE CASCADE) — Song side of the link.</description></item>
	/// <item><description><c>ArtistId</c> (INTEGER, PK composite, NOT NULL, FK → Artists.Id ON DELETE CASCADE) — Artist side of the link.</description></item>
	/// </list>
	/// </description>
	/// </item>
	/// <item>
	/// <description><c>ArtistSplitRules</c> (UNIQUE on Type + Pattern + IsRegex)
	/// <list type="bullet">
	/// <item><description><c>Id</c> (INTEGER, PRIMARY KEY AUTOINCREMENT) — Surrogate key.</description></item>
	/// <item><description><c>Type</c> (TEXT, NOT NULL, CHECK IN 'Splitter'/'Exception') — Rule type.</description></item>
	/// <item><description><c>Pattern</c> (TEXT, NOT NULL) — Literal string or regex pattern to match.</description></item>
	/// <item><description><c>IsRegex</c> (INTEGER, NOT NULL, DEFAULT 0) — 0/1 whether Pattern is a regex.</description></item>
	/// <item><description><c>Active</c> (INTEGER, NOT NULL, DEFAULT 1) — 0/1 whether the rule is enabled.</description></item>
	/// <item><description><c>IsBuiltIn</c> (INTEGER, NOT NULL, DEFAULT 0) — 0/1 whether this is an app-shipped default rule.</description></item>
	/// </list>
	/// </description>
	/// </item>
	/// <item>
	/// <description><c>PendingTagWrites</c>
	/// <list type="bullet">
	/// <item><description><c>Path</c> (TEXT, PRIMARY KEY, FK → Songs.Path ON DELETE CASCADE) — Library song with pending changes.</description></item>
	/// <item><description><c>Cover</c> (INTEGER, NOT NULL, DEFAULT 0) — Dirty flag for cover art.</description></item>
	/// <item><description><c>Title</c> (INTEGER, NOT NULL, DEFAULT 0) — Dirty flag for title.</description></item>
	/// <item><description><c>Artist</c> (INTEGER, NOT NULL, DEFAULT 0) — Dirty flag for artist.</description></item>
	/// <item><description><c>Album</c> (INTEGER, NOT NULL, DEFAULT 0) — Dirty flag for album.</description></item>
	/// <item><description><c>Genre</c> (INTEGER, NOT NULL, DEFAULT 0) — Dirty flag for genre.</description></item>
	/// <item><description><c>Year</c> (INTEGER, NOT NULL, DEFAULT 0) — Dirty flag for year.</description></item>
	/// <item><description><c>Lyrics</c> (INTEGER, NOT NULL, DEFAULT 0) — Dirty flag for lyrics.</description></item>
	/// <item><description><c>Track</c> (INTEGER, NOT NULL, DEFAULT 0) — Dirty flag for track number.</description></item>
	/// </list>
	/// </description>
	/// </item>
	/// <item>
	/// <description><c>SongFTS</c> (FTS5 virtual table, content='Songs', content_rowid='Id')
	/// <list type="bullet">
	/// <item><description><c>Title</c> — Indexed, mirrors Songs.Title.</description></item>
	/// <item><description><c>Album</c> — Indexed, mirrors Songs.Album.</description></item>
	/// <item><description><c>Genre</c> — Indexed, mirrors Songs.Genre.</description></item>
	/// <item><description><c>Year</c> — Indexed, mirrors Songs.Year.</description></item>
	/// <item><description><c>Artists</c> — Indexed, mirrors Songs.Artists.</description></item>
	/// <item><description><c>Path</c> — UNINDEXED, carried through for row identification.</description></item>
	/// </list>
	/// </description>
	/// </item>
	/// <item>
	/// <description><c>ArtistFTS</c> (FTS5 virtual table, content='Artists', content_rowid='Id')
	/// <list type="bullet">
	/// <item><description><c>Name</c> — Indexed, mirrors Artists.Name.</description></item>
	/// </list>
	/// </description>
	/// </item>
	/// <item>
	/// <description><c>FileScanMeta</c>
	/// <list type="bullet">
	/// <item><description><c>Path</c> (TEXT, PRIMARY KEY, FK → Songs.Path ON DELETE CASCADE) — Snapshot of a scanned file.</description></item>
	/// <item><description><c>LastModifiedUtc</c> (INTEGER, NOT NULL) — Last write time in UTC ticks.</description></item>
	/// <item><description><c>CreationTimeUtc</c> (INTEGER, NOT NULL) — Creation time in UTC ticks.</description></item>
	/// <item><description><c>FileSizeBytes</c> (INTEGER, NOT NULL) — Size of the file in bytes.</description></item>
	/// <item><description><c>LastScannedUtc</c> (INTEGER, NOT NULL) — UTC ticks of the scan that wrote the row.</description></item>
	/// </list>
	/// </description>
	/// </item>
	/// </list>
	/// The method also creates the supporting indexes (<c>idx_Songs_*</c>, <c>idx_ExternalSongs_*</c>,
	/// <c>idx_PlaylistSongs_*</c>, <c>idx_QueuedPlayingList_*</c>, <c>idx_SongArtists_*</c> and
	/// <c>idx_ArtistSplitRules_*</c>) and rebuilds both FTS tables.
	/// </summary>
	/// <returns>A <see cref="Task"/> that completes once schema creation, migration, and seeding have finished.</returns>
	private const string LyricsFlagsBackfillKey = "LyricsFlagsBackfillV1";

	/// <summary>
	/// Set during <see cref="InitializeDatabase"/> when the <c>LyricsFlags</c> column is newly added,
	/// the durable completion marker is absent, or existing rows still have uncomputed embedded lyrics flags.
	/// </summary>
	public bool NeedsLyricsFlagsBackfill { get; private set; }

	public async Task InitializeDatabase()
	{
		string? overridePath = Environment.GetEnvironmentVariable("TUNETASTIC_DB_PATH");
		var dbPath = !string.IsNullOrWhiteSpace(overridePath)
			? overridePath!
			: Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "tunetastic.db3");
		var directory = Path.GetDirectoryName(dbPath);
		if (!string.IsNullOrEmpty(directory))
			Directory.CreateDirectory(directory);
		_database = new SQLiteAsyncConnection(dbPath);

		async Task<bool> AddColumnIfMissing(string table, string column, string typeDef)
		{
			var columns = await _database.QueryAsync<PragmaTableInfo>($"PRAGMA table_info({table})");
			if (!columns.Any(c => string.Equals(c.Name, column, StringComparison.OrdinalIgnoreCase)))
			{
				await _database.ExecuteAsync($"ALTER TABLE {table} ADD COLUMN {column} {typeDef}");
				return true;
			}
			return false;
		}

		await _database.ExecuteAsync("PRAGMA foreign_keys = ON");
		await _database.ExecuteAsync("ANALYZE");
		await _database.ExecuteAsync("PRAGMA optimize");

		await _database.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS Library (
									   Name TEXT NOT NULL,
									   Path TEXT NOT NULL COLLATE NOCASE UNIQUE,
									   Scanned INTEGER NOT NULL DEFAULT 0)");

		await AddColumnIfMissing("Library", "Scanned", "INTEGER NOT NULL DEFAULT 1");

		await _database.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS MusicFormats (
									   Extension TEXT PRIMARY KEY COLLATE NOCASE,
									   Description TEXT NOT NULL,
									   Enabled INTEGER NOT NULL)");

		foreach (var col in new[] { "Category", "CategoryDescription", "Codecs" })
		{
			await AddColumnIfMissing("MusicFormats", col, "TEXT NOT NULL DEFAULT ''");
		}
		await AddColumnIfMissing("MusicFormats", "SortOrder", "INTEGER NOT NULL DEFAULT 0");

		await _database.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS Songs (
									   Id INTEGER PRIMARY KEY AUTOINCREMENT,
									   Path TEXT UNIQUE,
									   Title TEXT,
									   Artists TEXT,
									   Album TEXT,
									   Genre TEXT,
									   Year TEXT,
									   PlayCount INTEGER,
									   Cover TEXT,
									   Duration REAL,
									   DateAdded DATETIME,
									   DateLastPlayed DATETIME DEFAULT NULL,
									   Extension TEXT,
									   AudioBitrate TEXT DEFAULT NULL,
									   AudioChannels TEXT DEFAULT NULL,
									   AudioSampleRate TEXT DEFAULT NULL,
									   AudioCodecDescription TEXT DEFAULT NULL,
									   FileSize TEXT,
									   Lyrics TEXT DEFAULT NULL,
									   LyricsFlags INTEGER NOT NULL DEFAULT 0,
									   PlayerType TEXT NOT NULL DEFAULT 'Flyleaf',
									   Track INTEGER)");

		await _database.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS SchemaMigrations (
									   Key TEXT PRIMARY KEY,
									   CompletedUtc TEXT NOT NULL)");

		await AddColumnIfMissing("Songs", "Track", "INTEGER");
		bool addedLyricsFlags = await AddColumnIfMissing("Songs", "LyricsFlags", "INTEGER NOT NULL DEFAULT 0");
		bool backfillMarkedDone = await _database.ExecuteScalarAsync<int>(
			"SELECT COUNT(*) FROM SchemaMigrations WHERE Key = ?", LyricsFlagsBackfillKey) > 0;
		if (addedLyricsFlags || !backfillMarkedDone)
		{
			NeedsLyricsFlagsBackfill = true;
		}
		else
		{
			int missingEmbedded = await _database.ExecuteScalarAsync<int>(
				"SELECT COUNT(*) FROM Songs WHERE Lyrics IS NOT NULL AND TRIM(Lyrics) != '' AND (LyricsFlags & 3) = 0");
			NeedsLyricsFlagsBackfill = missingEmbedded > 0;
		}

		await _database.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_Songs_Path_nocase ON Songs(Path COLLATE NOCASE)");
		await _database.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_Songs_Title_nocase ON Songs(Title COLLATE NOCASE)");
		await _database.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_Songs_Album_nonempty ON Songs(Album) WHERE Album IS NOT NULL AND TRIM(Album) != ''");
		await _database.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_Songs_Genre_nonempty ON Songs(Genre) WHERE Genre IS NOT NULL AND TRIM(Genre) != ''");
		await _database.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_Songs_Year_nonempty  ON Songs(Year)  WHERE Year  IS NOT NULL AND TRIM(Year)  != ''");

		await _database.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS Playlists (
									   Id INTEGER PRIMARY KEY AUTOINCREMENT,
									   Name TEXT)");

		await _database.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS PlaylistSongs (
									   PlaylistId INTEGER,
									   SongPath TEXT,
									   Position INTEGER DEFAULT 0,
									   PRIMARY KEY (PlaylistId, SongPath),
									   FOREIGN KEY (PlaylistId) REFERENCES Playlists(Id) ON DELETE CASCADE,
									   FOREIGN KEY (SongPath) REFERENCES Songs(Path) ON DELETE CASCADE)");

		await _database.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_PlaylistSongs_PlaylistId_Position ON PlaylistSongs(PlaylistId, Position)");

		await _database.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS QueuedPlayingList (
									   Id INTEGER PRIMARY KEY AUTOINCREMENT,
									   Path TEXT NOT NULL,
									   Position INTEGER,
									   IsExternal INTEGER NOT NULL DEFAULT 0,
									   IsManualPick INTEGER NOT NULL DEFAULT 1)");

		var queueTableSql = await _database.ExecuteScalarAsync<string>("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'QueuedPlayingList'");
		if (!string.IsNullOrEmpty(queueTableSql) && queueTableSql.Contains("FOREIGN KEY", StringComparison.OrdinalIgnoreCase))
		{
			await _database.ExecuteAsync("PRAGMA foreign_keys = OFF");
			try
			{
				await _database.RunInTransactionAsync(conn =>
				{
					conn.Execute("DROP TABLE IF EXISTS QueuedPlayingList_new");
					conn.Execute(@"CREATE TABLE QueuedPlayingList_new (
								   Id INTEGER PRIMARY KEY AUTOINCREMENT,
								   Path TEXT NOT NULL,
								   Position INTEGER,
								   IsExternal INTEGER NOT NULL DEFAULT 0,
								   IsManualPick INTEGER NOT NULL DEFAULT 1)");
					conn.Execute(@"INSERT INTO QueuedPlayingList_new (Id, Path, Position, IsExternal, IsManualPick)
								   SELECT Id, Path, Position, 0, 1 FROM QueuedPlayingList");
					conn.Execute("DROP TABLE QueuedPlayingList");
					conn.Execute("ALTER TABLE QueuedPlayingList_new RENAME TO QueuedPlayingList");
				});
			}
			finally
			{
				await _database.ExecuteAsync("PRAGMA foreign_keys = ON");
			}
		}
		else
		{
			await AddColumnIfMissing("QueuedPlayingList", "IsExternal", "INTEGER NOT NULL DEFAULT 0");
			await AddColumnIfMissing("QueuedPlayingList", "IsManualPick", "INTEGER NOT NULL DEFAULT 1");
		}

		await _database.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_QueuedPlayingList_Path_Position ON QueuedPlayingList(Path, Position)");
		await _database.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_QueuedPlayingList_Position ON QueuedPlayingList(Position)");

		await _database.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS ExternalSongs (
									   Id INTEGER PRIMARY KEY AUTOINCREMENT,
									   Path TEXT UNIQUE,
									   Title TEXT,
									   Artists TEXT,
									   Album TEXT,
									   Genre TEXT,
									   Year TEXT,
									   PlayCount INTEGER,
									   Cover TEXT,
									   Duration REAL,
									   DateAdded DATETIME,
									   DateLastPlayed DATETIME DEFAULT NULL,
									   Extension TEXT,
									   AudioBitrate TEXT DEFAULT NULL,
									   AudioChannels TEXT DEFAULT NULL,
									   AudioSampleRate TEXT DEFAULT NULL,
									   AudioCodecDescription TEXT DEFAULT NULL,
									   FileSize TEXT,
									   Lyrics TEXT DEFAULT NULL,
									   LyricsFlags INTEGER NOT NULL DEFAULT 0,
									   PlayerType TEXT NOT NULL DEFAULT 'Flyleaf',
									   Track INTEGER,
									   InPlaySession INTEGER NOT NULL DEFAULT 0,
									   PlayOrder INTEGER NOT NULL DEFAULT 0)");

		await AddColumnIfMissing("ExternalSongs", "LyricsFlags", "INTEGER NOT NULL DEFAULT 0");

		await _database.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_ExternalSongs_Path_nocase ON ExternalSongs(Path COLLATE NOCASE)");

		await _database.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS Artists (
									   Id INTEGER PRIMARY KEY AUTOINCREMENT,
									   Name TEXT NOT NULL COLLATE NOCASE UNIQUE,
									   ArtistImage TEXT,
									   ArtistDescription TEXT)");

		await _database.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS SongArtists (
									   SongPath TEXT NOT NULL,
									   ArtistId INTEGER NOT NULL,
									   PRIMARY KEY (SongPath, ArtistId),
									   FOREIGN KEY (SongPath) REFERENCES Songs(Path) ON DELETE CASCADE,
									   FOREIGN KEY (ArtistId) REFERENCES Artists(Id) ON DELETE CASCADE)");

		await _database.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_SongArtists_ArtistId ON SongArtists(ArtistId)");
		await _database.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_SongArtists_SongPath ON SongArtists(SongPath)");

		await _database.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS ArtistSplitRules (
									   Id INTEGER PRIMARY KEY AUTOINCREMENT,
									   Type TEXT NOT NULL CHECK (Type IN ('Splitter','Exception')),
									   Pattern TEXT NOT NULL,
									   IsRegex INTEGER NOT NULL DEFAULT 0,
									   Active INTEGER NOT NULL DEFAULT 1,
									   IsBuiltIn INTEGER NOT NULL DEFAULT 0,
									   UNIQUE(Type, Pattern, IsRegex))");

		await _database.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_ArtistSplitRules_ActiveType ON ArtistSplitRules(Active, Type)");

		await _database.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS PendingTagWrites (
									   Path TEXT PRIMARY KEY,
									   FOREIGN KEY (Path) REFERENCES Songs(Path) ON DELETE CASCADE)");

		foreach (var col in new[] { "Cover", "Title", "Artist", "Album", "Genre", "Year", "Lyrics", "Track" })
		{
			await AddColumnIfMissing("PendingTagWrites", col, "INTEGER NOT NULL DEFAULT 0");
		}

		await _database.ExecuteAsync("DROP TABLE IF EXISTS ExternalPendingTagWrites");

		var pendingTableSql = await _database.ExecuteScalarAsync<string>("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'PendingTagWrites'");
		if (!string.IsNullOrEmpty(pendingTableSql) && !pendingTableSql.Contains("FOREIGN KEY", StringComparison.OrdinalIgnoreCase))
		{
			await _database.ExecuteAsync("PRAGMA foreign_keys = OFF");
			try
			{
				await _database.RunInTransactionAsync(conn =>
				{
					conn.Execute("DROP TABLE IF EXISTS PendingTagWrites_new");
					conn.Execute(@"CREATE TABLE PendingTagWrites_new (
								   Path TEXT PRIMARY KEY,
								   Cover INTEGER NOT NULL DEFAULT 0,
								   Title INTEGER NOT NULL DEFAULT 0,
								   Artist INTEGER NOT NULL DEFAULT 0,
								   Album INTEGER NOT NULL DEFAULT 0,
								   Genre INTEGER NOT NULL DEFAULT 0,
								   Year INTEGER NOT NULL DEFAULT 0,
								   Lyrics INTEGER NOT NULL DEFAULT 0,
								   Track INTEGER NOT NULL DEFAULT 0,
								   FOREIGN KEY (Path) REFERENCES Songs(Path) ON DELETE CASCADE)");
					conn.Execute(@"INSERT INTO PendingTagWrites_new (Path, Cover, Title, Artist, Album, Genre, Year, Lyrics, Track)
								   SELECT Path, Cover, Title, Artist, Album, Genre, Year, Lyrics, Track
								   FROM PendingTagWrites
								   WHERE Path IN (SELECT Path FROM Songs)");
					conn.Execute("DROP TABLE PendingTagWrites");
					conn.Execute("ALTER TABLE PendingTagWrites_new RENAME TO PendingTagWrites");
				});
			}
			finally
			{
				await _database.ExecuteAsync("PRAGMA foreign_keys = ON");
			}
		}

		await _database.ExecuteAsync(@"CREATE VIRTUAL TABLE IF NOT EXISTS SongFTS
									   USING fts5(
									   Title,
									   Album,
									   Genre,
									   Year,
									   Artists,
									   Path UNINDEXED,
									   content='Songs',
									   content_rowid='Id',
									   tokenize='unicode61')");

		await _database.ExecuteAsync("INSERT INTO SongFTS(SongFTS) VALUES('rebuild')");

		await _database.ExecuteAsync(@"CREATE VIRTUAL TABLE IF NOT EXISTS ArtistFTS
									   USING fts5(
									   Name,
									   content='Artists',
									   content_rowid='Id',
									   tokenize='unicode61')");

		await _database.ExecuteAsync("INSERT INTO ArtistFTS(ArtistFTS) VALUES('rebuild')");

		await _database.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS FileScanMeta (
									   Path TEXT PRIMARY KEY,
									   LastModifiedUtc INTEGER NOT NULL,
									   CreationTimeUtc INTEGER NOT NULL,
									   FileSizeBytes INTEGER NOT NULL,
									   LastScannedUtc INTEGER NOT NULL,
									   FOREIGN KEY (Path) REFERENCES Songs(Path) ON DELETE CASCADE);");

		await _database.RunInTransactionAsync(conn =>
		{
			bool songActivityExists = conn.ExecuteScalar<int>(
				"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'SongActivity'") > 0;

			conn.Execute(@"CREATE TABLE IF NOT EXISTS SongActivity (
						   SongPath TEXT NOT NULL,
						   YearMonth TEXT NOT NULL,
						   PlayCount INTEGER NOT NULL DEFAULT 0,
						   SkipCount INTEGER NOT NULL DEFAULT 0,
						   DirectPickCount INTEGER NOT NULL DEFAULT 0,
						   ReplayCount INTEGER NOT NULL DEFAULT 0,
						   ListenSeconds REAL NOT NULL DEFAULT 0,
						   PRIMARY KEY (SongPath, YearMonth),
						   FOREIGN KEY (SongPath) REFERENCES Songs(Path) ON DELETE CASCADE)");

			conn.Execute(@"CREATE INDEX IF NOT EXISTS idx_SongActivity_YearMonth ON SongActivity(YearMonth)");

			if (!songActivityExists)
			{
				conn.Execute(@"INSERT OR IGNORE INTO SongActivity (SongPath, YearMonth, PlayCount)
							   SELECT Path, ?, PlayCount
							   FROM Songs
							   WHERE PlayCount > 0", LegacyMonthBucket);
			}
		});

		await TryInitializeDetailedStatsStartDateAsync();

		await PopulateMusicFormatTable();

		await EnsureDefaultArtistRules();
		await ReloadArtistSplitRules();

		await EnsureArtistLinksPopulated();
	}

	/// <summary>
	/// Records the initial local <c>yyyy-MM-dd</c> date when detailed <c>SongActivity</c> tracking began
	/// if not already configured (using the earliest non-legacy <c>SongActivity</c> month when rows exist).
	/// Safe no-op in unpackaged CLI/test contexts and never overwrites an existing or restored date.
	/// </summary>
	private async Task TryInitializeDetailedStatsStartDateAsync()
	{
		try
		{
			var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
			if (localSettings.Values.TryGetValue(nameof(LocalSave.DetailedStatsStartDate), out var existing)
				&& !string.IsNullOrWhiteSpace(existing?.ToString()))
			{
				return;
			}

			string? earliestMonth = await _database.ExecuteScalarAsync<string?>(
				"SELECT MIN(YearMonth) FROM SongActivity WHERE YearMonth != ?",
				LegacyMonthBucket);

			string startDate = !string.IsNullOrWhiteSpace(earliestMonth) && earliestMonth.Length == 7 && earliestMonth[4] == '-'
				? earliestMonth + "-01"
				: DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

			localSettings.Values[nameof(LocalSave.DetailedStatsStartDate)] = startDate;
		}
		catch (Exception)
		{
			// ApplicationData.Current may be unavailable in unpackaged CLI/test contexts.
		}
	}

	/// <summary>
	/// Retrieves all saved library entries from the database.
	/// This method queries the 'Library' table and fetches the name and path of each library,
	/// sorted in ascending order based on the row ID.
	/// If an error occurs during the query execution, an empty list is returned.
	/// </summary>
	/// <returns>
	/// A task that represents the asynchronous operation of fetching all libraries.
	/// The task result contains a list of <see cref="LibraryModel"/> objects representing the retrieved library entries.
	/// </returns>
	public async Task<List<LibraryModel>> GetAllLibraries()
	{
		try
		{
			return await _database.QueryAsync<LibraryModel>("SELECT Name, Path, Scanned FROM Library ORDER BY rowid ASC");
		}
		catch (Exception)
		{
			return [];
		}
	}

	/// <summary>
	/// Retrieves library folders that have been added but not yet included in a completed scan.
	/// </summary>
	public async Task<List<LibraryModel>> GetUnscannedLibraries()
	{
		try
		{
			return await _database.QueryAsync<LibraryModel>("SELECT Name, Path, Scanned FROM Library WHERE Scanned = 0 ORDER BY rowid ASC");
		}
		catch (Exception)
		{
			return [];
		}
	}

	/// <summary>
	/// Marks only the specified library paths as scanned so libraries added during a scan remain pending.
	/// </summary>
	public async Task MarkLibrariesScannedAsync(IEnumerable<string> paths)
	{
		var pathList = paths
			.Where(p => !string.IsNullOrWhiteSpace(p))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();

		if (pathList.Count == 0)
			return;

		await _database.RunInTransactionAsync(conn =>
		{
			foreach (var path in pathList)
				conn.Execute("UPDATE Library SET Scanned = 1 WHERE Scanned = 0 AND Path = ?", path);
		});
	}

	/// <summary>
	/// Adds new library or updates existing ones in the database based on its paths.
	/// This method ensures that library with the same path is updated with new names,
	/// while new library is inserted.
	/// </summary>
	/// <param name="library">A model of <see cref="LibraryModel"/> containing the library's name and path.</param>
	/// <returns>
	/// A task that represents the asynchronous operation of adding or updating library in the database.
	/// </returns>
	/// <summary>
	/// Returns a friendly display name for a library folder path.
	/// </summary>
	public static string GetFolderDisplayName(string path)
	{
		var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		var name = Path.GetFileName(trimmed);
		return string.IsNullOrWhiteSpace(name) ? trimmed : name;
	}

	public async Task AddOrUpdateLibrary(LibraryModel library)
	{
		if (library == null) return;

		string name = string.IsNullOrWhiteSpace(library.Name) && !string.IsNullOrWhiteSpace(library.Path)
			? GetFolderDisplayName(library.Path)
			: library.Name;

		const string sql = @"INSERT INTO Library (Name, Path, Scanned)
							 VALUES (?, ?, ?)
							 ON CONFLICT(Path) DO UPDATE SET
							 Name = excluded.Name,
							 Scanned = excluded.Scanned;";

		await _database.RunInTransactionAsync(conn =>
		{
			conn.Execute(sql, name, library.Path, library.Scanned ? 1 : 0);
		});
	}

	/// <summary>
	/// Removes a specified library from the database based on its path.
	/// This operation performs a deletion in the 'Library' table for the given library model.
	/// </summary>
	/// <param name="model">
	/// The <see cref="LibraryModel"/> object representing the library to be removed.
	/// The model must have a non-null, non-empty, and non-whitespace Path property.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation of removing a library from the database.
	/// </returns>
	public async Task RemoveLibrary(LibraryModel model)
	{
		if (model == null || string.IsNullOrWhiteSpace(model.Path))
			return;

		await _database.ExecuteAsync("DELETE FROM Library WHERE Path = ?", model.Path);
	}

	/// <summary>
	/// Seeds the <c>MusicFormats</c> table with the app's built-in catalogue of supported audio file formats.
	/// Each seed entry (extension, description, category, category description, codecs and default enabled state)
	/// is upserted keyed on <c>Extension</c>, with <c>SortOrder</c> set to the entry's position in the seed list so
	/// formats are listed in their intended display order.
	/// On conflict only the descriptive columns (<c>Description</c>, <c>Category</c>, <c>CategoryDescription</c>,
	/// <c>Codecs</c> and <c>SortOrder</c>) are refreshed, so the user's <c>Enabled</c> choice is preserved, and rows
	/// not present in the seed list are left untouched — the method never deletes rows.
	/// Categories group the formats for the settings UI (e.g. Lossy, Lossless, Container, Legacy and Game / Console).
	/// Invoked by <see cref="InitializeDatabase"/> after the schema has been created.
	/// </summary>
	/// <returns>A <see cref="Task"/> that completes once every seed format has been inserted or updated.</returns>
	private async Task PopulateMusicFormatTable()
	{
		const string upsertSql = @"INSERT INTO MusicFormats (Extension, Description, Category, CategoryDescription, Codecs, SortOrder, Enabled)
								   VALUES (@Extension, @Description, @Category, @CategoryDescription, @Codecs, @SortOrder, @DefaultEnabled)
								   ON CONFLICT(Extension) DO UPDATE SET
								   Description = excluded.Description,
								   Category = excluded.Category,
								   CategoryDescription = excluded.CategoryDescription,
								   Codecs = excluded.Codecs,
								   SortOrder = excluded.SortOrder";

		var seedFormats = new (string Extension, string Description, string Category, string CategoryDescription, string Codecs, bool DefaultEnabled)[]
		{
			// Lossy - the most common everyday compressed audio formats
			(".mp3", "Perceptual lossy audio compression format using psychoacoustic masking to reduce file sizes significantly while maintaining acceptable sound quality.", "Lossy", "The most common everyday compressed audio formats", "MP3 (MPEG-1/2 Layer III)", true),
			(".aac", "Raw Advanced Audio Coding elementary stream utilizing MDCT-based lossy compression for improved coding efficiency compared to MP3 at similar bitrates.", "Lossy", "The most common everyday compressed audio formats", "AAC, HE-AAC/AAC+, xHE-AAC, AAC-ELD", true),
			(".m4b", "MPEG-4 audio container variation with support for bookmarking points and chapter index markers, commonly used for audiobooks.", "Lossy", "The most common everyday compressed audio formats", "AAC", false),
			(".m4r", "MPEG-4 audio container variation formatted for customizable mobile device ringtone loops.", "Lossy", "The most common everyday compressed audio formats", "AAC", false),
			(".opus", "IETF-standardized low-delay lossy codec utilizing SILK for speech coding and CELT for music delivery across dynamic bitrates.", "Lossy", "The most common everyday compressed audio formats", "Opus", false),
			(".ac3", "Perceptual audio coding format delivering up to 5.1 discrete surround sound channels using psychoacoustic bitrate allocation, widely used for cinema and home theater.", "Lossy", "The most common everyday compressed audio formats", "AC-3 / Dolby Digital", false),
			(".eac3", "Enhanced AC-3 bitstream format increasing channel counts, efficiency, and supported bitrates over traditional Dolby Digital streams.", "Lossy", "The most common everyday compressed audio formats", "E-AC-3 / Dolby Digital Plus", false),
			(".ec3", "Alternative extension for Enhanced AC-3 surround sound bitstreams.", "Lossy", "The most common everyday compressed audio formats", "E-AC-3 / Dolby Digital Plus", false),
			(".a52", "Raw ATSC A/52 bitstream file containing unencapsulated Dolby Digital surround audio.", "Lossy", "The most common everyday compressed audio formats", "AC-3 / Dolby Digital", false),
			(".amr", "Adaptive Multi-Rate audio bitstream designed for speech coding using Algebraic Code-Excited Linear Prediction algorithms, historically the standard voice codec for GSM phones.", "Lossy", "The most common everyday compressed audio formats", "AMR-NB, AMR-WB / G.722.2", false),
			(".awb", "Wideband Adaptive Multi-Rate speech stream operating at higher sample rates to improve voice clarity.", "Lossy", "The most common everyday compressed audio formats", "AMR-WB / G.722.2, AMR-WB+", false),
			(".evrc", "Enhanced Variable Rate Codec format dynamically adjusting speech bitrate according to background noise levels.", "Lossy", "The most common everyday compressed audio formats", "EVRC / EVRC-B / EVRC-WB", false),
			(".qcp", "Qualcomm Code Excited Linear Prediction format wrapping variable-rate speech data into RIFF chunks.", "Lossy", "The most common everyday compressed audio formats", "EVRC / EVRC-B / EVRC-WB, QCELP", false),
			(".gsm", "Full Rate speech coding audio file format based on Regular Pulse Excitation - Long Term Prediction algorithms, one of the original GSM cellular voice codecs.", "Lossy", "The most common everyday compressed audio formats", "GSM 06.10", false),
			(".spx", "Patent-free speech compression codec based on CELP algorithm variations, optimized for low latency and voice processing features.", "Lossy", "The most common everyday compressed audio formats", "Speex", false),
			(".ilbc", "Internet Low Bitrate Codec designed for speech over IP networks, offering robust packet-loss concealment per frame.", "Lossy", "The most common everyday compressed audio formats", "iLBC", false),
			(".ulaw", "Raw audio file encoded with North American and Japanese standard ITU-T G.711 logarithmic companding for speech compression.", "Lossy", "The most common everyday compressed audio formats", "G.711 (u-law)", false),
			(".alaw", "Raw audio file encoded with European standard ITU-T G.711 logarithmic companding for voice data.", "Lossy", "The most common everyday compressed audio formats", "G.711 (A-law)", false),
			(".g722", "Standardized wideband speech codec utilizing Sub-band Adaptive Differential Pulse Code Modulation operating at a 16 kHz sample rate.", "Lossy", "The most common everyday compressed audio formats", "G.722", false),
			(".g726", "ADPCM speech coding format compressing PCM audio into low-bitrate streams for telecommunications.", "Lossy", "The most common everyday compressed audio formats", "G.726", false),
			(".g729", "Narrowband speech codec utilizing Conjugate-Structure Algebraic-Code-Excited Linear-Prediction to encode voice at very low bitrates.", "Lossy", "The most common everyday compressed audio formats", "G.729", false),
			(".g723", "Dual-rate speech codec utilizing multipulse Maximum Likelihood Quantization and CELP algorithms for telecom applications.", "Lossy", "The most common everyday compressed audio formats", "G.723.1", false),
			(".silk", "Variable bitrate audio compression format utilizing linear predictive coding for speech transmission, developed for Skype.", "Lossy", "The most common everyday compressed audio formats", "Silk (Skype)", false),
			(".siren", "Wideband audio codec developed for teleconferencing systems using Transform-domain Weighted Interleave Vector Quantization.", "Lossy", "The most common everyday compressed audio formats", "Siren", false),
			(".at3", "Adaptive Transform Acoustic Coding bitstream using sub-band coding and psychoacoustic masking, developed by Sony for Walkman and MiniDisc devices.", "Lossy", "The most common everyday compressed audio formats", "ATRAC / ATRAC3", false),
			(".oma", "OpenMG Audio container format wrapping ATRAC-compressed streams with embedded DRM protection frameworks.", "Lossy", "The most common everyday compressed audio formats", "ATRAC / ATRAC3", false),
			(".aa3", "ATRAC3 audio file variant used within Sony software and hardware playback systems.", "Lossy", "The most common everyday compressed audio formats", "ATRAC / ATRAC3", false),
			(".mp2", "Earlier MPEG perceptual audio layer offering less compression efficiency than MP3, historically used in broadcast and digital radio.", "Lossy", "The most common everyday compressed audio formats", "MP2 (MPEG-1/2 Layer II)", false),
			(".mp1", "Original MPEG audio layer with the simplest psychoacoustic model of the three, largely superseded by Layer II and III.", "Lossy", "The most common everyday compressed audio formats", "MP1 (MPEG-1/2 Layer I)", false),
			(".vqf", "Transform-domain audio format co-developed by NTT and Yamaha, utilizing Vector Quantization to compress audio at low bitrates.", "Lossy", "The most common everyday compressed audio formats", "VQF (TwinVQ)", false),
			(".swf", "Shockwave Flash vector graphic container packaging sound assets encoded in Nellymoser or similar low-bitrate codecs.", "Lossy", "The most common everyday compressed audio formats", "Nellymoser ASAO", false),

			// Lossy / Container - lossy-encoded audio wrapped inside a general multimedia container
			(".mp4", "MPEG-4 Part 14 multimedia container storing synchronized audio bitstreams alongside metadata, menus, or video tracks.", "Lossy / Container", "Lossy-encoded audio wrapped inside a general multimedia container", "AAC, MP4 audio", false),
			(".ogg", "Open-source multimedia container managed by Xiph.Org designed to multiplex lossy codecs like Vorbis or Opus into streamable packets.", "Lossy / Container", "Lossy-encoded audio wrapped inside a general multimedia container", "Vorbis, Opus, CELT, OGG", false),
			(".oga", "Official Xiph.Org file extension designated specifically for audio-only content stored inside an OGG container.", "Lossy / Container", "Lossy-encoded audio wrapped inside a general multimedia container", "Vorbis, OGG", false),
			(".flv", "Flash Video container encoding audio frames using legacy bitstream protocols like Nellymoser or AAC.", "Lossy / Container", "Lossy-encoded audio wrapped inside a general multimedia container", "Nellymoser ASAO, Flash Video audio", false),
			(".rmvb", "RealMedia Variable Bitrate container varying compression dynamically according to image/sound complexity.", "Lossy / Container", "Lossy-encoded audio wrapped inside a general multimedia container", "RealAudio, RealMedia", false),

			// Lossless - formats that preserve full audio fidelity, popular for archiving and audiophile use
			(".flac", "Free Lossless Audio Codec format using linear prediction algorithms to compress digital audio without removing any original acoustic data.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "FLAC", true),
			(".alac", "ALAC stands for Apple Lossless Audio Codec. A codec is a piece of computer code or a program that compresses (shrinks) and decompresses data.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "ALAC", true),
			(".caf", "Core Audio Format container designed by Apple to break 4GB file boundaries using 64-bit offsets for high-capacity audio storage.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "ALAC, Core Audio Format", false),
			(".ape", "Highly efficient lossless audio compression format popular for archiving, trading complex encode/decode CPU cost for strong file-size reduction with no quality loss.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "Monkey's Audio", false),
			(".wv", "Flexible audio compression format featuring a hybrid mode that generates a lossy file alongside a correction file to restore the lossless original.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "WavPack", false),
			(".pcm", "Raw headerless digital audio file consisting of sequential binary pulse-code modulation signal samples.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "PCM", false),
			(".raw", "Unformatted binary sample file lacking standard header information, requiring manual specification of sampling rate, bit depth, and channels.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "PCM", false),
			(".bwf", "Extension of the standard WAV format incorporating broadcast-specific metadata chunks like timestamping and origin identifiers.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "BWF (Broadcast Wave Format)", false),
			(".rf64", "64-bit extension of the RIFF/WAV format replacing the 4GB file size limit with a 64-bit address space for long multi-channel recordings.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "RF64", false),
			(".tta", "Simple real-time lossless audio compressor operating on 8, 16, and 24-bit PCM data using adaptive predictive filtering.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "TTA (True Audio)", false),
			(".shn", "Early lossless compression format utilizing waveform differential predictive coding for archiving digital audio files.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "Shorten", false),
			(".mlp", "Proprietary lossless coding system applying matrixing and Huffman coding to compress multi-channel audio data.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "MLP (Meridian Lossless Packing)", false),
			(".dtshd", "High-definition audio extension containing a core DTS bitstream alongside lossless extension data for full bit-for-bit master reproduction.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "DTS-HD Master Audio", false),
			(".thd", "Lossless audio bitstream format built on Meridian Lossless Packing technology to deliver high-bandwidth, multi-channel surround sound.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "Dolby TrueHD", false),
			(".truehd", "Alternative long extension for Meridian Lossless Packing-based Dolby TrueHD multi-channel audio tracks.", "Lossless", "Formats that preserve full audio fidelity, popular for archiving and audiophile use", "Dolby TrueHD", false),

			// Lossless / Container - uncompressed audio wrapped in a structured container
			(".aiff", "Audio Interchange File Format developed by Apple, storing uncompressed PCM sample data in big-endian byte order inside IFF chunk structures.", "Lossless / Container", "Uncompressed audio wrapped in a structured container", "PCM, AIFF", false),
			(".aifc", "Compressed variant of the Audio Interchange File Format capable of wrapping both compressed and uncompressed audio chunks.", "Lossless / Container", "Uncompressed audio wrapped in a structured container", "AIFF-C (lossless), AIFF", false),

			// Lossless / Lossy / Container - container or format able to hold either lossless or lossy encoded audio
			(".m4a", "MPEG-4 audio container designed to wrap lossy Advanced Audio Coding streams or lossless Apple Lossless streams into a lightweight file structure.", "Lossless / Lossy / Container", "Container or format able to hold either lossless or lossy encoded audio", "ALAC, AAC, HE-AAC/AAC+, xHE-AAC, AAC-ELD, MP4 audio", true),
			(".wav", "Uncompressed or raw audio format based on the Resource Interchange File Format structure, storing pulse-code modulation data across studios and digital audio workstations.", "Lossless / Lossy / Container", "Container or format able to hold either lossless or lossy encoded audio", "PCM, BWF, RF64, G.711, G.726, RIFF/WAV", false),
			(".wma", "Windows Media Audio stream compressed using Microsoft's proprietary compression algorithms ranging from low-bitrate voice to full lossless configurations.", "Lossless / Lossy / Container", "Container or format able to hold either lossless or lossy encoded audio", "WMA Lossless, WMA, WMA Pro, WMA Voice, ASF", false),
			(".ra", "RealAudio file format housing proprietary lossy or lossless audio streams designed for streaming over low-bandwidth dial-up connections.", "Lossless / Lossy / Container", "Container or format able to hold either lossless or lossy encoded audio", "RealAudio Lossless, RealAudio, Cook, RealMedia", false),
			(".rm", "RealMedia multimedia container packaging RealAudio bitstreams alongside control tracks.", "Lossless / Lossy / Container", "Container or format able to hold either lossless or lossy encoded audio", "RealAudio Lossless, RealAudio, RealMedia", false),

			// Lossless / Lossy - single format spanning both fully lossless and compressed variants
			(".dts", "Digital Theater Systems bitstream delivering multi-channel surround sound via perceptual audio coding, used primarily in cinema and home theater systems.", "Lossless / Lossy", "Single format spanning both fully lossless and compressed variants", "DTS-HD Master Audio, DTS, DTS Express, DTS:X", false),

			// Lossless / Lossy / Legacy - legacy format spanning both compression types plus old telephony encodings
			(".au", "Header-based audio file format introduced by Sun Microsystems, capable of storing uncompressed PCM or companded G.711 speech samples.", "Lossless / Lossy / Legacy", "Legacy format spanning both compression types plus old telephony encodings","PCM, G.711, AU (Sun/NeXT)", false),

			// Container - general multimedia containers primarily used for video/audio distribution
			(".mov", "Apple QuickTime multimedia container storing structured tracks of compressed or uncompressed audio with timecode references.", "Container", "General multimedia containers primarily used for video/audio distribution", "QuickTime", false),
			(".webm", "Royalty-free HTML5-focused media container based on Matroska, optimized for web playback of audio encoded in Opus or Vorbis.", "Container", "General multimedia containers primarily used for video/audio distribution", "WebM audio", false),
			(".asf", "Advanced Systems Format container structured around GUID-identified objects to multiplex compressed audio streams and metadata.", "Container", "General multimedia containers primarily used for video/audio distribution", "ASF / Windows Media", false),
			(".mka", "Extensible open-standard audio-only container based on EBML (Extensible Binary Meta Language) housing arbitrary audio codecs.", "Container", "General multimedia containers primarily used for video/audio distribution", "Matroska Audio", false),
			(".mxf", "Material Exchange Format container storing audio essence with associated descriptive structural metadata for professional production workflows.", "Container", "General multimedia containers primarily used for video/audio distribution", "MXF", false),
			(".ts", "MPEG-2 Transport Stream container multiplexing packetized audio streams with error-correction capabilities for noisy communication channels.", "Container", "General multimedia containers primarily used for video/audio distribution", "MPEG transport stream", false),
			(".mts", "High-definition AVCHD video and audio file format utilizing modified MPEG transport stream packetizing.", "Container", "General multimedia containers primarily used for video/audio distribution", "MPEG transport stream", false),
			(".m2ts", "Blu-ray Disc audio/video container format based on the MPEG-2 transport stream, modified with a 4-byte timestamp prefix per packet.", "Container", "General multimedia containers primarily used for video/audio distribution", "LPCM in MPEG", false),
			(".ogx", "Xiph.Org container extension used for multiplexed application-level streams and complex media sessions.", "Container", "General multimedia containers primarily used for video/audio distribution", "OGG", false),
			(".f4a", "MPEG-4 audio file variant structured for Flash Player media distribution.", "Container", "General multimedia containers primarily used for video/audio distribution", "Flash Video audio", false),
			(".3gp", "Simplified multimedia container format defined by the 3rd Generation Partnership Project for low-bandwidth mobile transmission.", "Container", "General multimedia containers primarily used for video/audio distribution", "3GPP audio", false),
			(".3g2", "3GPP2 media container optimized for CDMA-based cellular network delivery.", "Container", "General multimedia containers primarily used for video/audio distribution", "3GPP audio", false),
			(".qt", "Alternative extension for Apple QuickTime movie and audio container files.", "Container", "General multimedia containers primarily used for video/audio distribution", "QuickTime", false),
			(".aif", "Three-character extension variation for uncompressed Audio Interchange File Format audio files.", "Container", "General multimedia containers primarily used for video/audio distribution", "AIFF", false),

			// Legacy / Tracker - old-school module/tracker music formats
			(".mod", "Module file format combining digital instrument sound samples with musical score pattern tracks.", "Legacy / Tracker", "Old-school module/tracker music formats", "MOD", false),
			(".xm", "FastTracker 2 module format supporting 16-bit sound samples, multi-sample instruments, volume envelope controls, and effects tracks.", "Legacy / Tracker", "Old-school module/tracker music formats", "XM (Extended Module)", false),
			(".it", "Impulse Tracker module file utilizing sample compression, resonant filters, and instrument envelope controls.", "Legacy / Tracker", "Old-school module/tracker music formats", "IT (Impulse Tracker)", false),
			(".s3m", "Scream Tracker 3 module format supporting up to 16 digital audio channels and custom tracker effects.", "Legacy / Tracker", "Old-school module/tracker music formats", "S3M", false),

			// Legacy / Sound Card - vintage computer and sound-card-native audio formats
			(".voc", "Headered audio format developed for early PC sound cards, capable of housing PCM, ADPCM, and silence markers.", "Legacy / Sound Card", "Vintage computer and sound-card-native audio formats", "VOC (Creative Voice)", false),
			(".snd", "Alternative extension for Sun/NeXT audio files or sound resources on legacy computing architectures.", "Legacy / Sound Card", "Vintage computer and sound-card-native audio formats", "AU (Sun/NeXT)", false),
			(".iff", "Interchange File Format chunk-based structure housing 8-bit sample data and audio metadata.", "Legacy / Sound Card", "Vintage computer and sound-card-native audio formats", "8SVX / IFF (Amiga)", false),
			(".8svx", "8-Bit Sampled Voice sub-format within the IFF standard designed for digital playback on Amiga systems.", "Legacy / Sound Card", "Vintage computer and sound-card-native audio formats", "8SVX / IFF (Amiga)", false),
			(".sd2", "Monophonic or stereophonic audio file format storing waveform data alongside audio resource forks.", "Legacy / Sound Card", "Vintage computer and sound-card-native audio formats", "SD2 (Sound Designer II)", false),

			// Game / Console - platform-specific formats designed for video game consoles
			(".adx", "Audio file format utilizing ADPCM encoding with looping points for interactive media and video game sound drivers.", "Game / Console", "Platform-specific formats designed for video game consoles", "ADX (CRI Middleware)", false),
			(".xa", "eXtended Architecture audio stream containing multi-channel ADPCM data designed for hardware decoding, used on the original PlayStation.", "Game / Console", "Platform-specific formats designed for video game consoles", "XA (PlayStation)", false),
			(".xma", "Hardware-accelerated lossy audio format based on WMA Pro, optimized for video game console playback.", "Game / Console", "Platform-specific formats designed for video game consoles", "XMA / XMA2", false),
			(".xwma", "Compressed WMA-based audio structure optimized for memory-constrained game hardware buffers.", "Game / Console", "Platform-specific formats designed for video game consoles", "XWMA (Xbox)", false),
			(".dsp", "Game hardware audio format containing ADPCM sound samples with custom looping flags and coefficients, used on Nintendo GameCube and Wii.", "Game / Console", "Platform-specific formats designed for video game consoles", "DSP (Nintendo GCN/Wii)", false),
			(".adp", "Alternative file extension for game system ADPCM audio streams.", "Game / Console", "Platform-specific formats designed for video game consoles", "DSP (Nintendo GCN/Wii)", false),
		};

		for (int i = 0; i < seedFormats.Length; i++)
		{
			var format = seedFormats[i];
			await _database.ExecuteAsync(upsertSql,
				format.Extension, format.Description, format.Category, format.CategoryDescription,
				format.Codecs, i, format.DefaultEnabled ? 1 : 0);
		}
	}

	/// <summary>
	/// Updates the enabled status of a specific music file format in the database.
	/// This method modifies the 'MusicFormats' table, changing the 'Enabled' state of the specified file extension.
	/// </summary>
	/// <param name="extension">
	/// The file extension representing the music format (e.g., ".mp3", ".flac").
	/// If the provided extension is null, empty, or contains only whitespace, the method exits without making updates.
	/// </param>
	/// <param name="enabled">
	/// A boolean indicating the desired enabled status for the music format.
	/// Pass <c>true</c> to enable the music format, or <c>false</c> to disable it.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation of updating the enabled status.
	/// </returns>
	public async Task SetMusicFormatEnabled(string extension, bool enabled)
	{
		if (string.IsNullOrWhiteSpace(extension))
			return;

		var ext = extension.Trim();
		if (!ext.StartsWith(".")) ext = "." + ext;

		await _database.ExecuteAsync("UPDATE MusicFormats SET Enabled = ? WHERE Extension = ? COLLATE NOCASE", enabled ? 1 : 0, ext);
	}

	/// <summary>
	/// Retrieves every music format entry together with its enabled state, in the order it is stored.
	/// </summary>
	/// <returns>A task that represents the asynchronous operation. The task result contains the list of
	/// <see cref="MusicFormatModel"/> entries.</returns>
	public async Task<List<MusicFormatModel>> GetAllMusicFormats()
	{
		return await _database.QueryAsync<MusicFormatModel>("SELECT * FROM MusicFormats ORDER BY SortOrder");
	}

	/// <summary>
	/// Inserts multiple songs into the `Songs` table of the database.
	/// This method uses a database transaction to insert or update the given list of songs.
	/// If a song with the same path already exists, it is replaced with the provided data.
	/// </summary>
	/// <param name="songs">
	/// A list of songs to be inserted into the database. Each song should contain details such as title, path, artists, album, genre, duration, and more.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation of inserting the songs into the database.
	/// </returns>
	private static void UpsertSongCore(SQLiteConnection conn, Song song)
	{
		string lyricsFlagsConflictExpr = song.ExternalLrcReadFailed
			? "(Songs.LyricsFlags & 4) | (excluded.LyricsFlags & ~4)"
			: "excluded.LyricsFlags";

		conn.Execute($@"INSERT OR REPLACE INTO Songs
					   (Path, Title, Artists, Album, Genre, Year, PlayCount, Cover, Duration, DateAdded, DateLastPlayed, Extension, AudioBitrate, AudioChannels, AudioCodecDescription, AudioSampleRate, Lyrics, LyricsFlags, FileSize, PlayerType, Track)
					   VALUES
					   (?,	  ?,	 ?,		  ?,	 ?,		?,	  ?,		 ?,		?,		  ?,		 ?,				 ?,			?,			  ?,			 ?,						?,				 ?,		 ?,			  ?,		 ?,		   ?)
					   ON CONFLICT(Path) DO UPDATE SET
					   Title = excluded.Title,
					   Artists = excluded.Artists,
					   Album = excluded.Album,
					   Genre = excluded.Genre,
					   Year = excluded.Year,
					   PlayCount = excluded.PlayCount,
					   Cover = excluded.Cover,
					   Duration = excluded.Duration,
					   DateAdded = excluded.DateAdded,
					   DateLastPlayed = excluded.DateLastPlayed,
					   Extension = excluded.Extension,
					   AudioBitrate = excluded.AudioBitrate,
					   AudioChannels = excluded.AudioChannels,
					   AudioCodecDescription = excluded.AudioCodecDescription,
					   AudioSampleRate = excluded.AudioSampleRate,
					   Lyrics = excluded.Lyrics,
					   LyricsFlags = {lyricsFlagsConflictExpr},
					   FileSize = excluded.FileSize,
					   PlayerType = excluded.PlayerType,
					   Track = excluded.Track;",
					   song.Path, song.Title, song.Artists, song.Album, song.Genre, song.Year,
					   song.PlayCount, song.Cover, song.Duration, song.DateAdded, song.DateLastPlayed,
					   song.Extension, song.AudioBitrate, song.AudioChannels, song.AudioCodecDescription, song.AudioSampleRate, song.Lyrics, song.LyricsFlags, song.FileSize, song.PlayerType, song.Track);
	}

	public async Task InsertMultipleSongs(List<Song> songs)
	{
		await _database.RunInTransactionAsync(conn =>
		{
			foreach (var song in songs)
			{
				UpsertSongCore(conn, song);
				SyncSongArtistsForSong(conn, song);
			}
		});
		await PruneUnusedArtists();
		await RebuildFts();
	}

	/// <summary>
	/// Atomically revalidates per-path tag versions under each path's pending-write lock and upserts
	/// only the songs and scan metadata whose tags were not modified concurrently since staging.
	/// </summary>
	/// <returns>The paths skipped because their tag version changed after staging.</returns>
	public async Task<List<string>> UpsertSongsAndMetaIfVersionMatchesAsync(IReadOnlyList<(Song Song, FileScanMeta Meta, long ExpectedVersion)> items)
	{
		if (items == null || items.Count == 0)
			return [];

		bool anyUpserted = false;
		var skippedPaths = new List<string>();

		await RunWithPendingTagWriteLocksAsync(items.Select(i => i.Song.Path), async () =>
		{
			var validItems = new List<(Song Song, FileScanMeta Meta, long ExpectedVersion)>();
			foreach (var item in items)
			{
				if (GetPathTagVersion(item.Song.Path) == item.ExpectedVersion &&
					!HasFileChangedSinceExtraction(item.Song, item.Song.Path))
				{
					validItems.Add(item);
				}
				else
				{
					skippedPaths.Add(item.Song.Path);
				}
			}

			if (validItems.Count > 0)
			{
				await _database.RunInTransactionAsync(conn =>
				{
					foreach (var (song, meta, _) in validItems)
					{
						MergePendingAndUpsertSongCore(conn, song);
						meta.Path = song.Path;
						UpsertFileScanMetaCore(conn, meta);
					}
				});
				anyUpserted = true;
			}
		});

		if (anyUpserted)
		{
			await PruneUnusedArtists();
			await RebuildFts();
		}

		return skippedPaths;
	}

	/// <summary>
	/// Inserts or updates a single library song and its scan metadata while the caller already holds
	/// the per-path pending-write lock, merging any pending <c>PendingTagWrites</c> /
	/// <c>ExternalPendingTagWrites</c> values and transferring external ownership transactionally.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> if the song and scan metadata were committed; <see langword="false"/> if the file
	/// changed after initial extraction and re-reading its tags failed (leaving existing data untouched).
	/// </returns>
	/// <summary>
	/// Outcome of importing a song after checking for concurrent file changes and import policies.
	/// </summary>
	public enum SongImportResult
	{
		Imported,
		ReadFailed,
		SkippedBelowDuration,
		SkippedDuplicate
	}

	public async Task<SongImportResult> ImportSongAndMetaAlreadyLockedAsync(
		Song song,
		FileScanMeta meta,
		double? ignoreTrackDuration = null,
		bool ignoreDuplicates = false)
	{
		string? replacedCover = null;
		if (HasFileChangedSinceExtraction(song, song.Path))
		{
			var (refreshed, succeeded) = await LibraryScanner.ExtractSongMetadata(song.Path, ignoreTrackDuration ?? 0);
			if (!succeeded)
				return SongImportResult.ReadFailed;

			if (ignoreTrackDuration.HasValue && refreshed.Duration <= ignoreTrackDuration.Value)
				return SongImportResult.SkippedBelowDuration;

			replacedCover = CopyExtractedMetadataFields(song, refreshed);
			meta = LibraryScanner.BuildFileScanMeta(song.Path);
		}

		bool deleteReplacedCover = false;
		bool skippedDuplicate = false;
		await _database.RunInTransactionAsync(conn =>
		{
			if (!MergePendingAndUpsertSongCore(conn, song, ignoreDuplicates))
			{
				skippedDuplicate = true;
				return;
			}

			meta.Path = song.Path;
			UpsertFileScanMetaCore(conn, meta);

			if (!string.IsNullOrEmpty(replacedCover) &&
				!string.Equals(replacedCover, song.Cover, StringComparison.OrdinalIgnoreCase))
			{
				bool stillReferenced = conn.ExecuteScalar<int>(
					@"SELECT EXISTS(
						SELECT 1 FROM Songs WHERE Cover = ? COLLATE NOCASE
						UNION ALL
						SELECT 1 FROM ExternalSongs WHERE Cover = ? COLLATE NOCASE
					  )",
					replacedCover, replacedCover) != 0;
				deleteReplacedCover = !stillReferenced;
			}
		});

		if (skippedDuplicate)
			return SongImportResult.SkippedDuplicate;

		if (deleteReplacedCover)
			CoverArtHelper.DeleteThumbnailFiles(replacedCover);

		await PruneUnusedArtists();
		await RebuildFts();
		return SongImportResult.Imported;
	}

	/// <summary>
	/// Imports or updates songs (for example from CLI playlist add) inside a transaction while
	/// preserving any still-queued pending tag values, re-checking duration/duplicate policies after
	/// refreshing changed files, and safely promoting matching <c>ExternalSongs</c>.
	/// </summary>
	public async Task<Dictionary<string, SongImportResult>> ImportSongsPreservingPendingWritesAsync(
		List<Song> songs,
		double? ignoreTrackDuration = null,
		bool ignoreDuplicates = false)
	{
		var results = new Dictionary<string, SongImportResult>(StringComparer.OrdinalIgnoreCase);
		if (songs == null || songs.Count == 0)
			return results;

		await RunWithPendingTagWriteLocksAsync(songs.Select(s => s.Path), async () =>
		{
			for (int attempt = 0; attempt < 2; attempt++)
			{
				await RefreshStaleSongSnapshotsAsync(songs);
				bool changedBeforeCommit = false;
				results.Clear();
				await _database.RunInTransactionAsync(conn =>
				{
					if (attempt == 0 && songs.Any(s => HasFileChangedSinceExtraction(s, s.Path)))
					{
						changedBeforeCommit = true;
						return;
					}

					foreach (var song in songs)
					{
						if (ignoreTrackDuration.HasValue && song.Duration <= ignoreTrackDuration.Value)
						{
							results[song.Path] = SongImportResult.SkippedBelowDuration;
							continue;
						}

						results[song.Path] = MergePendingAndUpsertSongCore(conn, song, ignoreDuplicates)
							? SongImportResult.Imported
							: SongImportResult.SkippedDuplicate;
					}
				});
				if (!changedBeforeCommit)
					break;
			}
			await PruneUnusedArtists();
			await RebuildFts();
		});

		return results;
	}

	private bool MergePendingAndUpsertSongCore(SQLiteConnection conn, Song song, bool ignoreDuplicates = false)
	{
		var existingSong = conn.Query<Song>("SELECT * FROM Songs WHERE Path = ?", song.Path).FirstOrDefault()
			?? conn.Query<Song>("SELECT * FROM Songs WHERE Path = ? COLLATE NOCASE LIMIT 1", song.Path).FirstOrDefault();
		var existingExternal = conn.Query<Song>("SELECT * FROM ExternalSongs WHERE Path = ?", song.Path).FirstOrDefault()
			?? conn.Query<Song>("SELECT * FROM ExternalSongs WHERE Path = ? COLLATE NOCASE LIMIT 1", song.Path).FirstOrDefault();

		string canonicalPath = existingSong?.Path ?? existingExternal?.Path ?? song.Path;
		song.Path = canonicalPath;

		var libPending = conn.Query<PendingTagWriteRow>("SELECT * FROM PendingTagWrites WHERE Path = ?", canonicalPath).FirstOrDefault();

		var historySource = existingSong ?? existingExternal;
		if (historySource != null)
		{
			if (historySource.PlayCount > song.PlayCount)
				song.PlayCount = historySource.PlayCount;
			if (historySource.DateLastPlayed.HasValue &&
				(!song.DateLastPlayed.HasValue || historySource.DateLastPlayed.Value > song.DateLastPlayed.Value))
			{
				song.DateLastPlayed = historySource.DateLastPlayed;
			}
		}

		if (existingSong != null && libPending != null)
			ApplyPendingTagFields(song, existingSong, libPending);

		if (ignoreDuplicates && conn.ExecuteScalar<int>(
			"SELECT COUNT(*) FROM Songs WHERE Title = ? AND Artists = ? AND Album = ? AND Path != ?",
			song.Title, song.Artists, song.Album, canonicalPath) > 0)
		{
			return false;
		}

		UpsertSongCore(conn, song);
		SyncSongArtistsForSong(conn, song);

		if (existingExternal != null)
		{
			conn.Execute("DELETE FROM ExternalSongs WHERE Path = ? AND InPlaySession = 0", canonicalPath);
			conn.Execute("UPDATE QueuedPlayingList SET IsExternal = 0 WHERE Path = ?", canonicalPath);
		}

		BumpPathTagVersion(canonicalPath);
		return true;
	}

	/// <summary>
	/// Updates the database with the provided list of songs. This process includes:
	/// <br/>
	/// - Retrieving existing song data along with play count and last played date.
	/// <br/>
	/// - Retrieving existing playlist-to-song relationships.
	/// <br/>
	/// - Clearing all records from the `Songs` table.
	/// <br/>
	/// - Inserting the provided songs into the database, preserving play count and last played date for existing entries.
	/// <br/>
	/// - Restoring playlist-to-song relationships in the `PlaylistSongs` table.
	/// <br/>
	/// - Cleaning up unused artist records and rebuilding the full-text search (FTS) indexing.
	/// </summary>
	/// <param name="songs">A collection of song objects to be saved into or updated within the database.</param>
	/// <param name="thumbnailSession">Optional thumbnail backup session used to restore pending cover thumbnails before commit.</param>
	/// <param name="expectedTagVersions">Optional per-path tag versions sampled before metadata extraction.</param>
	/// <param name="scanMetas">Optional scan metadata map updated in place if any track is re-extracted.</param>
	/// <returns>A task representing the asynchronous operation of updating the songs database.</returns>
	private sealed class PlaylistSongSnapshotRow
	{
		public int PlaylistId { get; set; }
		public string SongPath { get; set; } = string.Empty;
		public int Position { get; set; }
	}

	public async Task<int> UpdateSongsDatabase(
		List<Song> songs,
		CoverArtHelper.ThumbnailBackupSession? thumbnailSession = null,
		IReadOnlyDictionary<string, long>? expectedTagVersions = null,
		IDictionary<string, FileScanMeta>? scanMetas = null,
		bool ignoreDuplicates = false,
		double ignoreTrackDuration = 0)
	{
		var lockPaths = await _database.QueryAsync<PendingTagWriteRow>("SELECT Path FROM PendingTagWrites");
		var coversToEnsure = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		int survivingCount = 0;

		var trackedVersions = expectedTagVersions != null
			? new Dictionary<string, long>(expectedTagVersions, StringComparer.OrdinalIgnoreCase)
			: null;

		var pathsToLock = new HashSet<string>(lockPaths.Select(p => p.Path), StringComparer.OrdinalIgnoreCase);
		foreach (var song in songs)
		{
			if ((trackedVersions != null && trackedVersions.TryGetValue(song.Path, out var expected) && GetPathTagVersion(song.Path) != expected) ||
				HasFileChangedSinceExtraction(song, song.Path))
			{
				pathsToLock.Add(song.Path);
			}
		}

		for (int attempt = 0; attempt < 3; attempt++)
		{
			bool needsReconcileRetry = false;
			coversToEnsure.Clear();

			await RunWithPendingTagWriteLocksAsync(pathsToLock, async () =>
			{
				foreach (var song in songs)
				{
					if (!pathsToLock.Contains(song.Path))
						continue;

					bool versionChanged = trackedVersions != null &&
						trackedVersions.TryGetValue(song.Path, out var expected) &&
						GetPathTagVersion(song.Path) != expected;

					if (versionChanged || HasFileChangedSinceExtraction(song, song.Path))
					{
						long currentVersion = GetPathTagVersion(song.Path);
						var (refreshed, succeeded) = await LibraryScanner.ExtractSongMetadata(song.Path, 0);
						if (succeeded)
						{
							CopyExtractedMetadataFields(song, refreshed);
							if (scanMetas != null && scanMetas.ContainsKey(song.Path))
								scanMetas[song.Path] = LibraryScanner.BuildFileScanMeta(song.Path);
						}
						if (trackedVersions != null)
							trackedVersions[song.Path] = currentVersion;
					}
				}

				await _database.RunInTransactionAsync(conn =>
				{
					if (attempt < 2)
					{
						foreach (var song in songs)
						{
							if (pathsToLock.Contains(song.Path))
								continue;

							bool versionChanged = trackedVersions != null &&
								trackedVersions.TryGetValue(song.Path, out var expected) &&
								GetPathTagVersion(song.Path) != expected;

							if (versionChanged || HasFileChangedSinceExtraction(song, song.Path))
							{
								pathsToLock.Add(song.Path);
								needsReconcileRetry = true;
							}
						}

						if (needsReconcileRetry)
							return;
					}

					var existingHistory = conn.Query<Song>("SELECT Path, PlayCount, DateLastPlayed FROM Songs")
						.GroupBy(s => s.Path, StringComparer.Ordinal)
						.ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

					var pendingByPath = conn.Query<PendingTagWriteRow>("SELECT * FROM PendingTagWrites")
						.ToDictionary(p => p.Path, p => p, StringComparer.Ordinal);
					var pendingSongsByPath = pendingByPath.Count > 0
						? conn.Query<Song>("SELECT * FROM Songs WHERE Path IN (SELECT Path FROM PendingTagWrites)")
							.ToDictionary(s => s.Path, s => s, StringComparer.Ordinal)
						: new Dictionary<string, Song>(StringComparer.Ordinal);

					// Read PlaylistSongs and SongActivity inside the same transaction immediately before DELETE FROM Songs
					// so concurrent edits/restores cannot be overwritten and ON DELETE CASCADE does not lose history.
					var existingPlaylistLinks = conn.Query<PlaylistSongSnapshotRow>(
						"SELECT PlaylistId, SongPath, Position FROM PlaylistSongs");
					var existingSongActivity = conn.Query<SongActivity>(
						"SELECT SongPath, YearMonth, PlayCount, SkipCount, DirectPickCount, ReplayCount, ListenSeconds FROM SongActivity");

					conn.Execute("DELETE FROM Songs");

					// Apply pending tag overlays before duplicate detection so deferred edits participate in
					// identity comparison, and prioritize songs with pending edits deterministically.
					var orderedSongs = ignoreDuplicates
						? songs
							.OrderBy(s => pendingByPath.ContainsKey(s.Path) ? 0 : 1)
							.ThenBy(s => s.Path, StringComparer.OrdinalIgnoreCase)
						: (IEnumerable<Song>)songs;
					var uniqueMetadata = ignoreDuplicates
						? new HashSet<(string Title, string Artist, string Album)>()
						: null;

					var restoredPaths = new HashSet<string>(StringComparer.Ordinal);
					foreach (var song in orderedSongs)
					{
						if (song.Duration <= ignoreTrackDuration)
							continue;

						PendingTagWriteRow? libPending = null;
						Song? pendingSong = null;
						bool hasPendingOverlay = pendingSongsByPath.TryGetValue(song.Path, out pendingSong) &&
							pendingByPath.TryGetValue(song.Path, out libPending);
						if (hasPendingOverlay)
							ApplyPendingTagFields(song, pendingSong!, libPending!);

						bool isDuplicate = uniqueMetadata != null && !uniqueMetadata.Add((song.Title, song.Artists, song.Album));
						if (isDuplicate && !hasPendingOverlay)
							continue;

						restoredPaths.Add(song.Path);
						existingHistory.TryGetValue(song.Path, out var history);
						song.PlayCount = history?.PlayCount ?? 0;
						song.DateLastPlayed = history?.DateLastPlayed;

						if (hasPendingOverlay && libPending!.Cover > 0 && !string.IsNullOrEmpty(pendingSong!.Cover))
							coversToEnsure.Add(pendingSong.Cover);

						UpsertSongCore(conn, song);
						SyncSongArtistsForSong(conn, song);
					}

					survivingCount = restoredPaths.Count;
					if (scanMetas != null)
					{
						foreach (var path in scanMetas.Keys.Where(p => !restoredPaths.Contains(p)).ToList())
							scanMetas.Remove(path);
					}

					foreach (var pending in pendingByPath.Values)
					{
						if (!restoredPaths.Contains(pending.Path))
							continue;

						conn.Execute(BuildPendingTagWriteUpsertSql("PendingTagWrites"),
									 pending.Path, pending.Cover, pending.Title, pending.Artist, pending.Album,
									 pending.Genre, pending.Year, pending.Lyrics, pending.Track);
						BumpPathTagVersion(pending.Path);
					}

					foreach (var link in existingPlaylistLinks)
					{
						// Only restore links whose song survived the rescan; the CLI can link tracks that live
						// outside the libraries, and restoring those would violate the foreign key and wipe the DB.
						// Position is restored too, so playlist order survives a re-scan.
						if (restoredPaths.Contains(link.SongPath))
							conn.Execute("INSERT OR IGNORE INTO PlaylistSongs (PlaylistId, SongPath, Position) VALUES (?, ?, ?)", link.PlaylistId, link.SongPath, link.Position);
					}

					foreach (var activity in existingSongActivity)
					{
						if (restoredPaths.Contains(activity.SongPath))
						{
							conn.Execute(
								@"INSERT OR REPLACE INTO SongActivity (SongPath, YearMonth, PlayCount, SkipCount, DirectPickCount, ReplayCount, ListenSeconds)
								  VALUES (?, ?, ?, ?, ?, ?, ?)",
								activity.SongPath, activity.YearMonth, activity.PlayCount, activity.SkipCount,
								activity.DirectPickCount, activity.ReplayCount, activity.ListenSeconds);
						}
					}
				});
			});

			if (!needsReconcileRetry)
				break;
		}

		foreach (var coverPath in coversToEnsure)
		{
			if (thumbnailSession != null)
				thumbnailSession.RestoreThumbnail(coverPath);
			else
				CoverArtHelper.EnsureThumbnailExists(coverPath);
		}

		await PruneUnusedArtists();
		await RebuildFts();
		return survivingCount;
	}

	/// <summary>
	/// Deletes all song records from the database by removing all entries in the `Songs` table.
	/// This operation permanently clears any data stored for the songs in the database.
	/// </summary>
	/// <returns>
	/// A task that represents the asynchronous operation of deleting all songs from the database.
	/// </returns>
	public async Task DeleteAllSongsFromDB()
	{
		await _database.RunInTransactionAsync(conn =>
		{
			conn.Execute("DELETE FROM Songs");
			conn.Execute("DELETE FROM QueuedPlayingList WHERE IsExternal = 0");
		});
	}

	/// <summary>
	/// Deletes a song entry from the database using the specified file path.
	/// This method removes the corresponding record from the `Songs` table
	/// and optionally from the `SongFTS` table, if it exists.
	/// </summary>
	/// <param name="path">
	/// The file path of the song to be deleted from the database.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation of deleting the song entry from the database.
	/// </returns>
	public async Task DeleteSongFromDB(string path)
	{
		await DeleteSongsFromDB([path]);
	}

	/// <summary>
	/// Loads all songs from the database and sorts them based on the specified property, order and limit.
	/// </summary>
	/// <param name="orderBy">The property to sort the songs by, such as Title, Artists, or Album. Defaults to Title.</param>
	/// <param name="ascending">A boolean indicating whether the songs should be sorted in ascending order. Defaults to true.</param>
	/// <param name="limit">The maximum number of songs to return. Defaults to 0, which returns every matching song.</param>
	/// <param name="whereCondition">An optional SQL condition added as a WHERE clause. Defaults to null, which
	/// returns every song.</param>
	/// <returns>A task that represents the asynchronous operation. The task result contains a list of songs ordered by the specified property, order and limit.
	/// If an exception occurs, an empty list is returned.</returns>
	public async Task<List<Song>> LoadSongsFromDB(SongProperty orderBy = SongProperty.Title, bool ascending = true, int limit = 0, string? whereCondition = null, object[]? whereArgs = null)
	{
		try
		{
			return await _database.QueryAsync<Song>(
				$"SELECT * FROM Songs {(whereCondition == null ? "" : $" WHERE {whereCondition}")} ORDER BY {orderBy.ToString()} {(ascending ? "ASC" : "DESC")}{(limit > 0 ? $" LIMIT {limit}" : "")}",
				whereArgs ?? []);
		}
		catch (Exception)
		{
			return [];
		}
	}

	/// <summary>
	/// Loads songs whose <paramref name="column"/> exactly matches <paramref name="value"/> using a parameterized SQL query.
	/// </summary>
	public Task<List<Song>> LoadSongsByColumnAsync(SongProperty column, string value, SongProperty orderBy = SongProperty.Title, bool ascending = true)
		=> LoadSongsFromDB(orderBy, ascending, whereCondition: $"{column} = ?", whereArgs: [value]);

	/// <summary>
	/// Loads songs whose <paramref name="column"/> exactly matches any value in <paramref name="values"/> using a parameterized SQL query.
	/// </summary>
	public Task<List<Song>> LoadSongsByColumnValuesAsync(SongProperty column, IEnumerable<string> values, SongProperty orderBy = SongProperty.Title, bool ascending = true)
	{
		var valueArray = values.Cast<object>().ToArray();
		if (valueArray.Length == 0)
			return Task.FromResult<List<Song>>([]);

		string placeholders = string.Join(",", Enumerable.Repeat("?", valueArray.Length));
		return LoadSongsFromDB(orderBy, ascending, whereCondition: $"{column} IN ({placeholders})", whereArgs: valueArray);
	}

	/// <summary>
	/// Retrieves the total count of songs stored in the `Songs` table of the database.
	/// In case of an error during the query execution, this method returns 0.
	/// </summary>
	/// <returns>
	/// A task that represents the asynchronous operation of fetching the song count.
	/// The task result contains the count of songs as an integer, or 0 if an error occurs.
	/// </returns>
	public async Task<int> GetSongsCount()
	{
		return await TryGetSongsCount() ?? 0;
	}

	/// <summary>
	/// Retrieves the total count of songs stored in the `Songs` table of the database, letting callers
	/// distinguish an empty database from a query that failed.
	/// </summary>
	/// <returns>
	/// A task that represents the asynchronous operation of fetching the song count.
	/// The task result contains the count of songs as an integer, or <see langword="null"/> when the query fails.
	/// </returns>
	public async Task<int?> TryGetSongsCount()
	{
		try
		{
			return await _database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Songs");
		}
		catch (Exception)
		{
			return null;
		}
	}

	/// <summary>
	/// Checks whether the estimated total play time of the library is above one hour, counting 60% of the
	/// duration of every song that was played more than once.
	/// </summary>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result is <see langword="true"/> when the
	/// estimate exceeds 3600 seconds, and <see langword="false"/> otherwise or when the query fails.
	/// </returns>
	public async Task<bool> CheckIfTotalPlayTimeIsAbove1Hour()
	{
		try
		{
			return await _database.ExecuteScalarAsync<bool>(@"SELECT 
																	CASE 
																		WHEN SUM(CASE WHEN PlayCount > 1 THEN playcount * duration * 0.6 ELSE 0 END) > 3600
																		THEN 1
																		ELSE 0
																	END AS condition_met
																FROM Songs");
		}
		catch (Exception)
		{
			return false;
		}
	}

	/// <summary>
	/// Retrieves a song from the database by its file path.
	/// This method queries the Songs table to find a song that matches the provided path.
	/// </summary>
	/// <param name="path">The file path of the song to retrieve from the database.</param>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result contains the matching
	/// <see cref="Song"/> object if found, or null if no match is found or an error occurs.
	/// </returns>
	/// <summary>
	/// Persists unindexed external tracks (and minimal session-order markers for library tracks when
	/// <paramref name="sessionMarkerOnlyPaths"/> is provided) into <c>ExternalSongs</c> so mixed and
	/// all-library Explorer play sessions restore in exact order without duplicating library metadata.
	/// </summary>
	public async Task UpsertExternalSongsAsync(
		IEnumerable<Song> songs,
		bool forPlaySession,
		IReadOnlySet<string>? sessionMarkerOnlyPaths = null)
	{
		var songList = songs.Where(s => !string.IsNullOrEmpty(s.Path)).ToList();
		if (songList.Count == 0)
			return;

		var toRefresh = sessionMarkerOnlyPaths is { Count: > 0 }
			? songList.Where(s => !sessionMarkerOnlyPaths.Contains(s.Path)).ToList()
			: songList;

		await RunWithPendingTagWriteLocksAsync(songList.Select(s => s.Path), async () =>
		{
			if (toRefresh.Count > 0)
				await RefreshStaleSongSnapshotsAsync(toRefresh);

			await _database.RunInTransactionAsync(conn =>
			{
				if (forPlaySession)
				{
					conn.Execute("UPDATE ExternalSongs SET InPlaySession = 0");
					DeleteUnprotectedExternalSongsCore(conn);
				}

				int order = 0;
				foreach (var song in songList)
				{
					int inSession = forPlaySession ? 1 : 0;
					int playOrder = forPlaySession ? order++ : 0;

					if (sessionMarkerOnlyPaths != null && sessionMarkerOnlyPaths.Contains(song.Path))
					{
						string canonicalPath = conn.ExecuteScalar<string?>(
							"SELECT Path FROM Songs WHERE Path = ? COLLATE NOCASE LIMIT 1", song.Path) ?? song.Path;
						conn.Execute(@"INSERT INTO ExternalSongs (Path, InPlaySession, PlayOrder)
									   VALUES (?, ?, ?)
									   ON CONFLICT(Path) DO UPDATE SET
									   InPlaySession = CASE WHEN excluded.InPlaySession = 1 THEN 1 ELSE ExternalSongs.InPlaySession END,
									   PlayOrder = CASE WHEN excluded.InPlaySession = 1 THEN excluded.PlayOrder ELSE ExternalSongs.PlayOrder END;",
									   canonicalPath, inSession, playOrder);
						continue;
					}

					string extLyricsFlagsConflictExpr = song.ExternalLrcReadFailed
						? "(ExternalSongs.LyricsFlags & 4) | (excluded.LyricsFlags & ~4)"
						: "excluded.LyricsFlags";

					conn.Execute($@"INSERT INTO ExternalSongs
								   (Path, Title, Artists, Album, Genre, Year, PlayCount, Cover, Duration, DateAdded, DateLastPlayed, Extension, AudioBitrate, AudioChannels, AudioSampleRate, AudioCodecDescription, FileSize, Lyrics, LyricsFlags, PlayerType, Track, InPlaySession, PlayOrder)
								   VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
								   ON CONFLICT(Path) DO UPDATE SET
								   Title = excluded.Title,
								   Artists = excluded.Artists,
								   Album = excluded.Album,
								   Genre = excluded.Genre,
								   Year = excluded.Year,
								   Cover = excluded.Cover,
								   Duration = excluded.Duration,
								   Extension = excluded.Extension,
								   AudioBitrate = excluded.AudioBitrate,
								   AudioChannels = excluded.AudioChannels,
								   AudioSampleRate = excluded.AudioSampleRate,
								   AudioCodecDescription = excluded.AudioCodecDescription,
								   FileSize = excluded.FileSize,
								   Lyrics = excluded.Lyrics,
								   LyricsFlags = {extLyricsFlagsConflictExpr},
								   PlayerType = excluded.PlayerType,
								   Track = excluded.Track,
								   InPlaySession = CASE WHEN excluded.InPlaySession = 1 THEN 1 ELSE ExternalSongs.InPlaySession END,
								   PlayOrder = CASE WHEN excluded.InPlaySession = 1 THEN excluded.PlayOrder ELSE ExternalSongs.PlayOrder END;",
								   song.Path, song.Title, song.Artists, song.Album, song.Genre, song.Year,
								   0, song.Cover, song.Duration, song.DateAdded, song.DateLastPlayed,
								   song.Extension, song.AudioBitrate, song.AudioChannels, song.AudioSampleRate, song.AudioCodecDescription,
								   song.FileSize, song.Lyrics, song.LyricsFlags, song.PlayerType, song.Track, inSession, playOrder);
				}
			});
		});
	}

	/// <summary>
	/// Returns true when <paramref name="path"/> exists in <c>ExternalSongs</c> and not in <c>Songs</c>.
	/// </summary>
	public async Task<bool> IsExternalSongAsync(string? path)
	{
		if (string.IsNullOrEmpty(path))
			return false;
		try
		{
			var inSongs = await _database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Songs WHERE Path = ?", path);
			if (inSongs > 0)
				return false;
			var inExternal = await _database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ExternalSongs WHERE Path = ?", path);
			return inExternal > 0;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// Returns external tracks from the active Explorer play session in play order,
	/// resolving metadata from <c>Songs</c> for any session track that has been promoted.
	/// </summary>
	public async Task<List<Song>> GetExternalPlaySessionSongs()
	{
		try
		{
			var sessionRows = await _database.QueryAsync<Song>("SELECT * FROM ExternalSongs WHERE InPlaySession = 1 ORDER BY PlayOrder ASC");
			if (sessionRows.Count == 0)
				return sessionRows;

			var promoted = await _database.QueryAsync<Song>("SELECT * FROM Songs WHERE Path IN (SELECT Path FROM ExternalSongs WHERE InPlaySession = 1)");
			if (promoted.Count == 0)
				return sessionRows;

			var byPath = promoted.ToDictionary(s => s.Path, StringComparer.OrdinalIgnoreCase);
			return sessionRows.Select(s => byPath.TryGetValue(s.Path, out var lib) ? lib : s).ToList();
		}
		catch
		{
			return new List<Song>();
		}
	}

	/// <summary>
	/// Clears external play-session tracks when switching to a library/playlist or running a full scan,
	/// preserving any external tracks still waiting in <c>QueuedPlayingList</c> until played once.
	/// </summary>
	private volatile string? _activeExternalPlaybackPath;
	private string? _pendingExternalPlaybackPath;

	/// <summary>
	/// Records the track currently loading or playing so <see cref="ClearExternalSongsAsync"/>
	/// retains its <c>ExternalSongs</c> metadata row until playback moves to another track.
	/// </summary>
	public void SetActiveExternalPlaybackPath(string? path)
	{
		_activeExternalPlaybackPath = path;
	}

	/// <summary>
	/// Records a queued track being dequeued and loaded so <see cref="ClearExternalSongsAsync"/>
	/// retains its <c>ExternalSongs</c> metadata row alongside the active track until loading completes.
	/// </summary>
	public void SetPendingExternalPlaybackPath(string? path)
	{
		Volatile.Write(ref _pendingExternalPlaybackPath, path);
	}

	/// <summary>
	/// Clears the pending external playback path if it still matches <paramref name="path"/>.
	/// </summary>
	public void ClearPendingExternalPlaybackPath(string path)
	{
		Interlocked.CompareExchange(ref _pendingExternalPlaybackPath, null, path);
	}

	private void DeleteUnprotectedExternalSongsCore(SQLiteConnection conn)
	{
		string? activePath = _activeExternalPlaybackPath;
		string? pendingPath = Volatile.Read(ref _pendingExternalPlaybackPath);
		if (!string.IsNullOrEmpty(activePath) && !string.IsNullOrEmpty(pendingPath))
		{
			conn.Execute(
				"DELETE FROM ExternalSongs WHERE InPlaySession = 0 AND Path != ? COLLATE NOCASE AND Path != ? COLLATE NOCASE AND Path NOT IN (SELECT Path FROM QueuedPlayingList WHERE IsExternal = 1)",
				activePath, pendingPath);
		}
		else if (!string.IsNullOrEmpty(activePath) || !string.IsNullOrEmpty(pendingPath))
		{
			string keepPath = !string.IsNullOrEmpty(activePath) ? activePath : pendingPath!;
			conn.Execute(
				"DELETE FROM ExternalSongs WHERE InPlaySession = 0 AND Path != ? COLLATE NOCASE AND Path NOT IN (SELECT Path FROM QueuedPlayingList WHERE IsExternal = 1)",
				keepPath);
		}
		else
		{
			conn.Execute(
				"DELETE FROM ExternalSongs WHERE InPlaySession = 0 AND Path NOT IN (SELECT Path FROM QueuedPlayingList WHERE IsExternal = 1)");
		}
	}

	public async Task ClearExternalSongsAsync(bool includePlaySession = true)
	{
		try
		{
			await _database.RunInTransactionAsync(conn =>
			{
				if (includePlaySession)
					conn.Execute("UPDATE ExternalSongs SET InPlaySession = 0");

				DeleteUnprotectedExternalSongsCore(conn);
			});
		}
		catch
		{
			// Ignore if table not yet created.
		}
	}

	/// <summary>
	/// Promotes an external song into <c>Songs</c> (used when adding it to a playlist)
	/// and clears its <c>ExternalSongs</c> / external queue markers under the per-path lock.
	/// </summary>
	public async Task PromoteExternalSongToDatabaseAsync(Song song)
	{
		await RunWithPendingTagWriteLockAsync(song.Path, async () =>
		{
			await _database.RunInTransactionAsync(conn =>
			{
				var existingSong = conn.Query<Song>("SELECT * FROM Songs WHERE Path = ?", song.Path).FirstOrDefault();
				var latestExternal = conn.Query<Song>("SELECT * FROM ExternalSongs WHERE Path = ?", song.Path).FirstOrDefault();

				Song songToPromote = existingSong ?? latestExternal ?? song;

				UpsertSongCore(conn, songToPromote);
				SyncSongArtistsForSong(conn, songToPromote);
				conn.Execute("DELETE FROM ExternalSongs WHERE Path = ? AND InPlaySession = 0", songToPromote.Path);
				conn.Execute("UPDATE QueuedPlayingList SET IsExternal = 0 WHERE Path = ?", songToPromote.Path);
				BumpPathTagVersion(songToPromote.Path);
			});
			await PruneUnusedArtists();
			await RebuildFts();
		});
	}

	public async Task<Song?> GetSongByPath(string path)
	{
		try
		{
			var result = await _database.QueryAsync<Song>("SELECT * FROM Songs WHERE Path = ?", path);
			if (result.Count > 0)
				return result[0];
			var external = await _database.QueryAsync<Song>("SELECT * FROM ExternalSongs WHERE Path = ?", path);
			return external.Count > 0 ? external[0] : null;
		}
		catch (Exception)
		{
			return null;
		}
	}

	/// <summary>
	/// Retrieves a song from the database by its file path, ignoring case.
	/// Used by the CLI import so a path passed with different casing resolves to the stored row
	/// instead of creating a case-variant duplicate (the <c>Songs.Path</c> key uses binary collation).
	/// Transient database lock contention is retried a few times with a short delay; when the
	/// database stays busy the caller gets a friendly notification instead of a raw exception and
	/// the lookup returns null. Other failures return null without noise, as before.
	/// </summary>
	/// <remarks>
	/// A null result after exhausted retries is indistinguishable from "not stored"; a caller that
	/// then inserts could in theory create a case-variant duplicate while another process holds a
	/// long write lock. The window is narrow (a lookup that stays busy while a later insert in the
	/// same run succeeds) and read contention is rare in practice, but callers that rely on this
	/// lookup for history preservation should treat a null result as "unknown", not as proof that
	/// the song is new.
	/// </remarks>
	/// <param name="path">The file path of the song to retrieve from the database.</param>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result contains the matching
	/// <see cref="Song"/> object if found, or null if no match is found or the lookup could not complete.
	/// </returns>
	public async Task<Song?> GetSongByPathNoCase(string path)
	{
		const int maxAttempts = 3;

		for (int attempt = 1; ; attempt++)
		{
			try
			{
				var result = await _database.QueryAsync<Song>("SELECT * FROM Songs WHERE Path = ? COLLATE NOCASE", path);
				if (result.Count > 0)
					return result[0];
				var external = await _database.QueryAsync<Song>("SELECT * FROM ExternalSongs WHERE Path = ? COLLATE NOCASE", path);
				return external.Count > 0 ? external[0] : null;
			}
			catch (SQLiteException ex) when (ex.Result == SQLite3.Result.Busy || ex.Result == SQLite3.Result.Locked)
			{
				if (attempt >= maxAttempts)
				{
					if (MainWindow._instance is not null)
						GlobalNotification.Error($"The music library database stayed busy, so the lookup for '{path}' could not complete. Close other apps using Tunetastic data and try again.");
					return null;
				}
				await Task.Delay(TimeSpan.FromMilliseconds(40));
			}
			catch (Exception)
			{
				return null;
			}
		}
	}

	/// <summary>
	/// Retrieves the PlayerType value for a song based on its file path.
	/// This method queries the Songs table and returns the PlayerType associated with the specified path.
	/// </summary>
	/// <param name="path">The file path of the song whose PlayerType is to be retrieved.</param>
	/// <returns>
	/// A task representing the asynchronous operation. The task result contains the PlayerType as a string,
	/// or null if the song is not found or an error occurs.
	/// </returns>
	public async Task<string?> GetPlayerTypeByPath(string path)
	{
		try
		{
			var playerType = await _database.ExecuteScalarAsync<string>(
				"SELECT PlayerType FROM Songs WHERE Path = ?", path);
			if (!string.IsNullOrEmpty(playerType))
				return playerType;
			return await _database.ExecuteScalarAsync<string>(
				"SELECT PlayerType FROM ExternalSongs WHERE Path = ?", path);
		}
		catch (Exception)
		{
			return null;
		}
	}

	/// <summary>
	/// Filters the provided list of file paths to include only those that exist in the database.
	/// This method checks the `Songs` table in the database for paths matching the given list
	/// and returns only the paths that are found in the database.
	/// </summary>
	/// <param name="paths">A list of file paths to be filtered. The list may contain paths that may or may not exist in the database.</param>
	/// <returns>
	/// A task that represents the asynchronous operation. The result contains a list of file paths that exist in the database.
	/// </returns>
	public async Task<List<string>> FilterExistingSongs(List<string> paths)
	{
		if (paths == null || paths.Count == 0)
			return [];

		string placeholders = string.Join(", ", paths.Select(_ => "?"));
		string query = $"SELECT Path FROM Songs WHERE Path IN ({placeholders})";

		var existing = await _database.QueryAsync<Song>(query, paths.Cast<object>().ToArray());
		var existingSet = existing.Select(s => s.Path).ToHashSet();

		return paths.Where(p => existingSet.Contains(p)).ToList();
	}

	/// <summary>
	/// Raised after the play count of a song was changed, so the library views can refresh.
	/// </summary>
	public static event Action? OnPlayCountUpdated;

	/// <summary>
	/// Returns the current local calendar month key in <c>yyyy-MM</c> format for <c>SongActivity</c>.
	/// </summary>
	public static string GetCurrentYearMonth()
		=> DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);

	/// <summary>
	/// Resolves the canonical <c>Songs.Path</c> value case-insensitively so <c>SongActivity</c> foreign keys
	/// match <c>Songs(Path)</c> character-for-character and external non-library tracks safely no-op.
	/// </summary>
	private static string? ResolveCanonicalSongPathInTransaction(SQLiteConnection conn, string? songPath)
	{
		if (string.IsNullOrWhiteSpace(songPath))
			return null;

		return conn.ExecuteScalar<string?>(
			"SELECT Path FROM Songs WHERE Path = ? COLLATE NOCASE LIMIT 1",
			songPath);
	}

	private static void UpsertSongActivityDeltaInTransaction(
		SQLiteConnection conn,
		string canonicalSongPath,
		string yearMonth,
		int playCountDelta = 0,
		int skipCountDelta = 0,
		int directPickCountDelta = 0,
		int replayCountDelta = 0,
		double listenSecondsDelta = 0)
	{
		conn.Execute(@"INSERT INTO SongActivity (SongPath, YearMonth, PlayCount, SkipCount, DirectPickCount, ReplayCount, ListenSeconds)
					   VALUES (?, ?, ?, ?, ?, ?, ?)
					   ON CONFLICT(SongPath, YearMonth) DO UPDATE SET
					   PlayCount = PlayCount + excluded.PlayCount,
					   SkipCount = SkipCount + excluded.SkipCount,
					   DirectPickCount = DirectPickCount + excluded.DirectPickCount,
					   ReplayCount = ReplayCount + excluded.ReplayCount,
					   ListenSeconds = ListenSeconds + excluded.ListenSeconds",
			canonicalSongPath, yearMonth, playCountDelta, skipCountDelta, directPickCountDelta, replayCountDelta, listenSecondsDelta);
	}

	/// <summary>
	/// Increments the play count of a song atomically in both <c>Songs</c> and the current month's
	/// <c>SongActivity</c> bucket. Safely no-ops for external non-library tracks.
	/// </summary>
	/// <param name="songPath">
	/// The file path of the song whose play count should be incremented.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation of updating the play count in the database.
	/// </returns>
	public async Task IncrementPlayCount(string songPath)
	{
		bool updated = false;
		string yearMonth = GetCurrentYearMonth();
		await _database.RunInTransactionAsync(conn =>
		{
			var canonicalPath = ResolveCanonicalSongPathInTransaction(conn, songPath);
			if (canonicalPath is null)
				return;

			conn.Execute("UPDATE Songs SET PlayCount = COALESCE(PlayCount, 0) + 1 WHERE Path = ?", canonicalPath);
			UpsertSongActivityDeltaInTransaction(conn, canonicalPath, yearMonth, playCountDelta: 1);
			updated = true;
		});

		if (updated)
			OnPlayCountUpdated?.Invoke();
	}

	/// <summary>
	/// Increments <c>SkipCount</c> for the current month in <c>SongActivity</c>.
	/// Safely no-ops for external non-library tracks.
	/// </summary>
	public async Task RecordSkipAsync(string songPath)
	{
		string yearMonth = GetCurrentYearMonth();
		await _database.RunInTransactionAsync(conn =>
		{
			var canonicalPath = ResolveCanonicalSongPathInTransaction(conn, songPath);
			if (canonicalPath is null)
				return;

			UpsertSongActivityDeltaInTransaction(conn, canonicalPath, yearMonth, skipCountDelta: 1);
		});
	}

	/// <summary>
	/// Increments <c>DirectPickCount</c> for the current month in <c>SongActivity</c>.
	/// Safely no-ops for external non-library tracks.
	/// </summary>
	public async Task RecordDirectPickAsync(string songPath)
	{
		string yearMonth = GetCurrentYearMonth();
		await _database.RunInTransactionAsync(conn =>
		{
			var canonicalPath = ResolveCanonicalSongPathInTransaction(conn, songPath);
			if (canonicalPath is null)
				return;

			UpsertSongActivityDeltaInTransaction(conn, canonicalPath, yearMonth, directPickCountDelta: 1);
		});
	}

	/// <summary>
	/// Increments <c>ReplayCount</c> for the current month in <c>SongActivity</c>.
	/// Safely no-ops for external non-library tracks.
	/// </summary>
	public async Task RecordReplayAsync(string songPath)
	{
		string yearMonth = GetCurrentYearMonth();
		await _database.RunInTransactionAsync(conn =>
		{
			var canonicalPath = ResolveCanonicalSongPathInTransaction(conn, songPath);
			if (canonicalPath is null)
				return;

			UpsertSongActivityDeltaInTransaction(conn, canonicalPath, yearMonth, replayCountDelta: 1);
		});
	}

	/// <summary>
	/// Adds active listening time in seconds to the specified (or current) month's <c>SongActivity</c> bucket.
	/// Ignores non-positive or non-finite values and safely no-ops for external non-library tracks.
	/// </summary>
	public async Task AddListenSecondsAsync(string songPath, double seconds, string? yearMonth = null)
	{
		if (seconds <= 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
			return;

		string targetMonth = string.IsNullOrWhiteSpace(yearMonth) ? GetCurrentYearMonth() : yearMonth;
		await _database.RunInTransactionAsync(conn =>
		{
			var canonicalPath = ResolveCanonicalSongPathInTransaction(conn, songPath);
			if (canonicalPath is null)
				return;

			UpsertSongActivityDeltaInTransaction(conn, canonicalPath, targetMonth, listenSecondsDelta: seconds);
		});
	}

	private long _playbackResetEpoch;

	/// <summary>
	/// Gets the monotonic counter incremented whenever <see cref="ResetAllPlaybackHistory"/> commits,
	/// allowing in-memory trackers to discard unflushed pre-reset activity even across threads.
	/// </summary>
	public long PlaybackResetEpoch => Interlocked.Read(ref _playbackResetEpoch);

	/// <summary>
	/// Raised after playback history is reset for a single song (non-null path) or all songs (null path).
	/// </summary>
	public static event Action<string?>? OnPlaybackHistoryReset;

	/// <summary>
	/// Resets the play count of a specific song to zero and removes its <c>SongActivity</c> rows.
	/// </summary>
	/// <param name="songPath">The file path of the song whose play count is to be reset.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public async Task ResetPlayCount(string songPath)
	{
		await _database.RunInTransactionAsync(conn =>
		{
			conn.Execute("UPDATE Songs SET PlayCount = 0 WHERE Path = ?", songPath);
			conn.Execute("DELETE FROM SongActivity WHERE SongPath = ? COLLATE NOCASE", songPath);
		});
		OnPlaybackHistoryReset?.Invoke(songPath);
	}

	/// <summary>
	/// Raised after the last played date of a song was changed, so the library views can refresh.
	/// </summary>
	public static event Action? OnDateLastPlayedUpdated;

	/// <summary>
	/// Updates the `DateLastPlayed` field of a song in the database to the current date and time.
	/// This method queries the `Songs` table and modifies the corresponding row with the provided song path.
	/// </summary>
	/// <param name="songPath">
	/// The file path of the song whose `DateLastPlayed` field needs to be updated.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation of updating the `DateLastPlayed` field in the database.
	/// </returns>
	public async Task UpdateDateLastPlayed(string songPath)
	{
		await _database.ExecuteAsync("UPDATE Songs SET DateLastPlayed = ? WHERE Path = ?", DateTime.Now, songPath);
		OnDateLastPlayedUpdated?.Invoke();
	}

	/// <summary>
	/// Resets the date a song was last played by setting the DateLastPlayed field to NULL for the specified song in the database.
	/// </summary>
	/// <param name="songPath">The file path of the song for which the last played date needs to be reset.</param>
	/// <returns>A task that represents the asynchronous operation.</returns>
	public async Task ResetDateLastPlayed(string songPath)
	{
		await _database.ExecuteAsync("UPDATE Songs SET DateLastPlayed = NULL WHERE Path = ?", songPath);
	}

	/// <summary>
	/// Resets the playback history for all songs in the database.
	/// Sets <c>PlayCount</c> to 0 and <c>DateLastPlayed</c> to NULL for all songs and clears <c>SongActivity</c>.
	/// </summary>
	/// <returns>A task representing the asynchronous operation.</returns>
	public async Task ResetAllPlaybackHistory()
	{
		await _database.RunInTransactionAsync(conn =>
		{
			conn.Execute("UPDATE Songs SET PlayCount = 0, DateLastPlayed = NULL");
			conn.Execute("DELETE FROM SongActivity");
			Interlocked.Increment(ref _playbackResetEpoch);
		});
		OnPlaybackHistoryReset?.Invoke(null);
		OnPlayCountUpdated?.Invoke();
		OnDateLastPlayedUpdated?.Invoke();
	}

	/// <summary>
	/// Returns the monotonic in-memory tag-version counter for <paramref name="path"/> so background
	/// scanners can detect when a live tag edit or flush superseded an extracted snapshot.
	/// </summary>
	public long GetPathTagVersion(string path) => _pathTagVersions.TryGetValue(path, out var version) ? version : 0;

	/// <summary>
	/// Advances the monotonic in-memory tag-version counter for <paramref name="path"/>.
	/// </summary>
	public void BumpPathTagVersion(string path) => _pathTagVersions.AddOrUpdate(path, 1, static (_, v) => v + 1);

	/// <summary>
	/// Retrieves the pending tag-write flags for <paramref name="path"/>, or <c>null</c> if none are queued.
	/// </summary>
	public async Task<PendingTagWriteRow?> GetPendingTagWrite(string path)
	{
		try
		{
			var rows = await _database.QueryAsync<PendingTagWriteRow>("SELECT * FROM PendingTagWrites WHERE Path = ?", path);
			return rows.Count > 0 ? rows[0] : null;
		}
		catch (Exception)
		{
			return null;
		}
	}

	/// <summary>
	/// Copies any still-pending tag values from <paramref name="existingSong"/> onto a freshly extracted
	/// <paramref name="scannedSong"/> so Auto Sync refreshes never overwrite queued user edits with stale on-disk tags.
	/// </summary>
	public async Task PreservePendingTagsAsync(Song scannedSong, Song? existingSong)
	{
		if (existingSong == null) return;

		var pending = await GetPendingTagWrite(scannedSong.Path);
		if (pending == null) return;

		ApplyPendingTagFields(scannedSong, existingSong, pending);
	}

	private static async Task RefreshStaleSongSnapshotsAsync(IEnumerable<Song> songs)
	{
		foreach (var song in songs)
		{
			if (HasFileChangedSinceExtraction(song, song.Path))
			{
				var (refreshed, succeeded) = await LibraryScanner.ExtractSongMetadata(song.Path, 0);
				if (succeeded)
					CopyExtractedMetadataFields(song, refreshed);
			}
		}
	}

	private static bool HasFileChangedSinceExtraction(Song candidate, string path)
	{
		if (!candidate.ExtractedFileSizeBytes.HasValue || !candidate.ExtractedLastWriteTimeUtcTicks.HasValue)
			return false;

		if (string.IsNullOrEmpty(path) || !File.Exists(path))
			return false;

		var current = new FileInfo(path);
		return current.Length != candidate.ExtractedFileSizeBytes.Value
			|| current.LastWriteTimeUtc.Ticks != candidate.ExtractedLastWriteTimeUtcTicks.Value;
	}

	private static string? CopyExtractedMetadataFields(Song target, Song source)
	{
		// Defer thumbnail deletion until after pending-tag merge so a pending cover overlaid on target is never deleted.
		string? replacedCover = !string.Equals(target.Cover, source.Cover, StringComparison.OrdinalIgnoreCase)
			? target.Cover
			: null;
		target.Title = source.Title;
		target.Artists = source.Artists;
		target.Album = source.Album;
		target.Genre = source.Genre;
		target.Year = source.Year;
		target.Cover = source.Cover;
		target.Duration = source.Duration;
		target.DateAdded = source.DateAdded;
		target.Extension = source.Extension;
		target.AudioBitrate = source.AudioBitrate;
		target.AudioChannels = source.AudioChannels;
		target.AudioSampleRate = source.AudioSampleRate;
		target.AudioCodecDescription = source.AudioCodecDescription;
		target.Lyrics = source.Lyrics;
		target.LyricsFlags = source.ExternalLrcReadFailed
			? (target.LyricsFlags & (int)LyricsFlags.ExternalLrc) | (source.LyricsFlags & ~(int)LyricsFlags.ExternalLrc)
			: source.LyricsFlags;
		if (source.ExternalLrcReadFailed)
			target.ExternalLrcReadFailed = true;
		target.FileSize = source.FileSize;
		target.PlayerType = source.PlayerType;
		target.Track = source.Track;
		if (source.ExtractedFileSizeBytes.HasValue)
			target.ExtractedFileSizeBytes = source.ExtractedFileSizeBytes;
		if (source.ExtractedLastWriteTimeUtcTicks.HasValue)
			target.ExtractedLastWriteTimeUtcTicks = source.ExtractedLastWriteTimeUtcTicks;
		return replacedCover;
	}

	private static void ApplyPendingTagFields(Song targetSong, Song sourceSong, PendingTagWriteRow pending)
	{
		if (pending.Cover > 0)
		{
			if (!string.Equals(targetSong.Cover, sourceSong.Cover, StringComparison.OrdinalIgnoreCase))
				CoverArtHelper.DeleteThumbnailFiles(targetSong.Cover);
			targetSong.Cover = sourceSong.Cover;
		}
		if (pending.Title > 0)  targetSong.Title = sourceSong.Title;
		if (pending.Artist > 0) targetSong.Artists = sourceSong.Artists;
		if (pending.Album > 0)  targetSong.Album = sourceSong.Album;
		if (pending.Genre > 0)  targetSong.Genre = sourceSong.Genre;
		if (pending.Year > 0)   targetSong.Year = sourceSong.Year;
		if (pending.Track > 0)  targetSong.Track = sourceSong.Track;
		if (pending.Lyrics > 0)
		{
			targetSong.Lyrics = sourceSong.Lyrics;
			int embeddedBits = (int)LrcParser.ComputeEmbeddedLyricsFlags(sourceSong.Lyrics);
			targetSong.LyricsFlags = (targetSong.LyricsFlags & ~(int)(LyricsFlags.Unsynced | LyricsFlags.Synced)) | embeddedBits;
		}
	}

	/// <summary>
	/// Acquires the per-path pending-write locks for all distinct <paramref name="paths"/> in deterministic
	/// order and executes <paramref name="operation"/> while holding them.
	/// </summary>
	private async Task RunWithPendingTagWriteLocksAsync(IEnumerable<string> paths, Func<Task> operation)
	{
		var sortedPaths = paths
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
			.ToList();

		var acquiredLocks = new List<SemaphoreSlim>(sortedPaths.Count);
		try
		{
			foreach (var path in sortedPaths)
			{
				var pathLock = _pendingTagWritePathLocks.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
				await pathLock.WaitAsync();
				acquiredLocks.Add(pathLock);
			}

			await operation();
		}
		finally
		{
			for (int i = acquiredLocks.Count - 1; i >= 0; i--)
				acquiredLocks[i].Release();
		}
	}

	/// <summary>
	/// Serializes tag edits, staged cover-art/metadata updates, and deferred tag-write flushes
	/// for the same song path so a flush never overwrites or removes a newer concurrent edit.
	/// </summary>
	/// <param name="path">The file path of the song being updated or flushed.</param>
	/// <param name="operation">The asynchronous operation to execute exclusively for <paramref name="path"/>.</param>
	/// <returns>A task representing the coordinated operation.</returns>
	public async Task RunWithPendingTagWriteLockAsync(string path, Func<Task> operation)
	{
		var pathLock = _pendingTagWritePathLocks.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
		await pathLock.WaitAsync();
		try
		{
			await operation();
		}
		finally
		{
			pathLock.Release();
		}
	}

	/// <summary>
	/// Inserts or merges a pending tag write entry for the specified song path.
	/// Non-zero pending flags in a subsequent call overwrite their corresponding flags while preserving
	/// previously queued flags for other attributes.
	/// </summary>
	/// <param name="path">The file path of the song whose tag write is pending.</param>
	/// <param name="pendingCover">1 to embed cover art, 2 to clear cover art, or 0 to leave unchanged.</param>
	/// <param name="pendingTitle">1 to write title, 2 to clear title, or 0 to leave unchanged.</param>
	/// <param name="pendingArtist">1 to write artists, 2 to clear artists, or 0 to leave unchanged.</param>
	/// <param name="pendingAlbum">1 to write album, 2 to clear album, or 0 to leave unchanged.</param>
	/// <param name="pendingGenre">1 to write genre, 2 to clear genre, or 0 to leave unchanged.</param>
	/// <param name="pendingYear">1 to write year, 2 to clear year, or 0 to leave unchanged.</param>
	/// <param name="pendingLyrics">1 when the lyrics still have to be written into the file; otherwise 0.</param>
	/// <param name="pendingTrack">1 to write track number, 2 to clear track number, or 0 to leave unchanged.</param>
	/// <returns>A task that represents the asynchronous operation of storing the pending write.</returns>
	private static string BuildPendingTagWriteUpsertSql(string tableName) =>
		$@"INSERT INTO {tableName} (Path, Cover, Title, Artist, Album, Genre, Year, Lyrics, Track)
		   VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
		   ON CONFLICT(Path) DO UPDATE SET
		   Cover  = CASE WHEN excluded.Cover  > 0 THEN excluded.Cover  ELSE {tableName}.Cover  END,
		   Title  = CASE WHEN excluded.Title  > 0 THEN excluded.Title  ELSE {tableName}.Title  END,
		   Artist = CASE WHEN excluded.Artist > 0 THEN excluded.Artist ELSE {tableName}.Artist END,
		   Album  = CASE WHEN excluded.Album  > 0 THEN excluded.Album  ELSE {tableName}.Album  END,
		   Genre  = CASE WHEN excluded.Genre  > 0 THEN excluded.Genre  ELSE {tableName}.Genre  END,
		   Year   = CASE WHEN excluded.Year   > 0 THEN excluded.Year   ELSE {tableName}.Year   END,
		   Lyrics = CASE WHEN excluded.Lyrics > 0 THEN excluded.Lyrics ELSE {tableName}.Lyrics END,
		   Track  = CASE WHEN excluded.Track  > 0 THEN excluded.Track  ELSE {tableName}.Track  END";

	public async Task AddPendingTagWrite(string path, int pendingCover = 0, int pendingTitle = 0, int pendingArtist = 0, int pendingAlbum = 0, int pendingGenre = 0, int pendingYear = 0, int pendingLyrics = 0, int pendingTrack = 0)
	{
		int inSongs = await _database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Songs WHERE Path = ?", path);
		if (inSongs > 0)
		{
			await _database.ExecuteAsync(BuildPendingTagWriteUpsertSql("PendingTagWrites"),
										   path, pendingCover, pendingTitle, pendingArtist, pendingAlbum, pendingGenre, pendingYear, pendingLyrics, pendingTrack);
			BumpPathTagVersion(path);
		}
	}

	/// <summary>
	/// Clears pending flags for fields written by a successful immediate save, removing the pending row
	/// when no other pending attributes remain.
	/// </summary>
	public async Task ClearPendingTagWriteFields(
		string path,
		bool clearCover = false,
		bool clearTitle = false,
		bool clearArtist = false,
		bool clearAlbum = false,
		bool clearGenre = false,
		bool clearYear = false,
		bool clearLyrics = false,
		bool clearTrack = false)
	{
		var setClauses = new List<string>();
		if (clearCover)  setClauses.Add("Cover = 0");
		if (clearTitle)  setClauses.Add("Title = 0");
		if (clearArtist) setClauses.Add("Artist = 0");
		if (clearAlbum)  setClauses.Add("Album = 0");
		if (clearGenre)  setClauses.Add("Genre = 0");
		if (clearYear)   setClauses.Add("Year = 0");
		if (clearLyrics) setClauses.Add("Lyrics = 0");
		if (clearTrack)  setClauses.Add("Track = 0");

		if (setClauses.Count == 0)
			return;

		var setList = string.Join(", ", setClauses);
		await _database.RunInTransactionAsync(conn =>
		{
			int updated = conn.Execute($"UPDATE PendingTagWrites SET {setList} WHERE Path = ?", path);
			if (updated > 0)
			{
				conn.Execute(@"DELETE FROM PendingTagWrites
							   WHERE Path = ?
							   AND Cover = 0 AND Title = 0 AND Artist = 0 AND Album = 0
							   AND Genre = 0 AND Year = 0 AND Lyrics = 0 AND Track = 0", path);
			}
		});
		BumpPathTagVersion(path);
	}

	/// <summary>
	/// Formats a byte count into a human-readable file size string matching library scan entries.
	/// </summary>
	/// <param name="bytes">The file length in bytes.</param>
	/// <returns>The formatted size string (B, KB, MB, GB, or TB).</returns>
	public static string FormatFileSize(long bytes) => bytes switch
	{
		>= 1L << 40 => $"{bytes / Math.Pow(1024, 4):0.##} TB",
		>= 1L << 30 => $"{bytes / Math.Pow(1024, 3):0.##} GB",
		>= 1L << 20 => $"{bytes / Math.Pow(1024, 2):0.##} MB",
		>= 1L << 10 => $"{bytes / 1024d:0.##} KB",
		_ => $"{bytes} B"
	};

	/// <summary>
	/// Updates only the <c>Lyrics</c> column for a song without overwriting other fields from a stale snapshot.
	/// </summary>
	/// <param name="path">The file path of the song to update.</param>
	/// <param name="lyrics">The updated lyrics text, or <c>null</c> to clear.</param>
	/// <returns><c>true</c> if a matching song row was updated; otherwise <c>false</c>.</returns>
	public async Task<bool> UpdateSongLyrics(string path, string? lyrics)
	{
		int embeddedBits = (int)LrcParser.ComputeEmbeddedLyricsFlags(lyrics);
		int updated = await _database.ExecuteAsync(
			"UPDATE Songs SET Lyrics = ?, LyricsFlags = (LyricsFlags & ~3) | ? WHERE Path = ?",
			lyrics, embeddedBits, path);
		if (updated > 0)
			BumpPathTagVersion(path);
		return updated > 0;
	}

	/// <summary>
	/// Atomically updates <c>Lyrics</c> in <c>Songs</c> and queues its pending lyrics write flag in the same
	/// SQLite transaction. Returns <see langword="false"/> for external or missing tracks.
	/// </summary>
	public async Task<bool> UpdateSongLyricsAndQueuePendingAsync(string path, string? lyrics)
	{
		int embeddedBits = (int)LrcParser.ComputeEmbeddedLyricsFlags(lyrics);
		bool updated = false;
		await _database.RunInTransactionAsync(conn =>
		{
			if (conn.Execute("UPDATE Songs SET Lyrics = ?, LyricsFlags = (LyricsFlags & ~3) | ? WHERE Path = ?", lyrics, embeddedBits, path) > 0)
			{
				conn.Execute(BuildPendingTagWriteUpsertSql("PendingTagWrites"), path, 0, 0, 0, 0, 0, 0, 1, 0);
				updated = true;
			}
		});

		if (updated)
			BumpPathTagVersion(path);

		return updated;
	}

	/// <summary>
	/// Recomputes and persists <see cref="Song.LyricsFlags"/> for existing songs whose flags were not yet
	/// populated (embedded lyrics plus valid sidecar <c>.lrc</c> files). Intended to run on a background thread.
	/// </summary>
	/// <returns>The number of song rows whose <c>LyricsFlags</c> changed.</returns>
	public async Task<int> BackfillLyricsFlagsAsync()
	{
		var rows = await _database.QueryAsync<Song>("SELECT Path, Lyrics, LyricsFlags FROM Songs WHERE Path IS NOT NULL AND Path != ''");
		var updates = new List<(string Path, int Flags, int OriginalFlags)>();

		foreach (var row in rows)
		{
			int computed = (int)LrcParser.ComputeLyricsFlags(row.Lyrics, row.Path, (LyricsFlags)row.LyricsFlags);
			if (computed != row.LyricsFlags)
				updates.Add((row.Path, computed, row.LyricsFlags));
		}

		int changed = 0;
		if (updates.Count > 0)
		{
			await _database.RunInTransactionAsync(conn =>
			{
				foreach (var (path, flags, originalFlags) in updates)
				{
					changed += conn.Execute(
						"UPDATE Songs SET LyricsFlags = ? WHERE Path = ? AND LyricsFlags = ?",
						flags, path, originalFlags);
				}
			});
		}

		var extRows = await _database.QueryAsync<Song>("SELECT Path, Lyrics, LyricsFlags FROM ExternalSongs WHERE Path IS NOT NULL AND Path != ''");
		var extUpdates = new List<(string Path, int Flags, int OriginalFlags)>();
		foreach (var row in extRows)
		{
			int computed = (int)LrcParser.ComputeLyricsFlags(row.Lyrics, row.Path, (LyricsFlags)row.LyricsFlags);
			if (computed != row.LyricsFlags)
				extUpdates.Add((row.Path, computed, row.LyricsFlags));
		}

		if (extUpdates.Count > 0)
		{
			await _database.RunInTransactionAsync(conn =>
			{
				foreach (var (path, flags, originalFlags) in extUpdates)
				{
					conn.Execute(
						"UPDATE ExternalSongs SET LyricsFlags = ? WHERE Path = ? AND LyricsFlags = ?",
						flags, path, originalFlags);
				}
			});
		}

		// Persist completion only after both Songs and ExternalSongs updates finish cleanly.
		await _database.ExecuteAsync(
			"INSERT OR REPLACE INTO SchemaMigrations (Key, CompletedUtc) VALUES (?, ?)",
			LyricsFlagsBackfillKey, DateTime.UtcNow.ToString("O"));
		NeedsLyricsFlagsBackfill = false;
		return changed;
	}

	/// <summary>
	/// Updates only the <see cref="LyricsFlags.ExternalLrc"/> bit on a song row without touching embedded flags.
	/// </summary>
	/// <returns><see langword="true"/> when the row's flag actually changed.</returns>
	public async Task<bool> UpdateSongExternalLrcFlagAsync(string songPath, bool hasExternalLrc)
	{
		int bit = hasExternalLrc ? (int)LyricsFlags.ExternalLrc : 0;
		int updated = await _database.ExecuteAsync(
			"UPDATE Songs SET LyricsFlags = (LyricsFlags & ~4) | ? WHERE Path = ? COLLATE NOCASE AND (LyricsFlags & 4) != ?",
			bit, songPath, bit);
		if (updated == 0)
		{
			updated = await _database.ExecuteAsync(
				"UPDATE ExternalSongs SET LyricsFlags = (LyricsFlags & ~4) | ? WHERE Path = ? COLLATE NOCASE AND (LyricsFlags & 4) != ?",
				bit, songPath, bit);
		}
		return updated > 0;
	}

	/// <summary>
	/// Batch-updates the <see cref="LyricsFlags.ExternalLrc"/> bit for multiple song paths in one transaction.
	/// </summary>
	/// <returns>The number of song rows whose flag actually changed.</returns>
	public async Task<int> UpdateSongExternalLrcFlagsBatchAsync(IReadOnlyDictionary<string, bool> updates)
	{
		if (updates.Count == 0)
			return 0;

		int changed = 0;
		await _database.RunInTransactionAsync(conn =>
		{
			foreach (var (songPath, hasExternalLrc) in updates)
			{
				int bit = hasExternalLrc ? (int)LyricsFlags.ExternalLrc : 0;
				changed += conn.Execute(
					"UPDATE Songs SET LyricsFlags = (LyricsFlags & ~4) | ? WHERE Path = ? COLLATE NOCASE AND (LyricsFlags & 4) != ?",
					bit, songPath, bit);
			}
		});
		return changed;
	}

	/// <summary>
	/// Persists only the song metadata fields modified in the Tag Editor, preserving untouched columns
	/// (such as <c>PlayCount</c>, <c>DateLastPlayed</c>, <c>FileSize</c>, and <c>DateAdded</c> when deferred).
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when an owning <c>Songs</c> row was updated (and any requested pending flags
	/// were queued); <see langword="false"/> when no library row exists or nothing changed.
	/// </returns>
	public async Task<bool> UpdateSongEditedTags(
		string path,
		string? cover = null, bool updateCover = false,
		string? title = null, bool updateTitle = false,
		string? artists = null, bool updateArtists = false,
		string? album = null, bool updateAlbum = false,
		string? genre = null, bool updateGenre = false,
		string? year = null, bool updateYear = false,
		int? track = null, bool updateTrack = false,
		string? lyrics = null, bool updateLyrics = false,
		string? fileSize = null, DateTime? dateAdded = null,
		bool queuePending = false,
		int pendingCover = 0, int pendingTitle = 0, int pendingArtist = 0, int pendingAlbum = 0,
		int pendingGenre = 0, int pendingYear = 0, int pendingTrack = 0, int pendingLyrics = 0)
	{
		var setClauses = new List<string>();
		var args = new List<object?>();

		if (updateCover)   { setClauses.Add("Cover = ?");     args.Add(cover); }
		if (updateTitle)   { setClauses.Add("Title = ?");     args.Add(title); }
		if (updateArtists) { setClauses.Add("Artists = ?");   args.Add(artists); }
		if (updateAlbum)   { setClauses.Add("Album = ?");     args.Add(album); }
		if (updateGenre)   { setClauses.Add("Genre = ?");     args.Add(genre); }
		if (updateYear)    { setClauses.Add("Year = ?");      args.Add(year); }
		if (updateTrack)   { setClauses.Add("Track = ?");     args.Add(track); }
		if (updateLyrics)
		{
			setClauses.Add("Lyrics = ?");
			args.Add(lyrics);
			setClauses.Add("LyricsFlags = (LyricsFlags & ~3) | ?");
			args.Add((int)LrcParser.ComputeEmbeddedLyricsFlags(lyrics));
		}
		if (fileSize != null)   { setClauses.Add("FileSize = ?");  args.Add(fileSize); }
		if (dateAdded.HasValue) { setClauses.Add("DateAdded = ?"); args.Add(dateAdded.Value); }

		bool hasAnyPending = queuePending && (pendingCover > 0 || pendingTitle > 0 || pendingArtist > 0 || pendingAlbum > 0 || pendingGenre > 0 || pendingYear > 0 || pendingLyrics > 0 || pendingTrack > 0);
		if (setClauses.Count == 0 && !hasAnyPending)
			return false;

		var setClause = string.Join(", ", setClauses);
		var songsSql = $"UPDATE Songs SET {setClause} WHERE Path = ?";
		args.Add(path);
		var paramArray = args.ToArray();

		bool updatedSongs = false;
		bool persisted = false;
		await _database.RunInTransactionAsync(conn =>
		{
			int songsUpdated = setClauses.Count > 0
				? conn.Execute(songsSql, paramArray)
				: conn.ExecuteScalar<int>("SELECT COUNT(*) FROM Songs WHERE Path = ?", path);
			if (songsUpdated > 0)
			{
				updatedSongs = setClauses.Count > 0;
				if (updateArtists)
					SyncSongArtistsForSong(conn, path, artists ?? "Unknown Artist");
				if (hasAnyPending)
					conn.Execute(BuildPendingTagWriteUpsertSql("PendingTagWrites"),
								 path, pendingCover, pendingTitle, pendingArtist, pendingAlbum, pendingGenre, pendingYear, pendingLyrics, pendingTrack);
				persisted = true;
			}
		});

		if (!persisted)
			return false;

		if (updatedSongs && updateArtists)
			await PruneUnusedArtists();

		if (updatedSongs && (updateTitle || updateArtists || updateAlbum || updateGenre || updateYear))
			await RebuildFts();

		BumpPathTagVersion(path);
		return true;
	}

	/// <summary>
	/// Updates the stored <c>FileSize</c> and <c>DateAdded</c> fields for an existing song after its tags
	/// are written to disk.
	/// </summary>
	/// <param name="path">The file path of the song to update.</param>
	/// <param name="fileSize">The formatted file size string.</param>
	/// <param name="dateAdded">The file's updated last-write timestamp.</param>
	/// <returns>A task that represents the asynchronous database update.</returns>
	public async Task UpdateSongFileInfo(string path, string fileSize, DateTime dateAdded)
	{
		int updated = await _database.ExecuteAsync("UPDATE Songs SET FileSize = ?, DateAdded = ? WHERE Path = ?", fileSize, dateAdded, path);
		if (updated > 0)
			BumpPathTagVersion(path);
	}

	/// <summary>
	/// Checks if a pending tag write entry exists for the specified file path.
	/// </summary>
	/// <param name="path">The file path to check for pending tag writes.</param>
	/// <param name="attribute">The attribute to check for pending tag writes.</param>
	/// <returns></returns> 
	public async Task<int> PendingTagWritesExist(string path, string attribute)
	{
		return await _database.ExecuteScalarAsync<int>(
			$"SELECT COALESCE((SELECT {attribute} FROM PendingTagWrites WHERE Path = ?), 0)", path);
	}

	/// <summary>
	/// Retrieves all pending tag write entries from the database.
	/// </summary>
	/// <returns>A list of file paths with pending tag writes.</returns>
	public async Task<List<string>> GetAllPendingTagWrites()
	{
		try
		{
			var rows = await _database.QueryAsync<PendingTagWriteRow>("SELECT Path FROM PendingTagWrites ORDER BY rowid ASC");
			return rows.Select(r => r.Path).ToList();
		}
		catch (Exception)
		{
			return [];
		}
	}

	/// <summary>
	/// Deletes a pending tag write entry for the specified file path.
	/// </summary>
	/// <param name="path">The file path of the song to remove from pending writes.</param>
	public async Task DeletePendingTagWrite(string path)
	{
		await _database.ExecuteAsync("DELETE FROM PendingTagWrites WHERE Path = ?", path);
		BumpPathTagVersion(path);
	}

	/// <summary>
	/// Creates a new playlist with the specified name and adds it to the database.
	/// </summary>
	/// <param name="playlistName">
	/// The name of the playlist to be created. This name must be unique to avoid duplication in the database.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation of inserting the playlist into the database.
	/// </returns>
	public async Task CreatePlaylist(string playlistName)
	{
		await _database.ExecuteAsync("INSERT INTO Playlists (Name) VALUES (?)", playlistName);
	}

	/// <summary>
	/// Retrieves a list of all playlist names stored in the database, ordered by their associated IDs in ascending order.
	/// This method queries the `Playlists` table and extracts the names of all available playlists.
	/// </summary>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result contains a list of strings representing the playlist names.
	/// </returns>
	public async Task<List<string>> GetAllPlaylistNames()
	{
		var result = await _database.QueryAsync<PlaylistName>("SELECT * FROM Playlists ORDER BY Id ASC");
		return result.Select(p => p.Name).ToList();
	}

	/// <summary>
	/// Removes a playlist and all its associated song entries from the database based on the specified playlist name.
	/// This method ensures that both the playlist record and its related entries in the `PlaylistSongs` table are deleted.
	/// </summary>
	/// <param name="playlistName">The name of the playlist to be removed.</param>
	/// <returns>
	/// A task representing the asynchronous operation of removing the playlist and its associated data.
	/// </returns>
	public async Task RemovePlaylist(string playlistName)
	{
		await _database.ExecuteAsync("DELETE FROM Playlists WHERE Name = ?", playlistName);
	}

	/// <summary>
	/// Renames an existing playlist in the database by updating its name.
	/// </summary>
	/// <param name="oldName">The current name of the playlist to be renamed.</param>
	/// <param name="newName">The new name to assign to the playlist.</param>
	/// <returns>
	/// A task that represents the asynchronous operation of renaming the playlist.
	/// </returns>
	public async Task RenamePlaylist(string oldName, string newName)
	{
		await _database.ExecuteAsync("UPDATE Playlists SET Name = ? WHERE Name = ?", newName, oldName);
	}

	/// <summary>
	/// Adds a song to the specified playlist in the database.
	/// If the song already exists in the playlist, this method will ignore the duplicate entry.
	/// The method assigns the next available position within the playlist for the song.
	/// </summary>
	/// <param name="playlistName">The name of the playlist to which the song should be added.</param>
	/// <param name="songPath">The file path of the song to be added to the playlist.</param>
	/// <returns>
	/// A task that represents the asynchronous operation of adding the song to the playlist.
	/// </returns>
	public async Task AddSongToPlaylist(string playlistName, string songPath)
	{
		int nextPosition = await GetNextPlaylistPosition(playlistName);
		await _database.ExecuteAsync(@"INSERT OR IGNORE INTO PlaylistSongs (PlaylistId, SongPath, Position)
									   VALUES ((SELECT Id FROM Playlists WHERE Name = ?), ?, ?)", playlistName, songPath, nextPosition);
	}

	/// <summary>
	/// Adds a list of songs to the specified playlist in the database.
	/// This method inserts song paths into the `PlaylistSongs` table, associating them with the playlist
	/// name provided. Songs are added starting at the next available position within the playlist.
	/// </summary>
	/// <param name="playlistName">The name of the playlist to which the songs will be added.</param>
	/// <param name="songPaths">A list of file paths for the songs to be added to the playlist.</param>
	/// <returns>
	/// A task representing the asynchronous operation of adding songs to the playlist.
	/// </returns>
	public async Task AddSongsToPlaylist(string playlistName, List<string> songPaths)
	{
		int basePosition = await GetNextPlaylistPosition(playlistName);

		await _database.RunInTransactionAsync(conn =>
		{
			int position = basePosition;
			foreach (var songPath in songPaths)
			{
				conn.Execute(@"INSERT OR IGNORE INTO PlaylistSongs (PlaylistId, SongPath, Position)
							   VALUES ((SELECT Id FROM Playlists WHERE Name = ?), ?, ?)", playlistName, songPath, position++);
			}
		});
	}

	/// <summary>
	/// Retrieves the next available position number for a song in the specified playlist.
	/// This method determines the maximum current position in the playlist and increments it by one.
	/// It is used to assign a position to a new song being added to the playlist.
	/// </summary>
	/// <param name="playlistName">
	/// The name of the playlist for which the next position number is being calculated.
	/// </param>
	/// <returns>
	/// A task representing the asynchronous operation, containing the next available position number in the playlist.
	/// </returns>
	private async Task<int> GetNextPlaylistPosition(string playlistName)
	{
		return await _database.ExecuteScalarAsync<int>(@"SELECT COALESCE(MAX(Position), -1) + 1
														 FROM PlaylistSongs
														 WHERE PlaylistId = (SELECT Id FROM Playlists WHERE Name = ?)", playlistName);
	}

	/// <summary>
	/// Removes multiple songs from a specified playlist in the database.
	/// This method deletes entries from the `PlaylistSongs` table where the provided song paths
	/// are associated with the given playlist.
	/// </summary>
	/// <param name="playlistName">
	/// The name of the playlist from which the songs will be removed.
	/// </param>
	/// <param name="songPaths">
	/// A list of file paths representing the songs to be removed from the playlist.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation of removing songs from the playlist.
	/// </returns>
	public async Task RemoveSongsFromPlaylist(string playlistName, List<string> songPaths)
	{
		await _database.RunInTransactionAsync(conn =>
		{
			foreach (var songPath in songPaths)
			{
				conn.Execute("DELETE FROM PlaylistSongs WHERE PlaylistId IN (SELECT Id FROM Playlists WHERE Name = ?) AND SongPath = ?", playlistName, songPath);
			}
		});
	}

	/// <summary>
	/// Retrieves all songs associated with a given playlist, ordered by their position within the playlist.
	/// </summary>
	/// <param name="playlistName">
	/// The name of the playlist whose songs are to be retrieved.
	/// </param>
	/// <returns>
	/// A task representing the asynchronous operation, with a list of <see cref="Song"/> objects that belong to the specified playlist.
	/// </returns>
	public async Task<List<Song>> GetSongsInPlaylist(string playlistName)
	{
		return await _database.QueryAsync<Song>(@"SELECT S.* FROM Songs S
												  JOIN PlaylistSongs P ON S.Path = P.SongPath
												  WHERE P.PlaylistId = (SELECT Id FROM Playlists WHERE Name = ?)
												  ORDER BY P.Position ASC", playlistName);
	}

	/// <summary>
	/// Sorts the songs in a specified playlist based on the given column and sorting order.
	/// Updates the `Position` of each song in the playlist to reflect the new order.
	/// </summary>
	/// <param name="playlistName">
	/// The name of the playlist whose songs need to be sorted.
	/// </param>
	/// <param name="orderByColumn">
	/// The column by which the playlist songs should be sorted (e.g., Title, Artists, Album).
	/// </param>
	/// <param name="ascending">
	/// Indicates whether the sorting should be in ascending (`true`) or descending (`false`) order.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation of sorting songs in the playlist.
	/// </returns>
	public async Task SortPlaylistSongs(string playlistName, SongProperty orderByColumn, bool ascending)
	{
		var songPaths = (await _database.QueryAsync<Song>($@"SELECT S.Path FROM Songs S
															 JOIN PlaylistSongs P ON S.Path = P.SongPath
															 WHERE P.PlaylistId = (SELECT Id FROM Playlists WHERE Name = ?)
															 ORDER BY S.{orderByColumn.ToString()} {(ascending ? "ASC" : "DESC")}", playlistName)).Select(s => s.Path).ToList();

		await _database.RunInTransactionAsync(conn =>
		{
			int position = 0;
			foreach (var path in songPaths)
			{
				conn.Execute(@"UPDATE PlaylistSongs
							   SET Position = ?
							   WHERE PlaylistId = (SELECT Id FROM Playlists WHERE Name = ?)
							   AND SongPath = ?", position++, playlistName, path);
			}
		});
	}

	/// <summary>
	/// Reorders the songs in a specified playlist by updating their Position values
	/// to match the provided ordered list of song paths.
	/// </summary>
	/// <param name="playlistName">The name of the playlist whose songs need to be reordered.</param>
	/// <param name="orderedSongPaths">
	/// A list of song file paths in the desired order. Each song's Position will be set
	/// to its index in this list.
	/// </param>
	/// <returns>A task that represents the asynchronous operation of reordering songs in the playlist.</returns>
	public async Task ReorderPlaylistSongs(string playlistName, List<string> orderedSongPaths)
	{
		await _database.RunInTransactionAsync(conn =>
		{
			int position = 0;
			foreach (var path in orderedSongPaths)
			{
				conn.Execute(@"UPDATE PlaylistSongs
							   SET Position = ?
							   WHERE PlaylistId = (SELECT Id FROM Playlists WHERE Name = ?)
							   AND SongPath = ?", position++, playlistName, path);
			}
		});
	}

	/// <summary>
	/// Adds a list of songs to the 'QueuedPlayingList' table in the database.
	/// Each song is inserted into the queue with a unique position. If duplicate entries are not allowed,
	/// it ensures songs are not repeated within the queue.
	/// </summary>
	/// <param name="songPaths">
	/// A list of file paths representing the songs to be added to the queued playing list.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation of adding the provided songs to the queue.
	/// </returns>
	public Task AddSongsToQueuedPlayingList(List<string> songPaths, bool isExternal = false, bool isManualPick = true)
		=> AddSongsToQueuedPlayingList(songPaths.Select(p => (p, isExternal)), isManualPick);

	/// <summary>
	/// Adds songs to the end of the queued playing list while preserving selection order, per-track external state,
	/// and whether the enqueue was a manual user pick.
	/// </summary>
	public async Task AddSongsToQueuedPlayingList(IEnumerable<(string Path, bool IsExternal)> songs, bool isManualPick = true)
	{
		var items = songs.ToList();
		if (items.Count == 0)
			return;

		await _database.RunInTransactionAsync(conn =>
		{
			int position = conn.ExecuteScalar<int>("SELECT COALESCE(MAX(Position), -1) + 1 FROM QueuedPlayingList");
			bool duplicateAllowed = bool.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.duplicateQueueAllowed)]?.ToString() ?? "false");

			foreach (var (songPath, isExternal) in items)
			{
				if (!duplicateAllowed)
				{
					var exists = conn.ExecuteScalar<int>("SELECT COUNT(*) FROM QueuedPlayingList WHERE Path = ?", songPath);
					if (exists > 0) continue;
				}

				conn.Execute(@"INSERT INTO QueuedPlayingList (Path, Position, IsExternal, IsManualPick) VALUES (?, ?, ?, ?)",
					songPath, position++, isExternal ? 1 : 0, isManualPick ? 1 : 0);
			}
		});
		MusicControl._instance?.ViewModel.CurrentSongInfoForUpdateOverlay();
	}

	private sealed class QueuedPickRow
	{
		public string Path { get; set; } = string.Empty;
		public int IsManualPick { get; set; }
	}

	/// <summary>
	/// Peeks at the next item in <c>QueuedPlayingList</c> along with its <c>IsManualPick</c> flag,
	/// or returns <c>null</c> when the queue is empty.
	/// </summary>
	public async Task<(string Path, bool IsManualPick)?> PeekNextQueuedItemAsync()
	{
		var row = (await _database.QueryAsync<QueuedPickRow>(
			"SELECT Path, IsManualPick FROM QueuedPlayingList ORDER BY Position ASC LIMIT 1")).FirstOrDefault();
		return row is null ? null : (row.Path, row.IsManualPick != 0);
	}

	/// <summary>
	/// Retrieves the list of songs from the queued playing list, preserving the order
	/// in which they are meant to be played.
	/// The queue is managed within the `QueuedPlayingList` table, which references
	/// the song information stored in the `Songs` table.
	/// This method ensures that the items in the queue are returned in ascending order
	/// based on their respective positions.
	/// </summary>
	/// <returns>
	/// A task representing the asynchronous operation of retrieving the queued playing list.
	/// The result contains a list of `Song` objects representing the queued songs in their
	/// respective order.
	/// </returns>
	public async Task<List<Song>> GetQueuedPlayingList()
	{
		var queuedRows = await _database.QueryAsync<(string Path, int IsExternal)>("SELECT Path, IsExternal FROM QueuedPlayingList ORDER BY Position ASC");
		if (queuedRows.Count == 0)
			return new List<Song>();

		var dbSongs = await _database.QueryAsync<Song>(@"SELECT S.* FROM Songs S
												  JOIN QueuedPlayingList Q ON S.Path = Q.Path");
		var extSongs = await _database.QueryAsync<Song>(@"SELECT E.* FROM ExternalSongs E
												   JOIN QueuedPlayingList Q ON E.Path = Q.Path");

		var dbByPath = new Dictionary<string, Song>(StringComparer.OrdinalIgnoreCase);
		foreach (var song in dbSongs)
			dbByPath[song.Path] = song;

		var extByPath = new Dictionary<string, Song>(StringComparer.OrdinalIgnoreCase);
		foreach (var song in extSongs)
			extByPath[song.Path] = song;

		var result = new List<Song>(queuedRows.Count);
		foreach (var (path, isExternal) in queuedRows)
		{
			if (isExternal == 0 && dbByPath.TryGetValue(path, out var dbSong))
				result.Add(dbSong);
			else if (isExternal != 0 && extByPath.TryGetValue(path, out var extSong))
				result.Add(extSong);
			else if (dbByPath.TryGetValue(path, out var fallbackDb))
				result.Add(fallbackDb);
			else if (extByPath.TryGetValue(path, out var fallbackExt))
				result.Add(fallbackExt);
		}
		return result;
	}

	/// <summary>
	/// Retrieves the next available position in the queue for the `QueuedPlayingList` table.
	/// This method calculates the maximum position value currently present in the table,
	/// increments it by one, and returns the result.
	/// </summary>
	/// <returns>
	/// A task representing the asynchronous operation that returns the next queue position as an integer.
	/// </returns>
	private async Task<int> GetNextQueuePosition()
	{
		return await _database.ExecuteScalarAsync<int>("SELECT COALESCE(MAX(Position), -1) + 1 FROM QueuedPlayingList");
	}

	/// <summary>
	/// Reorders the queued playing list based on the provided sequence of paths.
	/// Updates the positions of the items in the queue to match the new order.
	/// </summary>
	/// <param name="orderedPaths">A list of song paths that defines the new order of the queue. Each path corresponds to a song in the queue.</param>
	/// <returns>
	/// A task that represents the asynchronous operation of reordering the queued playing list.
	/// </returns>
	public async Task ReorderQueue(List<string> orderedPaths)
	{
		await _database.RunInTransactionAsync(conn =>
		{
			int position = 0;
			foreach (var path in orderedPaths)
			{
				conn.Execute(@"UPDATE QueuedPlayingList SET Position = ?
							   WHERE Id = (SELECT Id FROM QueuedPlayingList WHERE Path = ? ORDER BY Position ASC LIMIT 1)", position++, path);
			}
		});
	}

	/// <summary>
	/// Moves the specified item in the `QueuedPlayingList` table one position up in the queue.
	/// If the item is already at the top of the queue, no changes are made.
	/// </summary>
	/// <param name="path">The path of the song to be moved up in the queue.</param>
	/// <returns>
	/// A task that represents the asynchronous operation of moving the queue item up.
	/// </returns>
	public async Task MoveQueueItemUp(string path)
	{
		var currentRow = await _database.QueryAsync<(int Id, int Position)>("SELECT Id, Position FROM QueuedPlayingList WHERE Path = ? ORDER BY Position ASC LIMIT 1", path);

		if (currentRow.Count == 0) return;

		var current = currentRow[0];

		var aboveRow = await _database.QueryAsync<(int Id, int Position)>("SELECT Id, Position FROM QueuedPlayingList WHERE Position < ? ORDER BY Position DESC LIMIT 1", current.Position);

		if (aboveRow.Count == 0) return;

		var above = aboveRow[0];

		await _database.RunInTransactionAsync(conn =>
		{
			conn.Execute("UPDATE QueuedPlayingList SET Position = ? WHERE Id = ?", current.Position, above.Id);
			conn.Execute("UPDATE QueuedPlayingList SET Position = ? WHERE Id = ?", above.Position, current.Id);
		});
	}

	/// <summary>
	/// Moves a queued item in the `QueuedPlayingList` table down by one position.
	/// This method swaps the current item's position with the next item in the queue,
	/// ensuring they maintain their relative order.
	/// </summary>
	/// <param name="path">The unique file path of the queued item to be moved down in the list.</param>
	/// <returns>
	/// A task that represents the asynchronous operation of moving the item down in the queue.
	/// If the item is already at the bottom of the queue or not found, no changes are made.
	/// </returns>
	public async Task MoveQueueItemDown(string path)
	{
		var currentRow = await _database.QueryAsync<(int Id, int Position)>("SELECT Id, Position FROM QueuedPlayingList WHERE Path = ? ORDER BY Position ASC LIMIT 1", path);

		if (currentRow.Count == 0) return;
		var current = currentRow[0];

		var belowRow = await _database.QueryAsync<(int Id, int Position)>("SELECT Id, Position FROM QueuedPlayingList WHERE Position > ? ORDER BY Position ASC LIMIT 1", current.Position);

		if (belowRow.Count == 0) return;
		var below = belowRow[0];

		await _database.RunInTransactionAsync(conn =>
		{
			conn.Execute("UPDATE QueuedPlayingList SET Position = ? WHERE Id = ?", current.Position, below.Id);
			conn.Execute("UPDATE QueuedPlayingList SET Position = ? WHERE Id = ?", below.Position, current.Id);
		});
	}

	/// <summary>
	/// Moves a song in the queue to the top of the queued playing list.
	/// This operation identifies the song by its path, finds the current position, and adjusts it
	/// to ensure that the song appears at the top of the queue, preceding all other songs.
	/// </summary>
	/// <param name="path">
	/// The file path of the song to be moved to the top.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation of moving the song to the top of the queued playing list.
	/// </returns>
	public async Task MoveQueueItemToTop(string path)
	{
		var currentRow = await _database.QueryAsync<(int Id, int Position)>("SELECT Id, Position FROM QueuedPlayingList WHERE Path = ? ORDER BY Position ASC LIMIT 1", path);

		if (currentRow.Count == 0) return;
		var current = currentRow[0];

		var minPosition = await _database.ExecuteScalarAsync<int>("SELECT MIN(Position) FROM QueuedPlayingList");

		if (current.Position == minPosition) return;

		await _database.ExecuteAsync("UPDATE QueuedPlayingList SET Position = ? WHERE Id = ?", minPosition - 1, current.Id);
	}

	/// <summary>
	/// Moves a specific song in the queued playing list to the bottom position.
	/// This method updates the position of the song identified by its path in the `QueuedPlayingList` table.
	/// </summary>
	/// <param name="path">
	/// The file path of the song to be moved to the bottom of the queue.
	/// </param>
	/// <returns>
	/// A task representing the asynchronous operation of repositioning the song in the queue.
	/// </returns>
	public async Task MoveQueueItemToBottom(string path)
	{
		var currentRow = await _database.QueryAsync<(int Id, int Position)>("SELECT Id, Position FROM QueuedPlayingList WHERE Path = ? ORDER BY Position ASC LIMIT 1", path);

		if (currentRow.Count == 0) return;
		var current = currentRow[0];

		var maxPosition = await _database.ExecuteScalarAsync<int>("SELECT MAX(Position) FROM QueuedPlayingList");

		await _database.ExecuteAsync("UPDATE QueuedPlayingList SET Position = ? WHERE Id = ?", maxPosition + 1, current.Id);
	}

	/// <summary>
	/// Removes a song from the queued playing list. If a specific song path is provided, the first occurrence
	/// of that song in the queue, based on position, will be removed. If no path is specified, the first song
	/// in the queue will be removed.
	/// </summary>
	/// <param name="path">
	/// The file path of the song to remove from the queue. If null, the first song in the queue will be cleared.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation of removing a song from the queued playing list.
	/// </returns>
	public async Task ClearFromQueue(string? path = null)
	{
		if (!string.IsNullOrEmpty(path))
		{
			await _database.ExecuteAsync(@"DELETE FROM QueuedPlayingList
										   WHERE Id = (SELECT Id FROM QueuedPlayingList WHERE Path = ? ORDER BY Position ASC LIMIT 1)", path);
		}
		else
		{
			var firstId = await _database.ExecuteScalarAsync<int?>("SELECT Id FROM QueuedPlayingList ORDER BY Position ASC LIMIT 1");

			if (firstId.HasValue)
				await _database.ExecuteAsync("DELETE FROM QueuedPlayingList WHERE Id = ?", firstId.Value);
		}

		await ClearExternalSongsAsync(includePlaySession: false);
	}

	/// <summary>
	/// Retrieves a list of songs grouped by year from the database.
	/// The query counts the number of songs, sums their total duration,
	/// and categorizes them by year. For records where the year is null or empty,
	/// they are categorized under 'Unknown'.
	/// </summary>
	/// <returns>
	/// A task representing the asynchronous operation that returns a list of
	/// <see cref="YearModel"/> objects, where each object contains the year, a count
	/// of songs for that year, and their total duration.
	/// </returns>
	public async Task<List<YearModel>> GetSongsGroupedByYear(bool ascending = true)
	{
		var result = await _database.QueryAsync<YearModel>(@$"SELECT CASE WHEN TRIM(Year) = 'Unknown Year' THEN 'Unknown' ELSE Year END AS Year, Year AS YearKey, COUNT(*) AS Count, SUM(Duration) AS TotalDuration
															  FROM Songs
															  WHERE Year IS NOT NULL AND TRIM(Year) != ''
															  GROUP BY Year
															  ORDER BY Year {(ascending ? "ASC" : "DESC")}");

		return result.ToList();
	}

	/// <summary>
	/// Retrieves a list of songs grouped by their genres from the database.
	/// The method aggregates songs based on their genre, calculates the total count
	/// and total duration for each genre, and groups them accordingly.
	/// Genres with the value 'Unknown Genre' are handled as 'Unknown'.
	/// </summary>
	/// <param name="ascending">A boolean indicating whether the genres should be ordered alphabetically in ascending order. Defaults to true.</param>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result contains
	/// a list of <see cref="GenreModel"/> objects where each object represents a genre,
	/// its count, and the total duration of songs in that genre.
	/// </returns>
	public async Task<List<GenreModel>> GetSongsGroupedByGenre(bool ascending = true)
	{
		var result = await _database.QueryAsync<GenreModel>(@$"SELECT CASE WHEN TRIM(Genre) = 'Unknown Genre' THEN 'Unknown' ELSE Genre END AS Genre, Genre AS GenreKey, COUNT(*) AS Count, SUM(Duration) AS TotalDuration
															   FROM Songs
															   WHERE Genre IS NOT NULL AND TRIM(Genre) != ''
															   GROUP BY Genre
															   ORDER BY Genre {(ascending ? "ASC" : "DESC")}");

		return result.ToList();
	}

	/// <summary>
	/// Retrieves the songs grouped by their album, with the song count, the total duration and a cover per album.
	/// Albums named 'Unknown Album' are grouped as 'Unknown'.
	/// </summary>
	/// <param name="ascending">A boolean indicating whether the albums should be ordered alphabetically in
	/// ascending order. Defaults to true.</param>
	/// <returns>A task that represents the asynchronous operation. The task result contains the list of
	/// <see cref="AlbumModel"/> objects.</returns>
	public async Task<List<AlbumModel>> GetSongsGroupedByAlbum(bool ascending = true)
	{
		var result = await _database.QueryAsync<AlbumModel>(@$"SELECT CASE WHEN TRIM(Album) = 'Unknown Album' THEN 'Unknown' ELSE Album END AS Album, Album AS AlbumKey, COUNT(*) AS Count, SUM(Duration) AS TotalDuration,
															   COALESCE(NULLIF(MAX(CASE WHEN Cover NOT LIKE '%{Constants.DefaultCoverFileName}' THEN Cover END), ''), MAX(Cover), '') AS Cover
															   FROM Songs
															   WHERE Album IS NOT NULL AND TRIM(Album) != ''
															   GROUP BY Album
															   ORDER BY Album {(ascending ? "ASC" : "DESC")}");
		return result.ToList();
	}

	/// <summary>
	/// Retrieves lightweight song records (Path, Duration, and Cover) for folder aggregation and modeling.
	/// </summary>
	/// <returns>A task that represents the asynchronous query operation returning a list of songs with Path, Duration, and Cover populated.</returns>
	public async Task<List<Song>> GetSongPathsWithMetadataAsync()
	{
		try
		{
			return await _database.QueryAsync<Song>("SELECT Path, Duration, Cover FROM Songs WHERE Path IS NOT NULL AND Path != ''");
		}
		catch (Exception)
		{
			return [];
		}
	}

	/// <summary>
	/// A private regex variable used to split artist names from a given string.
	/// It defines patterns for common separators such as ",", "&amp;", "and", "feat.", "ft.", "x", etc.,
	/// ensuring case-insensitivity and cultural variance while using a compiled regex for optimal performance.
	/// </summary>
	private static readonly TimeSpan ArtistRegexTimeout = TimeSpan.FromMilliseconds(250);
	private Regex _artistSplitRegex = new(DefaultArtistSplitPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, ArtistRegexTimeout);

	/// <summary>
	/// A private field used to store a collection of active exception patterns for artist name splitting.
	/// This field ensures that certain artist names specified as exceptions are not split
	/// incorrectly during processing. It is initialized and updated based on database records.
	/// </summary>
	private HashSet<string> _activeExceptionNames = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Ensures that default artist splitting rules are present in the database.
	/// These rules consist of predefined patterns and configurations to handle
	/// common artist name separations (e.g., separators like "&amp;", "and", "feat.").
	/// If these rules do not already exist, they will be inserted as built-in entries.
	/// Additionally, existing rules matching the default configurations will be updated
	/// to mark them as built-in.
	/// </summary>
	/// <returns>
	/// A task representing the asynchronous operation to ensure default artist splitting rules.
	/// </returns>
	private async Task EnsureDefaultArtistRules()
	{
		var defaults = new (string Pattern, bool IsRegex)[]
		{
			(",", false),
			("&", false),
			(@"\band\b", true),
			(@"\bfeat\.?\s+", true),
			(@"\bft\.?\s+", true),
			(@"\bx\b", true),
		};

		await _database.RunInTransactionAsync(conn =>
		{
			conn.Execute(@"DELETE from ArtistSplitRules where Pattern in ('\bfeat\.?\b', '\bft\.?\b') and IsBuiltIn = 1");

			foreach (var d in defaults)
			{
				conn.Execute(@"INSERT OR IGNORE INTO ArtistSplitRules (Type, Pattern, IsRegex, Active, IsBuiltIn) VALUES ('Splitter', ?, ?, 1, 1)", d.Pattern, d.IsRegex ? 1 : 0);

				conn.Execute(@"UPDATE ArtistSplitRules SET IsBuiltIn = 1 WHERE Type = 'Splitter' AND Pattern = ? AND IsRegex = ?", d.Pattern, d.IsRegex ? 1 : 0);
			}
		});
	}

	/// <summary>
	/// Reloads and updates the artist split rules and exception patterns used for parsing artist names.
	/// This method retrieves the active rules from the database, compiles them into a regular expression
	/// pattern for splitting artist names, and updates the set of exception names.
	/// </summary>
	/// <returns>
	/// A task that represents the asynchronous operation of reloading the artist split rules and exception patterns.
	/// </returns>
	private const string DefaultArtistSplitPattern = @"\s*(?:,|&|\band\b|\bfeat\.?\b|\bft\.?\b|\bx\b)\s*";

	private static Regex CompileArtistSplitRegex(IEnumerable<ArtistSplitRule> splitters)
	{
		var parts = new List<string>();
		foreach (var r in splitters)
		{
			if (string.IsNullOrWhiteSpace(r.Pattern))
				continue;

			if (r.IsRegex)
			{
				// Validate each rule on its own so unbalanced groups across rules cannot sneak through.
				_ = new Regex(r.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
				parts.Add(r.Pattern);
			}
			else
			{
				parts.Add(Regex.Escape(r.Pattern));
			}
		}

		string pattern = parts.Count > 0 ? @"\s*(?:" + string.Join("|", parts) + @")\s*" : DefaultArtistSplitPattern;
		return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, ArtistRegexTimeout);
	}

	private async Task ReloadArtistSplitRules()
	{
		var splitters = await _database.QueryAsync<ArtistSplitRule>("SELECT Id, Pattern, IsRegex FROM ArtistSplitRules WHERE Active = 1 AND Type = 'Splitter'");

		try
		{
			_artistSplitRegex = CompileArtistSplitRegex(splitters);
		}
		catch (ArgumentException)
		{
			var validSplitters = new List<ArtistSplitRule>();
			var invalidIds = new List<int>();
			foreach (var r in splitters)
			{
				if (!r.IsRegex)
				{
					validSplitters.Add(r);
					continue;
				}

				try
				{
					_ = new Regex(r.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
					validSplitters.Add(r);
				}
				catch (ArgumentException)
				{
					invalidIds.Add(r.Id);
				}
			}

			if (invalidIds.Count > 0)
			{
				await _database.RunInTransactionAsync(conn =>
				{
					foreach (int id in invalidIds)
						conn.Execute("UPDATE ArtistSplitRules SET Active = 0 WHERE Id = ?", id);
				});
			}

			try
			{
				_artistSplitRegex = CompileArtistSplitRegex(validSplitters);
			}
			catch (ArgumentException)
			{
				_artistSplitRegex = new Regex(DefaultArtistSplitPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, ArtistRegexTimeout);
			}
		}

		var exceptions = await _database.QueryAsync<ArtistSplitRule>("SELECT Pattern FROM ArtistSplitRules WHERE Active = 1 AND Type = 'Exception'");

		_activeExceptionNames = new HashSet<string>(exceptions.Select(e => e.Pattern).Where(p => !string.IsNullOrWhiteSpace(p)), StringComparer.OrdinalIgnoreCase);
	}


	/// <summary>
	/// Normalizes an artist's name by applying standard formatting rules, such as trimming leading and trailing
	/// whitespace or special characters and reducing multiple spaces to a single space.
	/// </summary>
	/// <param name="s">The raw artist name string to be normalized.</param>
	/// <returns>The normalized artist name as a string.</returns>
	private static string NormalizeArtist(string s)
	{
		if (string.IsNullOrWhiteSpace(s)) return string.Empty;
		s = s.Trim(' ', '"', '“', '”', '\'');
		s = WhitespaceRegex().Replace(s, " ");
		return s;
	}

	/// <summary>
	/// Splits a string of artist names into individual normalized artist names based on common delimiters
	/// such as commas, "and", "feat", "ft", "&amp;", and "x". Supports handling artist exceptions to preserve
	/// specific sequences of names as a single unit.
	/// </summary>
	/// <param name="artistsField">The string containing the names of artists to be split.</param>
	/// <returns>
	/// An enumerable collection of normalized artist names. Artist names considered "Unknown" or
	/// "Unknown Artist" are standardized to "Unknown Artist."
	/// </returns>
	private IEnumerable<string> SplitArtists(string artistsField)
	{
		if (string.IsNullOrWhiteSpace(artistsField))
			yield break;

		string source = artistsField;
		var placeholderMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		int idx = 0;

		foreach (var exc in _activeExceptionNames)
		{
			if (string.IsNullOrWhiteSpace(exc)) continue;
			string placeholder = $"§§EXC{idx++}§§";

			source = Regex.Replace(source, Regex.Escape(exc), placeholder, RegexOptions.IgnoreCase);
			placeholderMap[placeholder] = exc;
		}

		string[] rawTokens;
		try
		{
			rawTokens = _artistSplitRegex.Split(source);
		}
		catch (RegexMatchTimeoutException)
		{
			rawTokens = [artistsField];
		}

		foreach (var raw in rawTokens)
		{
			var token = NormalizeArtist(raw);
			if (token.Length == 0) continue;

			if (placeholderMap.TryGetValue(token, out var original))
				token = original;

			if (token.Equals("Unknown", StringComparison.OrdinalIgnoreCase) || token.Equals("Unknown Artist", StringComparison.OrdinalIgnoreCase))
			{
				yield return "Unknown Artist";
			}
			else
			{
				yield return token;
			}
		}
	}

	/// <summary>
	/// Synchronizes the linkage between a song and its associated artists in the database.
	/// This method ensures the `SongArtists` table accurately reflects the relationships between a specified song and its artists.
	/// If the artists do not already exist in the `Artists` table, they are added.
	/// </summary>
	/// <param name="conn">
	/// The SQLite database connection used to execute commands.
	/// </param>
	/// <param name="songPath">
	/// The file path of the song whose artist associations are to be synchronized.
	/// </param>
	/// <param name="artistsField">
	/// A string containing the names of the artists associated with the song, typically separated by delimiters.
	/// </param>
	private void SyncSongArtistsForSong(SQLiteConnection conn, string songPath, string artistsField)
	{
		conn.Execute("DELETE FROM SongArtists WHERE SongPath = ?", songPath);

		var artistNames = SplitArtists(artistsField).ToList();
		if (artistNames.Count == 0) return;

		foreach (var name in artistNames)
		{
			conn.Execute("INSERT OR IGNORE INTO Artists (Name) VALUES (?)", name);
			conn.Execute(@"INSERT OR IGNORE INTO SongArtists (SongPath, ArtistId) SELECT ?, Id FROM Artists WHERE Name = ? COLLATE NOCASE", songPath, name);
		}
	}

	/// <summary>
	/// Synchronizes the artist data for a specific song with the corresponding entries in the database.
	/// This method updates the 'Artists' and 'SongArtists' tables based on the artist field of the given song.
	/// Ensures that individual artists are split, added to the database, and mapped correctly to the provided song.
	/// </summary>
	/// <param name="conn">The SQLite connection used for database operations.</param>
	/// <param name="song">The song object containing the details, including the artist information to sync.</param>
	private void SyncSongArtistsForSong(SQLiteConnection conn, Song song) => SyncSongArtistsForSong(conn, song.Path, song.Artists);

	/// <summary>
	/// Ensures that the SongArtists table is populated with relationships between songs and their associated artists.
	/// If the table already contains data, this method exits without performing any further operations.
	/// Otherwise, it queries the Songs table for entries with non-empty artist metadata and populates the necessary links.
	/// This operation is executed within a database transaction to ensure data consistency.
	/// </summary>
	/// <returns>
	/// A task that represents the asynchronous operation of populating artist links.
	/// </returns>
	private async Task EnsureArtistLinksPopulated()
	{
		var linkCount = await _database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM SongArtists");
		if (linkCount > 0) return;

		var songs = await _database.QueryAsync<(string Path, string Artists)>("SELECT Path, Artists FROM Songs WHERE Artists IS NOT NULL AND TRIM(Artists) != ''");

		await _database.RunInTransactionAsync(conn =>
		{
			foreach (var s in songs)
				SyncSongArtistsForSong(conn, s.Path, s.Artists);
		});
	}

	/// <summary>
	/// Removes any artist entries from the database that are no longer linked to any songs or related data.
	/// This operation ensures that the `Artists` table and its related full-text search table
	/// only contain artists currently associated with existing songs, maintaining database consistency and optimization.
	/// </summary>
	/// <returns>
	/// A task that represents the asynchronous operation of pruning unused artist entries
	/// from the `Artists` table and its associated full-text search table.
	/// </returns>
	private async Task PruneUnusedArtists()
	{
		await _database.ExecuteAsync(@"DELETE FROM Artists WHERE Id NOT IN (SELECT DISTINCT ArtistId FROM SongArtists)");
		try
		{
			await _database.ExecuteAsync(@"DELETE FROM ArtistFTS WHERE Name NOT IN (SELECT Name FROM Artists)");
		}
		catch (Exception)
		{
			//ignored
		}
	}

	/// <summary>
	/// Retrieves a list of artists, each grouped with the number of songs they are associated with and the total duration of those songs.
	/// The results are ordered by the artist's name in either ascending or descending order.
	/// </summary>
	/// <param name="ascending">
	/// A boolean indicating the order of the artist names.
	/// Set to true for ascending order, or false for descending order.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation.
	/// The task result contains a list of <see cref="ArtistModel"/> objects,
	/// where each object includes the artist's name, the count of their associated songs, and the total duration of their songs.
	/// </returns>
	public async Task<List<ArtistModel>> GetSongsGroupedByArtist(bool ascending = true)
	{
		var result = await _database.QueryAsync<ArtistModel>($@"SELECT A.Id AS ArtistId, CASE WHEN TRIM(A.Name) = 'Unknown Artist' THEN 'Unknown' ELSE A.Name END AS Artist, A.Name AS ArtistKey, COUNT(*) AS Count, SUM(S.Duration) AS TotalDuration
																FROM Artists A
																JOIN SongArtists SA ON SA.ArtistId = A.Id
																JOIN Songs S ON S.Path = SA.SongPath
																GROUP BY A.Name
																ORDER BY A.Name {(ascending ? "ASC" : "DESC")}");
		return result.ToList();
	}

	/// <summary>
	/// Retrieves a list of songs associated with a specific artist from the database.
	/// The result can be ordered by a specified song property, either in ascending or descending order.
	/// </summary>
	/// <param name="artistName">The name of the artist whose songs are to be retrieved.</param>
	/// <param name="orderBy">The property by which the results should be ordered. Defaults to sorting by the song title.</param>
	/// <param name="ascending">Specifies whether the results should be sorted in ascending order. Defaults to true if not specified.</param>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result contains a list of songs matching the specified artist and order criteria.
	/// </returns>
	public async Task<List<Song>> GetSongsByArtist(string artistName, SongProperty orderBy = SongProperty.Title, bool ascending = true)
	{
		return await GetSongsByArtists(new[] { artistName }, orderBy, ascending, matchAll: false);
	}

	/// <summary>
	/// Retrieves a list of songs associated with the specified artist names.
	/// Supports ordering, sorting direction, and matching either any or all artists.
	/// </summary>
	/// <param name="artistNames">
	/// An enumerable collection of artist names to filter songs by. Names are normalized and deduplicated.
	/// </param>
	/// <param name="orderBy">
	/// The property by which to order the results. Defaults to <see cref="SongProperty.Title"/>.
	/// </param>
	/// <param name="ascending">
	/// If true, sorts results in ascending order; otherwise, sorts in descending order.
	/// </param>
	/// <param name="matchAll">
	/// If true, only returns songs that match all provided artist names; if false, returns songs matching any of the names.
	/// </param>
	/// <returns>
	/// A task representing the asynchronous operation. The result contains a list of <see cref="Song"/> objects matching the criteria.
	/// </returns>
	public async Task<List<Song>> GetSongsByArtists(IEnumerable<string> artistNames, SongProperty orderBy = SongProperty.Title, bool ascending = true, bool matchAll = false)
	{
		var names = (artistNames ?? Enumerable.Empty<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

		if (names.Count == 0)
			return [];

		var placeholders = string.Join(", ", Enumerable.Repeat("?", names.Count));

		if (!matchAll)
		{
			var sql = $@"SELECT DISTINCT S.*
						 FROM Songs S
						 JOIN SongArtists SA ON SA.SongPath = S.Path
						 JOIN Artists A ON A.Id = SA.ArtistId
						 WHERE A.Name IN ({placeholders}) COLLATE NOCASE
						 ORDER BY S.{orderBy} {(ascending ? "ASC" : "DESC")}";

			var args = names.Cast<object>().ToArray();
			return await _database.QueryAsync<Song>(sql, args);
		}
		else
		{
			var sql = $@"SELECT S.*
						 FROM Songs S
						 JOIN SongArtists SA ON SA.SongPath = S.Path
						 JOIN Artists A ON A.Id = SA.ArtistId
						 WHERE A.Name IN ({placeholders}) COLLATE NOCASE
						 GROUP BY S.Path
						 HAVING COUNT(DISTINCT A.Id) = ?
						 ORDER BY S.{orderBy} {(ascending ? "ASC" : "DESC")}";

			var argsList = names.Cast<object>().ToList();
			argsList.Add(names.Count);
			return await _database.QueryAsync<Song>(sql, argsList.ToArray());
		}
	}

	/// <summary>
	/// Inserts or updates the metadata for a given artist in the database.
	/// If the artist does not exist, a new entry is created with the provided name.
	/// If the artist already exists, the image URL and description fields are updated.
	/// </summary>
	/// <param name="artistName">
	/// The name of the artist whose metadata is being inserted or updated. This value serves as the unique identifier for the artist.
	/// </param>
	/// <param name="imagePath">
	/// The URL of the artist's image. If null, no update will be made to the image URL.
	/// </param>
	/// <param name="description">
	/// A textual description of the artist. If null, no update will be made to the description field.
	/// </param>
	/// <returns>
	/// A task representing the asynchronous operation of upserting the artist metadata.
	/// </returns>
	public async Task UpsertArtistMetadata(string artistName, string? imagePath, string? description)
	{
		await _database.ExecuteAsync("INSERT OR IGNORE INTO Artists (Name) VALUES (?)", artistName);
		await _database.ExecuteAsync("UPDATE Artists SET ArtistImage = ?, ArtistDescription = ? WHERE Name = ? COLLATE NOCASE", imagePath, description, artistName);
	}

	/// <summary>
	/// Retrieves a list of artist split rules from the database. Artist split rules are used to define how metadata
	/// related to artists (e.g., collaborations, remixes) should be handled or split based on specified patterns.
	/// The method supports filtering by active or inactive rules, depending on the parameter provided.
	/// </summary>
	/// <param name="includeInactive">
	/// If true, includes both active and inactive artist split rules in the returned list.
	/// If false, only active artist split rules are included.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation. The result is a list of
	/// <see cref="ArtistSplitRule"/> objects containing the retrieved artist split rules.
	/// </returns>
	public async Task<List<ArtistSplitRule>> GetArtistSplitRules(bool includeInactive = true)
	{
		if (includeInactive)
			return await _database.Table<ArtistSplitRule>().OrderBy(r => r.Id).ToListAsync();

		return await _database.QueryAsync<ArtistSplitRule>("SELECT * FROM ArtistSplitRules WHERE Active = 1 ORDER BY Id ASC");
	}

	/// <summary>
	/// Determines whether the provided string contains special characters commonly associated with regular expressions.
	/// </summary>
	/// <param name="pattern">The input string to analyze for regular expression indicators.</param>
	/// <returns>
	/// A boolean value indicating whether the input string likely represents a regular expression.
	/// Returns true if the string contains special regex characters; otherwise, false.
	/// </returns>
	private static bool IsProbablyRegex(string pattern)
	{
		if (string.IsNullOrWhiteSpace(pattern)) return false;

		return pattern.IndexOfAny(new[] { '\\', '.', '?', '*', '+', '^', '$', '|', '(', ')', '[', ']', '{', '}' }) >= 0;
	}


	/// <summary>
	/// Ensures that a provided regex pattern is properly wrapped with word boundaries (`\b`) only when applicable.
	/// This method validates the pattern for existing anchors, boundaries or special characters and avoids
	/// redundant or incorrect boundary additions.
	/// </summary>
	/// <param name="pattern">The regex pattern to evaluate and optionally modify with word boundaries.</param>
	/// <returns>
	/// A string containing the updated pattern with word boundaries if applicable, or the original pattern
	/// if no modification is needed.
	/// <br/>
	/// Examples:
	/// <br/>
	/// - "and"     -> "\band\b"
	/// <br/>
	/// - "feat\.?" -> "\bfeat\.?\b"
	/// <br/>
	/// - "\band\b" -> stays as-is
	/// <br/>
	/// - "(?i)and" -> stays as-is (already uses flags/anchors)
	/// <br/>
	/// - "x"       -> "\bx\b"
	/// </returns>
	private static string EnsureWordBoundaries(string pattern)
	{
		if (string.IsNullOrWhiteSpace(pattern)) return pattern;

		if (RegexMetaCharCheckRegex().IsMatch(pattern))
			return pattern;

		bool startsWordChar = StartsWordCharRegex().IsMatch(pattern);
		bool endsWordChar = EndsWordCharRegex().IsMatch(pattern);

		if (!startsWordChar && !endsWordChar)
			return pattern;
		if (startsWordChar && endsWordChar)
			return $@"\b{pattern}\b";
		if (startsWordChar && !endsWordChar)
			return $@"\b{pattern}";
		if (!startsWordChar && endsWordChar)
			return $@"{pattern}\b";

		return pattern;
	}

	/// <summary>
	/// Adds a new artist rule or enables an existing one in the database.
	/// The rule defines how artists should be split or treated as exceptions based on the given pattern.
	/// If the rule already exists but is inactive, it will be activated.
	/// The method determines if the pattern should be treated as a regex or plain text based on provided overrides or by analyzing the pattern.
	/// </summary>
	/// <param name="type">The type of the artist rule, either "Splitter" or "Exception".</param>
	/// <param name="pattern">The pattern to be used for the rule, which can be a regex or plain text.</param>
	/// <param name="isRegexOverride">
	/// An optional boolean to explicitly indicate if the pattern should be treated as a regex.
	/// If null, the system will attempt to determine automatically if the pattern is a regex.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result contains the unique ID of the rule in the database.
	/// </returns>
	public async Task<int> AddOrEnableArtistRule(ArtistRuleType type, string pattern, bool? isRegexOverride = null)
	{
		if (string.IsNullOrWhiteSpace(pattern))
			throw new ArgumentException("Pattern is required", nameof(pattern));

		pattern = pattern.Trim();
		string typeStr = type.ToString();

		int isRegexInt;
		string finalPattern = pattern;

		if (type == ArtistRuleType.Exception)
		{
			isRegexInt = 0;
		}
		else
		{
			bool useRegex = isRegexOverride ?? IsProbablyRegex(pattern);
			isRegexInt = useRegex ? 1 : 0;

			if (useRegex)
			{
				finalPattern = EnsureWordBoundaries(pattern);
			}
		}

		await _database.ExecuteAsync(@"INSERT OR IGNORE INTO ArtistSplitRules (Type, Pattern, IsRegex, Active, IsBuiltIn) VALUES ('Splitter', ?, ?, 1, 1)", finalPattern, isRegexInt);

		await _database.ExecuteAsync(@"UPDATE ArtistSplitRules SET Active = 1 WHERE Type = ? AND Pattern = ? AND IsRegex = ?", typeStr, finalPattern, isRegexInt);

		var id = await _database.ExecuteScalarAsync<int>(@"SELECT Id FROM ArtistSplitRules WHERE Type = ? AND Pattern = ? AND IsRegex = ?", typeStr, finalPattern, isRegexInt);

		await ReloadArtistSplitRules();

		return id;
	}

	/// <summary>
	/// Deactivates an artist split rule by setting its `Active` flag to `0` in the database.
	/// Also triggers a reload of the artist split rules after the update.
	/// </summary>
	/// <param name="id">The unique identifier of the artist split rule to be deactivated.</param>
	/// <returns>
	/// A task that represents the asynchronous operation of removing the artist split rule.
	/// </returns>
	public async Task RemoveArtistRule(int id)
	{
		await _database.ExecuteAsync("UPDATE ArtistSplitRules SET Active = 0 WHERE Id = ?", id);
		await ReloadArtistSplitRules();
	}

	/// <summary>
	/// Removes an active artist rule from the database by updating its status to inactive.
	/// This operation is performed for a specific rule type, pattern, and optional regular expression flag.
	/// </summary>
	/// <param name="type">
	/// The type of the artist rule to be removed. It can be either a 'Splitter' or an 'Exception'.
	/// </param>
	/// <param name="pattern">
	/// The pattern associated with the artist rule that is to be removed. This is typically a string value.
	/// </param>
	/// <param name="isRegex">
	/// Indicates whether the pattern should be treated as a regular expression.
	/// Pass 'true' if the pattern is a regex, otherwise 'false'.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation. The task completes once the rule has been removed from the database.
	/// </returns>
	public async Task RemoveArtistRule(ArtistRuleType type, string pattern, bool isRegex = false)
	{
		var typeStr = type.ToString();
		int isRegexInt = (type == ArtistRuleType.Splitter && isRegex) ? 1 : 0;

		await _database.ExecuteAsync("UPDATE ArtistSplitRules SET Active = 0 WHERE Type = ? AND Pattern = ? AND IsRegex = ?", typeStr, pattern.Trim(), isRegexInt);
	}


	/// <summary>
	/// Restores the default artist split rules in the database by ensuring built-in rules are active.
	/// This involves enabling all built-in artist splitter rules and reloading them into the application.
	/// </summary>
	/// <returns>
	/// A task that represents the asynchronous operation of restoring the default artist rules.
	/// </returns>
	public async Task RestoreDefaultArtistRules()
	{
		await EnsureDefaultArtistRules();
		await _database.ExecuteAsync("UPDATE ArtistSplitRules SET Active = 1 WHERE IsBuiltIn = 1 AND Type = 'Splitter'");
		await ReloadArtistSplitRules();
	}

	/// <summary>
	/// Rebuilds all song-artist links in the database based on the current data and rules.
	/// This method processes all songs in the database and regenerates the associations
	/// between songs and artists to ensure consistency and accuracy.
	/// Additionally, it prunes any unused artists to clean up the database.
	/// </summary>
	/// <returns>
	/// A task that represents the asynchronous operation of rebuilding all song-artist links.
	/// </returns>
	private async Task RebuildAllSongArtistLinks()
	{
		var songs = await _database.QueryAsync<(string Path, string Artists)>("SELECT Path, Artists FROM Songs");

		await _database.RunInTransactionAsync(conn =>
		{
			foreach (var s in songs)
				SyncSongArtistsForSong(conn, s.Path, s.Artists);
		});

		await PruneUnusedArtists();
	}

	/// <summary>
	/// Applies changes made to artist rules by updating or reloading the necessary configurations.
	/// If the rebuild parameter is set to true, this method triggers a complete rebuild of song-artist links
	/// to reflect the updated rules in the database.
	/// </summary>
	/// <param name="rebuild">A boolean flag indicating whether to rebuild all song-artist links. If true, the links will be fully rebuilt.</param>
	/// <returns>
	/// A task that represents the asynchronous operation of applying changes to artist rules.
	/// </returns>
	public async Task ApplyArtistRulesChanges(bool rebuild = false)
	{
		await ReloadArtistSplitRules();
		if (rebuild)
			await RebuildAllSongArtistLinks();
	}

	/// <summary>
	/// Previews the result of splitting an artist field into individual artist names based on specific delimiters or patterns.
	/// This method does not modify the database or persist any changes and is intended to provide a preview of the parsed output.
	/// </summary>
	/// <param name="artistField">The string containing the artist information to split. Multiple artist names are usually delimited by a specific separator, such as a comma or ampersand.</param>
	/// <returns>
	/// A list of individual artist names extracted from the input artist field.
	/// </returns>
	public List<string> PreviewSplit(string artistField)
	{
		return SplitArtists(artistField).ToList();
	}

	/// <summary>
	/// Rebuilds the Full-Text Search (FTS) indexes for the Songs and Artists tables in the database.
	/// This method ensures that the FTS indexes are up-to-date by performing the following operations:
	/// <br/>
	/// - Deletes existing entries from the SongFTS table to clear previous index data.
	/// <br/>
	/// - Deletes existing entries from the ArtistFTS table to clear previous index data.
	/// <br/>
	/// - Initiates a rebuild of the SongFTS index by inserting a special rebuild command entry.
	/// <br/>
	/// - Initiates a rebuild of the ArtistFTS index by inserting a special rebuild command entry.
	/// <br/>
	/// Errors during individual delete operations are caught and ignored to prevent interruption of the rebuild process.
	/// </summary>
	/// <returns>A task representing the asynchronous operation of rebuilding the FTS indexes.</returns>
	public async Task RebuildFts()
	{
		try
		{
			await _database.ExecuteAsync("DELETE FROM SongFTS");
		}
		catch (Exception)
		{
			//ignored
		}
		try
		{
			await _database.ExecuteAsync("DELETE FROM ArtistFTS");
		}
		catch (Exception)
		{
			//ignored
		}
		await _database.ExecuteAsync("INSERT INTO SongFTS(SongFTS) VALUES('rebuild')");
		await _database.ExecuteAsync("INSERT INTO ArtistFTS(ArtistFTS) VALUES('rebuild')");
	}

	/// <summary>
	/// Retrieves the name of every artist stored in the `Artists` table, ordered by name.
	/// </summary>
	/// <returns>A task that represents the asynchronous operation. The task result contains the artist names.</returns>
	public async Task<List<string>> GetAllArtists()
	{
		var artists = await _database.QueryAsync<Artist>("SELECT Name FROM Artists ORDER BY Name ASC");
		return artists.Select(x => x.Name).ToList();
	}

	/// <summary>
	/// Retrieves the distinct album names stored in the `Songs` table, ordered by name.
	/// </summary>
	/// <returns>A task that represents the asynchronous operation. The task result contains the album names.</returns>
	public async Task<List<string>> GetAllAlbums()
	{
		var albums = await _database.QueryAsync<Song>("SELECT DISTINCT Album FROM Songs WHERE Album IS NOT NULL AND Album != '' ORDER BY Album ASC");
		return albums.Select(x => x.Album).ToList();
	}

	/// <summary>
	/// Retrieves the distinct genre names stored in the `Songs` table, leaving out the unknown ones, ordered by name.
	/// </summary>
	/// <returns>A task that represents the asynchronous operation. The task result contains the genre names.</returns>
	public async Task<List<string>> GetAllGenres()
	{
		var genres = await _database.QueryAsync<Song>("SELECT DISTINCT Genre FROM Songs WHERE Genre IS NOT NULL AND Genre != '' AND Genre != 'Unknown' AND Genre != 'Unknown Genre' ORDER BY Genre ASC");
		return genres.Select(x => x.Genre).ToList();
	}

	/// <summary>
	/// Inserts or updates the scan metadata snapshot of the given files in the `FileScanMeta` table, in one transaction.
	/// </summary>
	/// <param name="metas">The metadata rows to write. The call does nothing when the list is null or empty.</param>
	/// <returns>A task that represents the asynchronous operation of writing the metadata.</returns>
	private static void UpsertFileScanMetaCore(SQLiteConnection conn, FileScanMeta meta)
	{
		conn.Execute(@"INSERT INTO FileScanMeta (Path, LastModifiedUtc, CreationTimeUtc, FileSizeBytes, LastScannedUtc)
					   VALUES (?, ?, ?, ?, ?)
					   ON CONFLICT(Path) DO UPDATE SET
					   LastModifiedUtc = excluded.LastModifiedUtc,
					   CreationTimeUtc = excluded.CreationTimeUtc,
					   FileSizeBytes = excluded.FileSizeBytes,
					   LastScannedUtc = excluded.LastScannedUtc;",
					   meta.Path, meta.LastModifiedUtc, meta.CreationTimeUtc, meta.FileSizeBytes, meta.LastScannedUtc);
	}

	public async Task UpdateFileScanMeta(List<FileScanMeta> metas)
	{
		if (metas == null || metas.Count == 0) return;

		await _database.RunInTransactionAsync(conn =>
		{
			foreach (var meta in metas)
				UpsertFileScanMetaCore(conn, meta);
		});
	}

	/// <summary>
	/// Retrieves the scan metadata snapshot stored for a single file path.
	/// </summary>
	/// <param name="path">The full path of the file to look up.</param>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result contains the matching
	/// <see cref="FileScanMeta"/>, or null when the path is not tracked or the query fails.
	/// </returns>
	public async Task<FileScanMeta?> GetFileScanMeta(string path)
	{
		try
		{
			var result = await _database.QueryAsync<FileScanMeta>("SELECT Path, LastModifiedUtc, CreationTimeUtc, FileSizeBytes, LastScannedUtc FROM FileScanMeta WHERE Path = ?", path);
			return result.Count > 0 ? result[0] : null;
		}
		catch (Exception)
		{
			return null;
		}
	}

	/// <summary>
	/// Retrieves the scan metadata snapshot of every tracked file.
	/// </summary>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result contains the
	/// <see cref="FileScanMeta"/> rows, or an empty list when the query fails.
	/// </returns>
	public async Task<List<FileScanMeta>> GetAllFileScanMeta()
	{
		try
		{
			return await _database.QueryAsync<FileScanMeta>("SELECT Path, LastModifiedUtc, CreationTimeUtc, FileSizeBytes, LastScannedUtc FROM FileScanMeta");
		}
		catch (Exception)
		{
			return [];
		}
	}

	/// <summary>
	/// Removes every scan metadata row, so the next pass treats the library as never scanned.
	/// </summary>
	/// <returns>A task that represents the asynchronous operation of clearing the table.</returns>
	public async Task WipeFileScanMeta()
	{
		await _database.ExecuteAsync("DELETE FROM FileScanMeta");
	}

	/// <summary>
	/// Repoints a song row and its scan metadata to a new path, and moves the playlist, artist, queue and pending
	/// tag write references with them, so the entry keeps its play history and memberships.
	/// </summary>
	/// <param name="oldPath">The path the song is currently stored under.</param>
	/// <param name="newPath">The path the file now lives at.</param>
	/// <returns>A task that represents the asynchronous operation of the rename.</returns>
	/// <remarks>
	/// Foreign key enforcement is deferred until the transaction commits, because the child rows keep pointing at
	/// the old path until <see cref="MoveSongLinks"/> has run.
	/// </remarks>
	public async Task RenameSongPath(string oldPath, string newPath)
	{
		if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath) || oldPath == newPath)
			return;

		await _database.RunInTransactionAsync(conn =>
		{
			// The child rows (FileScanMeta, SongArtists, PlaylistSongs, QueuedPlayingList, PendingTagWrites)
			// reference Songs(Path) with ON DELETE CASCADE but no ON UPDATE, and foreign keys are enforced
			// immediately. Updating the parent key first would orphan them and fail the whole transaction,
			// so enforcement is deferred until COMMIT, where the state is consistent again.
			conn.Execute("PRAGMA defer_foreign_keys = ON");

			conn.Execute("UPDATE Songs SET Path = ? WHERE Path = ?", newPath, oldPath);
			conn.Execute("UPDATE FileScanMeta SET Path = ? WHERE Path = ?", newPath, oldPath);

			MoveSongLinks(conn, oldPath, newPath);
		});

		await RebuildFts();
	}

	/// <summary>
	/// Moves every child reference of a song to its new path. Expects foreign key enforcement to be
	/// deferred for the current transaction (see <see cref="RenameSongPath"/>).
	/// </summary>
	/// <remarks>
	/// The <c>UPDATE OR IGNORE</c> plus <c>DELETE</c> of the leftovers covers rows that already exist for
	/// the new path (PlaylistSongs and SongArtists have composite primary keys), where the new path's row
	/// wins. Removing the leftovers is also what keeps the transaction free of orphaned child rows.
	/// </remarks>
	private static void MoveSongLinks(SQLiteConnection conn, string oldPath, string newPath)
	{
		conn.Execute("UPDATE OR IGNORE PlaylistSongs SET SongPath = ? WHERE SongPath = ?", newPath, oldPath);
		conn.Execute("DELETE FROM PlaylistSongs WHERE SongPath = ?", oldPath);
		conn.Execute("UPDATE OR IGNORE SongArtists SET SongPath = ? WHERE SongPath = ?", newPath, oldPath);
		conn.Execute("DELETE FROM SongArtists WHERE SongPath = ?", oldPath);
		conn.Execute("UPDATE OR IGNORE QueuedPlayingList SET Path = ? WHERE Path = ?", newPath, oldPath);
		conn.Execute("DELETE FROM QueuedPlayingList WHERE Path = ?", oldPath);
		conn.Execute("UPDATE OR IGNORE PendingTagWrites SET Path = ? WHERE Path = ?", newPath, oldPath);
		conn.Execute("DELETE FROM PendingTagWrites WHERE Path = ?", oldPath);
		conn.Execute(@"INSERT INTO SongActivity (SongPath, YearMonth, PlayCount, SkipCount, DirectPickCount, ReplayCount, ListenSeconds)
					   SELECT ?, YearMonth, PlayCount, SkipCount, DirectPickCount, ReplayCount, ListenSeconds
					   FROM SongActivity
					   WHERE SongPath = ?
					   ON CONFLICT(SongPath, YearMonth) DO UPDATE SET
					   PlayCount = PlayCount + excluded.PlayCount,
					   SkipCount = SkipCount + excluded.SkipCount,
					   DirectPickCount = DirectPickCount + excluded.DirectPickCount,
					   ReplayCount = ReplayCount + excluded.ReplayCount,
					   ListenSeconds = ListenSeconds + excluded.ListenSeconds", newPath, oldPath);
		conn.Execute("DELETE FROM SongActivity WHERE SongPath = ?", oldPath);
	}

	/// <summary>
	/// Copies the playback bookkeeping (play count, last played and date added) of a song onto an already
	/// tracked path and moves the playlist/artist/queue references with it, then removes the old entry.
	/// </summary>
	/// <remarks>
	/// Used when a move between folders or libraries was observed as a delete plus a create instead of a
	/// single rename, so the new entry keeps its play count, dates and playlist membership.
	/// </remarks>
	public async Task TransferSongData(string oldPath, string newPath)
	{
		if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath) || oldPath == newPath)
			return;

		await _database.RunInTransactionAsync(conn =>
		{
			conn.Execute("PRAGMA defer_foreign_keys = ON");

			var oldSong = conn.Query<Song>("SELECT PlayCount, DateLastPlayed, DateAdded FROM Songs WHERE Path = ? LIMIT 1", oldPath).FirstOrDefault();
			var newSong = conn.Query<Song>("SELECT PlayCount, DateLastPlayed, DateAdded FROM Songs WHERE Path = ? LIMIT 1", newPath).FirstOrDefault();

			if (oldSong is not null && newSong is not null)
			{
				int mergedPlayCount = newSong.PlayCount + oldSong.PlayCount;
				DateTime? mergedLastPlayed = PickLaterLocalDateTime(newSong.DateLastPlayed, oldSong.DateLastPlayed);

				conn.Execute(@"UPDATE Songs SET
								   PlayCount = ?,
								   DateLastPlayed = ?,
								   DateAdded = ?
							   WHERE Path = ?",
					mergedPlayCount,
					mergedLastPlayed,
					oldSong.DateAdded,
					newPath);
			}

			MoveSongLinks(conn, oldPath, newPath);

			conn.Execute("DELETE FROM Songs WHERE Path = ?", oldPath);
			conn.Execute("DELETE FROM FileScanMeta WHERE Path = ?", oldPath);
		});
	}

	/// <summary>
	/// Checks whether a song with the same title, artists and album is already stored in the database, which the
	/// duplicate filter uses before a track is added.
	/// </summary>
	/// <param name="title">The title to match.</param>
	/// <param name="artist">The artist to match.</param>
	/// <param name="album">The album to match.</param>
	/// <param name="excludePath">A path that is left out of the comparison, so a tracked file can check for
	/// duplicates of itself. Optional.</param>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result is <see langword="true"/> when a
	/// matching row exists, and <see langword="false"/> otherwise or when the query fails.
	/// </returns>
	public async Task<bool> SongMetadataExists(string title, string artist, string album, string? excludePath = null)
	{
		try
		{
			if (excludePath != null)
				return await _database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Songs WHERE Title = ? AND Artists = ? AND Album = ? AND Path != ?", title, artist, album, excludePath) > 0;

			return await _database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Songs WHERE Title = ? AND Artists = ? AND Album = ?", title, artist, album) > 0;
		}
		catch (Exception)
		{
			return false;
		}
	}

	/// <summary>
	/// Removes the scan metadata rows of the given paths, in one transaction.
	/// </summary>
	/// <param name="paths">The paths to forget. The call does nothing when the list is null or empty.</param>
	/// <returns>A task that represents the asynchronous operation of deleting the rows.</returns>
	public async Task DeleteFileScanMeta(List<string> paths)
	{
		if (paths == null || paths.Count == 0) return;

		await _database.RunInTransactionAsync(conn =>
		{
			foreach (var path in paths)
				conn.Execute("DELETE FROM FileScanMeta WHERE Path = ?", path);
		});
	}

	/// <summary>
	/// Removes the given songs together with their rows in the search index, and prunes the artists that are left
	/// without songs.
	/// </summary>
	/// <param name="paths">The paths of the songs to delete. The call does nothing when the list is null or empty.</param>
	/// <returns>A task that represents the asynchronous operation of deleting the songs.</returns>
	public async Task DeleteSongsFromDB(List<string> paths)
	{
		if (paths == null || paths.Count == 0) return;

		await _database.RunInTransactionAsync(conn =>
		{
			foreach (var path in paths)
			{
				conn.Execute("DELETE FROM Songs WHERE Path = ?", path);
				conn.Execute("DELETE FROM QueuedPlayingList WHERE Path = ? AND IsExternal = 0", path);
			}
		});

		await PruneUnusedArtists();

		try
		{
			await _database.RunInTransactionAsync(conn =>
			{
				foreach (var path in paths)
					conn.Execute("DELETE FROM SongFTS WHERE Path = ?", path);
			});
		}
		catch (Exception)
		{
			//ignored
		}
	}

	// NOTE: Below are some helper methods for advanced search functionality

	/// <summary>
	/// Parses the user-provided search input into groups of terms for advanced search functionality.
	/// The input is split into <b>OR</b> groups using the <b>';'</b> delimiter, and within each group, <b>AND</b> terms are identified using the <b>'+'</b> delimiter.
	/// This allows complex search queries to be processed for further operations, such as database lookups.
	/// </summary>
	/// <param name="input">
	/// The raw search string provided by the user. Delimiters (';' and '+') are used to define OR and AND groupings in the query.
	/// </param>
	/// <returns>
	/// A list of OR groups, where each group is a list of AND terms. Each inner list represents terms that must all match within an OR grouping.
	/// </returns>
	private static List<List<string>> ParseSearchInput(string input)
	{
		var groups = new List<List<string>>();
		foreach (var orPart in input.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
		{
			var andTerms = orPart.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
								 .Where(t => !string.IsNullOrWhiteSpace(t))
								 .ToList();
			if (andTerms.Count > 0) groups.Add(andTerms);
		}
		return groups;
	}

	/// <summary>
	/// Escapes a string for use in a Full-Text Search (FTS) query by processing special characters.
	/// Specifically, doubles any embedded quotes in the input string to maintain correct FTS query syntax
	/// while ensuring proper handling of word boundaries as defined by the Unicode61 tokenizer.
	/// </summary>
	/// <param name="s">The input string to be escaped for use in an FTS context. This string may contain special characters requiring escaping.</param>
	/// <returns>An escaped string suitable for FTS queries. If the input string is null or contains only whitespace, an empty string is returned.</returns>
	private static string EscapeFts(string s)
	{
		if (string.IsNullOrWhiteSpace(s))
			return string.Empty;

		var escaped = s.Replace("\"", "\"\"");
		return $"\"{escaped}\"";
	}

	/// <summary>
	/// Constructs a full-text search (FTS) query by processing a list of search terms
	/// and appending a wildcard '*' to each term. The terms are then combined
	/// with an "AND" logical operator, creating a query that matches all given terms.
	/// </summary>
	/// <param name="terms">A list of terms to be included in the query. These terms are first escaped and then appended with wildcards.</param>
	/// <returns>
	/// A string representing the constructed FTS query. If there is only one term, the resulting query
	/// consists of that term with the wildcard. If there are multiple terms, they are joined with "AND".
	/// </returns>
	public static string BuildAndPrefix(List<string> terms)
	{
		var escaped = terms.Select(t => $"{EscapeFts(t)}*").ToList();
		return escaped.Count == 1 ? escaped[0] : string.Join(" AND ", escaped);
	}

	/// <summary>
	/// Constructs a column-specific match query for a group of search terms, tailored to the specified search scope.
	/// This method generates a Full-Text Search (FTS) match string intended for use in querying a database for songs.
	/// Depending on the search scope, the generated match string targets specific columns (e.g., title, artist, album)
	/// or performs a broader search across multiple fields.
	/// </summary>
	/// <param name="andTerms">A list of terms to be combined with an AND logic. These terms are matched within a column or across columns based on the scope.</param>
	/// <param name="scope">The search scope determining which database columns are matched. Possible values include Title, Artist, Album, or All.</param>
	/// <param name="isAndQuery">Whether this group holds more than one term, so every term has to match in at
	/// least one column. Defaults to false, which combines the terms into a single prefix expression limited by
	/// <paramref name="scope"/>.</param>
	/// <returns>A string representing the match query formatted according to the specified scope and terms. For example, a scope of Title will return a match string targeting only the title column, while a scope of All matches across multiple columns.</returns>
	private static string BuildSongFtsMatchForGroup(List<string> andTerms, SearchScope scope, bool isAndQuery = false)
	{
		if (isAndQuery)
		{
			var perTerm = andTerms.Select(t =>
			{
				var e = $"{EscapeFts(t)}*";
				return $"title:({e}) OR album:({e}) OR artists:({e}) OR genre:({e}) OR year:({e})";
			});
			return string.Join(" AND ", perTerm.Select(expr => $"({expr})"));
		}

		var andExpr = BuildAndPrefix(andTerms);
		return scope switch
		{
			SearchScope.Title => $"title:({andExpr})",
			SearchScope.Artist => $"artists:({andExpr})",
			SearchScope.Album => $"album:({andExpr})",
			_ => $"title:({andExpr}) OR album:({andExpr}) OR artists:({andExpr}) OR genre:({andExpr}) OR year:({andExpr})"
		};
	}

	/// <summary>
	/// Constructs an artist-specific full-text search (FTS) query for a group of terms.
	/// This method generates a search expression targeting the "name" field in the database by combining the given terms
	/// with logical operators and applying FTS-specific formatting. If there is only one term, it is suffixed with '*'
	/// to allow prefix matching. If multiple terms are provided, they are combined as a logical conjunction within parentheses.
	/// </summary>
	/// <param name="andTerms">A list of search terms to be combined in the FTS query for the artist match.</param>
	/// <returns>A formatted string representing an FTS query for matching artist names.</returns>
	private static string BuildArtistFtsMatchForGroup(List<string> andTerms)
	{
		var tokens = andTerms
			.SelectMany(t => t.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			.Where(t => !string.IsNullOrWhiteSpace(t))
			.Select(t => $"{EscapeFts(t)}*")
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();

		var expr = tokens.Count == 1 ? tokens[0] : string.Join(" AND ", tokens);
		return $"name:({expr})";
	}


	/// <summary>
	/// Detects and returns the primary search category based on the search query structure and scope.
	/// <br/>
	/// The method analyzes the search pattern using several heuristic rules:
	/// <br/>
	/// 1. Honors explicitly provided search scope if specified (not 'All')
	/// <br/>
	/// 2. Defaults to Title category for queries with multiple AND terms, unless matching the year pattern
	/// <br/>
	/// 3. For single terms, tries to match common patterns:
	/// <br/>
	/// - Year pattern (4 digits)
	/// <br/>
	/// - Artist name existence
	/// <br/>
	/// - Album title existence
	/// <br/>
	/// - Song title existence
	/// <br/>
	/// 4. Falls back to 'All' category if no specific matches found
	/// </summary>
	/// <param name="groups">The parsed search query organized as groups of terms</param>
	/// <param name="scope">The search scope preference provided by the user</param>
	/// <returns>The detected primary <see cref="SearchCategory"/> for organizing results</returns>
	private async Task<SearchCategory> DetectPrimaryCategory(List<List<string>> groups, SearchScope scope)
	{
		if (scope != SearchScope.All)
		{
			return scope switch
			{
				SearchScope.Artist => SearchCategory.Artist,
				SearchScope.Album => SearchCategory.Album,
				SearchScope.Title => SearchCategory.Title,
				_ => SearchCategory.All
			};
		}

		if (groups.Any(g => g.Count >= 2))
		{
			bool isSingleYear =
				groups.Count == 1 &&
				groups[0].Count == 1 &&
				FourDigitYearRegex().IsMatch(groups[0][0].Trim());

			if (!isSingleYear)
				return SearchCategory.Title;
		}

		var first = groups.FirstOrDefault()?.FirstOrDefault();
		if (string.IsNullOrWhiteSpace(first)) return SearchCategory.All;

		var term = first.Trim();
		if (FourDigitYearRegex().IsMatch(term)) return SearchCategory.Year;

		var artistHits = await _database.ExecuteScalarAsync<int>(
			"SELECT COUNT(*) FROM ArtistFTS WHERE ArtistFTS MATCH ? LIMIT 1", $"name:({EscapeFts(term)}*)");
		if (artistHits > 0) return SearchCategory.Artist;

		var albumHits = await _database.ExecuteScalarAsync<int>(
			"SELECT COUNT(*) FROM SongFTS WHERE SongFTS MATCH ? LIMIT 1", $"album:({EscapeFts(term)}*)");
		if (albumHits > 0) return SearchCategory.Album;

		var titleHits = await _database.ExecuteScalarAsync<int>(
			"SELECT COUNT(*) FROM SongFTS WHERE SongFTS MATCH ? LIMIT 1", $"title:({EscapeFts(term)}*)");
		if (titleHits > 0) return SearchCategory.Title;

		return SearchCategory.All;
	}

	/// <summary>
	/// Checks if all provided artist terms exist in the database.
	/// The function queries the ArtistFTS table to determine if each term has a match.
	/// </summary>
	/// <param name="terms">A collection of terms to verify against the ArtistFTS table. Each term should be non-empty and trimmed.</param>
	/// <returns>A task that represents the asynchronous operation. The task result is <c>true</c> if all terms are found in the database, otherwise <c>false</c>.</returns>
	private async Task<bool> AreAllArtistTerms(IEnumerable<string> terms)
	{
		foreach (var t in terms)
		{
			if (string.IsNullOrWhiteSpace(t)) return false;
			var hits = await _database.ExecuteScalarAsync<int>(
				"SELECT COUNT(*) FROM ArtistFTS WHERE ArtistFTS MATCH ? LIMIT 1", $"name:({EscapeFts(t.Trim())}*)");
			if (hits == 0) return false;
		}
		return true;
	}

	/// <summary>
	/// Extracts unique 4-digit numeric tokens from a given collection of strings.
	/// This method identifies and returns all distinct year-like tokens (e.g., "2011") that consist of exactly four digits.
	/// Tokens are filtered, trimmed of surrounding whitespace, and compared case-insensitively to ensure uniqueness.
	/// </summary>
	/// <param name="terms">A collection of strings to parse and extract year-like tokens.</param>
	/// <returns>A list of unique 4-digit tokens extracted from the input collection.</returns>
	private static List<string> ExtractYearTokens(IEnumerable<string> terms)
	{
		return terms
			.Select(t => t.Trim())
			.Where(t => FourDigitYearRegex().IsMatch(t))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();
	}

	/// <summary>
	/// Represents a database row containing an artist's name in the Tunetastic application.
	/// This class is used for querying and retrieving artist-related data from the database.
	/// </summary>
	private sealed class ArtistNameRow
	{
		/// <summary>
		/// The artist name read from the `Artists` table.
		/// </summary>
		public string? Name { get; set; }
	}

	/// <summary>
	/// Represents a database row mapping for album names used within the Tunetastic application.
	/// This class serves as a lightweight data structure for querying and processing album information
	/// from the database, specifically in scenarios involving album search operations.
	/// </summary>
	private sealed class AlbumNameRow
	{
		/// <summary>
		/// The album name read from the `Songs` table.
		/// </summary>
		public string? Album { get; set; }
	}

	/// <summary>
	/// Defines the various categories used for organizing and prioritizing search results
	/// in the Tunetastic application.
	/// </summary>
	/// <remarks>
	/// This enumeration represents the primary classifications to filter or group music searches.
	/// Categories include titles, artists, albums, genres, years, or encompassing all available data.
	/// It aids in structuring search algorithms and refining results for user queries.
	/// </remarks>
	private enum SearchCategory
	{
		All,
		Title,
		Artist,
		Album,
		Genre,
		Year
	}

	/// <summary>
	/// Performs an asynchronous search operation across songs, artists, and albums in the database based on user input.
	/// This comprehensive search method employs sophisticated categorization, prioritization, and filtering mechanisms to deliver relevant results.
	/// <br/><br/>
	/// Key Features:
	/// <br/>
	/// - Supports single and multi-term queries with AND/OR logic using '+' and ';' delimiters<br/>
	/// - Detects and prioritizes primary search categories (Title, Artist, Album, Year)<br/>
	/// - Handles special cases like artist conjunction searches and year-only queries<br/>
	/// - Uses full-text search (FTS) for efficient text matching<br/>
	/// - Enforces search scopes for targeted results<br/>
	/// - Implements fallback logic when primary category yields no results<br/>
	/// <br/>
	/// Implementation Details:
	/// <br/>
	/// 1. Input Validation and Parsing<br/>
	/// 2. Primary Category Detection<br/>
	/// 3. Artist Conjunction Handling<br/>
	/// 4. Full-Text Search (FTS) for Songs<br/>
	/// 5. Artist Name Matching<br/>
	/// 6. Album Search and Hydration<br/>
	/// 7. Year-Only Override Logic<br/>
	/// 8. Scope Enforcement<br/>
	/// 9. Primary Category Fallbacks<br/>
	/// 10. Results Ordering and Assembly<br/>
	/// </summary>
	/// <param name="input">The search query string. Supports AND/OR logic using '+' and ';' delimiters.</param>
	/// <param name="scope">The search scope to limit results to specific categories (All, Title, Artist, Album).</param>
	/// <param name="limitPerCategory">Maximum number of results to return per category.</param>
	/// <returns>A SearchResults object containing matched songs, artists, and albums, along with primary category information.</returns>
	public async Task<SearchResults> Search(string input, SearchScope scope = SearchScope.All, int limitPerCategory = 5)
	{
		var results = new SearchResults();
		if (string.IsNullOrWhiteSpace(input)) return results;

		var groups = ParseSearchInput(input);
		if (groups.Count == 0) return results;

		bool preferArtistConjunction = false;
		List<string> artistAndTerms = new();
		if (groups.Count == 1 && groups[0].Count >= 2)
		{
			var terms = groups[0].Select(s => s.Trim()).Where(s => !string.IsNullOrEmpty(s)).ToList();
			if (await AreAllArtistTerms(terms))
			{
				preferArtistConjunction = true;
				artistAndTerms = terms;
			}
		}

		var primary = await DetectPrimaryCategory(groups, scope);
		results.PrimaryCategory = primary.ToString();

		var songGroupMatches = groups.Select(g => BuildSongFtsMatchForGroup(g, scope, isAndQuery: g.Count > 1)).ToList();
		var artistGroupMatches = groups.Select(BuildArtistFtsMatchForGroup).ToList();
		var groupYears = groups.Select(g => ExtractYearTokens(g)).ToList();

		bool filledTitlesViaArtistConjunction = false;
		if (preferArtistConjunction)
		{
			var songs = await GetSongsByArtists(artistAndTerms, orderBy: SongProperty.Title, ascending: true, matchAll: true);
			if (songs.Count > 0)
			{
				results.Titles = songs.Take(limitPerCategory).ToList();
				results.PrimaryCategory = "Title";
				filledTitlesViaArtistConjunction = true;
			}
		}

		if (!filledTitlesViaArtistConjunction &&
			(scope == SearchScope.All || scope == SearchScope.Title || scope == SearchScope.Album || scope == SearchScope.Artist))
		{
			var songSubs = new List<string>();
			var songArgs = new List<object>();

			for (int i = 0; i < songGroupMatches.Count; i++)
			{
				var match = songGroupMatches[i];
				var years = groupYears[i];
				var yearClause = years.Count > 0
					? $" AND S.Year IN ({string.Join(", ", Enumerable.Repeat("?", years.Count))})"
					: string.Empty;

				songSubs.Add(@"SELECT S.*, bm25(SongFTS) AS Score
							   FROM SongFTS
							   JOIN Songs S ON S.Path = SongFTS.Path
							   WHERE SongFTS MATCH ?" + yearClause);

				songArgs.Add(match);
				if (years.Count > 0)
					songArgs.AddRange(years);
			}

			if (songSubs.Count > 0)
			{
				var songSql = $@"WITH matches AS MATERIALIZED (
								 {string.Join("\nUNION ALL\n", songSubs)})
								 SELECT Path, Title, Artists, Album, Genre, Year, PlayCount, Cover, Duration, DateAdded, DateLastPlayed, Extension, PlayerType
								 FROM matches
								 GROUP BY Path
								 ORDER BY MIN(Score) ASC
								 LIMIT {limitPerCategory}";

				results.Titles = await _database.QueryAsync<Song>(songSql, songArgs.ToArray());
			}
		}

		if (scope == SearchScope.All || scope == SearchScope.Artist)
		{
			var artistSubs = new List<string>();
			var artistArgs = new List<object>();
			foreach (var m in artistGroupMatches)
			{
				artistSubs.Add(@"SELECT Name, bm25(ArtistFTS) AS Score
								 FROM ArtistFTS
								 WHERE ArtistFTS MATCH ?");
				artistArgs.Add(m);
			}

			if (artistSubs.Count > 0)
			{
				var artistSql = $@"WITH matches(Name, Score) AS MATERIALIZED (
								   {string.Join("\nUNION ALL\n", artistSubs)})
								   SELECT Name
								   FROM matches
								   GROUP BY Name
								   ORDER BY MIN(Score) ASC
								   LIMIT {limitPerCategory}";

				var rows = await _database.QueryAsync<ArtistNameRow>(artistSql, artistArgs.ToArray());
				results.Artists = rows.Select(r => r.Name).ToList()!;
			}
		}

		if (scope == SearchScope.All || scope == SearchScope.Album)
		{
			var albumSubs = new List<string>();
			var albumArgs = new List<object>();

			for (int i = 0; i < songGroupMatches.Count; i++)
			{
				var match = songGroupMatches[i];
				var years = groupYears[i];
				var yearClause = years.Count > 0
					? $" AND S.Year IN ({string.Join(", ", Enumerable.Repeat("?", years.Count))})"
					: string.Empty;

				albumSubs.Add(@"SELECT SongFTS.Album AS Album, bm25(SongFTS) AS Score
								FROM SongFTS
								JOIN Songs S ON S.Path = SongFTS.Path
								WHERE SongFTS MATCH ?
								AND TRIM(SongFTS.Album) != ''" + yearClause);

				albumArgs.Add(match);
				if (years.Count > 0)
					albumArgs.AddRange(years);
			}

			if (albumSubs.Count > 0)
			{
				var albumSql = $@"WITH matches(Album, Score) AS MATERIALIZED (
								  {string.Join("\nUNION ALL\n", albumSubs)})
								  SELECT Album
								  FROM matches
								  WHERE TRIM(Album) != ''
								  GROUP BY Album
								  ORDER BY MIN(Score) ASC
								  LIMIT {limitPerCategory}";

				var rows = await _database.QueryAsync<AlbumNameRow>(albumSql, albumArgs.ToArray());
				var albumNames = rows
					.Select(r => r.Album)
					.Where(a => !string.IsNullOrWhiteSpace(a))
					.Distinct(StringComparer.OrdinalIgnoreCase)
					.ToList();

				if (albumNames.Count > 0)
				{
					var values = string.Join(", ", albumNames.Select((n, i) => $"(?, {i})"));
					var rankArgs = albumNames.Cast<object>().ToList();

					var hydrateSql = $@"WITH ranks(Name, Ord) AS (VALUES {values})
										SELECT
										CASE WHEN TRIM(S.Album) = 'Unknown Album' THEN 'Unknown' ELSE S.Album END AS Album,
										S.Album AS AlbumKey,
										COUNT(*) AS Count,
										SUM(S.Duration) AS TotalDuration,
										COALESCE(NULLIF(MAX(CASE WHEN S.Cover NOT LIKE '%{Constants.DefaultCoverFileName}' THEN S.Cover END), ''), MAX(S.Cover), '') AS Cover
										FROM Songs S
										JOIN ranks R ON R.Name = S.Album
										GROUP BY S.Album
										ORDER BY MIN(R.Ord) ASC
										LIMIT {limitPerCategory}";

					results.Albums = await _database.QueryAsync<AlbumModel>(hydrateSql, rankArgs.ToArray());
				}
			}
		}

		var singleYear = groups.Count == 1 && groups[0].Count == 1 && FourDigitYearRegex().IsMatch(groups[0][0]);
		if (singleYear)
		{
			var y = groups[0][0].Trim();

			results.Titles = await _database.QueryAsync<Song>("SELECT * FROM Songs WHERE Year = ? ORDER BY Title COLLATE NOCASE ASC LIMIT ?", y, limitPerCategory);

			results.Albums = await _database.QueryAsync<AlbumModel>($@"SELECT Album, COUNT(*) AS Count, SUM(Duration) AS TotalDuration,
																	  COALESCE(NULLIF(MAX(CASE WHEN Cover NOT LIKE '%{Constants.DefaultCoverFileName}' THEN Cover END), ''), MAX(Cover), '') AS Cover
																	  FROM Songs
																	  WHERE Year = ? AND TRIM(Album) != ''
																	  GROUP BY Album
																	  ORDER BY Album COLLATE NOCASE ASC
																	  LIMIT ?", y, limitPerCategory);

			results.PrimaryCategory = SearchCategory.Year.ToString();
		}

		if (scope == SearchScope.Title)
		{
			results.Artists.Clear();
			results.Albums.Clear();
			results.PrimaryCategory = SearchCategory.Title.ToString();
		}
		else if (scope == SearchScope.Artist)
		{
			results.Titles.Clear();
			results.Albums.Clear();
			results.PrimaryCategory = SearchCategory.Artist.ToString();
		}
		else if (scope == SearchScope.Album)
		{
			results.Titles.Clear();
			results.Artists.Clear();
			results.PrimaryCategory = SearchCategory.Album.ToString();
		}

		if (results.PrimaryCategory == SearchCategory.Artist.ToString() && results.Artists.Count == 0)
		{
			if (results.Titles.Count > 0) results.PrimaryCategory = SearchCategory.Title.ToString();
			else if (results.Albums.Count > 0) results.PrimaryCategory = SearchCategory.Album.ToString();
			else results.PrimaryCategory = SearchCategory.All.ToString();
		}
		else if (results.PrimaryCategory == SearchCategory.Album.ToString() && results.Albums.Count == 0)
		{
			if (results.Titles.Count > 0) results.PrimaryCategory = SearchCategory.Title.ToString();
			else if (results.Artists.Count > 0) results.PrimaryCategory = SearchCategory.Artist.ToString();
			else results.PrimaryCategory = SearchCategory.All.ToString();
		}
		else if (results.PrimaryCategory == SearchCategory.Title.ToString() && results.Titles.Count == 0)
		{
			if (results.Albums.Count > 0) results.PrimaryCategory = SearchCategory.Album.ToString();
			else if (results.Artists.Count > 0) results.PrimaryCategory = SearchCategory.Artist.ToString();
			else results.PrimaryCategory = SearchCategory.All.ToString();
		}

		results.Items = BuildOrderedItems(results);
		return results;
	}

	/// <summary>
	/// Builds an ordered list of search items based on the provided search results and primary category.
	/// </summary>
	/// <param name="results">
	/// The search results containing titles, artists and albums to be ordered. Contains a PrimaryCategory
	/// property that determines the ordering of items.
	/// </param>
	/// <returns>
	/// A list of SearchItems containing the search results ordered based on the primary category:
	/// <br/>
	/// - For "Title" category: Titles first, followed by Artists then Albums
	/// <br/>
	/// - For "Artist" category: Artists first, followed by Titles then Albums
	/// <br/>
	/// - For "Album" category: Albums first, followed by Titles then Artists
	/// <br/>
	/// - For "All/Unknown": Natural ordering of Titles, Artists then Albums is maintained
	/// </returns>
	private List<SearchItem> BuildOrderedItems(SearchResults results)
	{
		var items = new List<SearchItem>();

		void AddSongs(IEnumerable<Song>? src)
		{
			if (src == null) return;
			foreach (var s in src) items.Add(new SearchItem { Type = SearchItemType.Title, Title = s });
		}
		void AddArtists(IEnumerable<string>? src)
		{
			if (src == null) return;
			foreach (var a in src) items.Add(new SearchItem { Type = SearchItemType.Artist, Artist = a });
		}
		void AddAlbums(IEnumerable<AlbumModel>? src)
		{
			if (src == null) return;
			foreach (var a in src) items.Add(new SearchItem { Type = SearchItemType.Album, Album = a });
		}

		var primary = results?.PrimaryCategory?.Trim() ?? string.Empty;
		bool Is(string name) => primary.Equals(name, StringComparison.OrdinalIgnoreCase);

		if (Is("Title"))
		{
			AddSongs(results!.Titles);
			AddArtists(results.Artists);
			AddAlbums(results.Albums);
		}
		else if (Is("Artist"))
		{
			AddArtists(results!.Artists);
			AddSongs(results.Titles);
			AddAlbums(results.Albums);
		}
		else if (Is("Album"))
		{
			AddAlbums(results!.Albums);
			AddSongs(results.Titles);
			AddArtists(results.Artists);
		}
		else
		{
			// All/Unknown: keep your natural per-category ordering
			AddSongs(results!.Titles);
			AddArtists(results.Artists);
			AddAlbums(results.Albums);
		}

		return items;
	}

	#region Backup & Restore

	/// <summary>
	/// Queries lightweight playback statistics (<see cref="Song.Path"/>, <see cref="Song.PlayCount"/>,
	/// <see cref="Song.DateLastPlayed"/>) for all songs that have non-zero play count or a last-played timestamp.
	/// </summary>
	/// <summary>
	/// Retrieves all saved library entries for backup creation, propagating query failures.
	/// </summary>
	public Task<List<LibraryModel>> GetLibrariesForBackupAsync()
	{
		return _database.QueryAsync<LibraryModel>("SELECT Name, Path, Scanned FROM Library ORDER BY rowid ASC");
	}

	/// <summary>
	/// Reads <c>Songs</c> playback totals and <c>SongActivity</c> rows within a single transaction
	/// so backups always capture a consistent snapshot even during live playback writes.
	/// </summary>
	public async Task<(List<Song> Stats, Dictionary<string, ExtendedSongStatsSnapshot> ExtendedStats)> GetPlayHistorySnapshotForBackupAsync()
	{
		List<Song> stats = [];
		var extendedStats = new Dictionary<string, ExtendedSongStatsSnapshot>(StringComparer.OrdinalIgnoreCase);

		await _database.RunInTransactionAsync(conn =>
		{
			stats = conn.Query<Song>(
				@"SELECT Path, PlayCount, DateLastPlayed
				  FROM Songs
				  WHERE PlayCount > 0
				     OR DateLastPlayed IS NOT NULL
				     OR EXISTS (SELECT 1 FROM SongActivity WHERE SongPath = Songs.Path)");

			var rows = conn.Query<SongActivity>(
				@"SELECT SongPath, YearMonth, PlayCount, SkipCount, DirectPickCount, ReplayCount, ListenSeconds
				  FROM SongActivity
				  ORDER BY SongPath ASC, YearMonth ASC");

			foreach (var group in rows.GroupBy(r => r.SongPath, StringComparer.OrdinalIgnoreCase))
			{
				extendedStats[group.Key] = new ExtendedSongStatsSnapshot
				{
					MonthlyStats = group.Select(r => new MonthlySongStatBackupEntry
					{
						YearMonth = r.YearMonth,
						PlayCount = r.PlayCount,
						SkipCount = r.SkipCount,
						DirectPickCount = r.DirectPickCount,
						ReplayCount = r.ReplayCount,
						ListenSeconds = r.ListenSeconds
					}).ToList()
				};
			}
		});

		return (stats, extendedStats);
	}

	public async Task<List<Song>> GetPlaybackStatsForBackupAsync()
	{
		return await _database.QueryAsync<Song>(
			@"SELECT Path, PlayCount, DateLastPlayed
			  FROM Songs
			  WHERE PlayCount > 0
			     OR DateLastPlayed IS NOT NULL
			     OR EXISTS (SELECT 1 FROM SongActivity WHERE SongPath = Songs.Path)");
	}

	private sealed class PlaylistSongBackupRow
	{
		public int PlaylistId { get; set; }
		public string SongPath { get; set; } = string.Empty;
	}

	/// <summary>
	/// Retrieves all user-created playlists together with their ordered song paths.
	/// </summary>
	public async Task<List<(string Name, List<string> SongPaths)>> GetAllPlaylistsWithSongPathsAsync()
	{
		var playlists = await _database.QueryAsync<PlaylistName>("SELECT Id, Name FROM Playlists ORDER BY Id ASC");
		var links = await _database.QueryAsync<PlaylistSongBackupRow>(
			"SELECT PlaylistId, SongPath FROM PlaylistSongs ORDER BY PlaylistId ASC, Position ASC");

		var byId = links
			.GroupBy(l => l.PlaylistId)
			.ToDictionary(g => g.Key, g => g.Select(x => x.SongPath).ToList());

		var result = new List<(string Name, List<string> SongPaths)>(playlists.Count);
		foreach (var p in playlists)
		{
			result.Add((p.Name, byId.TryGetValue(p.Id, out var paths) ? paths : []));
		}
		return result;
	}

	/// <summary>
	/// Reads all <c>SongActivity</c> rows grouped by <c>SongPath</c> for backup export.
	/// </summary>
	public async Task<Dictionary<string, ExtendedSongStatsSnapshot>> GetExtendedPlaybackStatsForBackupAsync()
	{
		var rows = await _database.QueryAsync<SongActivity>(
			@"SELECT SongPath, YearMonth, PlayCount, SkipCount, DirectPickCount, ReplayCount, ListenSeconds
			  FROM SongActivity
			  ORDER BY SongPath ASC, YearMonth ASC");

		var result = new Dictionary<string, ExtendedSongStatsSnapshot>(StringComparer.OrdinalIgnoreCase);
		foreach (var group in rows.GroupBy(r => r.SongPath, StringComparer.OrdinalIgnoreCase))
		{
			result[group.Key] = new ExtendedSongStatsSnapshot
			{
				MonthlyStats = group.Select(r => new MonthlySongStatBackupEntry
				{
					YearMonth = r.YearMonth,
					PlayCount = r.PlayCount,
					SkipCount = r.SkipCount,
					DirectPickCount = r.DirectPickCount,
					ReplayCount = r.ReplayCount,
					ListenSeconds = r.ListenSeconds
				}).ToList()
			};
		}
		return result;
	}

	/// <summary>
	/// Restores library folder entries in <c>Replace</c> or <c>Merge</c> mode.
	/// </summary>
	public async Task RestoreLibrariesAsync(List<LibraryModel> libraries, RestoreConflictMode mode)
	{
		await _database.RunInTransactionAsync(conn =>
		{
			if (mode == RestoreConflictMode.Replace)
				conn.Execute("DELETE FROM Library");

			foreach (var lib in libraries)
			{
				if (string.IsNullOrWhiteSpace(lib.Path))
					continue;

				if (mode == RestoreConflictMode.Replace)
				{
					conn.Execute(
						@"INSERT INTO Library (Name, Path) VALUES (?, ?)
						  ON CONFLICT(Path) DO UPDATE SET Name = excluded.Name",
						lib.Name, lib.Path);
				}
				else
				{
					conn.Execute(
						"INSERT OR IGNORE INTO Library (Name, Path) VALUES (?, ?)",
						lib.Name, lib.Path);
				}
			}
		});
	}

	/// <summary>
	/// Restores enabled/disabled states for audio formats in the <c>MusicFormats</c> table.
	/// Unknown extensions from older/newer versions are ignored safely; newly added built-in formats keep their defaults.
	/// </summary>
	public async Task RestoreMusicFormatsAsync(IReadOnlyDictionary<string, bool> formatStates, RestoreConflictMode mode)
	{
		await _database.RunInTransactionAsync(conn =>
		{
			foreach (var kvp in formatStates)
			{
				if (string.IsNullOrWhiteSpace(kvp.Key))
					continue;

				var ext = kvp.Key.Trim();
				if (!ext.StartsWith('.'))
					ext = "." + ext;

				if (mode == RestoreConflictMode.Merge)
				{
					if (kvp.Value)
					{
						conn.Execute(
							"UPDATE MusicFormats SET Enabled = 1 WHERE Extension = ? COLLATE NOCASE",
							ext);
					}
				}
				else
				{
					conn.Execute(
						"UPDATE MusicFormats SET Enabled = ? WHERE Extension = ? COLLATE NOCASE",
						kvp.Value ? 1 : 0, ext);
				}
			}
		});
	}

	/// <summary>
	/// Validates the resulting active artist split regex set without modifying the database.
	/// </summary>
	public async Task ValidateArtistSplitRulesAsync(List<ArtistRuleBackupEntry> rules, RestoreConflictMode mode)
	{
		var existingSplitters = mode == RestoreConflictMode.Replace
			? await _database.QueryAsync<ArtistSplitRule>("SELECT Type, Pattern, IsRegex, Active, IsBuiltIn FROM ArtistSplitRules WHERE Type = 'Splitter' AND IsBuiltIn = 1")
			: await _database.QueryAsync<ArtistSplitRule>("SELECT Type, Pattern, IsRegex, Active, IsBuiltIn FROM ArtistSplitRules WHERE Type = 'Splitter'");

		var candidateSplitters = new Dictionary<(string Pattern, bool IsRegex), ArtistSplitRule>();
		foreach (var existing in existingSplitters)
			candidateSplitters[(existing.Pattern, existing.IsRegex)] = existing;

		foreach (var rule in rules)
		{
			if (string.IsNullOrWhiteSpace(rule.Pattern) || !string.Equals(rule.Type, "Splitter", StringComparison.Ordinal))
				continue;

			var key = (rule.Pattern, rule.IsRegex);
			if (candidateSplitters.TryGetValue(key, out var existing))
			{
				existing.Active = mode == RestoreConflictMode.Merge
					? (existing.Active || rule.Active)
					: rule.Active;
			}
			else
			{
				candidateSplitters[key] = new ArtistSplitRule
				{
					Type = rule.Type,
					Pattern = rule.Pattern,
					IsRegex = rule.IsRegex,
					Active = rule.Active,
					IsBuiltIn = rule.IsBuiltIn
				};
			}
		}

		try
		{
			_ = CompileArtistSplitRegex(candidateSplitters.Values.Where(r => r.Active));
		}
		catch (ArgumentException ex)
		{
			throw new ArgumentException($"Backup contains an invalid artist split regex rule: {ex.Message}", ex);
		}
	}

	/// <summary>
	/// Restores <c>ArtistSplitRules</c> in <c>Replace</c> or <c>Merge</c> mode and reloads/rebuilds artist links if songs exist.
	/// </summary>
	public async Task RestoreArtistSplitRulesAsync(List<ArtistRuleBackupEntry> rules, RestoreConflictMode mode)
	{
		await ValidateArtistSplitRulesAsync(rules, mode);

		await _database.RunInTransactionAsync(conn =>
		{
			if (mode == RestoreConflictMode.Replace)
			{
				conn.Execute("DELETE FROM ArtistSplitRules WHERE IsBuiltIn = 0");
			}

			foreach (var rule in rules)
			{
				if (string.IsNullOrWhiteSpace(rule.Pattern) || string.IsNullOrWhiteSpace(rule.Type))
					continue;

				if (mode == RestoreConflictMode.Merge)
				{
					conn.Execute(
						@"INSERT INTO ArtistSplitRules (Type, Pattern, IsRegex, Active, IsBuiltIn)
						  VALUES (?, ?, ?, ?, ?)
						  ON CONFLICT(Type, Pattern, IsRegex) DO UPDATE SET
						  Active = MAX(Active, excluded.Active)",
						rule.Type,
						rule.Pattern,
						rule.IsRegex ? 1 : 0,
						rule.Active ? 1 : 0,
						rule.IsBuiltIn ? 1 : 0);
				}
				else
				{
					conn.Execute(
						@"INSERT INTO ArtistSplitRules (Type, Pattern, IsRegex, Active, IsBuiltIn)
						  VALUES (?, ?, ?, ?, ?)
						  ON CONFLICT(Type, Pattern, IsRegex) DO UPDATE SET
						  Active = excluded.Active",
						rule.Type,
						rule.Pattern,
						rule.IsRegex ? 1 : 0,
						rule.Active ? 1 : 0,
						rule.IsBuiltIn ? 1 : 0);
				}
			}
		});

		bool hasSongs = await GetSongsCount() > 0;
		await ApplyArtistRulesChanges(rebuild: hasSongs);
	}

	/// <summary>
	/// Restores per-song <c>PlayCount</c>, <c>DateLastPlayed</c>, and future extended stats for tracks present in <c>Songs</c>.
	/// Returns resolved paths that could not be found in <c>Songs</c>.
	/// </summary>
	public async Task<List<string>> RestorePlayHistoryAsync(
		List<ResolvedSongHistoryRestoreItem> entries,
		RestoreConflictMode mode)
	{
		var missingPaths = new List<string>();

		await _database.RunInTransactionAsync(conn =>
		{
			var existingSongs = conn.Query<Song>("SELECT Path, PlayCount, DateLastPlayed FROM Songs");
			var songsByPath = new Dictionary<string, Song>(existingSongs.Count, StringComparer.OrdinalIgnoreCase);
			foreach (var s in existingSongs)
				songsByPath.TryAdd(s.Path, s);

			if (mode == RestoreConflictMode.Replace)
			{
				conn.Execute("UPDATE Songs SET PlayCount = 0, DateLastPlayed = NULL");
				ClearExtendedPlaybackStatsInTransaction(conn);
			}

			foreach (var entry in entries)
			{
				if (string.IsNullOrWhiteSpace(entry.ResolvedPath))
					continue;

				if (!songsByPath.TryGetValue(entry.ResolvedPath, out var existing))
				{
					missingPaths.Add(entry.ResolvedPath);
					continue;
				}

				int targetPlayCount;
				DateTime? targetLastPlayed;

				if (mode == RestoreConflictMode.Replace)
				{
					targetPlayCount = entry.PlayCount;
					targetLastPlayed = entry.DateLastPlayed;
				}
				else
				{
					targetPlayCount = existing.PlayCount + entry.PlayCount;
					targetLastPlayed = PickLaterLocalDateTime(existing.DateLastPlayed, entry.DateLastPlayed);
				}

				conn.Execute(
					"UPDATE Songs SET PlayCount = ?, DateLastPlayed = ? WHERE Path = ?",
					targetPlayCount,
					targetLastPlayed,
					existing.Path);

				existing.PlayCount = targetPlayCount;
				existing.DateLastPlayed = targetLastPlayed;

				RestoreExtendedPlaybackStatsInTransaction(conn, existing.Path, entry, mode);
			}
		});

		OnPlayCountUpdated?.Invoke();
		OnDateLastPlayedUpdated?.Invoke();

		return missingPaths;
	}

	/// <summary>
	/// Restores playlists and their song links for tracks present in <c>Songs</c>.
	/// Returns <c>(PlaylistName, SongPath)</c> pairs that could not be resolved in <c>Songs</c>.
	/// </summary>
	public async Task<List<(string PlaylistName, string SongPath)>> RestorePlaylistsAsync(
		List<(string Name, List<string> ResolvedSongPaths)> playlists,
		RestoreConflictMode mode)
	{
		var missingLinks = new List<(string PlaylistName, string SongPath)>();

		await _database.RunInTransactionAsync(conn =>
		{
			var existingPaths = conn.Query<Song>("SELECT Path FROM Songs");
			var songsByPath = new Dictionary<string, string>(existingPaths.Count, StringComparer.OrdinalIgnoreCase);
			foreach (var s in existingPaths)
				songsByPath.TryAdd(s.Path, s.Path);

			if (mode == RestoreConflictMode.Replace)
				conn.Execute("DELETE FROM Playlists");

			foreach (var (name, resolvedPaths) in playlists)
			{
				if (string.IsNullOrWhiteSpace(name))
					continue;

				var existingPlaylist = conn.Query<PlaylistName>(
					"SELECT Id, Name FROM Playlists WHERE Name = ? COLLATE NOCASE",
					name).FirstOrDefault();

				int playlistId;
				int position = 0;

				if (existingPlaylist is null)
				{
					conn.Execute("INSERT INTO Playlists (Name) VALUES (?)", name);
					playlistId = conn.ExecuteScalar<int>("SELECT last_insert_rowid()");
				}
				else
				{
					playlistId = existingPlaylist.Id;
					if (mode == RestoreConflictMode.Merge)
					{
						position = conn.ExecuteScalar<int>(
							"SELECT COALESCE(MAX(Position), -1) + 1 FROM PlaylistSongs WHERE PlaylistId = ?",
							playlistId);
					}
				}

				foreach (var resolvedPath in resolvedPaths)
				{
					if (string.IsNullOrWhiteSpace(resolvedPath))
						continue;

					if (songsByPath.TryGetValue(resolvedPath, out var exactPath))
					{
						int inserted = conn.Execute(
							"INSERT OR IGNORE INTO PlaylistSongs (PlaylistId, SongPath, Position) VALUES (?, ?, ?)",
							playlistId, exactPath, position);
						if (inserted > 0)
							position++;
					}
					else
					{
						missingLinks.Add((name, resolvedPath));
					}
				}
			}
		});

		return missingLinks;
	}

	/// <summary>
	/// Clears <c>SongActivity</c> inside <see cref="RestorePlayHistoryAsync"/> (Replace mode)
	/// before applying backup rows.
	/// </summary>
	private static void ClearExtendedPlaybackStatsInTransaction(SQLiteConnection conn)
	{
		conn.Execute("DELETE FROM SongActivity");
	}

	/// <summary>
	/// Restores per-song <c>SongActivity</c> rows for each matched song inside <see cref="RestorePlayHistoryAsync"/>.
	/// Falls back to the <c>"0000-00"</c> legacy bucket when restoring an older backup without <c>MonthlyStats</c>.
	/// </summary>
	private static void RestoreExtendedPlaybackStatsInTransaction(
		SQLiteConnection conn,
		string exactSongPath,
		ResolvedSongHistoryRestoreItem entry,
		RestoreConflictMode mode)
	{
		if (entry.MonthlyStats is { Count: > 0 } monthlyStats)
		{
			foreach (var stat in monthlyStats)
			{
				if (string.IsNullOrWhiteSpace(stat.YearMonth))
					continue;

				if (mode == RestoreConflictMode.Replace)
				{
					conn.Execute(
						@"INSERT OR REPLACE INTO SongActivity (SongPath, YearMonth, PlayCount, SkipCount, DirectPickCount, ReplayCount, ListenSeconds)
						  VALUES (?, ?, ?, ?, ?, ?, ?)",
						exactSongPath, stat.YearMonth, stat.PlayCount, stat.SkipCount,
						stat.DirectPickCount, stat.ReplayCount, stat.ListenSeconds);
				}
				else
				{
					UpsertSongActivityDeltaInTransaction(
						conn, exactSongPath, stat.YearMonth,
						playCountDelta: stat.PlayCount,
						skipCountDelta: stat.SkipCount,
						directPickCountDelta: stat.DirectPickCount,
						replayCountDelta: stat.ReplayCount,
						listenSecondsDelta: stat.ListenSeconds);
				}
			}
		}
		else if (entry.PlayCount > 0)
		{
			// Legacy .ttbak fallback: keep Option B invariant SUM(SongActivity.PlayCount) == Songs.PlayCount.
			if (mode == RestoreConflictMode.Replace)
			{
				conn.Execute(
					@"INSERT OR REPLACE INTO SongActivity (SongPath, YearMonth, PlayCount, SkipCount, DirectPickCount, ReplayCount, ListenSeconds)
					  VALUES (?, ?, ?, 0, 0, 0, 0)",
					exactSongPath, LegacyMonthBucket, entry.PlayCount);
			}
			else
			{
				UpsertSongActivityDeltaInTransaction(conn, exactSongPath, LegacyMonthBucket, playCountDelta: entry.PlayCount);
			}
		}
	}

	private static DateTime? PickLaterLocalDateTime(DateTime? existing, DateTime? incoming)
	{
		if (existing is null) return incoming;
		if (incoming is null) return existing;

		var existingUtc = DateTime.SpecifyKind(existing.Value, DateTimeKind.Local).ToUniversalTime();
		var incomingUtc = DateTime.SpecifyKind(incoming.Value, DateTimeKind.Local).ToUniversalTime();
		return incomingUtc >= existingUtc ? incoming : existing;
	}

	#endregion
}
