using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel;
using Windows.Storage;
using Windows.System;

namespace Tunetastic.Common.Services;

/// <summary>
/// Outcome of an update check against GitHub Releases.
/// </summary>
public enum UpdateCheckStatus
{
	UpToDate,
	UpdateAvailable,
	Error
}

/// <summary>
/// Metadata for a GitHub Release relevant to updating Tunetastic.
/// </summary>
public sealed record GitHubReleaseInfo(
	string TagName,
	Version Version,
	bool IsPrerelease,
	string HtmlUrl,
	string? Body,
	string? MsixAssetName,
	string? MsixDownloadUrl,
	long MsixSizeBytes);

/// <summary>
/// Result returned by <see cref="AppUpdateService.CheckForGitHubUpdateAsync"/>.
/// </summary>
public sealed record GitHubUpdateCheckResult(
	UpdateCheckStatus Status,
	GitHubReleaseInfo? Release = null,
	string? ErrorMessage = null);

/// <summary>
/// Progress snapshot reported while downloading an MSIX update package.
/// </summary>
public sealed record DownloadProgress(long BytesReceived, long? TotalBytes);

/// <summary>
/// Centralizes install-source detection and GitHub Releases update checking for sideloaded MSIX installs.
/// </summary>
public static partial class AppUpdateService
{
	public const string ReleasesPageUrl = "https://github.com/AMit-KP/Tunetastic/releases";

	private const string LatestReleaseApiUrl = "https://api.github.com/repos/AMit-KP/Tunetastic/releases/latest";
	private const string ReleasesListApiUrl = "https://api.github.com/repos/AMit-KP/Tunetastic/releases?per_page=20";

	private const string UpdateDownloadNotificationKey = "app-update-download";
	private const string UpdateDownloadInProgressNotificationKey = "app-update-download-in-progress";
	private static readonly TimeSpan DownloadReadInactivityTimeout = TimeSpan.FromSeconds(30);

	private static readonly HttpClient ApiHttpClient = CreateHttpClient(TimeSpan.FromSeconds(15));
	private static readonly HttpClient DownloadHttpClient = CreateHttpClient(Timeout.InfiniteTimeSpan);
	private static readonly SemaphoreSlim UpdateDialogLock = new(1, 1);
	private static int _isDownloadingUpdate;
	private static string? _lastDownloadNotificationKey;
	private static CancellationTokenSource? _activeDownloadCts;

	/// <summary>
	/// Gets whether the running package is signed by the Microsoft Store.
	/// </summary>
	public static bool IsStoreInstall => GetSignatureKind() == PackageSignatureKind.Store;

	/// <summary>
	/// Gets whether the running package is a sideloaded or loose-file debug install (anything non-Store and non-System).
	/// </summary>
	public static bool IsSideloadedInstall => GetSignatureKind() is PackageSignatureKind.Developer or PackageSignatureKind.Enterprise or PackageSignatureKind.None;

	/// <summary>
	/// Gets whether the user has opted into pre-release GitHub update checks.
	/// Defaults to <see langword="true"/>.
	/// </summary>
	public static bool IncludePreReleases
	{
		get
		{
			try
			{
				var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CheckForPreReleaseUpdates)]?.ToString();
				return !bool.TryParse(raw, out var enabled) || enabled;
			}
			catch
			{
				return true;
			}
		}
	}

	/// <summary>
	/// Checks GitHub Releases for a version newer than the currently running app version.
	/// </summary>
	public static async Task<GitHubUpdateCheckResult> CheckForGitHubUpdateAsync(
		bool includePreReleases,
		CancellationToken cancellationToken = default)
	{
		var currentVersion = ParseVersion(GetCurrentVersionString());
		if (currentVersion is null)
		{
			return new GitHubUpdateCheckResult(UpdateCheckStatus.Error, ErrorMessage: "Could not determine the current app version.");
		}

		var archSuffix = GetCurrentArchAssetSuffix();
		var url = includePreReleases ? ReleasesListApiUrl : LatestReleaseApiUrl;

		try
		{
			using var request = new HttpRequestMessage(HttpMethod.Get, url);
			using var response = await ApiHttpClient.SendAsync(request, cancellationToken);

			if (response.StatusCode == HttpStatusCode.NotFound && !includePreReleases)
			{
				return new GitHubUpdateCheckResult(UpdateCheckStatus.UpToDate);
			}

			if (response.StatusCode == HttpStatusCode.Forbidden
				&& response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
				&& remaining.Any(v => v == "0"))
			{
				return new GitHubUpdateCheckResult(
					UpdateCheckStatus.Error,
					ErrorMessage: "GitHub API rate limit reached. Please try again later or open the GitHub Releases page.");
			}

			if (!response.IsSuccessStatusCode)
			{
				return new GitHubUpdateCheckResult(
					UpdateCheckStatus.Error,
					ErrorMessage: $"GitHub returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
			}

			await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
			using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

			GitHubReleaseInfo? candidate;
			if (!includePreReleases)
			{
				candidate = ParseReleaseElement(document.RootElement, archSuffix);
			}
			else
			{
				candidate = SelectBestPreReleaseCandidate(document.RootElement, currentVersion, archSuffix);
			}

			if (candidate is null || candidate.Version.CompareTo(currentVersion) <= 0)
			{
				return new GitHubUpdateCheckResult(UpdateCheckStatus.UpToDate);
			}

			return new GitHubUpdateCheckResult(UpdateCheckStatus.UpdateAvailable, Release: candidate);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return new GitHubUpdateCheckResult(
				UpdateCheckStatus.Error,
				ErrorMessage: "Update check timed out. Please check your internet connection and try again.");
		}
		catch (HttpRequestException ex)
		{
			return new GitHubUpdateCheckResult(
				UpdateCheckStatus.Error,
				ErrorMessage: $"Could not reach GitHub: {ex.Message}");
		}
		catch (JsonException)
		{
			return new GitHubUpdateCheckResult(
				UpdateCheckStatus.Error,
				ErrorMessage: "Received an unexpected response from GitHub.");
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			return new GitHubUpdateCheckResult(
				UpdateCheckStatus.Error,
				ErrorMessage: $"Update check failed: {ex.Message}");
		}
	}

	/// <summary>
	/// Opens the given GitHub release URL (or the Releases overview page) in the default browser.
	/// </summary>
	public static async Task OpenReleasePageAsync(string? htmlUrl = null)
	{
		var target = !string.IsNullOrWhiteSpace(htmlUrl) && Uri.TryCreate(htmlUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
			? uri
			: new Uri(ReleasesPageUrl);

		await Launcher.LaunchUriAsync(target);
	}

	/// <summary>
	/// Downloads the matching MSIX asset from GitHub to a temporary updates directory.
	/// </summary>
	public static async Task<string> DownloadMsixAsync(
		GitHubReleaseInfo release,
		IProgress<DownloadProgress>? progress = null,
		CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(release.MsixDownloadUrl) || !IsTrustedGitHubDownloadUrl(release.MsixDownloadUrl))
		{
			throw new InvalidOperationException("The release does not provide a valid GitHub MSIX download URL.");
		}

		var updatesDir = Path.Combine(Path.GetTempPath(), "Tunetastic", "Updates");
		Directory.CreateDirectory(updatesDir);
		CleanupOldDownloads(updatesDir);

		var rawName = string.IsNullOrWhiteSpace(release.MsixAssetName)
			? $"Tunetastic_{release.Version.ToString(3)}.msix"
			: release.MsixAssetName;
		var safeFileName = Path.GetFileName(rawName);
		if (!safeFileName.EndsWith(".msix", StringComparison.OrdinalIgnoreCase))
			safeFileName += ".msix";

		var targetPath = Path.Combine(updatesDir, safeFileName);
		var partialPath = targetPath + ".partial";

		using var inactivityCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

		try
		{
			inactivityCts.CancelAfter(DownloadReadInactivityTimeout);
			using var response = await DownloadHttpClient.GetAsync(
				release.MsixDownloadUrl,
				HttpCompletionOption.ResponseHeadersRead,
				inactivityCts.Token);
			response.EnsureSuccessStatusCode();

			var totalBytes = response.Content.Headers.ContentLength ?? (release.MsixSizeBytes > 0 ? release.MsixSizeBytes : null);
			await using var sourceStream = await response.Content.ReadAsStreamAsync(inactivityCts.Token);
			await using (var targetStream = new FileStream(partialPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
			{
				var buffer = new byte[81920];
				long bytesReceived = 0;
				long lastReportTick = Environment.TickCount64;

				while (true)
				{
					inactivityCts.CancelAfter(DownloadReadInactivityTimeout);
					int read = await sourceStream.ReadAsync(buffer, inactivityCts.Token);
					if (read == 0)
						break;

					await targetStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
					bytesReceived += read;

					long now = Environment.TickCount64;
					if (now - lastReportTick >= 100)
					{
						lastReportTick = now;
						progress?.Report(new DownloadProgress(bytesReceived, totalBytes));
					}
				}

				inactivityCts.CancelAfter(Timeout.InfiniteTimeSpan);
				await targetStream.FlushAsync(cancellationToken);
				progress?.Report(new DownloadProgress(bytesReceived, totalBytes));
			}

			File.Move(partialPath, targetPath, overwrite: true);
			return targetPath;
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			TryDeleteFile(partialPath);
			throw new TimeoutException("Download timed out due to inactivity.");
		}
		catch
		{
			TryDeleteFile(partialPath);
			throw;
		}
	}

	/// <summary>
	/// Launches a downloaded MSIX package via Windows App Installer (with a shell-execute fallback).
	/// </summary>
	public static async Task<bool> LaunchMsixInstallerAsync(string msixPath)
	{
		if (string.IsNullOrWhiteSpace(msixPath) || !File.Exists(msixPath))
			return false;

		try
		{
			var file = await StorageFile.GetFileFromPathAsync(msixPath);
			if (await Launcher.LaunchFileAsync(file))
				return true;
		}
		catch
		{
			// Fall through to shell execute fallback
		}

		try
		{
			Process.Start(new ProcessStartInfo(msixPath) { UseShellExecute = true });
			return true;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// Displays the GitHub update prompt dialog and optionally downloads and launches the MSIX installer.
	/// </summary>
	public static async Task ShowGitHubUpdateDialogAsync(GitHubReleaseInfo release, XamlRoot xamlRoot)
	{
		if (!await UpdateDialogLock.WaitAsync(0))
			return;

		try
		{
			var currentVersionText = ParseVersion(GetCurrentVersionString())?.ToString(3) ?? "current";
			var targetVersionText = release.Version.ToString(3);
			bool hasAsset = !string.IsNullOrWhiteSpace(release.MsixDownloadUrl);

			var bodyStack = new StackPanel { Spacing = 10, MinWidth = 360 };

			var versionRow = new StackPanel
			{
				Orientation = Orientation.Horizontal,
				Spacing = 8,
				VerticalAlignment = VerticalAlignment.Center
			};

			versionRow.Children.Add(new TextBlock
			{
				Text = $"v{currentVersionText} → v{targetVersionText}",
				Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
				Foreground = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
				VerticalAlignment = VerticalAlignment.Center
			});

			if (release.IsPrerelease)
			{
				versionRow.Children.Add(new Border
				{
					CornerRadius = new CornerRadius(10),
					Padding = new Thickness(8, 2, 8, 2),
					VerticalAlignment = VerticalAlignment.Center,
					Background = (Brush)Application.Current.Resources["SystemFillColorCautionBackgroundBrush"],
					BorderBrush = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"],
					BorderThickness = new Thickness(1),
					Child = new TextBlock
					{
						Text = "Pre-release",
						FontSize = 11,
						FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
						Foreground = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"]
					}
				});
			}

			bodyStack.Children.Add(versionRow);

			if (hasAsset)
			{
				var sizeText = release.MsixSizeBytes > 0
					? $" ({FormatBytes(release.MsixSizeBytes)})"
					: string.Empty;
				bodyStack.Children.Add(new TextBlock
				{
					Text = $"Package ready for download: {release.MsixAssetName}{sizeText}. Installing will hand off to Windows App Installer.",
					TextWrapping = TextWrapping.WrapWholeWords,
					Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
					Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"]
				});
			}
			else
			{
				bodyStack.Children.Add(new TextBlock
				{
					Text = "The MSIX package for your architecture is not attached yet (it may still be building on GitHub). You can open the release page to check progress.",
					TextWrapping = TextWrapping.WrapWholeWords,
					Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
					Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"]
				});
			}

			if (!string.IsNullOrWhiteSpace(release.Body))
			{
				bodyStack.Children.Add(new TextBlock
				{
					Text = "Release notes",
					Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
					Margin = new Thickness(0, 4, 0, 0)
				});

				var notesText = release.Body.Trim();
				if (notesText.Length > 2500)
				{
					int lastNewLine = notesText.LastIndexOf('\n', 2500);
					int cutIndex = lastNewLine > 0 ? lastNewLine : 2500;
					notesText = notesText[..cutIndex].TrimEnd() + "\n…";
				}

				var notesContent = WhatsNewService.BuildMarkdownPanel(notesText, isTextSelectionEnabled: true);

				bodyStack.Children.Add(CustomScrollbar.Wrap(new ScrollViewer
				{
					MaxHeight = 220,
					Content = notesContent
				}));
			}

			if (release.IsPrerelease)
			{
				bodyStack.Children.Add(new TextBlock
				{
					Text = "To receive only stable updates, turn off \"Include pre-release updates\" in Settings → About.",
					TextWrapping = TextWrapping.WrapWholeWords,
					FontSize = 11,
					Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
					Margin = new Thickness(0, 4, 0, 0)
				});
			}

			var titlePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
			titlePanel.Children.Add(new Image
			{
				Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/AppIcon.png")),
				Width = 24,
				Height = 24
			});
			titlePanel.Children.Add(new TextBlock
			{
				Text = "Update Available",
				Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
				VerticalAlignment = VerticalAlignment.Center
			});

			var dialog = new ContentDialog
			{
				Title = titlePanel,
				Content = bodyStack,
				PrimaryButtonText = hasAsset ? "Download & Install" : null,
				SecondaryButtonText = "Open Release Page",
				CloseButtonText = "Later",
				DefaultButton = hasAsset ? ContentDialogButton.Primary : ContentDialogButton.Secondary,
				RequestedTheme = App.Current.ThemeService.ActualTheme,
				Background = (Brush)Application.Current.Resources["AcrylicBackgroundFillColorBaseBrush"],
				XamlRoot = xamlRoot
			};

			MainWindow._instance.WindowResizePermission(false);
			ContentDialogResult result;
			try
			{
				result = await dialog.ShowAsync();
			}
			finally
			{
				MainWindow._instance.WindowResizePermission(true);
			}

			if (result == ContentDialogResult.Secondary)
			{
				await OpenReleasePageAsync(release.HtmlUrl);
				return;
			}

			if (result == ContentDialogResult.Primary && hasAsset)
			{
				_ = DownloadAndLaunchWithNotificationAsync(release);
			}
		}
		finally
		{
			UpdateDialogLock.Release();
		}
	}

	private static async Task DownloadAndLaunchWithNotificationAsync(GitHubReleaseInfo release)
	{
		if (Interlocked.CompareExchange(ref _isDownloadingUpdate, 1, 0) != 0)
		{
			GlobalNotification.Info(
				"An update download is already in progress.",
				subTitle: "App Update",
				key: UpdateDownloadInProgressNotificationKey,
				actions:
				[
					new NotificationAction("Cancel", CancelActiveDownload)
				]);
			return;
		}

		var versionText = release.Version.ToString(3);
		var subTitle = release.IsPrerelease ? $"Pre-release v{versionText}" : $"Update v{versionText}";
		var notificationKey = $"{UpdateDownloadNotificationKey}-{Guid.NewGuid():N}";
		var previousKey = Interlocked.Exchange(ref _lastDownloadNotificationKey, notificationKey);
		if (!string.IsNullOrEmpty(previousKey))
			GlobalNotification.Dismiss(previousKey);

		using var cts = new CancellationTokenSource();
		Volatile.Write(ref _activeDownloadCts, cts);
		bool downloadFinished = false;
		bool handleCompleted = false;
		GrowlHandle? downloadHandle = null;

		try
		{
			var initialMessage = release.MsixSizeBytes > 0
				? $"Downloading {release.MsixAssetName}…\n0.0 MB / {FormatBytes(release.MsixSizeBytes)} (0%)"
				: $"Downloading {release.MsixAssetName}…";

			downloadHandle = await GlobalNotification.ShowProgressAsync(
				initialMessage,
				subTitle: subTitle,
				key: notificationKey,
				progressType: GrowlCardProgressType.Bar,
				progress: 0,
				isIndeterminate: release.MsixSizeBytes <= 0,
				actions:
				[
					new NotificationAction(
						"Cancel",
						() =>
						{
							if (!downloadFinished)
								cts.Cancel();
						},
						CloseOnClick: false)
				]);

			var dispatcher = App.MainWindow.DispatcherQueue;
			var progress = new Progress<DownloadProgress>(snap =>
			{
				if (downloadHandle is null || downloadHandle.IsClosed)
					return;

				dispatcher.TryEnqueue(() =>
				{
					if (downloadFinished || downloadHandle.IsClosed)
						return;

					if (snap.TotalBytes is > 0)
					{
						double percent = Math.Clamp(snap.BytesReceived * 100.0 / snap.TotalBytes.Value, 0, 100);
						string message = $"Downloading {release.MsixAssetName}…\n{FormatBytes(snap.BytesReceived)} / {FormatBytes(snap.TotalBytes.Value)} ({percent:0}%)";
						downloadHandle.Update(card =>
						{
							card.IsProgressIndeterminate = false;
							card.Progress = percent;
							card.Content = message;
						});
					}
					else
					{
						string message = $"Downloading {release.MsixAssetName}…\n{FormatBytes(snap.BytesReceived)}";
						downloadHandle.Update(card =>
						{
							card.IsProgressIndeterminate = true;
							card.Content = message;
						});
					}
				});
			});

			string downloadedPath = await DownloadMsixAsync(release, progress, cts.Token);
			downloadFinished = true;

			bool launched = await LaunchMsixInstallerAsync(downloadedPath);
			if (launched)
			{
				GlobalNotification.CompleteProgress(
					downloadHandle,
					GrowlCardSeverity.Success,
					"Download complete. Launching Windows App Installer…",
					subTitle: subTitle,
					duration: TimeSpan.FromSeconds(6),
					key: notificationKey);
			}
			else
			{
				GlobalNotification.CompleteProgress(
					downloadHandle,
					GrowlCardSeverity.Error,
					"The update was downloaded, but Windows App Installer could not be launched automatically.",
					subTitle: subTitle,
					duration: TimeSpan.FromSeconds(15),
					key: notificationKey,
					actions:
					[
						new NotificationAction("Open Release Page", () => _ = OpenReleasePageAsync(release.HtmlUrl), IsAccent: true)
					]);
			}
			handleCompleted = true;
		}
		catch (OperationCanceledException)
		{
			downloadFinished = true;
			GlobalNotification.CompleteProgress(
				downloadHandle,
				GrowlCardSeverity.Info,
				"Update download cancelled.",
				subTitle: subTitle,
				duration: TimeSpan.FromSeconds(4),
				key: notificationKey);
			handleCompleted = true;
		}
		catch (Exception ex)
		{
			downloadFinished = true;
			GlobalNotification.CompleteProgress(
				downloadHandle,
				GrowlCardSeverity.Error,
				$"Could not download the update package.\n{ex.Message}",
				subTitle: subTitle,
				duration: TimeSpan.FromSeconds(15),
				key: notificationKey,
				actions:
				[
					new NotificationAction("Open Release Page", () => _ = OpenReleasePageAsync(release.HtmlUrl), IsAccent: true)
				]);
			handleCompleted = true;
		}
		finally
		{
			if (!handleCompleted)
				downloadHandle?.Close();

			Interlocked.CompareExchange(ref _activeDownloadCts, null, cts);
			Interlocked.Exchange(ref _isDownloadingUpdate, 0);
		}
	}

	private static void CancelActiveDownload()
	{
		var cts = Volatile.Read(ref _activeDownloadCts);
		if (cts is null)
			return;

		try
		{
			cts.Cancel();
		}
		catch (ObjectDisposedException)
		{
			// Download finished between reading and canceling
		}
	}

	private static bool IsTrustedGitHubDownloadUrl(string url)
	{
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
			return false;

		var host = uri.Host;
		return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
			|| host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
			|| host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
	}

	private static void CleanupOldDownloads(string updatesDir)
	{
		try
		{
			foreach (var file in Directory.EnumerateFiles(updatesDir))
			{
				if (file.EndsWith(".msix", StringComparison.OrdinalIgnoreCase)
					|| file.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
				{
					TryDeleteFile(file);
				}
			}
		}
		catch
		{
			// Ignore cleanup failures
		}
	}

	private static void TryDeleteFile(string path)
	{
		try
		{
			if (File.Exists(path))
				File.Delete(path);
		}
		catch
		{
			// File may still be held by Windows App Installer
		}
	}

	private static string FormatBytes(long bytes)
	{
		double mb = bytes / (1024.0 * 1024.0);
		return $"{mb:0.0} MB";
	}

	private static GitHubReleaseInfo? SelectBestPreReleaseCandidate(
		JsonElement root,
		Version currentVersion,
		string archSuffix)
	{
		if (root.ValueKind != JsonValueKind.Array)
			return null;

		var newerReleases = new List<GitHubReleaseInfo>();
		foreach (var element in root.EnumerateArray())
		{
			var parsed = ParseReleaseElement(element, archSuffix);
			if (parsed is not null && parsed.Version.CompareTo(currentVersion) > 0)
			{
				newerReleases.Add(parsed);
			}
		}

		if (newerReleases.Count == 0)
			return null;

		// Prefer the highest version that already has a matching .msix asset uploaded;
		// if none have finished uploading yet, return the newest tag so manual checks can inform the user.
		return newerReleases
			.OrderByDescending(r => r.MsixDownloadUrl is not null)
			.ThenByDescending(r => r.Version)
			.First();
	}

	private static GitHubReleaseInfo? ParseReleaseElement(JsonElement element, string archSuffix)
	{
		if (element.ValueKind != JsonValueKind.Object)
			return null;

		if (element.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
			return null;

		var tagName = element.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : null;
		var version = ParseVersion(tagName);
		if (string.IsNullOrWhiteSpace(tagName) || version is null)
			return null;

		bool isPrerelease = element.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True;
		var htmlUrl = element.TryGetProperty("html_url", out var htmlProp) ? htmlProp.GetString() ?? ReleasesPageUrl : ReleasesPageUrl;
		var body = element.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() : null;

		string? assetName = null;
		string? downloadUrl = null;
		long sizeBytes = 0;

		if (element.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
		{
			foreach (var asset in assetsProp.EnumerateArray())
			{
				var name = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
				if (string.IsNullOrWhiteSpace(name) || !name.EndsWith(archSuffix, StringComparison.OrdinalIgnoreCase))
					continue;

				var candidateUrl = asset.TryGetProperty("browser_download_url", out var urlProp) ? urlProp.GetString() : null;
				if (string.IsNullOrWhiteSpace(candidateUrl))
					continue;

				assetName = name;
				downloadUrl = candidateUrl;
				sizeBytes = asset.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out var parsedSize)
					? parsedSize
					: 0;
				break;
			}
		}

		return new GitHubReleaseInfo(tagName, version, isPrerelease, htmlUrl, body, assetName, downloadUrl, sizeBytes);
	}

	private static PackageSignatureKind GetSignatureKind()
	{
		try
		{
			return Package.Current.SignatureKind;
		}
		catch
		{
			return PackageSignatureKind.None;
		}
	}

	private static string GetCurrentVersionString()
	{
		try
		{
			var pkgVersion = Package.Current.Id.Version;
			return $"{pkgVersion.Major}.{pkgVersion.Minor}.{pkgVersion.Build}";
		}
		catch
		{
			try
			{
				return ProcessInfoHelper.GetFileVersionInfo().FileVersion ?? string.Empty;
			}
			catch
			{
				return string.Empty;
			}
		}
	}

	private static string GetCurrentArchAssetSuffix()
	{
		try
		{
			return Package.Current.Id.Architecture switch
			{
				ProcessorArchitecture.Arm64 => "_arm64.msix",
				_ => "_x64.msix"
			};
		}
		catch
		{
			return RuntimeInformation.ProcessArchitecture switch
			{
				Architecture.Arm64 => "_arm64.msix",
				_ => "_x64.msix"
			};
		}
	}

	private static Version? ParseVersion(string? text)
	{
		if (string.IsNullOrWhiteSpace(text))
			return null;

		var cleaned = text.Trim().TrimStart('v', 'V');
		var dashIndex = cleaned.IndexOf('-');
		if (dashIndex >= 0)
			cleaned = cleaned[..dashIndex];

		var numbers = cleaned.Split('.').Take(3).ToList();
		while (numbers.Count < 3)
			numbers.Add("0");

		return Version.TryParse(string.Join('.', numbers), out var version) ? version : null;
	}

	private static HttpClient CreateHttpClient(TimeSpan timeout)
	{
		var client = new HttpClient { Timeout = timeout };
		var version = ParseVersion(GetCurrentVersionString())?.ToString(3) ?? "1.0.0";
		client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Tunetastic", version));
		client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
		client.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
		return client;
	}
}
