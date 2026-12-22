using Microsoft.UI.Dispatching;
using Windows.Storage;

namespace Tunetastic.Common.Services;

/// <summary>
/// Singleton service that manages the application's sleep timer state, persisted options,
/// countdown ticks, and end-of-timer actions (pause playback or exit the application).
/// </summary>
public sealed partial class SleepTimerService : ObservableObject
{
	private static SleepTimerService? _instance;

	/// <summary>
	/// Gets the maximum supported duration for the sleep timer (24 hours).
	/// </summary>
	public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);

	/// <summary>
	/// Gets the singleton <see cref="SleepTimerService"/> instance.
	/// </summary>
	public static SleepTimerService Instance => _instance ??= new SleepTimerService();

	private DispatcherQueue? _dispatcherQueue;
	private DispatcherQueueTimer? _timer;
	private DateTimeOffset? _endTimeUtc;

	/// <summary>
	/// Raised when the sleep timer expires with <see cref="CloseAppOnEnd"/> enabled.
	/// </summary>
	public event EventHandler? ExitRequested;

	private SleepTimerService() { }

	/// <summary>
	/// Gets whether a sleep timer countdown or end-of-song wait is currently active.
	/// </summary>
	public bool IsActive
	{
		get;
		private set => SetProperty(ref field, value);
	}

	/// <summary>
	/// Gets whether the countdown has finished and the timer is waiting for the current song to end.
	/// </summary>
	public bool IsWaitingForSongEnd
	{
		get;
		private set => SetProperty(ref field, value);
	}

	/// <summary>
	/// Gets the remaining time until the sleep timer triggers.
	/// </summary>
	public TimeSpan RemainingTime
	{
		get;
		private set => SetProperty(ref field, value);
	}

	/// <summary>
	/// Gets the local target date and time when the countdown is scheduled to finish, if active.
	/// </summary>
	public DateTimeOffset? TargetEndTime
	{
		get;
		private set => SetProperty(ref field, value);
	}

	/// <summary>
	/// Gets the compact unit-based countdown or status text shown on the title bar button (e.g., "5 hours", "10 mins", "10 secs").
	/// </summary>
	public string TitleBarText
	{
		get;
		private set => SetProperty(ref field, value);
	} = string.Empty;

	/// <summary>
	/// Gets the full countdown or status text shown inside the sleep timer flyout (e.g., "5:00:00", "10:00", "00:10").
	/// </summary>
	public string CountdownText
	{
		get;
		private set => SetProperty(ref field, value);
	} = string.Empty;

	/// <summary>
	/// Gets or sets whether the sleep timer waits for the currently playing song to finish after the countdown ends.
	/// </summary>
	public bool WaitForSongEnd
	{
		get;
		set
		{
			if (SetProperty(ref field, value))
			{
				ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.SleepTimerWaitForSongEnd)] = value;
				if (!value && IsWaitingForSongEnd)
				{
					Cancel();
					ExecuteEndAction(fromTrackEnd: false);
				}
			}
		}
	} = ReadBoolSetting(LocalSave.SleepTimerWaitForSongEnd, false);

	/// <summary>
	/// Gets or sets whether the sleep timer completely closes the application instead of pausing playback.
	/// </summary>
	public bool CloseAppOnEnd
	{
		get;
		set
		{
			if (SetProperty(ref field, value))
			{
				ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.SleepTimerCloseAppOnEnd)] = value;
			}
		}
	} = ReadBoolSetting(LocalSave.SleepTimerCloseAppOnEnd, false);

	/// <summary>
	/// Starts a countdown sleep timer for the specified duration.
	/// </summary>
	/// <param name="duration">The duration until the sleep timer expires. Must be greater than zero.</param>
	public void StartTimer(TimeSpan duration)
	{
		StartTimerInternal(duration, clampToMax: true);
	}

	private void StartTimerInternal(TimeSpan duration, bool clampToMax)
	{
		if (duration <= TimeSpan.Zero)
			return;

		if (clampToMax && duration > MaxDuration)
			duration = MaxDuration;

		EnsureTimerInitialized();

		var utcNow = DateTimeOffset.UtcNow;
		_endTimeUtc = utcNow + duration;
		TargetEndTime = _endTimeUtc.Value.ToLocalTime();
		IsWaitingForSongEnd = false;
		IsActive = true;
		_eligibleForOneMinuteWarning = duration > TimeSpan.FromSeconds(65);
		_oneMinuteWarningShown = false;

		UpdateCountdownDisplay();
		_timer?.Start();

		GlobalNotification.Success(
			$"Sleep timer set for {FormatTitleBarText(duration)} (ends at {TargetEndTime:t}).",
			subTitle: "Sleep Timer",
			duration: TimeSpan.FromSeconds(3),
			key: "sleep-timer");
	}

	/// <summary>
	/// Starts a sleep timer targeting the next occurrence of the specified local time of day.
	/// </summary>
	/// <param name="timeOfDay">The local wall-clock time at which the sleep timer should trigger.</param>
	public void StartAtClockTime(TimeSpan timeOfDay)
	{
		var nowLocal = DateTime.Now;
		var targetLocal = nowLocal.Date.Add(timeOfDay);
		if (targetLocal <= nowLocal)
			targetLocal = targetLocal.AddDays(1);

		var targetOffset = new DateTimeOffset(targetLocal, TimeZoneInfo.Local.GetUtcOffset(targetLocal));
		var duration = targetOffset - DateTimeOffset.UtcNow;
		// Do not clamp clock-time targets to 24h, because fall-back DST transitions can span up to 25 elapsed hours.
		StartTimerInternal(duration, clampToMax: false);
	}

	/// <summary>
	/// Extends an active countdown timer by the specified extra duration.
	/// </summary>
	/// <param name="extra">The amount of time to add to the current countdown.</param>
	public void Extend(TimeSpan extra)
	{
		if (!IsActive || IsWaitingForSongEnd || !_endTimeUtc.HasValue || extra <= TimeSpan.Zero)
			return;

		var maxEndTime = DateTimeOffset.UtcNow + MaxDuration;
		if (_endTimeUtc.Value >= maxEndTime)
			return;

		var candidateEndTime = _endTimeUtc.Value + extra;
		_endTimeUtc = candidateEndTime > maxEndTime ? maxEndTime : candidateEndTime;
		TargetEndTime = _endTimeUtc.Value.ToLocalTime();
		if (_endTimeUtc.Value - DateTimeOffset.UtcNow > TimeSpan.FromSeconds(65))
		{
			_eligibleForOneMinuteWarning = true;
			_oneMinuteWarningShown = false;
		}
		UpdateCountdownDisplay();

		GlobalNotification.Success(
			$"Sleep timer extended ({FormatTitleBarText(RemainingTime)} remaining).",
			subTitle: "Sleep Timer",
			duration: TimeSpan.FromSeconds(3),
			key: "sleep-timer");
	}

	/// <summary>
	/// Reduces an active countdown timer by the specified duration, keeping at least 1 second remaining.
	/// </summary>
	/// <param name="amount">The amount of time to subtract from the current countdown.</param>
	public void Reduce(TimeSpan amount)
	{
		if (!IsActive || IsWaitingForSongEnd || !_endTimeUtc.HasValue || amount <= TimeSpan.Zero)
			return;

		var minEndTime = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1);
		var candidateEndTime = _endTimeUtc.Value - amount;
		_endTimeUtc = candidateEndTime > minEndTime ? candidateEndTime : minEndTime;
		TargetEndTime = _endTimeUtc.Value.ToLocalTime();
		UpdateCountdownDisplay();

		GlobalNotification.Success(
			$"Sleep timer reduced ({FormatTitleBarText(RemainingTime)} remaining).",
			subTitle: "Sleep Timer",
			duration: TimeSpan.FromSeconds(3),
			key: "sleep-timer");
	}

	/// <summary>
	/// Cancels any active sleep timer or pending end-of-track trigger and resets state.
	/// </summary>
	public void Cancel()
	{
		bool wasActive = IsActive;
		ResetTimerState();

		if (wasActive)
		{
			GlobalNotification.Info(
				"Sleep timer cancelled.",
				subTitle: "Sleep Timer",
				duration: TimeSpan.FromSeconds(3),
				key: "sleep-timer");
		}
	}

	private bool _eligibleForOneMinuteWarning;
	private bool _oneMinuteWarningShown;

	private void ResetTimerState()
	{
		_timer?.Stop();
		_endTimeUtc = null;
		_eligibleForOneMinuteWarning = false;
		_oneMinuteWarningShown = false;
		IsWaitingForSongEnd = false;
		IsActive = false;
		RemainingTime = TimeSpan.Zero;
		TargetEndTime = null;
		TitleBarText = string.Empty;
		CountdownText = string.Empty;
	}

	/// <summary>
	/// Checks whether the sleep timer is waiting for the current song to end; if so, resets state,
	/// executes the configured end action, and returns <c>true</c>.
	/// </summary>
	/// <returns><c>true</c> if a pending end-of-track sleep timer was consumed; otherwise <c>false</c>.</returns>
	public bool ConsumePendingEndOfTrack()
	{
		if (!IsWaitingForSongEnd)
			return false;

		ResetTimerState();
		ExecuteEndAction(fromTrackEnd: true);
		return true;
	}

	private void EnsureTimerInitialized()
	{
		if (_timer != null)
			return;

		_dispatcherQueue ??= DispatcherQueue.GetForCurrentThread() ?? App.MainWindow?.DispatcherQueue;
		if (_dispatcherQueue == null)
			return;

		_timer = _dispatcherQueue.CreateTimer();
		_timer.Interval = TimeSpan.FromMilliseconds(500);
		_timer.IsRepeating = true;
		_timer.Tick += OnTimerTick;
	}

	private void OnTimerTick(DispatcherQueueTimer sender, object args)
	{
		UpdateCountdownDisplay();
	}

	private void UpdateCountdownDisplay()
	{
		if (!_endTimeUtc.HasValue)
			return;

		var remaining = _endTimeUtc.Value - DateTimeOffset.UtcNow;
		if (remaining <= TimeSpan.Zero)
		{
			HandleTimerExpired();
			return;
		}

		var roundedSeconds = Math.Ceiling(remaining.TotalSeconds);
		var displaySpan = TimeSpan.FromSeconds(roundedSeconds);

		RemainingTime = displaySpan;
		TitleBarText = FormatTitleBarText(displaySpan);
		CountdownText = FormatCountdownText(displaySpan);

		if (_eligibleForOneMinuteWarning && !_oneMinuteWarningShown && !WaitForSongEnd && remaining <= TimeSpan.FromSeconds(60))
		{
			_oneMinuteWarningShown = true;
			string endAction = CloseAppOnEnd ? "close the app" : "pause playback";
			GlobalNotification.Attention(
				$"Sleep timer will {endAction} in 1 minute.",
				subTitle: "Sleep Timer",
				duration: TimeSpan.FromSeconds(10),
				key: "sleep-timer",
				actions:
				[
					new NotificationAction("+5 min", () => Extend(TimeSpan.FromMinutes(5)), IsAccent: true),
					new NotificationAction("Cancel Timer", Cancel)
				]);
		}
	}

	private void HandleTimerExpired()
	{
		if (WaitForSongEnd && MusicPlayer.Instance.IsPlaying)
		{
			_timer?.Stop();
			_endTimeUtc = null;
			RemainingTime = TimeSpan.Zero;
			IsWaitingForSongEnd = true;
			TitleBarText = "After song";
			CountdownText = "After song";
			return;
		}

		ResetTimerState();
		ExecuteEndAction(fromTrackEnd: false);
	}

	private void ExecuteEndAction(bool fromTrackEnd)
	{
		if (CloseAppOnEnd)
		{
			if (fromTrackEnd)
			{
				MusicPlayer.Instance.ResetEndedTrackPosition();
			}

			ExitRequested?.Invoke(this, EventArgs.Empty);
			return;
		}

		if (fromTrackEnd)
		{
			MusicPlayer.Instance.PauseAfterTrackEnded();
			GlobalNotification.Info("Sleep timer ended after current song. Playback paused.", subTitle: "Sleep Timer", duration: TimeSpan.FromSeconds(6), key: "sleep-timer");
			return;
		}

		MusicPlayer.Instance.PauseOrSuppressPendingLoad();

		GlobalNotification.Info("Sleep timer ended. Playback paused.", subTitle: "Sleep Timer", duration: TimeSpan.FromSeconds(6), key: "sleep-timer");
	}

	private static string FormatTitleBarText(TimeSpan remaining)
	{
		if (remaining.TotalHours >= 1)
		{
			int hours = (int)remaining.TotalHours;
			return hours == 1 ? "1 hour" : $"{hours} hours";
		}

		if (remaining.TotalMinutes >= 1)
		{
			int minutes = (int)remaining.TotalMinutes;
			return minutes == 1 ? "1 min" : $"{minutes} mins";
		}

		int seconds = Math.Max(1, (int)remaining.TotalSeconds);
		return seconds == 1 ? "1 sec" : $"{seconds} secs";
	}

	private static string FormatCountdownText(TimeSpan remaining)
	{
		return remaining.TotalHours >= 1
			? $"{(int)remaining.TotalHours}:{remaining.Minutes:D2}:{remaining.Seconds:D2}"
			: $"{remaining.Minutes:D2}:{remaining.Seconds:D2}";
	}

	private static bool ReadBoolSetting(LocalSave key, bool defaultValue)
	{
		var raw = ApplicationData.Current.LocalSettings.Values[key.ToString()]?.ToString();
		return bool.TryParse(raw, out var parsed) ? parsed : defaultValue;
	}
}

