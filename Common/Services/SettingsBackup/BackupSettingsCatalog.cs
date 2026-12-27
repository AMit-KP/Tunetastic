using System.Globalization;
using Windows.Storage;

namespace Tunetastic.Common.Services.SettingsBackup;

/// <summary>
/// Dynamically classifies <c>ApplicationData.Current.LocalSettings.Values</c> entries into
/// <see cref="BackupSections.AppSettings"/>, <see cref="BackupSections.PageSettings"/>, or excluded transient state.
/// </summary>
/// <remarks>
/// Using rule-based classification means newly added <see cref="LocalSave"/> keys are automatically included
/// in backups without requiring manual registration, unless they belong to transient/session state.
/// </remarks>
public static class BackupSettingsCatalog
{
	private static readonly HashSet<string> ExcludedExactKeys = new(StringComparer.Ordinal)
	{
		// Playback resume state (intentionally excluded)
		nameof(LocalSave.LastPlayedTrack),
		nameof(LocalSave.PlayBackPosition),
		nameof(LocalSave.CurrentIndex),
		nameof(LocalSave.CurrentPlayinglist),

		// Transient last-clicked detail selections
		nameof(LocalSave.SelectedYear),
		nameof(LocalSave.SelectedGenre),
		nameof(LocalSave.SelectedAlbum),
		nameof(LocalSave.SelectedArtist),
		nameof(LocalSave.SelectedFolder),

		// Machine / install-specific transient state
		nameof(LocalSave.PostUpdateScanDoneVersion),
		nameof(LocalSave.WhatsNewDoneVersion),
		nameof(LocalSave.GivenStoreRating),
		nameof(LocalSave.CheckForPreReleaseUpdates),
		nameof(LocalSave.CommunityTranslationNoticeShown),
		nameof(LocalSave.CommunityTranslationNavDismissed),

		// Device-bound DPAPI auto-backup PIN (excluded so backups stay portable across devices)
		nameof(LocalSave.AutoBackupPinEnabled),
		nameof(LocalSave.AutoBackupProtectedPin),
		nameof(LocalSave.AutoBackupLastExitFailure),

		// Backed up and restored directly with PlayHistory on BackupPayload instead of AppSettings
		nameof(LocalSave.DetailedStatsStartDate)
	};

	private static readonly HashSet<string> PageExactKeys = new(StringComparer.Ordinal)
	{
		// Sidebar page visibility toggles
		nameof(LocalSave.ArtistsEnabled),
		nameof(LocalSave.AlbumsEnabled),
		nameof(LocalSave.GenresEnabled),
		nameof(LocalSave.YearsEnabled),
		nameof(LocalSave.FoldersEnabled),
		nameof(LocalSave.RecentlyAddedEnabled),
		nameof(LocalSave.RecentlyPlayedEnabled),
		nameof(LocalSave.MostPlayedEnabled)
	};

	/// <summary>
	/// Returns <see langword="true"/> when <paramref name="key"/> is transient or playback-resume state
	/// that should not be backed up or overwritten on restore.
	/// </summary>
	public static bool IsExcludedKey(string key) =>
		string.IsNullOrWhiteSpace(key)
		|| ExcludedExactKeys.Contains(key)
		|| key.StartsWith("ScanResult_", StringComparison.Ordinal);

	/// <summary>
	/// Returns <see langword="true"/> when <paramref name="key"/> belongs to individual page or navigation layout preferences.
	/// </summary>
	public static bool IsPageSettingKey(string key)
	{
		if (IsExcludedKey(key))
			return false;

		if (PageExactKeys.Contains(key))
			return true;

		if (key.EndsWith("_Playlist_ViewStyle", StringComparison.Ordinal))
			return true;

		if (key.StartsWith("RecentlyAdded", StringComparison.Ordinal)
			|| key.StartsWith("RecentlyPlayed", StringComparison.Ordinal)
			|| key.StartsWith("MostPlayed", StringComparison.Ordinal))
			return true;

		return key.Contains("ViewSortBy", StringComparison.Ordinal)
			|| key.Contains("ViewSortOrder", StringComparison.Ordinal)
			|| key.Contains("ViewStyle", StringComparison.Ordinal)
			|| key.Contains("ViewMode", StringComparison.Ordinal);
	}

	/// <summary>
	/// Reads all non-excluded settings from <see cref="ApplicationData.Current"/> and splits them into
	/// <paramref name="appSettings"/> and <paramref name="pageSettings"/>.
	/// </summary>
	public static void CaptureFromLocalSettings(
		BackupSections sections,
		out Dictionary<string, BackupSettingValue> appSettings,
		out Dictionary<string, BackupSettingValue> pageSettings)
	{
		appSettings = [];
		pageSettings = [];

		bool captureApp = sections.HasFlag(BackupSections.AppSettings);
		bool capturePage = sections.HasFlag(BackupSections.PageSettings);
		if (!captureApp && !capturePage)
			return;

		var values = ApplicationData.Current.LocalSettings.Values;
		foreach (var kvp in values)
		{
			if (IsExcludedKey(kvp.Key))
				continue;

			bool isPage = IsPageSettingKey(kvp.Key);
			if (isPage && !capturePage)
				continue;
			if (!isPage && !captureApp)
				continue;

			var encoded = EncodeValue(kvp.Value);
			if (isPage)
				pageSettings[kvp.Key] = encoded;
			else
				appSettings[kvp.Key] = encoded;
		}
	}

	/// <summary>
	/// Applies restored settings into <see cref="ApplicationData.Current"/> for the specified categories.
	/// In <see cref="RestoreConflictMode.Replace"/> mode, existing keys in each restored category are cleared first
	/// so target-machine defaults do not leak stale settings.
	/// </summary>
	public static void ApplyToLocalSettings(
		BackupPayload payload,
		BackupSections sections,
		RestoreConflictMode conflictMode)
	{
		var values = ApplicationData.Current.LocalSettings.Values;

		if (sections.HasFlag(BackupSections.AppSettings))
		{
			values.TryGetValue(nameof(LocalSave.BackupLocation), out var existingBackupLocation);

			if (conflictMode == RestoreConflictMode.Replace)
				RemoveKeysWhere(values, key => !IsExcludedKey(key) && !IsPageSettingKey(key));

			foreach (var kvp in payload.AppSettings)
			{
				if (IsExcludedKey(kvp.Key) || IsPageSettingKey(kvp.Key))
					continue;

				if (conflictMode == RestoreConflictMode.Merge && values.ContainsKey(kvp.Key))
					continue;

				object? decoded = DecodeValue(kvp.Value);

				// Preserve portable behavior across devices: only adopt a restored BackupLocation
				// if that folder exists on this device; otherwise keep the device's existing/default path.
				if (kvp.Key == nameof(LocalSave.BackupLocation))
				{
					string? restoredFolder = decoded?.ToString();
					if (string.IsNullOrWhiteSpace(restoredFolder) || !Directory.Exists(restoredFolder))
						continue;
				}

				values[kvp.Key] = decoded;
			}

			if (!values.ContainsKey(nameof(LocalSave.BackupLocation)) && existingBackupLocation is not null)
				values[nameof(LocalSave.BackupLocation)] = existingBackupLocation;
		}

		if (sections.HasFlag(BackupSections.PageSettings))
		{
			if (conflictMode == RestoreConflictMode.Replace)
				RemoveKeysWhere(values, IsPageSettingKey);

			foreach (var kvp in payload.PageSettings)
			{
				if (IsExcludedKey(kvp.Key) || !IsPageSettingKey(kvp.Key))
					continue;

				if (conflictMode == RestoreConflictMode.Merge && values.ContainsKey(kvp.Key))
					continue;

				values[kvp.Key] = DecodeValue(kvp.Value);
			}
		}
	}

	private static void RemoveKeysWhere(Windows.Foundation.Collections.IPropertySet values, Func<string, bool> predicate)
	{
		var keysToRemove = values.Keys.Where(predicate).ToList();
		foreach (var key in keysToRemove)
			values.Remove(key);
	}

	internal static BackupSettingValue EncodeValue(object? value) => value switch
	{
		bool b => new BackupSettingValue { Type = "b", Raw = b ? "true" : "false" },
		int i => new BackupSettingValue { Type = "i", Raw = i.ToString(CultureInfo.InvariantCulture) },
		long l => new BackupSettingValue { Type = "l", Raw = l.ToString(CultureInfo.InvariantCulture) },
		double d => new BackupSettingValue { Type = "d", Raw = d.ToString("R", CultureInfo.InvariantCulture) },
		float f => new BackupSettingValue { Type = "d", Raw = ((double)f).ToString("R", CultureInfo.InvariantCulture) },
		_ => new BackupSettingValue { Type = "s", Raw = value?.ToString() }
	};

	internal static object? DecodeValue(BackupSettingValue entry) => entry.Type switch
	{
		"b" when bool.TryParse(entry.Raw, out var b) => b,
		"i" when int.TryParse(entry.Raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) => i,
		"l" when long.TryParse(entry.Raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) => l,
		"d" when double.TryParse(entry.Raw, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var d) => d,
		_ => entry.Raw
	};
}

