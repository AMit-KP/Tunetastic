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
			File.Delete(path);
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
}

