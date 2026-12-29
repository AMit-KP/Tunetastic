using System.Collections.Concurrent;
using Tunetastic.Common.Services.SettingsBackup;
using Windows.Storage;

namespace Tunetastic.Common.Operations;

/// <summary>
/// Provides services for managing and updating metadata related to music libraries in the application.
/// </summary>
public class LibraryScanner
{
	private static Task? _scanTask;
	private static bool _isScanning = false;
	private static int _fullScanRunning = 0;

	/// <summary>
	/// Indicates whether a music library scan is currently in progress.
	/// </summary>
	/// <remarks>
	/// This property returns a boolean value to check the scanning state of the music library.
	/// Useful for preventing overlapping scan operations or triggering UI updates based
	/// on the scanning state.
	/// </remarks>
	public static bool IsScanning => _isScanning;

	/// <summary>
	/// Represents the progress of the library scanning operation as a percentage.
	/// </summary>
	/// <remarks>
	/// This property indicates the current state of the scan process, ranging from 0 to 100,
	/// where 0 represents the beginning and 100 signifies completion. It is updated dynamically
	/// during the scanning of music libraries and can be used to provide feedback to the user
	/// about the scan's progress.
	/// </remarks>
	public static double ScanProgress { get; private set; } = 0;

	/// <summary>
	/// Represents a human-readable description of the current library scanning phase.
	/// </summary>
	public static string ScanStatus { get; private set; } = string.Empty;

	/// <summary>
	/// Stops active file watchers, runs a full library scan, and restarts watchers if Auto Sync is enabled.
	/// </summary>
	public static async Task RunFullScanAsync()
	{
		if (IsScanning || Interlocked.CompareExchange(ref _fullScanRunning, 1, 0) != 0)
			return;

		try
		{
			await LibraryWatcherService.StopWatching(drainPending: false);
			await new LibraryScanner().UpdateMetaData();
		}
		finally
		{
			try
			{
				if (!IsScanning)
					await AutoScanService.ResumeIfEnabled();
			}
			finally
			{
				Volatile.Write(ref _fullScanRunning, 0);
			}
		}
	}

	/// <summary>
	/// Performs an asynchronous metadata update operation on the music libraries stored in the system.
	/// Ensures that simultaneous scanning operations are avoided and updates the global notifications
	/// based on the outcome of the scanning process.
	/// </summary>
	/// <returns>
	/// A <see cref="Task"/> that represents the asynchronous operation of updating metadata.
	/// The operation updates notification messages such as "Info," "Warning," or "Error" and resets
	/// the music player state upon completion.
	/// </returns>
	public async Task UpdateMetaData()
	{
		if (IsScanning) return;

		_isScanning = true;
		GrowlHandle? scanHandle = null;
		bool handleCompleted = false;
		try
		{
			GlobalNotification.Dismiss("full-scan-needed");
			string type = "";
			string message = "";
			List<string> failedFiles = [];
			List<string> scannedLibraries = [];

			scanHandle = await GlobalNotification.ShowProgressAsync(
				"Scanning music libraries...",
				subTitle: "Library Scan",
				key: "library-scan",
				progressType: GrowlCardProgressType.Bar,
				progress: 0);

			_scanTask = Task.Run(async () =>
			{
				(type, message, failedFiles, scannedLibraries) = await ScanLibraries(scanHandle);
			});

			await _scanTask;

			if (failedFiles.Count > 0)
			{
				var preview = string.Join("\n", failedFiles.Take(3).Select(Path.GetFileName));
				string failSummary = failedFiles.Count == 1
					? $"Failed to read metadata for:\n{failedFiles[0]}"
					: $"Failed to read metadata for {failedFiles.Count} files:\n{preview}" + (failedFiles.Count > 3 ? $"\n...and {failedFiles.Count - 3} more." : string.Empty);

				NotificationAction[]? copyAction = failedFiles.Count > 1
					? [new NotificationAction("Copy Paths", () =>
					{
						var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
						pkg.SetText(string.Join(Environment.NewLine, failedFiles));
						Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
					})]
					: null;

				GlobalNotification.Error(
					failSummary,
					subTitle: "Metadata Read Failed",
					duration: TimeSpan.FromSeconds(15),
					key: "scan-failed-files",
					actions: copyAction);
			}

			switch (type)
			{
				case "Success":
				case "Warning":
					try
					{
						await DatabaseHelper.Instance.MarkLibrariesScannedAsync(scannedLibraries);
					}
					catch (Exception ex)
					{
						GlobalNotification.Error(
							$"Scan finished, but could not mark libraries as scanned: {ex.Message}",
							subTitle: "Library Scan",
							duration: TimeSpan.FromSeconds(15),
							key: "library-scan-mark-error");
					}

					GlobalNotification.CompleteProgress(
						scanHandle,
						type == "Success" ? GrowlCardSeverity.Success : GrowlCardSeverity.Warning,
						message,
						subTitle: "Library Scan",
						duration: TimeSpan.FromSeconds(type == "Success" ? 8 : 10),
						key: "library-scan");
					handleCompleted = true;
					break;
				case "Error":
					GlobalNotification.CompleteProgress(scanHandle, GrowlCardSeverity.Error, message, subTitle: "Library Scan", duration: TimeSpan.FromSeconds(15), key: "library-scan");
					handleCompleted = true;
					break;
				default:
					scanHandle?.Close();
					handleCompleted = true;
					break;
			}
		}
		finally
		{
			if (!handleCompleted)
				scanHandle?.Close();

			_isScanning = false;
			FolderOperations.InvalidateCache();
			MusicPlayer.Instance.ResetOrReloadPlayer();
			TaskbarHelper.SetProgressState(App.Hwnd, TaskbarStates.NoProgress);
		}
	}

	/// <summary>
	/// Scans the music libraries to identify and process audio files, applying filters such as
	/// file format and optional configurations for ignoring duplicates or tracks below a certain duration.
	/// Updates the local settings and notifies the user with the scan results.
	/// Processes files in parallel (DOP=4) to fully utilize multi-core CPUs and SSDs.
	/// </summary>
	/// <returns>
	/// A <see cref="Task"/> that represents the asynchronous operation of scanning the music libraries.
	/// </returns>
	private async Task<(string, string, List<string>, List<string>)> ScanLibraries(GrowlHandle? scanHandle = null)
	{
		void SetScanState(double progress, string status, bool notify = true)
		{
			ScanProgress = progress;
			ScanStatus = status;
			TaskbarHelper.SetProgressValue(App.Hwnd, progress, 100);
			if (notify)
				scanHandle?.Update(progress: progress, message: status);
		}

		TaskbarHelper.SetProgressState(App.Hwnd, TaskbarStates.Normal);
		SetScanState(0, "Preparing library scan...");
		var audioFiles = new HashSet<string>();
		var foldersWithMusic = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		var libraries = new List<string>();

		foreach (LibraryModel library in await DatabaseHelper.Instance.GetAllLibraries())
		{
			libraries.Add(library.Path);
		}

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		var ignoreTrackDuration = double.Parse(localSettings.Values[nameof(LocalSave.IgnoreTracksBelowDuration)]?.ToString() ?? "0");
		var ignoreDuplicates = bool.Parse(localSettings.Values[nameof(LocalSave.IgnoreDuplicateEnabled)]?.ToString() ?? "false");

		var extensions = await GetEnabledExtensions();

		using var thumbnailSession = CoverArtHelper.CreateThumbnailBackupSession();


		SetScanState(0.5, "Discovering audio files...");

		if (libraries?.Count > 0)
		{
			var availableLibraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var uniqueFolders = ComputeEffectiveRoots(libraries, availableLibraries);

			var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, MaxRecursionDepth = 128 };

			foreach (var folder in uniqueFolders)
			{
				var files = Directory.EnumerateFiles(folder, "*.*", options)
									 .Where(file => extensions.Contains(Path.GetExtension(file).ToLower()));

				foreach (var file in files)
				{
					audioFiles.Add(file);
					foldersWithMusic.Add(Path.GetDirectoryName(file)!);
				}
			}

			// Thread-safe collections for parallel processing
			var songsContainer = new ConcurrentBag<Song>();
			var expectedTagVersions = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
			var scanMetaByPath = new ConcurrentDictionary<string, FileScanMeta>(StringComparer.OrdinalIgnoreCase);

			int processedFiles = 0;
			int totalFiles = audioFiles.Count;
			SetScanState(1, totalFiles > 0 ? $"Scanning tracks (0/{totalFiles})..." : "Finalizing scan...");
			int lastNotifiedPercent = -1;
			object progressNotifyLock = new();

			// Detect the storage type of the first library's drive and pick an
			// appropriate DOP. HDD must stay sequential (DOP=1) to avoid thrashing;
			// SATA SSD can saturate its queue at DOP=4; NVMe benefits from DOP=8.
			string probePath = uniqueFolders.Count > 0 ? uniqueFolders[0] : audioFiles.First();
			DiskKind diskKind = DiskSpeedDetector.GetDiskKind(probePath);
			int dop = DiskSpeedDetector.DopForKind(diskKind);

			var failedFiles = new ConcurrentBag<string>();
			// Parallel.ForEachAsync: DOP is chosen per detected storage type.
			// Each file is independent — no shared mutable state except the
			// thread-safe collections above.
			await Parallel.ForEachAsync(
				audioFiles,
				new ParallelOptions { MaxDegreeOfParallelism = dop },
				async (filePath, ct) =>
				{
					long versionBefore = DatabaseHelper.Instance.GetPathTagVersion(filePath);
					var (song, succeeded) = await ExtractSongMetadata(filePath, ignoreTrackDuration);

					if (!succeeded)
					{
						failedFiles.Add(filePath);
					}

					if (song.Duration > ignoreTrackDuration)
					{
						songsContainer.Add(song);
						expectedTagVersions[filePath] = versionBefore;
						scanMetaByPath[filePath] = BuildFileScanMeta(filePath);
					}

					// Atomically increment counter; update taskbar every 10 files to
					// avoid hammering the UI thread from 4 concurrent workers.
					int current = Interlocked.Increment(ref processedFiles);
					if (current % 10 == 0 || current == totalFiles)
					{
						double progress = Math.Round(2 + ((double)(current * 97) / totalFiles), 2);
						string status = $"Scanning tracks ({current}/{totalFiles})...";

						int wholePercent = (int)progress;
						bool shouldNotify = false;
						lock (progressNotifyLock)
						{
							if (wholePercent > lastNotifiedPercent || current == totalFiles)
							{
								lastNotifiedPercent = wholePercent;
								shouldNotify = true;
							}
						}

						SetScanState(progress, status, shouldNotify);
					}
				}
			);

			int songsCount = 0;
			try
			{
				SetScanState(99, "Updating library database...");
				songsCount = await AutoBackupService.RunWithBackupLockAsync(async () =>
				{
					int savedCount = await DatabaseHelper.Instance.UpdateSongsDatabase(
						songsContainer.ToList(), thumbnailSession, expectedTagVersions, scanMetaByPath, ignoreDuplicates, ignoreTrackDuration);
					await DatabaseHelper.Instance.ClearExternalSongsAsync();
					await DatabaseHelper.Instance.WipeFileScanMeta();
					await DatabaseHelper.Instance.UpdateFileScanMeta(scanMetaByPath.Values.ToList());
					return savedCount;
				});
				thumbnailSession.Commit();
				CoverImageConverter.ClearCache();
			}
			catch (Exception)
			{
				// Never wipe the library on a failed scan: the failure can be transient (e.g. a locked
				// database while another process writes), and deleting everything destroys data that the
				// scan never touched. Leave the previous library and thumbnail covers in place and report the failure.
				thumbnailSession.Rollback();
				await RefreshAutoScanResultMessage(message: "Library scan failed; kept the existing library.");
				TaskbarHelper.SetProgressState(App.Hwnd, TaskbarStates.Error);
				return ("Error", "Library scan failed; kept the existing library.", failedFiles.ToList(), []);
			}

			var librariesCount = libraries.Count;
			var scannedLibraries = libraries
				.Where(lib => availableLibraries.Contains(lib) && uniqueFolders.Any(root => IsSameOrNestedPath(lib, root)))
				.ToList();
			var foldersCount = foldersWithMusic.Count;
			extensions = null!;
			uniqueFolders = null!;
			libraries = null!;
			foldersWithMusic = null!;

			await RefreshAutoScanResultMessage(foldersCount);
			SetScanState(100, "Finalizing scan...");
			await Task.Delay(10);
			return ("Success", "Library scan completed.\nLibraries: " + librariesCount + "\nFolders: " + foldersCount + "\nSongs/Tracks: " + songsCount, failedFiles.ToList(), scannedLibraries);
		}
		else
		{
			thumbnailSession.Commit();
			CoverImageConverter.ClearCache();
			await DatabaseHelper.Instance.DeleteAllSongsFromDB();
			await DatabaseHelper.Instance.WipeFileScanMeta();
			await RefreshAutoScanResultMessage(0, "No libraries found");
			TaskbarHelper.SetProgressState(App.Hwnd, TaskbarStates.Error);
			return ("Warning", "No libraries found. Please add atleast one library.", [], []);
		}
	}

	/// <summary>
	/// Extracts song metadata from an audio file using TagLib, falling back to the Flyleaf player when the
	/// duration cannot be read from tags and building a partial song from file-system data when reading fails.
	/// </summary>
	/// <remarks>
	/// When TagLib reports a duration of zero or less, a temporary Flyleaf <c>Player</c> probes the real
	/// duration and the player type is forced to "Flyleaf". When TagLib throws, a fallback song is built from
	/// the file name with "Unknown" placeholders.
	/// </remarks>
	/// <param name="filePath">The full path to the audio file to read.</param>
	/// <param name="ignoreTrackDuration">
	/// Tracks of this duration or shorter (in seconds) are filtered out by the caller.
	/// </param>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result contains the extracted
	/// <see cref="Song"/> and a flag telling whether the metadata was read successfully.
	/// </returns>
	internal static async Task<(Song song, bool succeeded)> ExtractSongMetadata(string filePath, double ignoreTrackDuration)
	{
		try
		{
			var fileInfo = new FileInfo(filePath);
			long extractedFileSizeBytes = fileInfo.Exists ? fileInfo.Length : 0;
			long extractedLastWriteUtcTicks = fileInfo.Exists ? fileInfo.LastWriteTimeUtc.Ticks : 0;
			using var audioModel = TagLib.File.Create(filePath);

			var lyricsFlags = LrcParser.ComputeLyricsFlags(audioModel.Tag.Lyrics, filePath, out var lrcStatus);
			if (lrcStatus == ExternalLrcReadStatus.ReadFailed)
				LibraryWatcherService.QueueExternalLrcRetry(Path.ChangeExtension(filePath, ".lrc"));

			var song = new Song
			{
				Title = audioModel.Tag.Title ?? Path.GetFileNameWithoutExtension(filePath),
				Album = audioModel.Tag.Album ?? "Unknown Album",
				Artists = audioModel.Tag.Performers?.FirstOrDefault(p => !string.IsNullOrEmpty(p)) ?? "Unknown Artist",
				Duration = audioModel.Properties.Duration.TotalSeconds,
				Path = filePath,
				Year = audioModel.Tag.Year <= 0 ? "Unknown Year" : audioModel.Tag.Year.ToString(),
				Genre = audioModel.Tag.Genres?.FirstOrDefault(g => !string.IsNullOrEmpty(g)) ?? "Unknown Genre",
				Track = (int)audioModel.Tag.Track,
				Cover = audioModel.Tag.Pictures?.Length > 0
					? CoverArtHelper.CreateThumbnailImage(ThumbnailFolder.AllSongView, audioModel.Tag.Pictures, 300)
					: CoverArtHelper.GetOrCreateDefaultCover(ThumbnailFolder.AllSongView, 300),
				Lyrics = audioModel.Tag.Lyrics,
				LyricsFlags = (int)lyricsFlags,
				ExternalLrcReadFailed = lrcStatus == ExternalLrcReadStatus.ReadFailed,
				DateAdded = fileInfo.LastWriteTime,
				Extension = fileInfo.Extension,
				AudioCodecDescription = audioModel.Properties.Description,
				AudioSampleRate = audioModel.Properties.AudioSampleRate != 0 ? audioModel.Properties.AudioSampleRate.ToString() + " Hz" : null,
				AudioBitrate = audioModel.Properties.AudioBitrate != 0 ? audioModel.Properties.AudioBitrate.ToString() + " kbps" : null,
				AudioChannels = audioModel.Properties.AudioChannels switch
				{
					1 => "Mono",
					2 => "Stereo",
					4 => "Quadraphonic",
					5 => "Surround 5.0",
					6 => "Surround 5.1",
					7 => "Surround 6.1",
					8 => "Surround 7.1",
					>= 9 => "Immersive",
					_ => null
				},
				FileSize = fileInfo.Length switch
				{
					>= 1L << 40 => $"{fileInfo.Length / Math.Pow(1024, 4):0.##} TB",
					>= 1L << 30 => $"{fileInfo.Length / Math.Pow(1024, 3):0.##} GB",
					>= 1L << 20 => $"{fileInfo.Length / Math.Pow(1024, 2):0.##} MB",
					>= 1L << 10 => $"{fileInfo.Length / 1024d:0.##} KB",
					_ => $"{fileInfo.Length} B"
				},
				ExtractedFileSizeBytes = extractedFileSizeBytes,
				ExtractedLastWriteTimeUtcTicks = extractedLastWriteUtcTicks
			};

			song.PlayerType = DeterminePlayerType(song.AudioCodecDescription, filePath);

			if (song.Duration <= 0)
			{
				var d = FFmpegProbe.GetDuration(filePath);
				if (d is { } dur && dur > TimeSpan.Zero)
					song.Duration = dur.TotalSeconds;
			}

			return (song, true);
		}
		catch (Exception)
		{
			double duration = 0;
			try
			{
				var file = await StorageFile.GetFileFromPathAsync(filePath);
				var music = await file.Properties.GetMusicPropertiesAsync();

				duration = music.Duration.TotalSeconds;
			}
			catch (Exception)
			{
				duration = 0;
			}
			var fallbackLyricsFlags = LrcParser.ComputeLyricsFlags(null, filePath, out var fallbackLrcStatus);
			if (fallbackLrcStatus == ExternalLrcReadStatus.ReadFailed)
				LibraryWatcherService.QueueExternalLrcRetry(Path.ChangeExtension(filePath, ".lrc"));

			var fileInfo = new FileInfo(filePath);
			var song = new Song
			{
				Title = Path.GetFileNameWithoutExtension(filePath),
				Album = "Unknown Album",
				Artists = "Unknown Artist",
				Duration = duration,
				Path = filePath,
				Year = "Unknown Year",
				Genre = "Unknown Genre",
				Cover = CoverArtHelper.GetOrCreateDefaultCover(ThumbnailFolder.AllSongView, 300),
				LyricsFlags = (int)fallbackLyricsFlags,
				ExternalLrcReadFailed = fallbackLrcStatus == ExternalLrcReadStatus.ReadFailed,
				DateAdded = fileInfo.LastWriteTime,
				Extension = fileInfo.Extension,
				ExtractedFileSizeBytes = fileInfo.Exists ? fileInfo.Length : 0,
				ExtractedLastWriteTimeUtcTicks = fileInfo.Exists ? fileInfo.LastWriteTimeUtc.Ticks : 0
			};
			return (song, false);
		}
	}

	/// <summary>
	/// Captures the file system state of the file at <paramref name="filePath"/> as a
	/// <see cref="FileScanMeta"/> row, so later incremental passes can detect created, modified, renamed and
	/// deleted files without re-reading their tags.
	/// </summary>
	/// <remarks>
	/// Compared against the current disk state by <see cref="RenameDetector.DetectRenamesAndMoves"/>. All
	/// timestamps are UTC ticks, which keeps the comparison valid across time zones and daylight-saving changes.
	/// </remarks>
	/// <param name="filePath">The full path of the file to snapshot.</param>
	/// <returns>
	/// A <see cref="FileScanMeta"/> holding the path, last write time, creation time, size in bytes and the
	/// current UTC time.
	/// </returns>
	internal static FileScanMeta BuildFileScanMeta(string filePath)
	{
		var fileInfo = new FileInfo(filePath);
		return new FileScanMeta
		{
			Path = filePath,
			LastModifiedUtc = fileInfo.LastWriteTimeUtc.Ticks,
			CreationTimeUtc = fileInfo.CreationTimeUtc.Ticks,
			FileSizeBytes = fileInfo.Length,
			LastScannedUtc = DateTime.UtcNow.Ticks
		};
	}

	/// <summary>
	/// Reduces the configured library paths to the smallest set of root folders that still covers all of them,
	/// dropping every library that is itself a library or lives inside one already accepted.
	/// </summary>
	/// <remarks>
	/// Paths are sorted by length first, so a parent folder is always evaluated before its children. Library
	/// folders that no longer exist are reported through <see cref="GlobalNotification"/> and left out.
	/// </remarks>
	/// <param name="libraries">The library root paths as persisted in the database.</param>
	/// <param name="availableLibraries">Optional set populated with every library path that existed during discovery (including available nested libraries).</param>
	/// <returns>The distinct effective roots to enumerate, ordered by path length ascending.</returns>
	internal static List<string> ComputeEffectiveRoots(List<string> libraries, HashSet<string>? availableLibraries = null)
	{
		libraries = libraries.OrderBy(f => f.Length).ToList();

		var uniqueFolders = new List<string>();
		foreach (var folder in libraries)
		{
			if (!Directory.Exists(folder))
			{
				GlobalNotification.Error(
					"Library folder not found: " + folder + "\nFolder might be removed/renamed from system.",
					subTitle: "Missing Library Folder",
					duration: TimeSpan.FromSeconds(15),
					actions:
					[
						new NotificationAction("Open Settings", () =>
						{
							MainWindow._instance?.RestoreFromTrayOrTaskbar();
							App.Current.NavService.NavigateTo(typeof(SettingsPage));
						})
					]);
			}
			else
			{
				availableLibraries?.Add(folder);
				if (!uniqueFolders.Any(parent => IsSameOrNestedPath(folder, parent)))
					uniqueFolders.Add(folder);
			}
		}
		return uniqueFolders;
	}

	/// <summary>
	/// Determines whether <paramref name="path"/> is the same folder as <paramref name="parent"/> or lives
	/// beneath it.
	/// </summary>
	/// <remarks>
	/// The comparison is separator aware, so sibling folders that only share a name prefix
	/// (e.g. "D:\Music" and "D:\Music2") are not mistaken for nested ones and silently dropped.
	/// </remarks>
	internal static bool IsSameOrNestedPath(string path, string parent)
	{
		var trimmedParent = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

		return string.Equals(path, trimmedParent, StringComparison.OrdinalIgnoreCase)
			|| path.StartsWith(trimmedParent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Reads the audio formats configured in Settings and returns the file extensions that are currently
	/// enabled for scanning.
	/// </summary>
	/// <remarks>
	/// Extensions are stored in lower case with a leading dot, matching the comparison the callers use while
	/// enumerating files. <c>".mp3"</c> is returned when no format is enabled, so a scan never silently finds
	/// nothing.
	/// </remarks>
	/// <returns>
	/// A task whose result is the list of enabled file extensions, or a list containing only <c>".mp3"</c>.
	/// </returns>
	internal static async Task<List<string>> GetEnabledExtensions()
	{
		var formatList = await DatabaseHelper.Instance.GetAllMusicFormats();

		List<string> extensions = new();
		foreach (var format in formatList)
			if (format.Enabled) extensions.Add(format.Extension);

		if (extensions.Count == 0) extensions.Add(".mp3");
		return extensions;
	}

	/// <summary>
	/// Counts the distinct folders that directly contain at least one of the given tracks with an enabled
	/// extension. Used by incremental auto-scan passes, which never walk the library tree and therefore
	/// cannot recount folders from the file system like a full scan does.
	/// </summary>
	internal static int CountFoldersFromPaths(IEnumerable<string> trackedPaths)
	{
		var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var path in trackedPaths)
		{
			var directory = Path.GetDirectoryName(path);
			if (!string.IsNullOrEmpty(directory))
				folders.Add(directory);
		}
		return folders.Count;
	}

	/// <summary>
	/// Refreshes the persisted scan result values (library count, folder count, songs count and last scan
	/// time) and stores the situational scan result message. A scan that finished without problems clears
	/// the message, while the failure paths pass one in ("No libraries found", "No tracks could be added").
	/// </summary>
	/// <remarks>
	/// <paramref name="folderCount"/> is only supplied by full scans, which are the only passes that walk
	/// the library tree; the incremental auto-scan callers omit it so the last counted value is kept.
	/// </remarks>
	/// <param name="folderCount">
	/// The number of sub folders that directly contain at least one track with an enabled extension,
	/// or null to keep the previously stored value.
	/// </param>
	/// <param name="message">The message describing the scan outcome, or null when the scan succeeded.</param>
	internal static async Task RefreshAutoScanResultMessage(int? folderCount = null, string? message = null)
	{
		var librariesCount = (await DatabaseHelper.Instance.GetAllLibraries()).Count;
		var songsCount = await DatabaseHelper.Instance.GetSongsCount();
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;

		localSettings.Values[nameof(LocalSave.ScanResult_LibraryCount)] = librariesCount;
		localSettings.Values[nameof(LocalSave.ScanResult_SongsCount)] = songsCount;

		if (folderCount.HasValue)
			localSettings.Values[nameof(LocalSave.ScanResult_FolderCount)] = folderCount.Value;

		localSettings.Values[nameof(LocalSave.ScanResult_Time)] = new DateFormatConverter().Convert(DateTime.Now, null, "dddd, dd MMMM yyyy 'at' hh:mm:ss tt", null).ToString();

		if (string.IsNullOrEmpty(message))
			localSettings.Values.Remove(nameof(LocalSave.ScanResult_Message));
		else
			localSettings.Values[nameof(LocalSave.ScanResult_Message)] = message;
	}

	/// <summary>
	/// Determines the appropriate player type ("Windows" or "Flyleaf") for a given audio file,
	/// based on its file extension and codec description.
	/// </summary>
	/// <param name="codecDescription">
	/// The codec description string, typically obtained from TagLib, which provides information about the audio codec.
	/// </param>
	/// <param name="filePath">
	/// The full path to the audio file whose player type is to be determined.
	/// </param>
	/// <returns>
	/// Returns "Windows" if the file is best handled by the Windows-native player, or "Flyleaf" if it requires the Flyleaf player.
	/// </returns>
	internal static string DeterminePlayerType(string? codecDescription, string filePath)
	{
		var ext = System.IO.Path.GetExtension(filePath).ToLowerInvariant();

		switch (ext)
		{
			// Unambiguous Windows-native extensions
			case ".mp3":
			case ".mp2":
			case ".wma":
			case ".asf":
			case ".mid":
			case ".midi":
			case ".kar":
			case ".rmi":
				return "Windows";

			// Unambiguous Flyleaf-only extensions
			case ".ogg":
			case ".oga":
			case ".ogx":
			case ".opus":
			case ".ape":
			case ".wv":
			case ".tta":
			case ".mka":
			case ".webm":
			case ".ac3":
			case ".dts":
			case ".ra":
			case ".rm":
			case ".rmvb":
			case ".flac":
				return "Flyleaf";
		}

		// Ambiguous extensions — resolve using codec description from TagLib
		if (!string.IsNullOrWhiteSpace(codecDescription))
		{
			var codec = codecDescription.ToLowerInvariant();

			// Flyleaf-only codecs
			if (codec.Contains("apple lossless") ||
				codec.Contains("alac") ||
				codec.Contains("opus") ||
				codec.Contains("vorbis") ||
				codec.Contains("wavpack") ||
				codec.Contains("monkey") ||
				codec.Contains("g.711") ||
				codec.Contains("g711") ||
				codec.Contains("g.726") ||
				codec.Contains("g726") ||
				codec.Contains("rf64") ||
				codec.Contains("dolby") ||
				codec.Contains("xhe") ||
				codec.Contains("eld") ||
				codec.Contains("usac"))
			{
				return "Flyleaf";
			}

			// Windows-native codecs
			if (codec.Contains("mpeg audio") ||
				codec.Contains("aac") ||
				codec.Contains("mpeg-4 audio") ||
				codec.Contains("pcm") ||
				codec.Contains("windows media audio") ||
				codec.Contains("wma") ||
				codec.Contains("he-aac") ||
				codec.Contains("he aac"))
			{
				return "Windows";
			}
		}

		// No codec info or unrecognized — extension last resort
		switch (ext)
		{
			case ".m4a":
			case ".m4b":
			case ".m4r":
			case ".mp4":
			case ".aac":
			case ".wav":
			case ".bwf":
				// The Duration=0 path above will override to Flyleaf if needed.
				return "Windows";
			default:
				return "Flyleaf";
		}
	}

}
