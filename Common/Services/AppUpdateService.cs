using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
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
/// Centralizes install-source detection and GitHub Releases update checking for sideloaded MSIX installs.
/// </summary>
public static partial class AppUpdateService
{
	public const string ReleasesPageUrl = "https://github.com/AMit-KP/Tunetastic/releases";

	private const string LatestReleaseApiUrl = "https://api.github.com/repos/AMit-KP/Tunetastic/releases/latest";
	private const string ReleasesListApiUrl = "https://api.github.com/repos/AMit-KP/Tunetastic/releases?per_page=20";

	private static readonly HttpClient ApiHttpClient = CreateHttpClient(TimeSpan.FromSeconds(15));

	/// <summary>
	/// Gets whether the running package is signed by the Microsoft Store.
	/// </summary>
	public static bool IsStoreInstall => GetSignatureKind() == PackageSignatureKind.Store;

	/// <summary>
	/// Gets whether the running package is a sideloaded (developer- or enterprise-signed) MSIX.
	/// </summary>
	public static bool IsSideloadedInstall => GetSignatureKind() is PackageSignatureKind.Developer or PackageSignatureKind.Enterprise;

	/// <summary>
	/// Gets whether the user has opted into pre-release GitHub update checks.
	/// Defaults to <see langword="false"/>.
	/// </summary>
	public static bool IncludePreReleases
	{
		get
		{
			try
			{
				var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CheckForPreReleaseUpdates)]?.ToString();
				return bool.TryParse(raw, out var enabled) && enabled;
			}
			catch
			{
				return false;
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
			return ProcessInfoHelper.GetFileVersionInfo().FileVersion ?? string.Empty;
		}
		catch
		{
			return string.Empty;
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
