using System.Collections.Concurrent;

namespace Tunetastic.Common.Operations;

/// <summary>
/// Reconciles the scanned library snapshot with the files currently on disk, applying the changes that
/// happened while the application was not watching the library folders.
/// </summary>
public static class AutoScanReconciler
{
	/// <summary>
	/// Runs one catch-up pass: every matching file on disk is snapshotted and diffed against the tracked scan
	/// metadata, renames and moves are recovered through <see cref="RenameDetector.DetectRenamesAndMoves"/>, and
	/// the appeared, modified and unmatched disappeared paths are applied (see
	/// <see cref="BatchProcessCreatedAndModified"/>).
	/// </summary>
	/// <remarks>
	/// A failing file never aborts the pass: the step is reported through <see cref="GlobalNotification"/> and
	/// counted. Nothing happens when no library is configured.
	/// </remarks>
	/// <param name="showNotification">
	/// When <see langword="true"/>, a progress notification and a closing summary are shown; when
	/// <see langword="false"/>, the pass stays silent unless a change fails.
	/// </param>
	/// <returns>A task that represents the asynchronous operation.</returns>
	public static async Task RunCatchUpDiff(bool showNotification)
	{
		var libraries = new List<string>();
		foreach (LibraryModel library in await DatabaseHelper.Instance.GetAllLibraries())
			libraries.Add(library.Path);

		if (libraries.Count == 0)
			return;

		GrowlHandle? reconcileHandle = null;
		if (showNotification)
		{
			reconcileHandle = await GlobalNotification.ShowProgressAsync(
				"Scanning for changes please wait...",
				subTitle: "Auto Sync",
				key: "auto-scan-reconcile",
				isIndeterminate: true);
		}

		var effectiveRoots = LibraryScanner.ComputeEffectiveRoots(libraries);
		var extensions = await LibraryScanner.GetEnabledExtensions();

		var options = new EnumerationOptions { RecurseSubdirectories = true };
		var onDisk = new Dictionary<string, (long FileSizeBytes, long LastModifiedUtc, long CreationTimeUtc)>(StringComparer.OrdinalIgnoreCase);

		foreach (var folder in effectiveRoots)
		{
			var files = Directory.EnumerateFiles(folder, "*.*", options)
								 .Where(file => extensions.Contains(Path.GetExtension(file).ToLower()));

			foreach (var file in files)
			{
				var fileInfo = new FileInfo(file);
				onDisk[file] = (fileInfo.Length, fileInfo.LastWriteTimeUtc.Ticks, fileInfo.CreationTimeUtc.Ticks);
			}
		}

		var trackedMeta = await DatabaseHelper.Instance.GetAllFileScanMeta();
		var tracked = trackedMeta.ToDictionary(m => m.Path, m => m, StringComparer.OrdinalIgnoreCase);

		var disappearedPaths = tracked.Keys.Where(p => !onDisk.ContainsKey(p)).ToList();
		var appearedPaths = onDisk.Keys.Where(p => !tracked.ContainsKey(p)).ToList();

		var disappeared = disappearedPaths.ToDictionary(p => p, p => tracked[p], StringComparer.OrdinalIgnoreCase);
		var appeared = appearedPaths.ToDictionary(p => p, p => onDisk[p], StringComparer.OrdinalIgnoreCase);

		var matchResult = RenameDetector.DetectRenamesAndMoves(disappeared, appeared);

		int failedChanges = 0;

		foreach (var (oldPath, newPath) in matchResult.Renames)
		{
			try
			{
				await FileChangeProcessor.ProcessFileChange(oldPath, FileChangeType.Renamed, newPath);
			}
			catch (Exception ex)
			{
				// A single failing file must not abort the pass: that would also skip the deletions,
				// the new files, the folder recount and the notification below.
				failedChanges++;
				GlobalNotification.Error($"Couldn't update the library entry for:\n{oldPath}\n{ex.Message}", subTitle: "Auto Sync", duration: TimeSpan.FromSeconds(15));
			}
		}

		if (matchResult.UnmatchedDisappeared.Count > 0)
		{
			try
			{
				await DatabaseHelper.Instance.DeleteSongsFromDB(matchResult.UnmatchedDisappeared);
				await DatabaseHelper.Instance.DeleteFileScanMeta(matchResult.UnmatchedDisappeared);
			}
			catch (Exception ex)
			{
				failedChanges++;
				GlobalNotification.Error($"Couldn't remove the missing tracks from the library.\n{ex.Message}", subTitle: "Auto Sync", duration: TimeSpan.FromSeconds(15));
			}
		}

		var modifiedPaths = onDisk.Keys
			.Where(p => tracked.ContainsKey(p))
			.Where(p => tracked[p].FileSizeBytes != onDisk[p].FileSizeBytes || tracked[p].LastModifiedUtc != onDisk[p].LastModifiedUtc)
			.ToList();

		try
		{
			await BatchProcessCreatedAndModified(matchResult.UnmatchedAppeared, modifiedPaths);
		}
		catch (Exception ex)
		{
			failedChanges++;
			GlobalNotification.Error($"Couldn't add the new or changed tracks to the library.\n{ex.Message}", subTitle: "Auto Sync", duration: TimeSpan.FromSeconds(15));
		}

		// onDisk holds every extension-matching file currently on disk — the same set a full scan counts —
		// so the folder stat can be recounted exactly, including folders emptied by deletions.
		await LibraryScanner.RefreshAutoScanResultMessage(LibraryScanner.CountFoldersFromPaths(onDisk.Keys));

		int totalChanges = matchResult.Renames.Count + matchResult.UnmatchedDisappeared.Count + matchResult.UnmatchedAppeared.Count + modifiedPaths.Count;

		if (showNotification)
		{
			if (failedChanges > 0)
				GlobalNotification.CompleteProgress(reconcileHandle, GrowlCardSeverity.Warning, $"{failedChanges} change(s) could not be applied. See the messages above.", subTitle: "Auto Sync", duration: TimeSpan.FromSeconds(8), key: "auto-scan-reconcile");
			else
				GlobalNotification.CompleteProgress(reconcileHandle, GrowlCardSeverity.Success, "All libraries are in sync", subTitle: "Auto Sync", duration: TimeSpan.FromSeconds(4), key: "auto-scan-reconcile");
		}
		else if (totalChanges > 0 && failedChanges == 0)
		{
			GlobalNotification.Success($"Auto Sync updated {totalChanges} track(s).", subTitle: "Auto Sync", duration: TimeSpan.FromSeconds(4), key: "auto-scan-summary");
		}
	}

	/// <summary>
	/// Adds the appeared files and refreshes the modified ones in one batched pass that reads the tags of every
	/// path in parallel.
	/// </summary>
	/// <remarks>
	/// A tracked path keeps its <see cref="Song.PlayCount"/> and <see cref="Song.DateLastPlayed"/>, so a modified
	/// file is a refresh rather than a new song; files at or below the ignore threshold and duplicates against the
	/// database or the batch are skipped.
	/// </remarks>
	/// <param name="createdPaths">Paths that appeared since the previous scan.</param>
	/// <param name="modifiedPaths">Tracked paths whose size or last write time changed.</param>
	/// <returns>A task that represents the asynchronous operation.</returns>
	private static async Task BatchProcessCreatedAndModified(List<string> createdPaths, List<string> modifiedPaths)
	{
		var allPaths = createdPaths.Concat(modifiedPaths).ToList();
		if (allPaths.Count == 0)
			return;

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		var ignoreTrackDuration = double.Parse(localSettings.Values[nameof(LocalSave.IgnoreTracksBelowDuration)]?.ToString() ?? "0");
		var ignoreDuplicates = bool.Parse(localSettings.Values[nameof(LocalSave.IgnoreDuplicateEnabled)]?.ToString() ?? "false");

		var existingSongs = (await DatabaseHelper.Instance.LoadSongsFromDB())
			.ToDictionary(s => s.Path, s => s, StringComparer.OrdinalIgnoreCase);

		var staged = new ConcurrentBag<(Song Song, FileScanMeta Meta, long Version)>();
		var pathsToDelete = new ConcurrentBag<string>();
		var uniqueMetadata = new ConcurrentDictionary<(string Title, string Artist, string Album), byte>();

		await Parallel.ForEachAsync(allPaths, async (filePath, ct) =>
		{
			long versionBefore = DatabaseHelper.Instance.GetPathTagVersion(filePath);
			var (song, succeeded) = await LibraryScanner.ExtractSongMetadata(filePath, ignoreTrackDuration);
			if (!succeeded) return;

			if (song.Duration <= ignoreTrackDuration)
			{
				if (existingSongs.ContainsKey(filePath))
					pathsToDelete.Add(filePath);
				return;
			}

			if (existingSongs.TryGetValue(filePath, out var existingSong))
			{
				await DatabaseHelper.Instance.PreservePendingTagsAsync(song, existingSong);
				song.PlayCount = existingSong.PlayCount;
				song.DateLastPlayed = existingSong.DateLastPlayed;
			}

			if (ignoreDuplicates)
			{
				bool dupInDb = await DatabaseHelper.Instance.SongMetadataExists(song.Title, song.Artists, song.Album, excludePath: filePath);
				bool dupInBatch = !uniqueMetadata.TryAdd((song.Title, song.Artists, song.Album), 0);
				if (dupInDb || dupInBatch) return;
			}

			staged.Add((song, LibraryScanner.BuildFileScanMeta(filePath), versionBefore));
		});

		if (pathsToDelete.Count > 0)
		{
			var deleteList = pathsToDelete.ToList();
			await DatabaseHelper.Instance.DeleteSongsFromDB(deleteList);
			await DatabaseHelper.Instance.DeleteFileScanMeta(deleteList);
		}

		var songsToUpsert = new List<Song>();
		var metaToUpsert = new List<FileScanMeta>();
		foreach (var item in staged)
		{
			if (DatabaseHelper.Instance.GetPathTagVersion(item.Song.Path) == item.Version)
			{
				songsToUpsert.Add(item.Song);
				metaToUpsert.Add(item.Meta);
			}
		}

		if (songsToUpsert.Count > 0)
		{
			await DatabaseHelper.Instance.InsertMultipleSongs(songsToUpsert);
			await DatabaseHelper.Instance.UpdateFileScanMeta(metaToUpsert);
		}
	}
}
