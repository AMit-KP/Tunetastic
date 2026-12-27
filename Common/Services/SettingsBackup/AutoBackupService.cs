using System.Text;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;
using Windows.Storage;

namespace Tunetastic.Common.Services.SettingsBackup;

/// <summary>
/// Manages automatic backup scheduling, shared backup folder resolution, local DPAPI PIN storage,
/// retention pruning (<c>*auto-backup*.tunetasticbackup</c>), and exit-time backups.
/// </summary>
public static class AutoBackupService
{
	public const string BackupFileExtension = ".tunetasticbackup";
	private const string AutoBackupSearchPattern = "*auto-backup*.tunetasticbackup";
	private const string DpapiDescriptor = "LOCAL=user";

	private static readonly SemaphoreSlim BackupLock = new(1, 1);
	private static CancellationTokenSource? _timerCts;
	private static Task? _timerTask;
	private static readonly object TimerSync = new();

	/// <summary>
	/// Returns the default backup folder path (<c>Documents\Tunetastic</c>).
	/// </summary>
	public static string GetDefaultBackupFolder()
		=> Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Tunetastic");

	/// <summary>
	/// Normalizes <paramref name="rawPath"/> so it always points to a <c>Tunetastic</c> subfolder
	/// without double-appending <c>\Tunetastic\Tunetastic</c>.
	/// </summary>
	public static string NormalizeBackupFolderPath(string? rawPath)
	{
		if (string.IsNullOrWhiteSpace(rawPath))
			return GetDefaultBackupFolder();

		try
		{
			string full = Path.GetFullPath(rawPath.Trim());
			string trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

			if (trimmed.Length == 2 && trimmed[1] == ':')
				return Path.Combine(trimmed + Path.DirectorySeparatorChar, "Tunetastic");

			string leaf = Path.GetFileName(trimmed);
			return string.Equals(leaf, "Tunetastic", StringComparison.OrdinalIgnoreCase)
				? trimmed
				: Path.Combine(trimmed, "Tunetastic");
		}
		catch
		{
			return GetDefaultBackupFolder();
		}
	}

	public static string GetBackupFolder()
	{
		var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.BackupLocation)]?.ToString();
		return NormalizeBackupFolderPath(raw);
	}

	public static void SetBackupFolder(string? path)
	{
		string normalized = NormalizeBackupFolderPath(path);
		ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.BackupLocation)] = normalized;
	}

	public static bool IsAutoBackupEnabled()
	{
		var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoBackupEnabled)]?.ToString();
		return !bool.TryParse(raw, out bool enabled) || enabled; // Default: true
	}

	public static void SetAutoBackupEnabled(bool enabled)
	{
		ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoBackupEnabled)] = enabled;
		ReconfigureTimer();
	}

	public static BackupSections GetConfiguredSections()
	{
		var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoBackupSections)]?.ToString();
		if (int.TryParse(raw, out int value) && value > 0)
			return (BackupSections)value & BackupSections.All;

		return BackupSections.All;
	}

	public static void SetConfiguredSections(BackupSections sections)
	{
		ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoBackupSections)] = (int)(sections & BackupSections.All);
	}

	public static AutoBackupFrequency GetFrequency()
	{
		var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoBackupFrequency)]?.ToString();
		return Enum.TryParse<AutoBackupFrequency>(raw, out var freq)
			? freq
			: AutoBackupFrequency.BeforeClosing;
	}

	public static void SetFrequency(AutoBackupFrequency frequency)
	{
		ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoBackupFrequency)] = frequency.ToString();
		ReconfigureTimer();
	}

	/// <summary>
	/// Returns the maximum number of auto-backup files to retain (<c>0</c> means unlimited / <c>∞</c>).
	/// Defaults to <c>3</c>.
	/// </summary>
	public static int GetMaxBackups()
	{
		var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoBackupMaxCount)]?.ToString();
		return int.TryParse(raw, out int count) ? Math.Max(0, count) : 3;
	}

	public static void SetMaxBackups(int maxCount)
	{
		ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoBackupMaxCount)] = Math.Max(0, maxCount);
	}

	public static bool IsPinProtectionEnabled()
	{
		var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoBackupPinEnabled)]?.ToString();
		return bool.TryParse(raw, out bool enabled) && enabled;
	}

	public static bool HasStoredPin()
	{
		var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoBackupProtectedPin)]?.ToString();
		return !string.IsNullOrWhiteSpace(raw);
	}

	/// <summary>
	/// Encrypts and stores the 4-digit auto-backup PIN locally using Windows DPAPI (<c>LOCAL=user</c>),
	/// or clears it when <paramref name="pin"/> is null/empty.
	/// </summary>
	public static async Task SetStoredPinAsync(string? pin)
	{
		var values = ApplicationData.Current.LocalSettings.Values;
		if (string.IsNullOrWhiteSpace(pin))
		{
			values.Remove(nameof(LocalSave.AutoBackupProtectedPin));
			values[nameof(LocalSave.AutoBackupPinEnabled)] = false;
			return;
		}

		var provider = new DataProtectionProvider(DpapiDescriptor);
		byte[] plainBytes = Encoding.UTF8.GetBytes(pin.Trim());
		var plainBuffer = CryptographicBuffer.CreateFromByteArray(plainBytes);
		var protectedBuffer = await provider.ProtectAsync(plainBuffer).AsTask().ConfigureAwait(false);
		CryptographicBuffer.CopyToByteArray(protectedBuffer, out byte[] protectedBytes);

		values[nameof(LocalSave.AutoBackupProtectedPin)] = Convert.ToBase64String(protectedBytes);
		values[nameof(LocalSave.AutoBackupPinEnabled)] = true;
	}

	public static void SetPinProtectionEnabled(bool enabled)
	{
		ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoBackupPinEnabled)] = enabled;
	}

	/// <summary>
	/// Decrypts the locally stored DPAPI-protected auto-backup PIN, or returns <see langword="null"/> if disabled or unavailable.
	/// </summary>
	public static async Task<string?> GetStoredPinAsync()
	{
		if (!IsPinProtectionEnabled())
			return null;

		var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoBackupProtectedPin)]?.ToString();
		if (string.IsNullOrWhiteSpace(raw))
			return null;

		try
		{
			byte[] protectedBytes = Convert.FromBase64String(raw);
			var protectedBuffer = CryptographicBuffer.CreateFromByteArray(protectedBytes);
			var provider = new DataProtectionProvider();
			var plainBuffer = await provider.UnprotectAsync(protectedBuffer).AsTask().ConfigureAwait(false);
			CryptographicBuffer.CopyToByteArray(plainBuffer, out byte[] plainBytes);
			string pin = Encoding.UTF8.GetString(plainBytes);
			return string.IsNullOrWhiteSpace(pin) ? null : pin;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// Starts the periodic auto-backup timer if enabled and configured for a timed interval.
	/// </summary>
	public static void Initialize() => ReconfigureTimer();

	/// <summary>
	/// Restarts or stops the background auto-backup timer based on current settings.
	/// </summary>
	public static void ReconfigureTimer()
	{
		bool enabled = IsAutoBackupEnabled();
		TimeSpan? interval = enabled
			? GetFrequency() switch
			{
				AutoBackupFrequency.Every15Minutes => TimeSpan.FromMinutes(15),
				AutoBackupFrequency.Every30Minutes => TimeSpan.FromMinutes(30),
				AutoBackupFrequency.Every1Hour => TimeSpan.FromHours(1),
				AutoBackupFrequency.Every2Hours => TimeSpan.FromHours(2),
				_ => null
			}
			: null;

		lock (TimerSync)
		{
			StopTimerInternal();

			if (interval is null)
				return;

			var cts = new CancellationTokenSource();
			_timerCts = cts;
			_timerTask = RunPeriodicLoopAsync(interval.Value, cts.Token);
		}
	}

	/// <summary>
	/// Stops any active periodic auto-backup timer.
	/// </summary>
	public static void StopTimer()
	{
		lock (TimerSync)
		{
			StopTimerInternal();
		}
	}

	private static void StopTimerInternal()
	{
		if (_timerCts is not null)
		{
			_timerCts.Cancel();
			_timerCts.Dispose();
			_timerCts = null;
			_timerTask = null;
		}
	}

	/// <summary>
	/// Serializes manual backup or restore operations against background auto-backup runs.
	/// </summary>
	public static async Task<T> RunWithBackupLockAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken = default)
	{
		await BackupLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			return await action().ConfigureAwait(false);
		}
		finally
		{
			BackupLock.Release();
		}
	}

	private static readonly TimeSpan ExitBackupTimeout = TimeSpan.FromSeconds(5);

	private static void RecordExitFailure(string message)
	{
		try
		{
			string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
			ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoBackupLastExitFailure)] =
				$"Last exit auto-backup ({timestamp}) did not finish: {message}";
		}
		catch
		{
			// Best-effort persistence during shutdown
		}
	}

	private static void ClearExitFailure()
	{
		try
		{
			ApplicationData.Current.LocalSettings.Values.Remove(nameof(LocalSave.AutoBackupLastExitFailure));
		}
		catch
		{
			// Best-effort cleanup
		}
	}

	/// <summary>
	/// Returns and clears any persisted failure message from the previous exit auto-backup.
	/// </summary>
	public static string? ConsumePendingExitFailure()
	{
		try
		{
			var values = ApplicationData.Current.LocalSettings.Values;
			if (values.TryGetValue(nameof(LocalSave.AutoBackupLastExitFailure), out var raw) &&
				raw is string message &&
				!string.IsNullOrWhiteSpace(message))
			{
				values.Remove(nameof(LocalSave.AutoBackupLastExitFailure));
				return message;
			}
		}
		catch
		{
			// Ignore if settings are unavailable
		}

		return null;
	}

	/// <summary>
	/// Executes an auto-backup immediately during application shutdown if enabled and set to <see cref="AutoBackupFrequency.BeforeClosing"/>.
	/// Enforces a hard shutdown deadline and runs blocking I/O off the UI thread so stalled storage cannot prevent exit.
	/// Persists a failure or timeout notice for the next startup since shutdown suppresses live notifications.
	/// </summary>
	public static async Task RunOnExitIfEnabledAsync()
	{
		StopTimer();

		if (!IsAutoBackupEnabled() || GetFrequency() != AutoBackupFrequency.BeforeClosing)
			return;

		var cts = new CancellationTokenSource();
		using var delayCts = new CancellationTokenSource();
		var backupTask = Task.Run(() => RunAutoBackupCoreAsync(showNotification: false, isExitBackup: true, cts.Token));
		var delayTask = Task.Delay(ExitBackupTimeout, delayCts.Token);
		var completed = await Task.WhenAny(backupTask, delayTask).ConfigureAwait(false);
		if (completed != backupTask)
		{
			cts.Cancel();
			RecordExitFailure($"timed out after {ExitBackupTimeout.TotalSeconds:0}s before completing.");
			_ = backupTask.ContinueWith(t => { _ = t.Exception; cts.Dispose(); }, TaskScheduler.Default);
			return;
		}

		delayCts.Cancel();
		cts.Dispose();
		await backupTask.ConfigureAwait(false);
	}

	/// <summary>
	/// Creates an auto-backup file in the configured folder and enforces the retention limit.
	/// </summary>
	public static Task RunAutoBackupAsync(bool showNotification, CancellationToken cancellationToken = default)
		=> RunAutoBackupCoreAsync(showNotification, isExitBackup: false, cancellationToken);

	private static async Task RunAutoBackupCoreAsync(bool showNotification, bool isExitBackup, CancellationToken cancellationToken)
	{
		await BackupLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			string? pin = await GetStoredPinAsync().ConfigureAwait(false);
			if (pin is null && IsPinProtectionEnabled())
				throw new InvalidOperationException("Auto-backup PIN protection is enabled, but the stored PIN could not be recovered. Re-enter your PIN or disable PIN protection in Settings.");

			string folder = GetBackupFolder();
			await Task.Run(() => Directory.CreateDirectory(folder), cancellationToken).ConfigureAwait(false);

			BackupSections sections = GetConfiguredSections();
			if (sections == BackupSections.None)
				sections = BackupSections.All;

			string fileName = $"Tunetastic_auto-backup_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}{BackupFileExtension}";
			string outputPath = Path.Combine(folder, fileName);

			var summary = await BackupRestoreService.CreateBackupAsync(outputPath, sections, pin, cancellationToken).ConfigureAwait(false);

			int maxBackups = GetMaxBackups();
			await Task.Run(() => EnforceRetentionPolicy(folder, maxBackups), cancellationToken).ConfigureAwait(false);

			if (!cancellationToken.IsCancellationRequested)
				ClearExitFailure();

			if (showNotification)
			{
				GlobalNotification.Success(
					$"Auto-backup saved ({FormatSize(summary.FileSizeBytes)})\nLocation: {outputPath}",
					subTitle: "Auto-Backup",
					duration: TimeSpan.FromSeconds(8),
					key: "auto-backup",
					actions: [new NotificationAction("Open Folder", () => TrackFileHelper.OpenFolderSelectingFile(outputPath))]);
			}
		}
		catch (OperationCanceledException)
		{
			if (isExitBackup)
				RecordExitFailure($"timed out after {ExitBackupTimeout.TotalSeconds:0}s before completing.");
		}
		catch (Exception ex)
		{
			if (isExitBackup)
				RecordExitFailure(ex.Message);

			if (showNotification)
			{
				GlobalNotification.Error(
					$"Auto-backup failed: {ex.Message}",
					subTitle: "Auto-Backup",
					duration: TimeSpan.FromSeconds(15),
					key: "auto-backup");
			}
		}
		finally
		{
			BackupLock.Release();
		}
	}

	private static async Task RunPeriodicLoopAsync(TimeSpan interval, CancellationToken cancellationToken)
	{
		try
		{
			using var timer = new PeriodicTimer(interval);
			while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
			{
				await RunAutoBackupAsync(showNotification: true, cancellationToken).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException)
		{
			// Expected when stopped or reconfigured
		}
	}

	private static void EnforceRetentionPolicy(string folder, int maxCount)
	{
		if (maxCount <= 0 || !Directory.Exists(folder))
			return;

		var autoBackups = new DirectoryInfo(folder)
			.GetFiles(AutoBackupSearchPattern, SearchOption.TopDirectoryOnly)
			.OrderByDescending(f => f.LastWriteTimeUtc)
			.ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
			.Skip(maxCount);

		foreach (var oldFile in autoBackups)
		{
			try
			{
				oldFile.Delete();
			}
			catch
			{
				// Best-effort cleanup; ignore locked files
			}
		}
	}

	private static string FormatSize(long bytes) => bytes switch
	{
		>= 1L << 20 => $"{bytes / (1024d * 1024d):0.##} MB",
		>= 1L << 10 => $"{bytes / 1024d:0.##} KB",
		_ => $"{bytes} B"
	};
}

