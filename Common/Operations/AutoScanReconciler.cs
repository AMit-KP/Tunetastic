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

		var onDisk = new Dictionary<string, (long FileSizeBytes, long LastModifiedUtc, long CreationTimeUtc)>(StringComparer.OrdinalIgnoreCase);
		var lrcStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		List<string> effectiveRoots;
		try
		{
			effectiveRoots = LibraryScanner.ComputeEffectiveRoots(libraries);
			var extensions = await LibraryScanner.GetEnabledExtensions();

			var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, MaxRecursionDepth = 128 };

			foreach (var folder in effectiveRoots)
			{
				foreach (var file in Directory.EnumerateFiles(folder, "*.*", options))
				{
					var ext = Path.GetExtension(file);
					if (ext.Equals(".lrc", StringComparison.OrdinalIgnoreCase))
					{
						var stem = Path.ChangeExtension(file, null);
						if (!string.IsNullOrEmpty(stem))
							lrcStems.Add(stem);
						continue;
					}

					if (!extensions.Contains(ext.ToLower()))
						continue;

					var fileInfo = new FileInfo(file);
					onDisk[file] = (fileInfo.Length, fileInfo.LastWriteTimeUtc.Ticks, fileInfo.CreationTimeUtc.Ticks);
				}
			}
		}
		catch (Exception ex)
		{
			if (showNotification)
				GlobalNotification.CompleteProgress(reconcileHandle, GrowlCardSeverity.Error, $"Couldn't scan the libraries.\n{ex.Message}", subTitle: "Auto Sync", duration: TimeSpan.FromSeconds(15), key: "auto-scan-reconcile");
			throw;
		}

		var trackedMeta = await DatabaseHelper.Instance.GetAllFileScanMeta();
		var tracked = trackedMeta.ToDictionary(m => m.Path, m => m, StringComparer.OrdinalIgnoreCase);

		var disappearedPaths = tracked.Keys.Where(p => !onDisk.ContainsKey(p)).ToList();
		var appearedPaths = onDisk.Keys.Where(p => !tracked.ContainsKey(p)).ToList();

		var disappeared = disappearedPaths.ToDictionary(p => p, p => tracked[p], StringComparer.OrdinalIgnoreCase);
		var appeared = appearedPaths.ToDictionary(p => p, p => onDisk[p], StringComparer.OrdinalIgnoreCase);

		var matchResult = RenameDetector.DetectRenamesAndMoves(disappeared, appeared);

		int failedChanges = 0;
		int updatedCount = 0;

		foreach (var (oldPath, newPath) in matchResult.Renames)
		{
			try
			{
				await FileChangeProcessor.ProcessFileChange(oldPath, FileChangeType.Renamed, newPath);
				updatedCount++;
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
				updatedCount += matchResult.UnmatchedDisappeared.Count;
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

		var deferredPaths = new List<string>();
		try
		{
			int batchAppliedCount;
			(batchAppliedCount, deferredPaths) = await BatchProcessCreatedAndModified(matchResult.UnmatchedAppeared, modifiedPaths);
			updatedCount += batchAppliedCount;
		}
		catch (Exception ex)
		{
			failedChanges++;
			GlobalNotification.Error($"Couldn't add the new or changed tracks to the library.\n{ex.Message}", subTitle: "Auto Sync", duration: TimeSpan.FromSeconds(15));
		}

		// Reconcile external .lrc flags for tracks whose sidecar .lrc appeared, changed, or vanished while offline.
		try
		{
			var lrcUpdates = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
			var songs = await DatabaseHelper.Instance.LoadSongsFromDB();
			foreach (var song in songs)
			{
				var songDir = Path.GetDirectoryName(song.Path);
				bool insideEnumeratedRoot = !string.IsNullOrEmpty(songDir) &&
					effectiveRoots.Any(root => LibraryScanner.IsSameOrNestedPath(songDir, root));
				var stem = Path.ChangeExtension(song.Path, null);
				bool lrcExists = !string.IsNullOrEmpty(stem) && lrcStems.Contains(stem);
				bool currentlyMarked = ((LyricsFlags)song.LyricsFlags).HasFlag(LyricsFlags.ExternalLrc);

				if (lrcExists || !insideEnumeratedRoot)
				{
					LrcParser.TryLoadExternalLrc(song.Path, out var lrcStatus);
					if (lrcStatus == ExternalLrcReadStatus.ReadFailed)
					{
						LibraryWatcherService.QueueExternalLrcRetry(Path.ChangeExtension(song.Path, ".lrc"));
						continue;
					}

					bool isValid = lrcStatus == ExternalLrcReadStatus.Valid;
					if (isValid != currentlyMarked)
						lrcUpdates[song.Path] = isValid;
				}
				else if (currentlyMarked)
				{
					lrcUpdates[song.Path] = false;
				}
			}

			if (lrcUpdates.Count > 0)
				await DatabaseHelper.Instance.UpdateSongExternalLrcFlagsBatchAsync(lrcUpdates);
		}
		catch (Exception ex)
		{
			failedChanges++;
			GlobalNotification.Error($"Couldn't reconcile external .lrc files.\n{ex.Message}", subTitle: "Auto Sync", duration: TimeSpan.FromSeconds(15));
		}

		// onDisk holds every extension-matching file currently on disk — the same set a full scan counts —
		// so the folder stat can be recounted exactly, including folders emptied by deletions.
		await LibraryScanner.RefreshAutoScanResultMessage(LibraryScanner.CountFoldersFromPaths(onDisk.Keys));

		int deferredCount = deferredPaths.Count;
		int unresolvedChanges = failedChanges + deferredCount;

		if (showNotification)
		{
			if (unresolvedChanges > 0)
			{
				string message = (failedChanges, deferredCount) switch
				{
					( > 0, > 0) => $"{failedChanges} change(s) could not be applied and {deferredCount} track(s) were deferred due to concurrent tag updates.",
					( > 0, 0) => $"{failedChanges} change(s) could not be applied. See the messages above.",
					_ => $"{deferredCount} track(s) were skipped due to concurrent tag updates and will sync on the next scan."
				};
				GlobalNotification.CompleteProgress(reconcileHandle, GrowlCardSeverity.Warning, message, subTitle: "Auto Sync", duration: TimeSpan.FromSeconds(8), key: "auto-scan-reconcile");
			}
			else
			{
				GlobalNotification.CompleteProgress(reconcileHandle, GrowlCardSeverity.Success, "All libraries are in sync", subTitle: "Auto Sync", duration: TimeSpan.FromSeconds(4), key: "auto-scan-reconcile");
			}
		}
		else if (deferredCount > 0)
		{
			string summary = updatedCount > 0
				? $"Auto Sync updated {updatedCount} track(s); {deferredCount} track(s) deferred due to concurrent tag updates."
				: $"{deferredCount} track(s) were deferred due to concurrent tag updates and will sync on the next scan.";
			GlobalNotification.Warning(summary, subTitle: "Auto Sync", duration: TimeSpan.FromSeconds(6), key: "auto-scan-summary");
		}
		else if (updatedCount > 0 && failedChanges == 0)
		{
			GlobalNotification.Success($"Auto Sync updated {updatedCount} track(s).", subTitle: "Auto Sync", duration: TimeSpan.FromSeconds(4), key: "auto-scan-summary");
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
	private static async Task<(int AppliedCount, List<string> DeferredPaths)> BatchProcessCreatedAndModified(List<string> createdPaths, List<string> modifiedPaths)
	{
		var remainingPaths = createdPaths.Concat(modifiedPaths).ToList();
		if (remainingPaths.Count == 0)
			return (0, []);

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		var ignoreTrackDuration = double.Parse(localSettings.Values[nameof(LocalSave.IgnoreTracksBelowDuration)]?.ToString() ?? "0");
		var ignoreDuplicates = bool.Parse(localSettings.Values[nameof(LocalSave.IgnoreDuplicateEnabled)]?.ToString() ?? "false");

		int appliedCount = 0;
		const int maxAttempts = 2;
		for (int attempt = 0; attempt < maxAttempts && remainingPaths.Count > 0; attempt++)
		{
			var baselineVersions = remainingPaths
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToDictionary(p => p, DatabaseHelper.Instance.GetPathTagVersion, StringComparer.OrdinalIgnoreCase);

			var existingSongs = (await DatabaseHelper.Instance.LoadSongsFromDB())
				.ToDictionary(s => s.Path, s => s, StringComparer.OrdinalIgnoreCase);

			var staged = new ConcurrentBag<(Song Song, FileScanMeta Meta, long Version)>();
			var pathsToDelete = new ConcurrentBag<string>();
			var uniqueMetadata = new ConcurrentDictionary<(string Title, string Artist, string Album), byte>();

			await Parallel.ForEachAsync(remainingPaths, async (filePath, ct) =>
			{
				long versionBefore = baselineVersions[filePath];
				var (song, succeeded) = await LibraryScanner.ExtractSongMetadata(filePath, ignoreTrackDuration);
				if (!succeeded) return;

				if (song.Duration <= ignoreTrackDuration)
				{
					if (existingSongs.ContainsKey(filePath))
						pathsToDelete.Add(filePath);
					return;
				}

				var existingSong = existingSongs.TryGetValue(filePath, out var libSong)
					? libSong
					: await DatabaseHelper.Instance.GetSongByPath(filePath);
				if (existingSong != null)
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
				appliedCount += deleteList.Count;
			}

			if (staged.IsEmpty)
				return (appliedCount, []);

			var stagedList = staged.ToList();
			remainingPaths = await DatabaseHelper.Instance.UpsertSongsAndMetaIfVersionMatchesAsync(stagedList);
			appliedCount += Math.Max(0, stagedList.Count - remainingPaths.Count);
		}

		return (appliedCount, remainingPaths);
	}
}
