using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;

namespace Tunetastic.Common.Infrastructure;

/// <summary>
/// Duration presets for global notifications.
/// </summary>
public enum NotificationDuration
{
	Auto,
	Quick,
	Normal,
	Long,
	Extended,
	ErrorLong,
	UntilCompleted
}

/// <summary>
/// Describes an interactive button rendered inside a notification card.
/// </summary>
public sealed record NotificationAction(
	string Label,
	Action OnClick,
	bool IsAccent = false,
	bool CloseOnClick = true);

/// <summary>
/// Provides utility methods for displaying global Growl notifications to the user.
/// Supports all five severities, dynamic persistence, live progress updates,
/// key-based deduplication, and interactive action buttons.
/// </summary>
public static class GlobalNotification
{
	private static DispatcherQueue? _dispatcherQueue;
	private static readonly Dictionary<string, GrowlHandle> _activeHandlesByKey = new(StringComparer.Ordinal);
	private static readonly string VersionSuffix = ResolveThreePartVersion();

	private static string ResolveThreePartVersion()
	{
		try
		{
			var info = ProcessInfoHelper.GetFileVersionInfo();
			return $"v{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}";
		}
		catch
		{
			return ProcessInfoHelper.VersionWithPrefix;
		}
	}

	private static string GetNotificationTitle()
	{
		try
		{
			var values = ApplicationData.Current.LocalSettings.Values;
			object? raw = null;
			if (!values.TryGetValue(nameof(LocalSave.ShowVersionInfoWithTitle), out raw))
				values.TryGetValue("ShowVersionInfoOnTitleBar", out raw);

			bool showVersion = raw is null
				|| !bool.TryParse(raw.ToString(), out bool parsed)
				|| parsed;
			return showVersion ? $"{ProcessInfoHelper.ProductName} {VersionSuffix}" : ProcessInfoHelper.ProductName;
		}
		catch
		{
			return $"{ProcessInfoHelper.ProductName} {VersionSuffix}";
		}
	}

	private static IconElement GetImageIcon()
	{
		return new ImageIcon
		{
			Source = new BitmapImage(new Uri("ms-appx:///Assets/AppIcon.png"))
		};
	}

	/// <summary>
	/// Initializes <see cref="GrowlGlobal"/> defaults and captures the UI <see cref="DispatcherQueue"/>.
	/// Call once at startup right after <c>App.MainWindow</c> is created.
	/// </summary>
	public static void Initialize(DispatcherQueue dispatcherQueue)
	{
		_dispatcherQueue = dispatcherQueue;
		GrowlGlobal.DispatcherQueue = dispatcherQueue;
		GrowlGlobal.DefaultPosition = GrowlPosition.TopRight;
		GrowlGlobal.DefaultMonitor = GetSavedMonitor();
		GrowlGlobal.LayoutMode = GrowlHostLayoutMode.List;
		GrowlGlobal.MaxVisiblePerPosition = 5;
		GrowlGlobal.DefaultShowAnimation = GrowlShowAnimation.Slide;
		GrowlGlobal.DefaultCloseAnimation = GrowlCloseAnimation.Slide;
		GrowlGlobal.DefaultColorStyle = GrowlCardColorStyle.Gradient;
		GrowlGlobal.DefaultSound = GrowlSound.None;
	}

	/// <summary>
	/// Reads the persisted <see cref="GrowlMonitor"/> preference from local settings.
	/// </summary>
	public static GrowlMonitor GetSavedMonitor()
	{
		try
		{
			var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.NotificationMonitor)]?.ToString();
			return Enum.TryParse<GrowlMonitor>(raw, ignoreCase: true, out var monitor)
				? monitor
				: GrowlMonitor.Primary;
		}
		catch
		{
			return GrowlMonitor.Primary;
		}
	}

	/// <summary>
	/// Persists the preferred notification monitor and applies it to <see cref="GrowlGlobal"/> immediately.
	/// </summary>
	public static void SetMonitor(GrowlMonitor monitor)
	{
		try
		{
			ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.NotificationMonitor)] = monitor.ToString();
		}
		catch
		{
			// Ignore settings write failure
		}
		GrowlGlobal.DefaultMonitor = monitor;
	}

	/// <summary>
	/// Clears all active notifications and closes any global Growl windows on app exit.
	/// </summary>
	public static void Shutdown()
	{
		try
		{
			Growl.ClearAllHosts();
			GrowlGlobal.Shutdown();
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"[GlobalNotification] Failed to shutdown GrowlGlobal: {ex}");
		}
	}

	/// <summary>
	/// Resolves a <see cref="NotificationDuration"/> preset into a concrete <see cref="TimeSpan"/>,
	/// or <see langword="null"/> for <see cref="NotificationDuration.UntilCompleted"/>.
	/// </summary>
	public static TimeSpan? ResolveDuration(GrowlCardSeverity severity, string message, NotificationDuration preset, bool hasActions = false)
	{
		return preset switch
		{
			NotificationDuration.Quick => TimeSpan.FromSeconds(3),
			NotificationDuration.Normal => TimeSpan.FromSeconds(5),
			NotificationDuration.Long => TimeSpan.FromSeconds(8),
			NotificationDuration.Extended => TimeSpan.FromSeconds(12),
			NotificationDuration.ErrorLong => TimeSpan.FromSeconds(15),
			NotificationDuration.UntilCompleted => null,
			_ => ComputeDynamicDuration(severity, message, hasActions)
		};
	}

	private static TimeSpan ComputeDynamicDuration(GrowlCardSeverity severity, string message, bool hasActions)
	{
		int length = message?.Length ?? 0;

		double seconds = severity switch
		{
			GrowlCardSeverity.Info => Math.Clamp(3.0 + (length / 70.0), 3.0, 7.0),
			GrowlCardSeverity.Success => Math.Clamp(4.0 + (length / 70.0), 4.0, 8.0),
			GrowlCardSeverity.Warning => Math.Clamp(7.0 + (length / 60.0), 7.0, 12.0),
			GrowlCardSeverity.Attention => Math.Clamp((hasActions ? 10.0 : 8.0) + (length / 60.0), 8.0, 14.0),
			GrowlCardSeverity.Error => 15.0,
			_ => 5.0
		};

		return TimeSpan.FromSeconds(Math.Round(seconds, 1));
	}

	// ─── Fire-and-forget convenience methods (all 5 severities) ───────────

	public static void Info(
		string message,
		string? subTitle = null,
		TimeSpan? duration = null,
		string? key = null,
		NotificationAction[]? actions = null,
		Action? invoked = null,
		bool closeOnInvoke = false,
		GrowlSound? sound = null) =>
		_ = ShowAsync(GrowlCardSeverity.Info, message, subTitle, duration, NotificationDuration.Auto, key, actions, invoked, closeOnInvoke, sound);

	public static void Success(
		string message,
		string? subTitle = null,
		TimeSpan? duration = null,
		string? key = null,
		NotificationAction[]? actions = null,
		Action? invoked = null,
		bool closeOnInvoke = false,
		GrowlSound? sound = null) =>
		_ = ShowAsync(GrowlCardSeverity.Success, message, subTitle, duration, NotificationDuration.Auto, key, actions, invoked, closeOnInvoke, sound);

	public static void Warning(
		string message,
		string? subTitle = null,
		TimeSpan? duration = null,
		string? key = null,
		NotificationAction[]? actions = null,
		Action? invoked = null,
		bool closeOnInvoke = false,
		GrowlSound? sound = null) =>
		_ = ShowAsync(GrowlCardSeverity.Warning, message, subTitle, duration, NotificationDuration.Auto, key, actions, invoked, closeOnInvoke, sound);

	public static void Error(
		string message,
		string? subTitle = null,
		TimeSpan? duration = null,
		string? key = null,
		NotificationAction[]? actions = null,
		Action? invoked = null,
		bool closeOnInvoke = false,
		GrowlSound? sound = null) =>
		_ = ShowAsync(GrowlCardSeverity.Error, message, subTitle, duration, NotificationDuration.Auto, key, actions, invoked, closeOnInvoke, sound);

	public static void Attention(
		string message,
		string? subTitle = null,
		TimeSpan? duration = null,
		string? key = null,
		NotificationAction[]? actions = null,
		Action? invoked = null,
		bool closeOnInvoke = false,
		GrowlSound? sound = null) =>
		_ = ShowAsync(GrowlCardSeverity.Attention, message, subTitle, duration, NotificationDuration.Auto, key, actions, invoked, closeOnInvoke, sound);

	// ─── Async methods returning GrowlHandle? ─────────────────────────────

	public static Task<GrowlHandle?> InfoAsync(
		string message,
		string? subTitle = null,
		TimeSpan? duration = null,
		string? key = null,
		NotificationAction[]? actions = null,
		Action? invoked = null,
		bool closeOnInvoke = false,
		GrowlSound? sound = null) =>
		ShowAsync(GrowlCardSeverity.Info, message, subTitle, duration, NotificationDuration.Auto, key, actions, invoked, closeOnInvoke, sound);

	public static Task<GrowlHandle?> SuccessAsync(
		string message,
		string? subTitle = null,
		TimeSpan? duration = null,
		string? key = null,
		NotificationAction[]? actions = null,
		Action? invoked = null,
		bool closeOnInvoke = false,
		GrowlSound? sound = null) =>
		ShowAsync(GrowlCardSeverity.Success, message, subTitle, duration, NotificationDuration.Auto, key, actions, invoked, closeOnInvoke, sound);

	public static Task<GrowlHandle?> WarningAsync(
		string message,
		string? subTitle = null,
		TimeSpan? duration = null,
		string? key = null,
		NotificationAction[]? actions = null,
		Action? invoked = null,
		bool closeOnInvoke = false,
		GrowlSound? sound = null) =>
		ShowAsync(GrowlCardSeverity.Warning, message, subTitle, duration, NotificationDuration.Auto, key, actions, invoked, closeOnInvoke, sound);

	public static Task<GrowlHandle?> ErrorAsync(
		string message,
		string? subTitle = null,
		TimeSpan? duration = null,
		string? key = null,
		NotificationAction[]? actions = null,
		Action? invoked = null,
		bool closeOnInvoke = false,
		GrowlSound? sound = null) =>
		ShowAsync(GrowlCardSeverity.Error, message, subTitle, duration, NotificationDuration.Auto, key, actions, invoked, closeOnInvoke, sound);

	public static Task<GrowlHandle?> AttentionAsync(
		string message,
		string? subTitle = null,
		TimeSpan? duration = null,
		string? key = null,
		NotificationAction[]? actions = null,
		Action? invoked = null,
		bool closeOnInvoke = false,
		GrowlSound? sound = null) =>
		ShowAsync(GrowlCardSeverity.Attention, message, subTitle, duration, NotificationDuration.Auto, key, actions, invoked, closeOnInvoke, sound);

	/// <summary>
	/// Shows a persistent progress notification card and returns its <see cref="GrowlHandle"/>
	/// so the caller can update progress and morph to a final severity when complete.
	/// </summary>
	public static Task<GrowlHandle?> ShowProgressAsync(
		string message,
		string? subTitle = null,
		string? key = null,
		GrowlCardSeverity severity = GrowlCardSeverity.Info,
		GrowlCardProgressType progressType = GrowlCardProgressType.Bar,
		double progress = 0,
		bool isIndeterminate = false,
		NotificationAction[]? actions = null)
	{
		return ShowInternalAsync(
			severity: severity,
			message: message,
			subTitle: subTitle,
			explicitDuration: null,
			durationPreset: NotificationDuration.UntilCompleted,
			key: key,
			actions: actions,
			invoked: null,
			closeOnInvoke: false,
			sound: null,
			showProgress: true,
			progressType: progressType,
			progress: progress,
			isProgressIndeterminate: isIndeterminate);
	}

	/// <summary>
	/// Transitions an active progress <see cref="GrowlHandle"/> to a final severity and starts
	/// its auto-close countdown timer, falling back to a new notification if the handle is closed or null.
	/// </summary>
	public static void CompleteProgress(
		GrowlHandle? handle,
		GrowlCardSeverity severity,
		string message,
		string? subTitle = null,
		TimeSpan? duration = null,
		string? key = null,
		NotificationAction[]? actions = null)
	{
		TimeSpan effectiveDuration = duration ?? ResolveDuration(severity, message, NotificationDuration.Auto, actions is { Length: > 0 })!.Value;

		if (handle is not null && !handle.IsClosed)
		{
			GrowlHandle?[] handleRef = [handle];
			handle.Update(card =>
			{
				card.Title = GetNotificationTitle();
				if (subTitle is not null)
					card.SubTitle = subTitle;
				card.Content = message;
				card.ShowProgress = false;
				card.IsProgressIndeterminate = false;
				card.IsProgressError = false;
				card.ActionContent = actions is { Length: > 0 } ? BuildActionContent(actions, handleRef) : null;
				card.AutoCloseDuration = effectiveDuration;
				card.AutoClose = GrowlCardAutoClose.All;
				card.ShowCountdown = true;
				card.ShowCountdownText = true;
				card.CountdownSeverity = GrowlCardCountdownSeverity.FollowCardSeverity;
				card.CountdownColorStyle = GrowlCardCountdownColorStyle.Vivid;
				card.CountdownPlacement = GrowlCardCountdownPlacement.Bottom;
				card.Severity = severity;
			});
			return;
		}

		_ = ShowAsync(severity, message, subTitle, effectiveDuration, NotificationDuration.Auto, key, actions);
	}

	public static Task<GrowlHandle?> ShowAsync(
		GrowlCardSeverity severity,
		string message,
		string? subTitle = null,
		TimeSpan? duration = null,
		NotificationDuration preset = NotificationDuration.Auto,
		string? key = null,
		NotificationAction[]? actions = null,
		Action? invoked = null,
		bool closeOnInvoke = false,
		GrowlSound? sound = null)
	{
		return ShowInternalAsync(
			severity: severity,
			message: message,
			subTitle: subTitle,
			explicitDuration: duration,
			durationPreset: preset,
			key: key,
			actions: actions,
			invoked: invoked,
			closeOnInvoke: closeOnInvoke,
			sound: sound,
			showProgress: false,
			progressType: GrowlCardProgressType.Bar,
			progress: 0,
			isProgressIndeterminate: false);
	}

	private static Task<GrowlHandle?> ShowInternalAsync(
		GrowlCardSeverity severity,
		string message,
		string? subTitle,
		TimeSpan? explicitDuration,
		NotificationDuration durationPreset,
		string? key,
		NotificationAction[]? actions,
		Action? invoked,
		bool closeOnInvoke,
		GrowlSound? sound,
		bool showProgress,
		GrowlCardProgressType progressType,
		double progress,
		bool isProgressIndeterminate)
	{
		var tcs = new TaskCompletionSource<GrowlHandle?>(TaskCreationOptions.RunContinuationsAsynchronously);

		RunOnUIThread(async () =>
		{
			try
			{
				GrowlGlobal.DispatcherQueue ??= App.MainWindow?.DispatcherQueue;

				TimeSpan? resolvedDuration = explicitDuration
					?? ResolveDuration(severity, message, durationPreset, actions is { Length: > 0 });

				GrowlCardAutoClose autoClose = resolvedDuration.HasValue
					? GrowlCardAutoClose.All
					: GrowlCardAutoClose.None;

				GrowlHandle?[] handleRef = [null];
				object? actionContent = actions is { Length: > 0 }
					? BuildActionContent(actions, handleRef)
					: null;

				var options = new GrowlOptions
				{
					Scope = GrowlScope.Global,
					Severity = severity,
					Title = GetNotificationTitle(),
					SubTitle = subTitle ?? string.Empty,
					Message = message,
					ActionContent = actionContent,
					Key = key,
					DisplayMode = GrowlCardDisplayMode.Card,
					ColorStyle = GrowlCardColorStyle.Gradient,
					ShowGradientBackground = true,
					GradientIntensity = GrowlCardGradientIntensity.Light,
					IndicatorPlacement = GrowlCardIndicatorPlacement.Left,
					Icon = GetImageIcon(),
					ShowCloseButton = true,
					AutoClose = autoClose,
					AutoCloseDuration = resolvedDuration ?? TimeSpan.FromSeconds(15),
					PauseAutoCloseOnPointerOver = true,
					CountdownSeverity = GrowlCardCountdownSeverity.FollowCardSeverity,
					CountdownColorStyle = GrowlCardCountdownColorStyle.Vivid,
					SentTimeVisibility = (autoClose == GrowlCardAutoClose.None || severity is GrowlCardSeverity.Error or GrowlCardSeverity.Attention)
						? GrowlCardSentTimeVisibility.OnHover
						: GrowlCardSentTimeVisibility.Hidden,
					ShowAnimation = GrowlShowAnimation.Slide,
					CloseAnimation = GrowlCloseAnimation.Slide,
					ShowProgress = showProgress,
					ProgressType = progressType,
					Progress = progress,
					IsProgressIndeterminate = isProgressIndeterminate,
					CloseOnInvoke = closeOnInvoke,
					Invoked = invoked is not null ? _ => invoked() : null,
					Sound = sound,
					Configure = card =>
					{
						card.IndicatorThickness = 4;
						card.CountdownPlacement = GrowlCardCountdownPlacement.Bottom;
						card.ShowCountdown = autoClose != GrowlCardAutoClose.None;
						card.ShowCountdownText = autoClose != GrowlCardAutoClose.None;
					}
				};

				var handle = Growl.Show(options);
				handleRef[0] = handle;
				if (!string.IsNullOrEmpty(key) && handle is not null)
					_activeHandlesByKey[key] = handle;

				await Task.Delay(20);
				MainWindow._instance?.BringToFront();
				tcs.TrySetResult(handle);
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"[GlobalNotification] Failed to show notification: {ex}");
				tcs.TrySetResult(null);
			}
		});

		return tcs.Task;
	}

	private static object BuildActionContent(NotificationAction[] actions, GrowlHandle?[] handleRef)
	{
		Button CreateButton(NotificationAction spec)
		{
			var btn = new Button { Content = spec.Label };
			if (spec.IsAccent && Application.Current?.Resources.TryGetValue("AccentButtonStyle", out var styleObj) == true && styleObj is Style accentStyle)
			{
				btn.Style = accentStyle;
			}
			btn.Click += (_, _) =>
			{
				try
				{
					spec.OnClick();
				}
				finally
				{
					if (spec.CloseOnClick)
						handleRef[0]?.Close();
				}
			};
			return btn;
		}

		if (actions.Length == 1)
			return CreateButton(actions[0]);

		var panel = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			Spacing = 8
		};
		foreach (var action in actions)
			panel.Children.Add(CreateButton(action));
		return panel;
	}

	/// <summary>
	/// Closes an active notification previously shown with <paramref name="key"/>, if still open.
	/// </summary>
	public static void Dismiss(string key)
	{
		if (string.IsNullOrEmpty(key)) return;
		RunOnUIThread(() =>
		{
			if (_activeHandlesByKey.TryGetValue(key, out var handle))
			{
				_activeHandlesByKey.Remove(key);
				if (!handle.IsClosed)
					handle.Close();
			}
		});
	}

	private static void RunOnUIThread(Action action)
	{
		var dispatcherQueue = _dispatcherQueue ?? App.MainWindow?.DispatcherQueue;
		if (dispatcherQueue == null)
		{
			Debug.WriteLine("[GlobalNotification] No UI DispatcherQueue available; notification dropped.");
			return;
		}

		if (dispatcherQueue.HasThreadAccess)
		{
			action();
		}
		else
		{
			dispatcherQueue.TryEnqueue(() => action());
		}
	}
}
