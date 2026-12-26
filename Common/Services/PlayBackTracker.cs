namespace Tunetastic.Common.Services;

/// <summary>
/// Tracks playback activity of a media item, including play time, playback position, and playback count state.
/// </summary>
public class PlaybackTracker
{
	/// <summary>
	/// Stores the cumulative duration for which the current media item has been played.
	/// This value is updated when playback is paused or stopped and represents the total
	/// play time across all playback sessions. The value is reset when the playback
	/// tracker is reset.
	/// </summary>
	private TimeSpan _totalPlayTime = TimeSpan.Zero;

	/// <summary>
	/// Indicates whether the play count for the current media item has already been incremented
	/// during this playback session. Prevents multiple increments for the same playback period.
	/// The value is reset when the playback tracker is reset.
	/// </summary>
	public bool AlreadyCounted { get; private set; } = false;

	/// <summary>
	/// Gets or sets how the current playback session was initiated.
	/// </summary>
	public PlayOrigin Origin { get; set; } = PlayOrigin.AutoAdvance;

	/// <summary>
	/// Indicates whether the session's origin counter (<c>DirectPickCount</c> or <c>ReplayCount</c>)
	/// has already been recorded so pause/resume does not double-count.
	/// </summary>
	public bool HasRecordedOriginCount { get; private set; } = false;

	/// <summary>
	/// Tracks how many seconds of <see cref="_totalPlayTime"/> have already been flushed to the database
	/// so repeated flushes (pause, track change, exit) never double-count listening time.
	/// </summary>
	private double _flushedListenSeconds = 0;


	/// <summary>
	/// Tracks the timestamp marking the start of the most recent playback session.
	/// This value is set when playback begins and cleared when the session ends
	/// (e.g., when paused or stopped). It is used to calculate the elapsed playback
	/// time for the current session.
	/// </summary>
	private DateTime? _lastPlayStart = null;

	/// <summary>
	/// Starts playback for the current media item by tracking the beginning of the playback period.
	/// If playback has not started before, the start time is recorded.
	/// </summary>
	public void StartPlayback()
	{
		_lastPlayStart ??= DateTime.UtcNow;
	}

	/// <summary>
	/// Pauses the current playback session and updates the total play time by adding the elapsed time
	/// since the playback was last started. If playback has already been paused or not started, this
	/// method has no effect.
	/// </summary>
	public void PausePlayback()
	{
		if (_lastPlayStart != null)
		{
			_totalPlayTime += DateTime.UtcNow - _lastPlayStart.Value;
			_lastPlayStart = null;
		}
	}

	/// <summary>
	/// Calculates and returns the total playback time accumulated, including the active playback session if applicable.
	/// If playback is currently ongoing, the elapsed time since playback started is added to the previously tracked total time.
	/// </summary>
	/// <returns>The total playback time as a TimeSpan object.</returns>
	public TimeSpan GetTotalPlayTime()
	{
		if (_lastPlayStart != null)
		{
			var currentPlay = DateTime.UtcNow - _lastPlayStart.Value;
			return _totalPlayTime + currentPlay;
		}

		return _totalPlayTime;
	}

	/// <summary>
	/// Marks the play count as recorded for the current media playback session.
	/// This indicates that the play count should no longer be incremented
	/// for the current playback session to avoid duplicate updates.
	/// </summary>
	public void MarkPlayCountRecorded()
	{
		AlreadyCounted = true;
	}

	/// <summary>
	/// Marks the session's origin counter (<c>DirectPickCount</c> or <c>ReplayCount</c>) as recorded
	/// so subsequent resume events do not increment it again.
	/// </summary>
	public void MarkOriginCountRecorded()
	{
		HasRecordedOriginCount = true;
	}

	/// <summary>
	/// Returns the number of active playback seconds accumulated since the previous flush
	/// and advances the flushed watermark so listening time is never double-counted.
	/// </summary>
	public double ConsumeUnflushedListenSeconds()
	{
		double totalSeconds = GetTotalPlayTime().TotalSeconds;
		double delta = totalSeconds - _flushedListenSeconds;
		if (delta <= 0)
			return 0;

		_flushedListenSeconds = totalSeconds;
		return delta;
	}

	/// <summary>
	/// Resets the playback tracker by clearing all tracking data, including total play time,
	/// playback count state, origin attribution state, flushed listen watermark, and playback start timestamp.
	/// </summary>
	/// <param name="origin">The origin to assign to the new playback session.</param>
	public void Reset(PlayOrigin origin = PlayOrigin.AutoAdvance)
	{
		_totalPlayTime = TimeSpan.Zero;
		_lastPlayStart = null;
		AlreadyCounted = false;
		Origin = origin;
		HasRecordedOriginCount = false;
		_flushedListenSeconds = 0;
	}

	/// <summary>
	/// Restores a previously captured session state when a requested track transition is canceled,
	/// preserving accumulated play time, count flags, origin attribution, and the flushed watermark.
	/// </summary>
	public void Restore(
		TimeSpan totalPlayTime,
		bool alreadyCounted,
		PlayOrigin origin,
		bool hasRecordedOriginCount,
		double flushedListenSeconds)
	{
		_totalPlayTime = totalPlayTime;
		_lastPlayStart = null;
		AlreadyCounted = alreadyCounted;
		Origin = origin;
		HasRecordedOriginCount = hasRecordedOriginCount;
		_flushedListenSeconds = flushedListenSeconds;
	}
}
