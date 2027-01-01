using System.Drawing;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.WindowsAPICodePack.Taskbar;
using Tunetastic.Common.Services.TaskbarOverlay;
using Tunetastic.Overlay;
using Tunetastic.Overlay.Layouts;
using Windows.Media;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI.ViewManagement;


namespace Tunetastic.ViewModels;

/// <summary>
/// ViewModel for music playback control. All MediaPlayer/FlyleafLib references
/// have been replaced with the unified MusicPlayer surface (IsPlaying, CurTimeTicks,
/// PlaybackStateChanged, OpenCompleted, PositionChanged).
/// </summary>
public partial class MusicControlViewModel : ObservableRecipient
{
	private readonly DispatcherQueue _dispatcherQueue;

	private bool isUpdatingProgressBar = false;
	private bool _isRainbowActive = false;

	private static readonly TimeSpan SkipMinPlayTime = TimeSpan.FromSeconds(4);

	private readonly record struct OutgoingTrackSnapshot(
		string SongPath,
		TimeSpan TotalPlayTime,
		bool AlreadyCounted,
		PlayOrigin Origin = PlayOrigin.AutoAdvance,
		bool HasRecordedOriginCount = false,
		double FlushedListenSeconds = 0,
		long SessionId = 0);

	private readonly MusicPlayer _musicPlayer = MusicPlayer.Instance;
	private PlaybackTracker _playbackTracker = new();
	private OutgoingTrackSnapshot? _pendingOutgoingSnapshot;
	private string _activeTrackedSongPath = string.Empty;
	private long _playbackSessionId = 0;
	private long _lastHandledLeaveSessionId = -1;
	private int _activeLoadGeneration = -1;
	private int _lastOriginRecordedLoadGeneration = -1;
	private long _sessionResetEpoch = 0;
	private sealed class FailedListenKeyComparer : IEqualityComparer<(string Path, string YearMonth)>
	{
		public static readonly FailedListenKeyComparer Instance = new();

		public bool Equals((string Path, string YearMonth) x, (string Path, string YearMonth) y)
			=> string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase)
				&& string.Equals(x.YearMonth, y.YearMonth, StringComparison.Ordinal);

		public int GetHashCode((string Path, string YearMonth) obj)
			=> HashCode.Combine(
				StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path),
				StringComparer.Ordinal.GetHashCode(obj.YearMonth));
	}

	private readonly Lock _failedListenLock = new();
	private readonly Dictionary<(string Path, string YearMonth), double> _pendingFailedListenSeconds = new(FailedListenKeyComparer.Instance);
	private DispatcherTimer? _midpointTimer;
	private double _startupPosition = 0;
	private ThumbnailToolBarButton Play_Pause_Button = null!;
	private OverlayBase? _overlayGrid = null;
	private readonly UISettings _uiSettings = new();

	public SmoothProgressBar? ProgressBar
	{
		get;
		set
		{
			field?.Seeked -= OnProgressBarSeeked;
			field = value;
			field?.Seeked += OnProgressBarSeeked;
		}
	}

	private void OnProgressBarSeeked(object? sender, double seconds)
	{
		isUpdatingProgressBar = true;
		_progressBarValue = seconds;
		isUpdatingProgressBar = false;
		_musicPlayer.CurTimeTicks = TimeSpan.FromSeconds(seconds).Ticks;
		TaskbarHelper.SetProgressValue(App.Hwnd, seconds / DurationOfSong * 100, 100);
		_overlayGrid?.UpdateProgress(seconds / DurationOfSong);
	}

	private TimeSpan _thresoldDuration = TimeSpan.Zero;

	public string FontIconPlayPause
	{
		get;
		set => SetProperty(ref field, value);
	} = "\uE768";

	public string RepeatButtonFontIcon
	{
		get;
		set => SetProperty(ref field, value);
	} = "\uE8EE";

	private double _progressBarValue;
	public double ProgressBarValue
	{
		get => _progressBarValue;
		set
		{
			if (_progressBarValue != value)
			{
				_progressBarValue = value;
				try { OnPropertyChanged(nameof(ProgressBarValue)); } catch (Exception) { }

				if (!isUpdatingProgressBar)
					UpdatePlaybackPosition();
			}
		}
	}

	public double DurationOfSong
	{
		get;
		set => SetProperty(ref field, value);
	}

	public bool IsShuffleToggled
	{
		get;
		set => SetProperty(ref field, value);
	} = false;

	public Style RepeatButtonStyle
	{
		get;
		set => SetProperty(ref field, value);
	} = (Style)Application.Current.Resources["AccentButtonStyle"];

	public string ToolTipTextPlayPause
	{
		get;
		set => SetProperty(ref field, value);
	} = "Play";

	public string ToolTipTextShuffleButton
	{
		get;
		set => SetProperty(ref field, value);
	} = "Shuffle Off";

	public string ToolTipTextRepeatButton
	{
		get;
		set => SetProperty(ref field, value);
	} = "Repeat All";

	public string Title
	{
		get;
		set => SetProperty(ref field, value);
	} = "Please select a song";

	public string Artist
	{
		get;
		set => SetProperty(ref field, value);
	} = "";

	public string Cover
	{
		get;
		set => SetProperty(ref field, value);
	} = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png");

	public Visibility Forward_Rewind_Visibility
	{
		get;
		set => SetProperty(ref field, value);
	} = Visibility.Visible;

	public Storyboard? _vinylEffect { get; set; }

	public MusicControlViewModel()
	{
		_dispatcherQueue = DispatcherQueue.GetForCurrentThread();

		_musicPlayer.PlaybackStateChanged += OnPlaybackStateChanged;
		_musicPlayer.OpenCompleted += (s, e) => PlaybackSession_MediaOpenedAsync();
		_musicPlayer.PositionChanged += OnPositionChanged;
		_musicPlayer.TrackLeaving += OnTrackLeaving;
		_musicPlayer.TrackReplayed += OnTrackReplayed;
		_musicPlayer.TrackTransitionCanceled += OnTrackTransitionCanceled;
		DatabaseHelper.OnPlaybackHistoryReset += OnPlaybackHistoryReset;

		_musicPlayer.ShuffleStatusChanged += _musicPlayer_ShuffleStatusChanged;

		SetShuffleAndRepeat();
		_ = LoadLastPlayedTrack();

		App.TrayIcon?.Selected += OnTrayIconSelected;

		if (_musicPlayer.SMTC != null)
		{
			_musicPlayer.SMTC.ButtonPressed += (s, e) =>
			{
				switch (e.Button)
				{
					case SystemMediaTransportControlsButton.Play:
					case SystemMediaTransportControlsButton.Pause:
						_dispatcherQueue.TryEnqueue(async () => await TogglePlayPause());
						break;
					case SystemMediaTransportControlsButton.Next:
						_dispatcherQueue.TryEnqueue(async () => await NextSong());
						break;
					case SystemMediaTransportControlsButton.Previous:
						_dispatcherQueue.TryEnqueue(async () => await PreviousSong());
						break;
				}
			};
		}

		if (MainWindow._instance?.Content != null)
		{
			MainWindow._instance.Content.PreviewKeyDown += PreviewKeyDownMusicControl;
			MainWindow._instance.Content.ProcessKeyboardAccelerators += keyboardInput;
		}

		SetupTaskbarThumbnailToolBar();

		SetupTaskbarOverlay();
	}

	// ─────────────────────────────────────────────────────────
	//  Tray click Event handlers
	// ─────────────────────────────────────────────────────────
	private async void OnTrayIconSelected(WinUIEx.TrayIcon sender, WinUIEx.TrayIconEventArgs args)
	{
		await TogglePlayPause();
	}

	// ─────────────────────────────────────────────────────────
	//  Event handlers from unified MusicPlayer surface
	// ─────────────────────────────────────────────────────────

	/// <summary>
	/// Handles changes in playback state and updates the user interface and playback controls accordingly.
	/// </summary>
	/// <remarks>This method synchronizes UI elements and playback-related features with the current playback state.
	/// It should be used as an event handler for playback state change events.</remarks>
	/// <param name="sender">The source of the event, typically the music player instance.</param>
	/// <param name="e">An object containing data about the playback state change.</param>
	private void OnPlaybackStateChanged(object? sender, PlaybackStateChangedArgs e)
	{
		_dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, async () =>
		{
			switch (e.State)
			{
				case PlaybackState.Paused:
				case PlaybackState.Stopped:
					FontIconPlayPause = "\uE768";
					ToolTipTextPlayPause = "Play";

					_playbackTracker.PausePlayback();
					_vinylEffect?.Pause();
					ProgressBar?.NotifyPaused();

					MusicPlayer.Instance.SMTC?.PlaybackStatus = MediaPlaybackStatus.Paused;
					MainPage._instance?.AnimateTitle(startAnimation: false);
					TaskbarHelper.SetProgressState(App.Hwnd, TaskbarStates.Paused);
					Play_Pause_Button.Icon = new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "Fluent", $"play_{(App.Current.ThemeService.IsDark ? "light" : "dark")}.ico"));
					_overlayGrid?.SetPlayingState(isPlaying: false);

					await Task.Delay(500);

					if (_musicPlayer.IsPlaying)
					{
						StopRainbow();
						_isRainbowActive = false;
					}
					break;

				case PlaybackState.Playing:
					FontIconPlayPause = "\uE769";
					ToolTipTextPlayPause = "Pause";

					_playbackTracker.StartPlayback();
					_ = RecordOriginCountIfNeededAsync();
					_vinylEffect?.Resume();
					ProgressBar?.NotifyPlaying();

					MusicPlayer.Instance.SMTC?.PlaybackStatus = MediaPlaybackStatus.Playing;
					MainPage._instance?.AnimateTitle(startAnimation: true);
					TaskbarHelper.SetProgressState(App.Hwnd, TaskbarStates.Normal);
					Play_Pause_Button.Icon = new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "Fluent", $"pause_{(App.Current.ThemeService.IsDark ? "light" : "dark")}.ico"));
					_overlayGrid?.SetPlayingState(isPlaying: true);

					if (!_isRainbowActive)
					{
						StartRainbow();
						_isRainbowActive = true;
					}
					break;

				case PlaybackState.Ended:
					try
					{
						await _musicPlayer.Next(autoChange: true);
					}
					catch (Exception) { }
					break;
			}
		});
	}

	/// <summary>
	/// Handles position change events by updating the progress bar and taskbar progress indicator to reflect the current
	/// playback position.
	/// </summary>
	/// <remarks>This method is typically called in response to playback position updates, ensuring that the user
	/// interface remains synchronized with the current state of playback.</remarks>
	/// <param name="sender">The source of the event. This parameter is not used.</param>
	/// <param name="ticks">The current playback position, in ticks. Represents the number of 100-nanosecond intervals elapsed.</param>
	private void OnPositionChanged(object? sender, long ticks)
	{
		_dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
		{
			var seconds = TimeSpan.FromTicks(ticks).TotalSeconds;
			isUpdatingProgressBar = true;
			ProgressBarValue = seconds;
			isUpdatingProgressBar = false;
			// Drive the smooth control — it advances itself between these ticks
			ProgressBar?.SyncPosition(seconds);
			TaskbarHelper.SetProgressValue(App.Hwnd, seconds / DurationOfSong * 100, 100);
			_overlayGrid?.UpdateProgress(seconds / DurationOfSong);
		});
	}

	// ─────────────────────────────────────────────────────────
	//  Keyboard input
	// ─────────────────────────────────────────────────────────

	private async void keyboardInput(UIElement sender, ProcessKeyboardAcceleratorEventArgs args)
	{
		switch (args.Modifiers)
		{
			case Windows.System.VirtualKeyModifiers.Control when args.Key == Windows.System.VirtualKey.N:
				await NextSong();
				break;
			case Windows.System.VirtualKeyModifiers.Control when args.Key == Windows.System.VirtualKey.P:
				await PreviousSong();
				break;
		}
	}

	private void PreviewKeyDownMusicControl(object sender, KeyRoutedEventArgs e)
	{
		if (!(MainPage._instance?.searchBoxFocused ?? false) && e.Key == Windows.System.VirtualKey.Space)
		{
			e.Handled = true;
			_ = TogglePlayPause();
		}
		else if (e.Key == Windows.System.VirtualKey.Tab)
		{
			e.Handled = true;
		}
	}

	// ─────────────────────────────────────────────────────────
	//  Shuffle / Repeat init
	// ─────────────────────────────────────────────────────────
	private void SetShuffleAndRepeat()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		ShuffleToggle(bool.Parse(localSettings.Values[nameof(LocalSave.ShuffleStatus)]?.ToString() ?? "false"));
		RepeatButtonToggle(Enum.Parse<RepeatMode>(localSettings.Values[nameof(LocalSave.RepeatStatus)]?.ToString() ?? "All"));
	}

	// ─────────────────────────────────────────────────────────
	//  Startup: restore last played track
	// ─────────────────────────────────────────────────────────
	private async Task LoadLastPlayedTrack()
	{
		try
		{
			await Task.Delay(200);
			var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
			if (localSettings.Values.ContainsKey(nameof(LocalSave.LastPlayedTrack)))
			{
				var song = localSettings.Values[nameof(LocalSave.LastPlayedTrack)]?.ToString();
				if (string.IsNullOrEmpty(song)) return;
				var track = await DatabaseHelper.Instance.GetSongByPath(song!);

				if (track == null)
				{
					localSettings.Values.Remove(nameof(LocalSave.LastPlayedTrack));
					localSettings.Values.Remove(nameof(LocalSave.PlayBackPosition));
					localSettings.Values.Remove(nameof(LocalSave.CurrentPlayinglist));
					return;
				}

				var position = double.Parse(localSettings.Values[nameof(LocalSave.PlayBackPosition)]?.ToString() ?? "0");
				DurationOfSong = track.Duration;
				ProgressBarValue = position;
				_startupPosition = position;

				_musicPlayer.LoadPlaylist(song, play: bool.Parse(localSettings.Values[nameof(LocalSave.AutoStartStatus)]?.ToString() ?? "false"), startup: true);
			}
		}
		catch (Exception) { }
	}

	// ─────────────────────────────────────────────────────────
	//  Play / Pause toggle
	// ─────────────────────────────────────────────────────────
	[RelayCommand]
	private async Task TogglePlayPause()
	{
		if (_musicPlayer.IsPlaying)
		{
			MusicPlayer.Instance.SMTC?.PlaybackStatus = MediaPlaybackStatus.Paused;
			_musicPlayer.CancelSkipUnplayableSongs();
			_musicPlayer.Pause();
			_playbackTracker.PausePlayback();
		}
		else
		{
			MusicPlayer.Instance.SMTC?.PlaybackStatus = MediaPlaybackStatus.Playing;
			_musicPlayer.Play(playBackPosition: ProgressBarValue);
			_playbackTracker.StartPlayback();
		}
	}

	// ─────────────────────────────────────────────────────────
	//  Rainbow frame helpers
	// ─────────────────────────────────────────────────────────

	/// <summary>
	/// Initializes and starts the rainbow frame effect if the relevant user settings are enabled.
	/// </summary>
	/// <remarks>This method checks application settings to determine whether the rainbow frame effect should be
	/// activated and configures its speed accordingly. It is intended to be called when the application needs to update or
	/// start the rainbow frame based on user preferences.</remarks>
	private void StartRainbow()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		if (bool.Parse(localSettings.Values[nameof(LocalSave.RainbowFrameStatus)]?.ToString() ?? "false") &&
			bool.Parse(localSettings.Values[nameof(LocalSave.RainbowOnlyDuringPlayback)]?.ToString() ?? "false"))
		{
			App.Current.RainbowFrame.StartRainbowFrame();
			App.Current.RainbowFrame.UpdateEffectSpeed(51 - int.Parse(localSettings.Values[nameof(LocalSave.RainbowFrameSpeed)]?.ToString() ?? "31"));
		}
	}

	/// <summary>
	/// Stops the rainbow frame effect and resets the frame color to its default state if the relevant settings are
	/// enabled.
	/// </summary>
	/// <remarks>This method checks application settings to determine whether the rainbow frame effect should be
	/// stopped and the frame color reset. It has no effect if the required settings are not enabled.</remarks>
	private void StopRainbow()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		if (bool.Parse(localSettings.Values[nameof(LocalSave.RainbowFrameStatus)]?.ToString() ?? "false") &&
			bool.Parse(localSettings.Values[nameof(LocalSave.RainbowOnlyDuringPlayback)]?.ToString() ?? "false"))
		{
			App.Current.RainbowFrame.StopRainbowFrame();
			App.Current.RainbowFrame.ResetFrameColorToDefault();
		}
	}

	// ─────────────────────────────────────────────────────────
	//  Transport commands
	// ─────────────────────────────────────────────────────────

	/// <summary>
	/// Advances playback to the next song in the playlist and resets playback progress.
	/// </summary>
	/// <remarks>This method stops any active midpoint timer, resets the playback tracker, and updates the progress
	/// bar to the beginning of the next song. Use this command to skip to the next track during playback.</remarks>
	[RelayCommand(AllowConcurrentExecutions = true)]
	private async Task NextSong()
	{
		if (LibraryScanner.IsScanning)
			return;

		var (outgoingPath, delta) = CaptureSnapshotAndConsumeListenSeconds();
		ProgressBarValue = 0;
		_midpointTimer?.Stop();
		_midpointTimer?.Tick -= MidpointTimer_Tick;
		_playbackTracker.Reset();

		_ = RetryFailedListenSecondsAsync();
		if (delta > 0 && !string.IsNullOrWhiteSpace(outgoingPath))
			_ = PersistListenSecondsWithRetryAsync(outgoingPath, delta, _sessionResetEpoch);

		try
		{
			await _musicPlayer.Next();
		}
		catch (Exception) { }
	}

	/// <summary>
	/// Skips to the previous song in the playback queue and resets playback progress.
	/// </summary>
	/// <remarks>Calling this method resets the progress bar and playback tracker to the beginning of the previous
	/// song. If the current song is the first in the queue, behavior depends on the implementation of the underlying music
	/// player.</remarks>
	[RelayCommand(AllowConcurrentExecutions = true)]
	private async Task PreviousSong()
	{
		if (LibraryScanner.IsScanning)
			return;

		var (outgoingPath, delta) = CaptureSnapshotAndConsumeListenSeconds();
		ProgressBarValue = 0;
		_midpointTimer?.Stop();
		_midpointTimer?.Tick -= MidpointTimer_Tick;
		_playbackTracker.Reset();

		_ = RetryFailedListenSecondsAsync();
		if (delta > 0 && !string.IsNullOrWhiteSpace(outgoingPath))
			_ = PersistListenSecondsWithRetryAsync(outgoingPath, delta, _sessionResetEpoch);

		try
		{
			await _musicPlayer.Previous();
		}
		catch (Exception) { }
	}

	/// <summary>
	/// Advances the current song progress by one unit.
	/// </summary>
	/// <remarks>This method is typically used to move the playback position forward, such as when handling a user
	/// action to skip ahead. The actual effect depends on how the progress bar value is interpreted in the
	/// application.</remarks>
	[RelayCommand]
	private void ForwardSong() => ProgressBarValue++;

	/// <summary>
	/// Moves the current song position backward by one unit.
	/// </summary>
	/// <remarks>This method is typically used to rewind playback in a media player interface. If the song is
	/// already at the beginning, further calls may have no effect depending on the implementation of the progress
	/// bar.</remarks>
	[RelayCommand]
	private void RewindSong() => ProgressBarValue--;

	// ─────────────────────────────────────────────────────────
	//  Shuffle / Repeat
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Toggles the shuffle mode for music playback, optionally setting the shuffle state explicitly.
	/// </summary>
	/// <remarks>The shuffle state is persisted to local application settings. This method updates the shuffle
	/// button tooltip to reflect the current state.</remarks>
	/// <param name="shuffleSaved">If specified, determines whether shuffle mode is enabled. If null, the current shuffle state is toggled.</param>
	[RelayCommand]
	public void ShuffleToggle(bool? shuffleSaved = null)
	{
		IsShuffleToggled = shuffleSaved ?? IsShuffleToggled;
		_musicPlayer.ToggleShuffle(IsShuffleToggled ? ShuffleMode.On : ShuffleMode.Off);
		ToolTipTextShuffleButton = IsShuffleToggled ? "Shuffle On" : "Shuffle Off";
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.ShuffleStatus)] = IsShuffleToggled;

		if (_overlayGrid is not null && _overlayGrid is QueuePreviewOverlay)
			CurrentSongInfoForUpdateOverlay();

	}

	/// <summary>
	/// Toggles the repeat mode of the music player or sets it to a specified mode.
	/// </summary>
	/// <remarks>This method updates the music player's repeat mode and synchronizes the UI to reflect the current
	/// state. The selected repeat mode is also saved to local application settings for persistence across
	/// sessions.</remarks>
	/// <param name="repeatSaved">The repeat mode to set. If null, the repeat mode cycles through All, One, and None in sequence.</param>
	[RelayCommand]
	private void RepeatButtonToggle(RepeatMode? repeatSaved = null)
	{
		RepeatMode repeatMode = RepeatMode.All;
		if (repeatSaved != null)
			repeatMode = repeatSaved.Value;
		else
		{
			if (_musicPlayer.RepeatStatus == RepeatMode.All) repeatMode = RepeatMode.One;
			else if (_musicPlayer.RepeatStatus == RepeatMode.One) repeatMode = RepeatMode.None;
			else if (_musicPlayer.RepeatStatus == RepeatMode.None) repeatMode = RepeatMode.All;
		}

		switch (repeatMode)
		{
			case RepeatMode.All:
				_musicPlayer.SetRepeatMode(RepeatMode.All);
				RepeatButtonFontIcon = "\uE8EE";
				ToolTipTextRepeatButton = "Repeat All";
				RepeatButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"];
				break;
			case RepeatMode.One:
				_musicPlayer.SetRepeatMode(RepeatMode.One);
				RepeatButtonFontIcon = "\uE8ED";
				ToolTipTextRepeatButton = "Repeat One";
				RepeatButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"];
				break;
			case RepeatMode.None:
				_musicPlayer.SetRepeatMode(RepeatMode.None);
				RepeatButtonFontIcon = "\uF5E7";
				ToolTipTextRepeatButton = "Repeat Off";
				RepeatButtonStyle = (Style)Application.Current.Resources["DefaultButtonStyle"];
				break;
		}
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.RepeatStatus)] = _musicPlayer.RepeatStatus.ToString();

		if (_overlayGrid is not null && _overlayGrid is QueuePreviewOverlay)
			CurrentSongInfoForUpdateOverlay();
	}

	// ─────────────────────────────────────────────────────────
	//  Seek / scrub
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Seeks the active backend to ProgressBarValue (in seconds).
	/// Uses Normal priority and briefly mutes to avoid audio artifacts.
	/// </summary>
	private void UpdatePlaybackPosition()
	{
		_dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, async () =>
		{
			_musicPlayer.Volume = 0;
			_musicPlayer.CurTimeTicks = TimeSpan.FromSeconds(ProgressBarValue).Ticks;
			await Task.Delay(100);
			_musicPlayer.Volume = 100;
		});
	}

	// ─────────────────────────────────────────────────────────
	//  Media opened — update UI metadata
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Handles the media opened event for the playback session and updates the user interface with the current song's
	/// metadata asynchronously.
	/// </summary>
	/// <remarks>This method retrieves the current song information, updates playback tracking, and refreshes UI
	/// elements such as the title, artist, and cover art. It also manages playback-related timers and effects. This method
	/// is intended to be called when a new media file is successfully opened for playback.</remarks>
	private async void PlaybackSession_MediaOpenedAsync()
	{
		_dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, async () =>
		{
			var songPath = _musicPlayer.CurrentSong;
			if (string.IsNullOrEmpty(songPath)) return;
			int loadGeneration = _musicPlayer.CurrentLoadGeneration;
			var track = await DatabaseHelper.Instance.GetSongByPath(songPath!);
			if (track != null)
			{
				DurationOfSong = double.Parse(track.Duration.ToString());

				isUpdatingProgressBar = true;
				ProgressBarValue = _startupPosition > 0 ? _startupPosition : 0;
				isUpdatingProgressBar = false;

				ProgressBar?.NotifyTrackChanged(DurationOfSong);
				if (_musicPlayer.IsPlaying)
					ProgressBar?.NotifyPlaying();
				ProgressBar?.SetInitialPosition(_startupPosition);

				if (_startupPosition > 0)
					_startupPosition = 0;

				_thresoldDuration = TimeSpan.FromSeconds(DurationOfSong * 0.6);

				bool staleLoad = loadGeneration != _musicPlayer.CurrentLoadGeneration;
				bool alreadyInitializedByReplay = _activeLoadGeneration == loadGeneration
					&& string.Equals(_activeTrackedSongPath, songPath, StringComparison.OrdinalIgnoreCase);

				if (!staleLoad && !alreadyInitializedByReplay)
				{
					// Snapshot and flush the outgoing song before resetting, in case OpenCompleted ran before TrackLeaving.
					// Skip creating a snapshot if OnTrackLeaving already handled this outgoing session.
					if (!string.IsNullOrEmpty(_activeTrackedSongPath))
					{
						bool isSameTrack = string.Equals(_activeTrackedSongPath, songPath, StringComparison.OrdinalIgnoreCase);
						bool leaveAlreadyHandled = _lastHandledLeaveSessionId == _playbackSessionId;
						if (!isSameTrack && !leaveAlreadyHandled && _pendingOutgoingSnapshot is null)
						{
							var totalPlayed = _playbackTracker.GetTotalPlayTime();
							var alreadyCounted = _playbackTracker.AlreadyCounted;
							double delta = _playbackTracker.ConsumeUnflushedListenSeconds();
							_pendingOutgoingSnapshot = new OutgoingTrackSnapshot(
								_activeTrackedSongPath,
								totalPlayed,
								alreadyCounted,
								_playbackTracker.Origin,
								_playbackTracker.HasRecordedOriginCount,
								totalPlayed.TotalSeconds,
								_playbackSessionId);
							if (delta > 0)
								_ = PersistListenSecondsWithRetryAsync(_activeTrackedSongPath, delta, _sessionResetEpoch);
						}
						else if (isSameTrack)
						{
							double delta = _playbackTracker.ConsumeUnflushedListenSeconds();
							if (delta > 0)
								_ = PersistListenSecondsWithRetryAsync(_activeTrackedSongPath, delta, _sessionResetEpoch);
						}
					}

					_playbackSessionId++;
					_activeLoadGeneration = loadGeneration;
					_activeTrackedSongPath = songPath;
					_playbackTracker.Reset(_musicPlayer.PendingOrigin);
					RestartMidpointTimer();

					if (_musicPlayer.IsPlaying)
					{
						_playbackTracker.StartPlayback();
						_ = RecordOriginCountIfNeededAsync();
					}
				}

				Title = track.Title;
				Artist = track.Artists;
				Cover = track.Cover;
				UpdateInfoOnTaskbarOverlay(track);
			}

			_vinylEffect?.Begin();
			if (!_musicPlayer.IsPlaying) _vinylEffect?.Pause();
			MusicControl._instance?.FloatingPlayer(null, MainPage._instance?.IsMainPlayerPageOpened ?? false);
			MusicControl._instance?.SlideInDown();
		});
	}

	// ─────────────────────────────────────────────────────────
	//  Midpoint play-count timer
	// ─────────────────────────────────────────────────────────
	private async void MidpointTimer_Tick(object? sender, object e)
	{
		if (_playbackTracker.AlreadyCounted)
		{
			_midpointTimer?.Stop();
			_midpointTimer?.Tick -= MidpointTimer_Tick;
			return;
		}

		// Use the unified MusicPlayer surface — no direct Flyleaf Player reference
		if (_musicPlayer.IsPlaying &&
			TimeSpan.FromTicks(_musicPlayer.CurTimeTicks) >= _thresoldDuration &&
			_playbackTracker.GetTotalPlayTime() >= _thresoldDuration)
		{
			_midpointTimer?.Stop();
			_midpointTimer?.Tick -= MidpointTimer_Tick;
			_playbackTracker.MarkPlayCountRecorded();
			await DatabaseHelper.Instance.IncrementPlayCount(_musicPlayer.CurrentSong);
			await DatabaseHelper.Instance.UpdateDateLastPlayed(_musicPlayer.CurrentSong);
		}
	}

	private void RestartMidpointTimer()
	{
		_midpointTimer?.Stop();
		if (_midpointTimer is not null)
			_midpointTimer.Tick -= MidpointTimer_Tick;

		_midpointTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
		_midpointTimer.Tick += MidpointTimer_Tick;
		_midpointTimer.Start();
	}

	private void ClearFailedListenSeconds(string? songPath)
	{
		lock (_failedListenLock)
		{
			if (songPath is null)
			{
				_pendingFailedListenSeconds.Clear();
				return;
			}

			var keysToRemove = _pendingFailedListenSeconds.Keys
				.Where(k => string.Equals(k.Path, songPath, StringComparison.OrdinalIgnoreCase))
				.ToList();
			foreach (var key in keysToRemove)
				_pendingFailedListenSeconds.Remove(key);
		}
	}

	private async Task PersistListenSecondsWithRetryAsync(string songPath, double delta, long resetEpoch, string? yearMonth = null)
	{
		if (delta <= 0 || double.IsNaN(delta) || double.IsInfinity(delta) || string.IsNullOrWhiteSpace(songPath))
			return;

		if (resetEpoch != DatabaseHelper.Instance.PlaybackResetEpoch)
			return;

		string targetMonth = string.IsNullOrWhiteSpace(yearMonth)
			? DatabaseHelper.GetCurrentYearMonth()
			: yearMonth;

		try
		{
			await DatabaseHelper.Instance.AddListenSecondsAsync(songPath, delta, targetMonth);
		}
		catch (Exception)
		{
			// Retain the failed span with its original month for retry unless history was reset in the meantime.
			if (resetEpoch != DatabaseHelper.Instance.PlaybackResetEpoch)
				return;

			var key = (songPath, targetMonth);
			lock (_failedListenLock)
			{
				_pendingFailedListenSeconds.TryGetValue(key, out double existing);
				_pendingFailedListenSeconds[key] = existing + delta;
			}
		}
	}

	private async Task RetryFailedListenSecondsAsync()
	{
		List<(string Path, string YearMonth, double Seconds)> toRetry;
		lock (_failedListenLock)
		{
			if (_pendingFailedListenSeconds.Count == 0)
				return;

			toRetry = _pendingFailedListenSeconds.Select(kv => (kv.Key.Path, kv.Key.YearMonth, kv.Value)).ToList();
			_pendingFailedListenSeconds.Clear();
		}

		long epoch = DatabaseHelper.Instance.PlaybackResetEpoch;
		foreach (var (path, yearMonth, seconds) in toRetry)
			await PersistListenSecondsWithRetryAsync(path, seconds, epoch, yearMonth);
	}

	private bool DiscardIfResetEpochChanged()
	{
		long currentEpoch = DatabaseHelper.Instance.PlaybackResetEpoch;
		if (currentEpoch == _sessionResetEpoch)
			return false;

		_sessionResetEpoch = currentEpoch;
		ClearFailedListenSeconds(null);
		_pendingOutgoingSnapshot = null;
		_playbackSessionId++;
		var origin = _playbackTracker.Origin;
		_playbackTracker.Reset(origin);
		_playbackTracker.MarkOriginCountRecorded();
		RestartMidpointTimer();
		if (_musicPlayer.IsPlaying)
			_playbackTracker.StartPlayback();
		return true;
	}

	private void OnPlaybackHistoryReset(string? songPath)
	{
		void Handle()
		{
			bool resetAll = songPath is null;
			if (resetAll)
				_sessionResetEpoch = DatabaseHelper.Instance.PlaybackResetEpoch;

			ClearFailedListenSeconds(songPath);

			if (resetAll ||
				(_pendingOutgoingSnapshot is { } pending &&
					string.Equals(pending.SongPath, songPath, StringComparison.OrdinalIgnoreCase)))
			{
				_pendingOutgoingSnapshot = null;
			}

			bool affectsActiveTrack = resetAll
				|| string.Equals(_activeTrackedSongPath, songPath, StringComparison.OrdinalIgnoreCase)
				|| string.Equals(_musicPlayer.CurrentSong, songPath, StringComparison.OrdinalIgnoreCase);

			if (!affectsActiveTrack)
				return;

			_playbackSessionId++;
			var origin = _playbackTracker.Origin;
			_playbackTracker.Reset(origin);
			_playbackTracker.MarkOriginCountRecorded();
			RestartMidpointTimer();

			if (_musicPlayer.IsPlaying)
				_playbackTracker.StartPlayback();
		}

		if (_dispatcherQueue.HasThreadAccess) Handle();
		else _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, Handle);
	}

	private (string? OutgoingPath, double DeltaSeconds) CaptureSnapshotAndConsumeListenSeconds()
	{
		if (DiscardIfResetEpochChanged())
			return (null, 0);

		var outgoingPath = !string.IsNullOrEmpty(_activeTrackedSongPath)
			? _activeTrackedSongPath
			: _musicPlayer.CurrentSong;

		if (string.IsNullOrWhiteSpace(outgoingPath))
			return (null, 0);

		var totalPlayed = _playbackTracker.GetTotalPlayTime();
		var alreadyCounted = _playbackTracker.AlreadyCounted;
		var origin = _playbackTracker.Origin;
		var hasRecordedOriginCount = _playbackTracker.HasRecordedOriginCount;
		double delta = _playbackTracker.ConsumeUnflushedListenSeconds();
		double flushedListenSeconds = totalPlayed.TotalSeconds;

		// Guard against rapid double-presses overwriting a valid snapshot with a post-reset 0s snapshot.
		bool shouldUpdateSnapshot = _pendingOutgoingSnapshot is not { } existing
			|| existing.SessionId != _playbackSessionId
			|| !string.Equals(existing.SongPath, outgoingPath, StringComparison.OrdinalIgnoreCase)
			|| totalPlayed >= existing.TotalPlayTime;

		if (shouldUpdateSnapshot)
		{
			_pendingOutgoingSnapshot = new OutgoingTrackSnapshot(
				outgoingPath,
				totalPlayed,
				alreadyCounted,
				origin,
				hasRecordedOriginCount,
				flushedListenSeconds,
				_playbackSessionId);
		}

		return (outgoingPath, delta);
	}

	/// <summary>
	/// Flushes any accumulated listening seconds for the active track without recording a skip.
	/// Called on app exit so partial sessions are preserved.
	/// </summary>
	public async Task FlushListenSecondsAsync()
	{
		if (DiscardIfResetEpochChanged())
			return;

		await RetryFailedListenSecondsAsync();

		var songPath = !string.IsNullOrEmpty(_activeTrackedSongPath)
			? _activeTrackedSongPath
			: _musicPlayer.CurrentSong;

		if (string.IsNullOrWhiteSpace(songPath))
			return;

		double delta = _playbackTracker.ConsumeUnflushedListenSeconds();
		if (delta > 0)
			await PersistListenSecondsWithRetryAsync(songPath, delta, _sessionResetEpoch);
	}

	private async Task RecordOriginCountIfNeededAsync()
	{
		int loadGeneration = _musicPlayer.CurrentLoadGeneration;
		if (_activeLoadGeneration != loadGeneration
			|| _playbackTracker.HasRecordedOriginCount
			|| _lastOriginRecordedLoadGeneration == loadGeneration
			|| !_musicPlayer.IsPlaying)
			return;

		var songPath = !string.IsNullOrEmpty(_activeTrackedSongPath)
			? _activeTrackedSongPath
			: _musicPlayer.CurrentSong;

		if (string.IsNullOrWhiteSpace(songPath))
			return;

		var origin = _playbackTracker.Origin;
		_lastOriginRecordedLoadGeneration = loadGeneration;
		_playbackTracker.MarkOriginCountRecorded();

		if (origin == PlayOrigin.DirectPick)
			await DatabaseHelper.Instance.RecordDirectPickAsync(songPath);
		else if (origin == PlayOrigin.Replay)
			await DatabaseHelper.Instance.RecordReplayAsync(songPath);
	}

	private void OnTrackLeaving(object? sender, TrackLeavingEventArgs e)
	{
		void Handle()
		{
			if (DiscardIfResetEpochChanged())
				return;

			OutgoingTrackSnapshot? snapshot = null;
			if (_pendingOutgoingSnapshot is { } pending &&
				string.Equals(pending.SongPath, e.OutgoingSongPath, StringComparison.OrdinalIgnoreCase))
			{
				snapshot = pending;
				_pendingOutgoingSnapshot = null;
				_lastHandledLeaveSessionId = pending.SessionId;
			}
			else if (string.Equals(_activeTrackedSongPath, e.OutgoingSongPath, StringComparison.OrdinalIgnoreCase))
			{
				var totalPlayed = _playbackTracker.GetTotalPlayTime();
				var alreadyCounted = _playbackTracker.AlreadyCounted;
				double delta = _playbackTracker.ConsumeUnflushedListenSeconds();
				snapshot = new OutgoingTrackSnapshot(
					e.OutgoingSongPath,
					totalPlayed,
					alreadyCounted,
					SessionId: _playbackSessionId);
				_lastHandledLeaveSessionId = _playbackSessionId;
				if (delta > 0)
					_ = PersistListenSecondsWithRetryAsync(e.OutgoingSongPath, delta, _sessionResetEpoch);
			}

			_ = RetryFailedListenSecondsAsync();

			if (snapshot is { } s &&
				e.IsManualChange &&
				!e.IsUnplayableFailure &&
				!s.AlreadyCounted &&
				s.TotalPlayTime >= SkipMinPlayTime)
			{
				_ = DatabaseHelper.Instance.RecordSkipAsync(s.SongPath);
			}
		}

		if (_dispatcherQueue.HasThreadAccess) Handle();
		else _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, Handle);
	}

	private void OnTrackReplayed(object? sender, string songPath)
	{
		void Handle()
		{
			_pendingOutgoingSnapshot = null;
			int loadGeneration = _musicPlayer.CurrentLoadGeneration;

			if (_activeLoadGeneration == loadGeneration
				&& _playbackTracker.Origin == PlayOrigin.Replay
				&& _playbackTracker.HasRecordedOriginCount)
				return;

			if (string.Equals(_activeTrackedSongPath, songPath, StringComparison.OrdinalIgnoreCase))
			{
				double delta = _playbackTracker.ConsumeUnflushedListenSeconds();
				if (delta > 0)
					_ = PersistListenSecondsWithRetryAsync(songPath, delta, _sessionResetEpoch);
			}

			_ = RetryFailedListenSecondsAsync();

			_playbackSessionId++;
			_activeLoadGeneration = loadGeneration;
			_activeTrackedSongPath = songPath;
			_playbackTracker.Reset(PlayOrigin.Replay);
			RestartMidpointTimer();

			if (_musicPlayer.IsPlaying)
			{
				_playbackTracker.StartPlayback();
				_ = RecordOriginCountIfNeededAsync();
			}
		}

		if (_dispatcherQueue.HasThreadAccess) Handle();
		else _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, Handle);
	}

	private void OnTrackTransitionCanceled(object? sender, EventArgs e)
	{
		void Handle()
		{
			if (_pendingOutgoingSnapshot is not { } snapshot)
				return;

			_pendingOutgoingSnapshot = null;

			if (!string.Equals(snapshot.SongPath, _musicPlayer.CurrentSong, StringComparison.OrdinalIgnoreCase))
				return;

			// Restore the pre-reset tracker state so listening time and play-count tracking continue seamlessly.
			_activeTrackedSongPath = snapshot.SongPath;
			_playbackTracker.Restore(
				snapshot.TotalPlayTime,
				snapshot.AlreadyCounted,
				snapshot.Origin,
				snapshot.HasRecordedOriginCount,
				snapshot.FlushedListenSeconds);

			if (!snapshot.AlreadyCounted)
				RestartMidpointTimer();

			if (_musicPlayer.IsPlaying)
				_playbackTracker.StartPlayback();
		}

		if (_dispatcherQueue.HasThreadAccess) Handle();
		else _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, Handle);
	}

	// ─────────────────────────────────────────────────────────
	//  Shuffle event from MusicPlayer
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Handles the event that occurs when the shuffle mode of the music player changes.
	/// </summary>
	/// <param name="sender">The source of the event, typically the music player instance.</param>
	/// <param name="e">The new shuffle mode value indicating whether shuffle is enabled or disabled.</param>
	private void _musicPlayer_ShuffleStatusChanged(object? sender, ShuffleMode e)
		=> ShuffleToggle(e == ShuffleMode.On);

	// ─────────────────────────────────────────────────────────
	//  Storyboard / vinyl effect
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Updates the current storyboard used for the vinyl effect.
	/// </summary>
	/// <param name="storyboard">The storyboard to apply to the vinyl effect. Can be null to remove the current storyboard.</param>
	public void UpdateStoryBoard(Storyboard? storyboard) => _vinylEffect = storyboard;

	/// <summary>
	/// Resets the floating window displaying the current song to its default state.
	/// </summary>
	/// <remarks>This method clears the song information, resets the cover image to the default application icon,
	/// and stops any active vinyl effect. It also updates the floating player UI to prompt the user to select a song. This
	/// method is asynchronous but returns void, so exceptions may not be observed by callers.</remarks>
	public void ResetCurrentSongFloatingWindow()
	{
		_dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, async () =>
		{
			Title = "Please select a song";
			Artist = string.Empty;
			Cover = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png");
			DurationOfSong = 0;

			isUpdatingProgressBar = true;
			ProgressBarValue = 0;
			isUpdatingProgressBar = false;
			ProgressBar?.NotifyPaused();
			ProgressBar?.NotifyTrackChanged(0);
			ProgressBar?.SetInitialPosition(0);

			_midpointTimer?.Stop();
			await FlushListenSecondsAsync();
			_pendingOutgoingSnapshot = null;
			_playbackSessionId++;
			_activeLoadGeneration = -1;
			_activeTrackedSongPath = string.Empty;
			_playbackTracker.Reset();

			FontIconPlayPause = "\uE768";
			ToolTipTextPlayPause = "Play";
			Play_Pause_Button?.Icon = new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "Fluent", $"play_{(App.Current.ThemeService.IsDark ? "light" : "dark")}.ico"));

			MainPage._instance?.AnimateTitle(startAnimation: false);
			App.TrayIcon?.Tooltip = "Tunetastic";
			TaskbarHelper.SetProgressValue(App.Hwnd, 0, 100);
			TaskbarHelper.SetProgressState(App.Hwnd, TaskbarStates.NoProgress);

			if (_isRainbowActive)
			{
				StopRainbow();
				_isRainbowActive = false;
			}

			SetupTaskbarOverlay();

			await Task.Delay(50);
			_vinylEffect?.Stop();
			await Task.Delay(50);
			MusicControl._instance?.FloatingPlayer(null, MainPage._instance?.IsMainPlayerPageOpened ?? false);
		});
	}

	private void SetupTaskbarThumbnailToolBar()
	{
		var prevButton = new ThumbnailToolBarButton(
		new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "Fluent", $"prev_{(App.Current.ThemeService.IsDark ? "light" : "dark")}.ico")), "Previous");

		Play_Pause_Button = new ThumbnailToolBarButton(
		new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "Fluent", $"{(_musicPlayer.IsPlaying ? "pause" : "play")}_{(App.Current.ThemeService.IsDark ? "light" : "dark")}.ico")), "Play");

		var nextButton = new ThumbnailToolBarButton(
			new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "Fluent", $"next_{(App.Current.ThemeService.IsDark ? "light" : "dark")}.ico")), "Next");


		prevButton.Click += async (s, e) => await PreviousSong();
		Play_Pause_Button.Click += async (s, e) => await TogglePlayPause();
		nextButton.Click += async (s, e) => await NextSong();

		TaskbarManager.Instance.ThumbnailToolBars.AddButtons(App.Hwnd, prevButton, Play_Pause_Button, nextButton);

		App.Current.ThemeService.ThemeChanged += (s, e) =>
		{
			prevButton.Icon = new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "Fluent", $"prev_{(App.Current.ThemeService.IsDark ? "light" : "dark")}.ico"));
			Play_Pause_Button.Icon = new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "Fluent", $"{(_musicPlayer.IsPlaying ? "pause" : "play")}_{(App.Current.ThemeService.IsDark ? "light" : "dark")}.ico"));
			nextButton.Icon = new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "Fluent", $"next_{(App.Current.ThemeService.IsDark ? "light" : "dark")}.ico"));
		};
	}

	// ─────────────────────────────────────────────────────────
	//  Taskbar Overlay
	// ─────────────────────────────────────────────────────────

	public async void SetupTaskbarOverlay()
	{
		var theme = Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.TaskBarOverlayTheme)]?.ToString() ?? "LightTBOL";

		_uiSettings.ColorValuesChanged -= _uiSettings_ColorValuesChanged;

		switch (theme)
		{
			case "LightTBOL":
				OverlayGridCreation(OverlayTheme.Light);
				break;

			case "DarkTBOL":
				OverlayGridCreation(OverlayTheme.Dark);
				break;

			default:
			case "DefaultTBOL":
				_uiSettings.ColorValuesChanged += _uiSettings_ColorValuesChanged;
				_uiSettings_ColorValuesChanged(_uiSettings, null);
				return;
		}

		SetContentAndUpdateLayoutWithData();
	}

	private void _uiSettings_ColorValuesChanged(UISettings sender, object? args)
	{
		_dispatcherQueue.TryEnqueue(() =>
		{
			bool isDark = sender.GetColorValue(UIColorType.Background) == Windows.UI.Color.FromArgb(255, 0, 0, 0);
			OverlayGridCreation(isDark ? OverlayTheme.Dark : OverlayTheme.Light);
			SetContentAndUpdateLayoutWithData();
		});
	}

	private void OverlayGridCreation(OverlayTheme actualTheme)
	{
		var overlay = OverlayLayoutCatalog.All.FirstOrDefault(item => item.DisplayName == (Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.TaskBarOverlayDesign)]?.ToString() ?? "Compact Pill"))?.Layout;
		_overlayGrid = OverlayFactory.Create(overlay, actualTheme);

		if (_overlayGrid.RootGrid is not null)
		{
			_overlayGrid.PlayPauseButton?.Click += async (_, _) => await TogglePlayPause();
			_overlayGrid.PreviousButton?.Click += async (_, _) => await PreviousSong();
			_overlayGrid.NextButton?.Click += async (_, _) => await NextSong();
		}
	}

	public async void CurrentSongInfoForUpdateOverlay()
	{
		var song = Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.LastPlayedTrack)]?.ToString();
		if (string.IsNullOrEmpty(song)) return;

		var track = await DatabaseHelper.Instance.GetSongByPath(song);
		if (track is not null)
			UpdateInfoOnTaskbarOverlay(track);
	}

	private void SetContentAndUpdateLayoutWithData()
	{
		if (_overlayGrid is not null && _overlayGrid.RootGrid is not null)
			TaskbarOverlayManager.SetContent(_overlayGrid.RootGrid);

		CurrentSongInfoForUpdateOverlay();
	}

	private async void UpdateInfoOnTaskbarOverlay(Song track)
	{
		if (_overlayGrid is null) return;

		var albumArt = await GetAlbumArt(track.Cover);

		switch (_overlayGrid)
		{
			case CompactPillOverlay:
			case HoverRevealOverlay:
			case RightDockOverlay:
			case FullArtBarOverlay:
			case CenteredPillOverlay:
			case TopAccentStripeOverlay:
			case BottomAccentStripeOverlay:
			case ArcRingOverlay:
			case IconStripOverlay:
				((dynamic)_overlayGrid).UpdateTrack(track.Title, track.Artists, track.Album, albumArt);
				break;

			case TextOnlyOverlay:
			case TextOnlyReversedOverlay:
			case MarqueeTickerOverlay:
				((dynamic)_overlayGrid).UpdateTrack(track.Title, track.Artists, track.Album);
				break;

			case QueuePreviewOverlay qpo:
				var nextSongs = await _musicPlayer.GetUpcomingSongs();

				BitmapImage? nextSongArt1 = null, nextSongArt2 = null;

				if (nextSongs is not null && nextSongs.Count > 0)
				{
					nextSongArt1 = await GetAlbumArt(nextSongs[0].Cover);

					if (nextSongs.Count > 1)
						nextSongArt2 = await GetAlbumArt(nextSongs[1].Cover);
				}

				qpo.UpdateTrack(track.Title, track.Artists, track.Album, albumArt, nextSongArt1, nextSongArt2);
				break;

			case AccentAncientScrollOverlay:
			case AlbumTintOverlay:
			case TopAlbumAccentStripeOverlay:
			case AlbumTintProgressOverlay:
				((dynamic)_overlayGrid).UpdateTrack(track.Title, track.Artists, track.Album, track.Cover);
				break;
		}
		_overlayGrid.UpdateProgress(ProgressBarValue / DurationOfSong);

		static async Task<BitmapImage?> GetAlbumArt(string coverArt)
		{
			BitmapImage? albumArt = null;
			try
			{
				StorageFile file = await StorageFile.GetFileFromPathAsync(coverArt);
				using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read);
				albumArt = new BitmapImage();
				await albumArt.SetSourceAsync(stream);
			}
			catch (Exception)
			{
				albumArt = null;
			}

			return albumArt;
		}
	}
}
