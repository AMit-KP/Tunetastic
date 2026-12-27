namespace Tunetastic.Common.Helpers;

/// <summary>
/// Provides guarded file-system track operations with user-facing notification feedback.
/// </summary>
public static class TrackFileHelper
{
	/// <summary>
	/// Deletes a track file from disk and removes its entry from the database,
	/// reporting missing files or I/O/permission failures via <see cref="GlobalNotification"/>.
	/// </summary>
	/// <param name="path">The full file path of the track to delete.</param>
	/// <returns><see langword="true"/> if the file was deleted and removed from the database; otherwise <see langword="false"/>.</returns>
	public static async Task<bool> TryDeleteTrackFileAsync(string? path)
	{
		if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
		{
			GlobalNotification.Warning(
				$"Track file not found:\n{path}",
				subTitle: "Delete Track",
				duration: TimeSpan.FromSeconds(8),
				key: "delete-track");
			return false;
		}

		try
		{
			LibraryWatcherService.MarkSelfInitiated(path);
			try
			{
				File.Delete(path);
			}
			catch
			{
				LibraryWatcherService.ClearSelfInitiated(path);
				throw;
			}
			await DatabaseHelper.Instance.DeleteSongFromDB(path);
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			GlobalNotification.Error(
				$"Could not delete track:\n{path}\n{ex.Message}",
				subTitle: "Delete Track",
				duration: TimeSpan.FromSeconds(15),
				key: "delete-track");
			return false;
		}
	}

	/// <summary>
	/// Opens Windows File Explorer to the parent directory of <paramref name="filePath"/> with the file selected.
	/// </summary>
	public static async void OpenFolderSelectingFile(string filePath)
	{
		try
		{
			var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(filePath);
			var options = new Windows.System.FolderLauncherOptions();
			options.ItemsToSelect.Add(file);
			var folder = await file.GetParentAsync();
			await Windows.System.Launcher.LaunchFolderAsync(folder, options);
		}
		catch (Exception)
		{
			GlobalNotification.Error("Could not open containing folder. The file may have been moved or deleted.", subTitle: "File Explorer", duration: TimeSpan.FromSeconds(12));
		}
	}

	/// <summary>
	/// Opens Windows File Explorer to the parent directory of <paramref name="folderPath"/> with the folder selected.
	/// If the folder has no parent (e.g. a drive root), opens the folder itself.
	/// </summary>
	public static async void OpenParentFolderSelectingFolder(string folderPath)
	{
		try
		{
			var resolvedPath = folderPath.Trim();
			if (resolvedPath.Length == 2 && char.IsAsciiLetter(resolvedPath[0]) && resolvedPath[1] == ':')
				resolvedPath += Path.DirectorySeparatorChar;

			var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(resolvedPath);
			var parent = await folder.GetParentAsync();
			if (parent is not null)
			{
				var options = new Windows.System.FolderLauncherOptions();
				options.ItemsToSelect.Add(folder);
				await Windows.System.Launcher.LaunchFolderAsync(parent, options);
			}
			else
			{
				await Windows.System.Launcher.LaunchFolderAsync(folder);
			}
		}
		catch (Exception)
		{
			GlobalNotification.Error("Could not open containing folder. The folder may have been moved or deleted.", subTitle: "File Explorer", duration: TimeSpan.FromSeconds(12));
		}
	}
}

