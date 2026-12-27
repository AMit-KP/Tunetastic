using System.Globalization;
using System.Reflection;
using Tunetastic.Common.Services.TaskbarOverlay;
using Windows.Storage;

namespace Tunetastic.Common.Services.SettingsBackup;

/// <summary>
/// Indicates whether the current database is ready to restore track-dependent sections
/// (<see cref="BackupSections.PlayHistory"/> and <see cref="BackupSections.Playlists"/>).
/// </summary>
public enum TrackRestoreReadiness
{
	Ready,
	NoLibraries,
	NoFullScanDone
}

/// <summary>
/// Describes a backed-up library folder whose original path does not exist on the current machine.
/// </summary>
public sealed class MissingLibraryInfo
{
	public int LibraryIndex { get; init; }
	public string Name { get; init; } = string.Empty;
	public string OriginalPath { get; init; } = string.Empty;
}

/// <summary>
/// Summary returned after creating a <c>.ttbak</c> backup file.
/// </summary>
public sealed class BackupSummary
{
	public string OutputPath { get; init; } = string.Empty;
	public long FileSizeBytes { get; init; }
	public BackupSections Sections { get; init; }
	public bool IsEncrypted { get; init; }
	public int AppSettingsCount { get; init; }
	public int PageSettingsCount { get; init; }
	public int LibrariesCount { get; init; }
	public int FormatsCount { get; init; }
	public int ArtistRulesCount { get; init; }
	public int PlayHistoryCount { get; init; }
	public int PlaylistsCount { get; init; }
}

/// <summary>
/// Detailed summary returned after restoring from a <c>.ttbak</c> backup file,
/// including any track paths that could not be matched in the scanned <c>Songs</c> table.
/// </summary>
public sealed class RestoreReport
{
	public BackupSections AppliedSections { get; init; }
	public RestoreConflictMode ConflictMode { get; init; }
	public int AppSettingsApplied { get; init; }
	public int PageSettingsApplied { get; init; }
	public int LibrariesApplied { get; init; }
	public int FormatsApplied { get; init; }
	public int ArtistRulesApplied { get; init; }
	public int PlayHistoryMatched { get; init; }
	public int PlaylistsApplied { get; init; }
	public List<string> MissingPlayHistoryPaths { get; init; } = [];
	public List<(string PlaylistName, string SongPath)> MissingPlaylistSongs { get; init; } = [];
	public bool DetailedStatsStartDateUpdateFailed { get; init; }

	public int TotalMissingTracks => MissingPlayHistoryPaths.Count + MissingPlaylistSongs.Count;

	public bool RecommendsRestart =>
		AppliedSections.HasFlag(BackupSections.AppSettings)
		|| AppliedSections.HasFlag(BackupSections.PageSettings)
		|| AppliedSections.HasFlag(BackupSections.Libraries)
		|| AppliedSections.HasFlag(BackupSections.Playlists);
}

/// <summary>
/// Orchestrates exporting Tunetastic settings/data to <c>.ttbak</c> archives and restoring them
/// with library path remapping, pre-restore readiness checks, and missing-track reporting.
/// </summary>
public static class BackupRestoreService
{
	/// <summary>
	/// Reads only the unencrypted <c>TTBK</c> header of <paramref name="filePath"/>.
	/// </summary>
	public static Task<BackupFileHeader> InspectBackupAsync(string filePath, CancellationToken cancellationToken = default)
		=> BackupContainer.PeekHeaderAsync(filePath, cancellationToken);

	/// <summary>
	/// Reads, optionally decrypts, decompresses, and deserializes a <c>.ttbak</c> backup file.
	/// </summary>
	public static Task<(BackupFileHeader Header, BackupPayload Payload)> ReadBackupAsync(
		string filePath,
		string? pinOrPassword = null,
		CancellationToken cancellationToken = default)
		=> BackupContainer.ReadAsync(filePath, pinOrPassword, cancellationToken);

	/// <summary>
	/// Exports the requested <paramref name="sections"/> to <paramref name="outputPath"/>.
	/// </summary>
	public static async Task<BackupSummary> CreateBackupAsync(
		string outputPath,
		BackupSections sections,
		string? pinOrPassword = null,
		CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
		if (sections == BackupSections.None)
			throw new ArgumentException("At least one backup section must be selected.", nameof(sections));

		var payload = new BackupPayload();

		BackupSettingsCatalog.CaptureFromLocalSettings(
			sections,
			out var appSettings,
			out var pageSettings);
		payload.AppSettings = appSettings;
		payload.PageSettings = pageSettings;

		var db = DatabaseHelper.Instance;
		List<LibraryModel> libraries = [];

		if (sections.HasFlag(BackupSections.Libraries))
		{
			libraries = await db.GetLibrariesForBackupAsync().ConfigureAwait(false);
			foreach (var lib in libraries)
			{
				payload.Libraries.Add(new LibraryBackupEntry
				{
					Name = lib.Name,
					Path = lib.Path
				});
			}
		}

		if (sections.HasFlag(BackupSections.MusicFormats))
		{
			var formats = await db.GetAllMusicFormats().ConfigureAwait(false);
			foreach (var fmt in formats)
			{
				payload.MusicFormats.Add(new FormatBackupEntry
				{
					Extension = fmt.Extension,
					Enabled = fmt.Enabled
				});
			}
		}

		if (sections.HasFlag(BackupSections.ArtistSplitRules))
		{
			var rules = await db.GetArtistSplitRules(includeInactive: true).ConfigureAwait(false);
			foreach (var rule in rules)
			{
				payload.ArtistSplitRules.Add(new ArtistRuleBackupEntry
				{
					Type = rule.Type,
					Pattern = rule.Pattern,
					IsRegex = rule.IsRegex,
					Active = rule.Active,
					IsBuiltIn = rule.IsBuiltIn
				});
			}
		}

		if (sections.HasFlag(BackupSections.PlayHistory))
		{
			payload.DetailedStatsStartDate = TryGetDetailedStatsStartDate();
			var (stats, extendedStats) = await db.GetPlayHistorySnapshotForBackupAsync().ConfigureAwait(false);

			foreach (var song in stats)
			{
				var (libIdx, relOrFullPath) = EncodeSongPath(song.Path, libraries);
				long? lastPlayedUtcTicks = song.DateLastPlayed.HasValue
					? DateTime.SpecifyKind(song.DateLastPlayed.Value, DateTimeKind.Local).ToUniversalTime().Ticks
					: null;

				extendedStats.TryGetValue(song.Path, out var ext);

				payload.PlayHistory.Add(new SongHistoryBackupEntry
				{
					LibraryIndex = libIdx,
					Path = relOrFullPath,
					PlayCount = song.PlayCount,
					DateLastPlayedUtcTicks = lastPlayedUtcTicks,
					MonthlyStats = ext?.MonthlyStats
				});
			}
		}

		if (sections.HasFlag(BackupSections.Playlists))
		{
			var playlists = await db.GetAllPlaylistsWithSongPathsAsync().ConfigureAwait(false);
			foreach (var (name, songPaths) in playlists)
			{
				var entry = new PlaylistBackupEntry { Name = name };
				foreach (var songPath in songPaths)
				{
					var (libIdx, relOrFullPath) = EncodeSongPath(songPath, libraries);
					entry.Songs.Add(new SongRefBackupEntry
					{
						LibraryIndex = libIdx,
						Path = relOrFullPath
					});
				}
				payload.Playlists.Add(entry);
			}
		}

		bool hasExtendedPlayHistory = sections.HasFlag(BackupSections.PlayHistory)
			&& (!string.IsNullOrWhiteSpace(payload.DetailedStatsStartDate)
				|| payload.PlayHistory.Any(h => h.MonthlyStats is { Count: > 0 }));
		ushort targetFormatVersion = hasExtendedPlayHistory ? BackupContainer.CurrentFormatVersion : (ushort)1;
		payload.PayloadSchemaVersion = targetFormatVersion;

		string appVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
		await BackupContainer.WriteAsync(outputPath, payload, sections, appVersion, pinOrPassword, cancellationToken, formatVersion: targetFormatVersion).ConfigureAwait(false);

		var fileInfo = new FileInfo(outputPath);
		return new BackupSummary
		{
			OutputPath = outputPath,
			FileSizeBytes = fileInfo.Exists ? fileInfo.Length : 0,
			Sections = sections,
			IsEncrypted = !string.IsNullOrEmpty(pinOrPassword),
			AppSettingsCount = payload.AppSettings.Count,
			PageSettingsCount = payload.PageSettings.Count,
			LibrariesCount = payload.Libraries.Count,
			FormatsCount = payload.MusicFormats.Count,
			ArtistRulesCount = payload.ArtistSplitRules.Count,
			PlayHistoryCount = payload.PlayHistory.Count,
			PlaylistsCount = payload.Playlists.Count
		};
	}

	/// <summary>
	/// Checks whether the database currently has at least one configured library and at least one scanned song
	/// before attempting to restore track-dependent sections (<see cref="BackupSections.PlayHistory"/> / <see cref="BackupSections.Playlists"/>).
	/// </summary>
	public static async Task<TrackRestoreReadiness> CheckTrackRestoreReadinessAsync()
	{
		var libraries = await DatabaseHelper.Instance.GetAllLibraries().ConfigureAwait(false);
		if (libraries.Count == 0)
			return TrackRestoreReadiness.NoLibraries;

		int songsCount = await DatabaseHelper.Instance.GetSongsCount().ConfigureAwait(false);
		if (songsCount <= 0)
			return TrackRestoreReadiness.NoFullScanDone;

		return TrackRestoreReadiness.Ready;
	}

	/// <summary>
	/// Returns any backed-up libraries whose effective folder path does not currently exist on disk
	/// (ignoring libraries already resolved in <paramref name="libraryRemaps"/> or skipped in <paramref name="skippedLibraryIndices"/>).
	/// </summary>
	public static List<MissingLibraryInfo> GetMissingLibraries(
		BackupPayload payload,
		IReadOnlyDictionary<int, string>? libraryRemaps = null,
		IReadOnlySet<int>? skippedLibraryIndices = null)
	{
		var missing = new List<MissingLibraryInfo>();
		for (int i = 0; i < payload.Libraries.Count; i++)
		{
			if (skippedLibraryIndices is not null && skippedLibraryIndices.Contains(i))
				continue;

			string candidate = libraryRemaps is not null && libraryRemaps.TryGetValue(i, out var remapped)
				? remapped
				: payload.Libraries[i].Path;

			if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate))
			{
				missing.Add(new MissingLibraryInfo
				{
					LibraryIndex = i,
					Name = payload.Libraries[i].Name,
					OriginalPath = payload.Libraries[i].Path
				});
			}
		}
		return missing;
	}

	/// <summary>
	/// Applies the selected <paramref name="sections"/> from <paramref name="payload"/> into <c>LocalSettings</c>
	/// and <c>tunetastic.db3</c>. Does not trigger or wait for a library scan.
	/// </summary>
	public static async Task<RestoreReport> ApplyRestoreAsync(
		BackupPayload payload,
		BackupSections sections,
		RestoreConflictMode conflictMode,
		IReadOnlyDictionary<int, string>? libraryRemaps = null,
		IReadOnlySet<int>? skippedLibraryIndices = null)
	{
		ArgumentNullException.ThrowIfNull(payload);

		if (sections == BackupSections.None)
		{
			return new RestoreReport
			{
				AppliedSections = BackupSections.None,
				ConflictMode = conflictMode
			};
		}

		var db = DatabaseHelper.Instance;

		// Validate artist split rules before mutating any settings or database tables so an
		// invalid regex never leaves the restore partially applied.
		if (sections.HasFlag(BackupSections.ArtistSplitRules))
			await db.ValidateArtistSplitRulesAsync(payload.ArtistSplitRules, conflictMode).ConfigureAwait(false);

		// 1. LocalSettings (AppSettings & PageSettings)
		BackupSettingsCatalog.ApplyToLocalSettings(payload, sections, conflictMode);

		int appSettingsApplied = sections.HasFlag(BackupSections.AppSettings) ? payload.AppSettings.Count : 0;
		int pageSettingsApplied = sections.HasFlag(BackupSections.PageSettings) ? payload.PageSettings.Count : 0;

		// 2. Libraries
		int librariesApplied = 0;
		if (sections.HasFlag(BackupSections.Libraries))
		{
			var libsToRestore = new List<LibraryModel>();
			for (int i = 0; i < payload.Libraries.Count; i++)
			{
				if (skippedLibraryIndices is not null && skippedLibraryIndices.Contains(i))
					continue;

				string? remapped = null;
				bool isRemapped = libraryRemaps is not null && libraryRemaps.TryGetValue(i, out remapped);
				string resolvedPath = isRemapped && !string.IsNullOrWhiteSpace(remapped)
					? remapped
					: payload.Libraries[i].Path;

				if (string.IsNullOrWhiteSpace(resolvedPath))
					continue;

				resolvedPath = NormalizeRootForCombine(Path.GetFullPath(resolvedPath));

				string name = isRemapped && !string.IsNullOrWhiteSpace(remapped)
					? Path.GetFileName(resolvedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
					: payload.Libraries[i].Name;

				if (string.IsNullOrWhiteSpace(name))
					name = resolvedPath;

				libsToRestore.Add(new LibraryModel { Name = name, Path = resolvedPath });
			}

			await db.RestoreLibrariesAsync(libsToRestore, conflictMode).ConfigureAwait(false);
			librariesApplied = libsToRestore.Count;
		}

		// 3. MusicFormats
		int formatsApplied = 0;
		if (sections.HasFlag(BackupSections.MusicFormats))
		{
			var formatMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
			foreach (var fmt in payload.MusicFormats)
			{
				if (!string.IsNullOrWhiteSpace(fmt.Extension))
					formatMap[fmt.Extension] = fmt.Enabled;
			}
			await db.RestoreMusicFormatsAsync(formatMap, conflictMode).ConfigureAwait(false);
			formatsApplied = formatMap.Count;
		}

		// 4. ArtistSplitRules
		int artistRulesApplied = 0;
		if (sections.HasFlag(BackupSections.ArtistSplitRules))
		{
			await db.RestoreArtistSplitRulesAsync(payload.ArtistSplitRules, conflictMode).ConfigureAwait(false);
			artistRulesApplied = payload.ArtistSplitRules.Count;
		}

		// 5. PlayHistory
		int playHistoryMatched = 0;
		bool detailedStatsStartDateUpdateFailed = false;
		List<string> missingPlayHistory = [];
		if (sections.HasFlag(BackupSections.PlayHistory))
		{
			var resolvedHistory = new List<ResolvedSongHistoryRestoreItem>(payload.PlayHistory.Count);
			foreach (var item in payload.PlayHistory)
			{
				string? resolvedPath = ResolveSongPath(item.LibraryIndex, item.Path, payload.Libraries, libraryRemaps, skippedLibraryIndices);
				if (string.IsNullOrWhiteSpace(resolvedPath))
				{
					missingPlayHistory.Add(item.Path);
					continue;
				}

				DateTime? localLastPlayed = item.DateLastPlayedUtcTicks.HasValue
					? new DateTime(item.DateLastPlayedUtcTicks.Value, DateTimeKind.Utc).ToLocalTime()
					: null;

				resolvedHistory.Add(new ResolvedSongHistoryRestoreItem
				{
					ResolvedPath = resolvedPath,
					PlayCount = item.PlayCount,
					DateLastPlayed = localLastPlayed,
					MonthlyStats = item.MonthlyStats
				});
			}

			var dbMissing = await db.RestorePlayHistoryAsync(resolvedHistory, conflictMode).ConfigureAwait(false);
			var missingSet = dbMissing.ToHashSet(StringComparer.OrdinalIgnoreCase);
			var matchedHistory = resolvedHistory.Where(h => !missingSet.Contains(h.ResolvedPath)).ToList();
			detailedStatsStartDateUpdateFailed = !TryRestoreDetailedStatsStartDate(payload, matchedHistory, conflictMode);
			missingPlayHistory.AddRange(dbMissing);
			playHistoryMatched = Math.Max(0, resolvedHistory.Count - dbMissing.Count);
		}

		// 6. Playlists
		int playlistsApplied = 0;
		List<(string PlaylistName, string SongPath)> missingPlaylistSongs = [];
		if (sections.HasFlag(BackupSections.Playlists))
		{
			var resolvedPlaylists = new List<(string Name, List<string> ResolvedSongPaths)>(payload.Playlists.Count);
			foreach (var pl in payload.Playlists)
			{
				var paths = new List<string>(pl.Songs.Count);
				foreach (var songRef in pl.Songs)
				{
					string? resolved = ResolveSongPath(songRef.LibraryIndex, songRef.Path, payload.Libraries, libraryRemaps, skippedLibraryIndices);
					if (string.IsNullOrWhiteSpace(resolved))
						missingPlaylistSongs.Add((pl.Name, songRef.Path));
					else
						paths.Add(resolved);
				}
				resolvedPlaylists.Add((pl.Name, paths));
			}

			var dbMissingLinks = await db.RestorePlaylistsAsync(resolvedPlaylists, conflictMode).ConfigureAwait(false);
			missingPlaylistSongs.AddRange(dbMissingLinks);
			playlistsApplied = resolvedPlaylists.Count;
		}

		return new RestoreReport
		{
			AppliedSections = sections,
			ConflictMode = conflictMode,
			AppSettingsApplied = appSettingsApplied,
			PageSettingsApplied = pageSettingsApplied,
			LibrariesApplied = librariesApplied,
			FormatsApplied = formatsApplied,
			ArtistRulesApplied = artistRulesApplied,
			PlayHistoryMatched = playHistoryMatched,
			PlaylistsApplied = playlistsApplied,
			MissingPlayHistoryPaths = missingPlayHistory,
			MissingPlaylistSongs = missingPlaylistSongs,
			DetailedStatsStartDateUpdateFailed = detailedStatsStartDateUpdateFailed
		};
	}

	private static string? TryGetDetailedStatsStartDate()
	{
		try
		{
			var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.DetailedStatsStartDate)]?.ToString();
			return NormalizeDetailedStatsStartDate(raw);
		}
		catch (Exception)
		{
			return null;
		}
	}

	private static string? NormalizeDetailedStatsStartDate(string? raw)
	{
		if (string.IsNullOrWhiteSpace(raw))
			return null;

		string trimmed = raw.Trim();
		// Normalize month-only values ("yyyy-MM") to the first day of that month for consistent "yyyy-MM-dd" storage.
		return trimmed.Length == 7 && trimmed[4] == '-' ? trimmed + "-01" : trimmed;
	}

	private static bool TryRestoreDetailedStatsStartDate(
		BackupPayload payload,
		IReadOnlyCollection<ResolvedSongHistoryRestoreItem> matchedHistory,
		RestoreConflictMode conflictMode)
	{
		try
		{
			// In Merge mode, leave the target device's start date untouched if no history rows were actually merged.
			if (conflictMode == RestoreConflictMode.Merge && matchedHistory.Count == 0)
				return true;

			string? candidate = NormalizeDetailedStatsStartDate(payload.DetailedStatsStartDate);
			if (candidate is null)
			{
				candidate = NormalizeDetailedStatsStartDate(
					matchedHistory
						.SelectMany(h => h.MonthlyStats ?? [])
						.Select(m => m.YearMonth)
						.Where(ym => !string.IsNullOrWhiteSpace(ym) && ym != DatabaseHelper.LegacyMonthBucket)
						.OrderBy(ym => ym, StringComparer.Ordinal)
						.FirstOrDefault());
			}

			var values = ApplicationData.Current.LocalSettings.Values;
			if (candidate is null)
			{
				if (conflictMode == RestoreConflictMode.Replace)
					values[nameof(LocalSave.DetailedStatsStartDate)] = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

				return true;
			}

			string? existing = values.TryGetValue(nameof(LocalSave.DetailedStatsStartDate), out var existingObj)
				? NormalizeDetailedStatsStartDate(existingObj?.ToString())
				: null;

			if (conflictMode == RestoreConflictMode.Replace || existing is null)
			{
				values[nameof(LocalSave.DetailedStatsStartDate)] = candidate;
				return true;
			}

			if (string.CompareOrdinal(candidate, existing) < 0)
				values[nameof(LocalSave.DetailedStatsStartDate)] = candidate;
			else if (!string.Equals(existingObj?.ToString(), existing, StringComparison.Ordinal))
				values[nameof(LocalSave.DetailedStatsStartDate)] = existing;

			return true;
		}
		catch (Exception)
		{
			// ApplicationData.Current may be unavailable in unpackaged CLI/test contexts;
			// callers can inspect RestoreReport.DetailedStatsStartDateUpdateFailed.
			return false;
		}
	}

	/// <summary>
	/// Applies immediate live UI updates on the WinUI dispatcher after a restore when running inside the GUI.
	/// Safe no-op when invoked from the CLI.
	/// </summary>
	public static async Task ApplyRestoredRuntimeStateAsync(BackupSections restoredSections)
	{
		if (Application.Current is not App app || App.MainWindow is null)
			return;

		var localSettings = ApplicationData.Current.LocalSettings;

		if (restoredSections.HasFlag(BackupSections.AppSettings))
		{
			if (Enum.TryParse<ElementTheme>(localSettings.Values[nameof(LocalSave.Theme)]?.ToString(), out var theme))
				await app.ThemeService.SetElementThemeAsync(theme);

			var backdropStr = localSettings.Values[nameof(LocalSave.Backdrop)]?.ToString() ?? "Acrylic";
			if (Enum.TryParse<BackdropType>(backdropStr, out var backdrop))
				await app.ThemeService.SetBackdropTypeAsync(backdrop);

			if (backdropStr == "Mica" && bool.TryParse(localSettings.Values[nameof(LocalSave.BackdropTintColorStatus)]?.ToString(), out bool tintOn) && tintOn)
			{
				byte.TryParse(localSettings.Values[nameof(LocalSave.BackdropTintColorA)]?.ToString(), out byte a);
				byte.TryParse(localSettings.Values[nameof(LocalSave.BackdropTintColorR)]?.ToString(), out byte r);
				byte.TryParse(localSettings.Values[nameof(LocalSave.BackdropTintColorG)]?.ToString(), out byte g);
				byte.TryParse(localSettings.Values[nameof(LocalSave.BackdropTintColorB)]?.ToString(), out byte b);
				app.ThemeService.GetMicaSystemBackdrop()?.TintColor = Windows.UI.Color.FromArgb(a, r, g, b);
			}

			bool rainbowOn = bool.TryParse(localSettings.Values[nameof(LocalSave.RainbowFrameStatus)]?.ToString(), out bool rb) && rb;
			bool rainbowPlaybackOnly = bool.TryParse(localSettings.Values[nameof(LocalSave.RainbowOnlyDuringPlayback)]?.ToString(), out bool rpo) && rpo;
			if (rainbowOn && !rainbowPlaybackOnly)
			{
				app.RainbowFrame.StartRainbowFrame();
				int speed = int.TryParse(localSettings.Values[nameof(LocalSave.RainbowFrameSpeed)]?.ToString(), out int sp) ? sp : 31;
				app.RainbowFrame.UpdateEffectSpeed(51 - speed);
			}
			else
			{
				app.RainbowFrame.StopRainbowFrame();
				app.RainbowFrame.ResetFrameColorToDefault();
			}

			bool minimizeToTray = !bool.TryParse(localSettings.Values[nameof(LocalSave.MinimizeToTray)]?.ToString(), out bool mtt) || mtt;
			MainWindow.SetMinimizeBehaviourStatic(minimizeToTray);

			TrayIconService.ApplyCurrentStyle();

			var side = (localSettings.Values[nameof(LocalSave.TaskBarOverlaySide)]?.ToString() ?? "RightTBOL") == "RightTBOL"
				? OverlaySide.Right
				: OverlaySide.Left;
			bool overlayOn = !bool.TryParse(localSettings.Values[nameof(LocalSave.TaskBarOverlayStatus)]?.ToString(), out bool ov) || ov;
			TaskbarOverlayManager.SetSide(side);
			TaskbarOverlayManager.SetVisible(overlayOn);

			bool showVersion = !bool.TryParse(localSettings.Values[nameof(LocalSave.ShowVersionInfoWithTitle)]?.ToString(), out bool sv) || sv;
			MainPage._instance?.SetVersionInfoVisibility(showVersion);

			GlobalNotification.SetMonitor(GlobalNotification.GetSavedMonitor());

			bool showSleepTimer = !bool.TryParse(localSettings.Values[nameof(LocalSave.ShowSleepTimerOnTitleBar)]?.ToString(), out bool st) || st;
			MainPage._instance?.SetSleepTimerButtonVisibility(showSleepTimer);

			AutoBackupService.ReconfigureTimer();

			bool fwdRev = !bool.TryParse(localSettings.Values[nameof(LocalSave.ForwardRewindButtonVisibility)]?.ToString(), out bool fr) || fr;
			App.GetService<MusicControlViewModel>().Forward_Rewind_Visibility = fwdRev ? Visibility.Visible : Visibility.Collapsed;
		}

		if (restoredSections.HasFlag(BackupSections.Playlists))
		{
			MainPage._instance?.AddPlayLists();
		}
	}

	private static (int LibraryIndex, string Path) EncodeSongPath(string fullPath, IReadOnlyList<LibraryModel> libraries)
	{
		if (string.IsNullOrWhiteSpace(fullPath) || libraries.Count == 0)
			return (-1, fullPath);

		int bestIndex = -1;
		int bestLength = -1;

		for (int i = 0; i < libraries.Count; i++)
		{
			string libPath = libraries[i].Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			if (string.IsNullOrWhiteSpace(libPath))
				continue;

			if (LibraryScanner.IsSameOrNestedPath(fullPath, libPath) && libPath.Length > bestLength)
			{
				bestIndex = i;
				bestLength = libPath.Length;
			}
		}

		if (bestIndex < 0)
			return (-1, fullPath);

		string root = NormalizeRootForCombine(libraries[bestIndex].Path);
		string relative = Path.GetRelativePath(root, fullPath);
		return (bestIndex, relative);
	}

	private static string? ResolveSongPath(
		int libraryIndex,
		string path,
		IReadOnlyList<LibraryBackupEntry> libraries,
		IReadOnlyDictionary<int, string>? libraryRemaps,
		IReadOnlySet<int>? skippedLibraryIndices)
	{
		if (string.IsNullOrWhiteSpace(path))
			return null;

		if (libraryIndex < 0 || libraryIndex >= libraries.Count)
			return path;

		if (skippedLibraryIndices is not null && skippedLibraryIndices.Contains(libraryIndex))
			return null;

		string root = libraryRemaps is not null && libraryRemaps.TryGetValue(libraryIndex, out var remapped)
			? remapped
			: libraries[libraryIndex].Path;

		if (string.IsNullOrWhiteSpace(root))
			return null;

		if (Path.IsPathRooted(path))
			return null;

		string normalizedRoot = NormalizeRootForCombine(Path.GetFullPath(root));
		string combined = Path.GetFullPath(Path.Combine(normalizedRoot, path));
		return LibraryScanner.IsSameOrNestedPath(combined, normalizedRoot) ? combined : null;
	}

	private static string NormalizeRootForCombine(string root)
	{
		string trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		return trimmed.Length == 2 && trimmed[1] == ':'
			? trimmed + Path.DirectorySeparatorChar
			: trimmed;
	}
}

