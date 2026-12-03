using Microsoft.UI.Dispatching;

namespace Tunetastic.Common.Services;

/// <summary>
/// Singleton service that manages the application's sleep timer state, persisted options,
/// countdown ticks, and end-of-timer actions (pause playback or exit the application).
/// </summary>
public sealed partial class SleepTimerService : ObservableObject
{
	private static SleepTimerService? _instance;

	/// <summary>
	/// Gets the singleton <see cref="SleepTimerService"/> instance.
	/// </summary>
	public static SleepTimerService Instance => _instance ??= new SleepTimerService();

	private DispatcherQueue? _dispatcherQueue;
	private DispatcherQueueTimer? _timer;
	private DateTimeOffset? _endTimeUtc;

	private SleepTimerService()
	{
	}

	private bool _isActive;
	/// <summary>
	/// Gets whether a sleep timer countdown or end-of-song wait is currently active.
	/// </summary>
	public bool IsActive
	{
		get => _isActive;
		private set => SetProperty(ref _isActive, value);
	}

	private bool _isWaitingForSongEnd;
	/// <summary>
	/// Gets whether the countdown has finished and the timer is waiting for the current song to end.
	/// </summary>
	public bool IsWaitingForSongEnd
	{
		get => _isWaitingForSongEnd;
		private set => SetProperty(ref _isWaitingForSongEnd, value);
	}

	private TimeSpan _remainingTime;
	/// <summary>
	/// Gets the remaining time until the sleep timer triggers.
	/// </summary>
	public TimeSpan RemainingTime
	{
		get => _remainingTime;
		private set => SetProperty(ref _remainingTime, value);
	}

	private DateTimeOffset? _targetEndTime;
	/// <summary>
	/// Gets the local target date and time when the countdown is scheduled to finish, if active.
	/// </summary>
	public DateTimeOffset? TargetEndTime
	{
		get => _targetEndTime;
		private set => SetProperty(ref _targetEndTime, value);
	}

	private string _titleBarText = string.Empty;
	/// <summary>
	/// Gets the formatted countdown or status text shown on the title bar button.
	/// </summary>
	public string TitleBarText
	{
		get => _titleBarText;
		private set => SetProperty(ref _titleBarText, value);
	}
}

