using FlyleafLib;
using FlyleafLib.MediaPlayer;
using TagLib;
using Windows.Media;
using Windows.Media.Playback;
using File = System.IO.File;

namespace Tunetastic.Common.Services;

/// <summary>
/// Provides event arguments for playback state changes.
/// </summary>
public class PlaybackStateChangedArgs : EventArgs
{
	/// <summary>
	/// Gets the current playback state.
	/// </summary>
	public PlaybackState State { get; }

	/// <summary>
	/// Initializes a new instance of the <see cref="PlaybackStateChangedArgs"/> class with the specified playback state.
	/// </summary>
	/// <param name="state">The new playback state.</param>
	public PlaybackStateChangedArgs(PlaybackState state) => State = state;
}

/// <summary>
/// Event arguments describing a confirmed transition away from the previously active song.
/// </summary>
public sealed class TrackLeavingEventArgs : EventArgs
{
	public string OutgoingSongPath { get; }
	public bool IsManualChange { get; }
	public bool IsUnplayableFailure { get; }

	public TrackLeavingEventArgs(string outgoingSongPath, bool isManualChange, bool isUnplayableFailure)
	{
		OutgoingSongPath = outgoingSongPath;
		IsManualChange = isManualChange;
		IsUnplayableFailure = isUnplayableFailure;
	}
}

// ─────────────────────────────────────────────────────────────
//  MusicPlayer singleton
// ─────────────────────────────────────────────────────────────
/// <summary>
/// Singleton music player that routes audio to the Windows MediaPlayer backend
/// for common formats (smooth UI, no stutter) and falls back to FlyleafLib for
/// formats not natively supported by Windows Media Foundation.
/// </summary>
public class MusicPlayer
{
	private static MusicPlayer? _instance;

	// ── backends ─────────────────────────────────────────────
	// The Windows.Media.Playback.MediaPlayer serves dual purpose:
	//   • Always: provides SMTC (system media transport controls)
	//   • When Windows backend active: also outputs audio at full volume
	//   • When Flyleaf backend active: kept at Volume=0 for SMTC only
	/// <summary>
	/// Gets the System Media Transport Controls player used for SMTC functionality.
	/// </summary>
	public MediaPlayer SMTCPlayer { get; private set; } = null!;

	/// <summary>
	/// The underlying Flyleaf Player. Kept internal; external code should use
	/// the MusicPlayer surface (IsPlaying, CurTimeTicks, etc.).
	/// Exposed only for legacy compatibility — prefer the abstracted surface.
	/// </summary>
	internal Player FlyleafPlayer { get; private set; } = null!;

	private WindowsMediaBackend _windowsBackend = null!;
	private FlyleafMediaBackend _flyleafBackend = null!;
	private IMediaBackend _activeBackend = null!;
	private BackendType _activeBackendType = BackendType.Windows;
	private readonly SemaphoreSlim _pendingTagWriteLock = new(1, 1);
	private readonly Lock _trackChangeTagDebounceLock = new();
	private CancellationTokenSource? _trackChangeTagDebounceCts;
	private string _lastConfirmedSong = string.Empty;

	// ── public surface replacing direct MediaPlayer access ───

	/// <summary>Whether audio is currently playing on the active backend.</summary>
	public bool IsPlaying => _activeBackend?.IsPlaying ?? false;

	/// <summary>Current playback position in ticks (same unit as TimeSpan.Ticks).</summary>
	public long CurTimeTicks
	{
		get => _activeBackend?.CurTimeTicks ?? 0;
		set => _activeBackend?.CurTimeTicks = value;
	}

	/// <summary>Playback volume 0–100.</summary>
	public int Volume
	{
		get => _activeBackend?.Volume ?? 0;
		set => _activeBackend?.Volume = value;
	}

	// ── events replacing MediaPlayer.PropertyChanged ─────────

	/// <summary>Fires when playback state changes (Playing / Paused / Stopped / Ended).</summary>
	public event EventHandler<PlaybackStateChangedArgs>? PlaybackStateChanged;

	/// <summary>Fires when a new song finishes opening and is ready.</summary>
	public event EventHandler? OpenCompleted;

	/// <summary>Fires ~once per second with the current position in ticks while playing.</summary>
	public event EventHandler<long>? PositionChanged;

	// ── existing public events / properties ──────────────────
	/// <summary>Fires when the currently playing song changes.</summary>
	public event EventHandler<string>? CurrentSongChanged;

	/// <summary>Fires after the active track changes and the new track has opened (or playback is cleared).</summary>
	public event EventHandler<string>? TrackChanged;

	/// <summary>Fires once per confirmed outgoing transition before a new track replaces the previous one.</summary>
	public event EventHandler<TrackLeavingEventArgs>? TrackLeaving;

	/// <summary>Fires when the currently active track is confirmed to have restarted from the beginning.</summary>
	public event EventHandler<string>? TrackReplayed;

	/// <summary>Fires when a requested track transition does not change or restart the active track.</summary>
	public event EventHandler? TrackTransitionCanceled;

	/// <summary>Fires when the shuffle status changes.</summary>
	public event EventHandler<ShuffleMode>? ShuffleStatusChanged;

	/// <summary>
	/// Gets the play origin assigned to the active/pending load session so <see cref="PlaybackTracker"/>
	/// can attribute <c>DirectPickCount</c> or <c>ReplayCount</c> once playback is confirmed.
	/// </summary>
	public PlayOrigin PendingOrigin { get; private set; } = PlayOrigin.AutoAdvance;

	/// <summary>
	/// Gets the monotonic load-generation token for the active open/restart session (unchanged across same-track no-op resumes),
	/// allowing listeners to deduplicate callbacks that belong to the same load/replay attempt.
	/// </summary>
	public int CurrentLoadGeneration => Volatile.Read(ref _sessionLoadGeneration);

	/// <summary>
	/// Gets or sets the path of the currently playing song.
	/// </summary>
	public string CurrentSong
	{
		get;
		set
		{
			if (field != value)
			{
				field = value;
				CurrentSongChanged?.Invoke(this, field);
			}
		}
	} = string.Empty;

	/// <summary>
	/// Gets or sets the current shuffle mode.
	/// </summary>
	public ShuffleMode ShuffleStatus
	{
		get;
		set
		{
			if (field != value)
			{
				field = value;
				ShuffleStatusChanged?.Invoke(this, field);
			}
		}
	} = ShuffleMode.Off;

	/// <summary>
	/// Gets or sets the current repeat mode.
	/// </summary>
	public RepeatMode RepeatStatus { get; private set; } = RepeatMode.All;

	/// <summary>
	/// Gets the System Media Transport Controls instance for SMTC functionality.
	/// </summary>
	public SystemMediaTransportControls? SMTC { get; private set; }

	private bool isFading = false;
	private const int initialVolume = 100;

	// ── playlist state ────────────────────────────────────────
	private List<string>? OriginalPlaylist;
	private List<string>? ActualPlaylist;
	private bool SongQueue = false;
	private int currentIndex = 0;

	// ─────────────────────────────────────────────────────────
	//  Construction
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Initializes a new instance of the MusicPlayer class.
	/// </summary>
	private MusicPlayer()
	{
		if (!FlyleafLib.Engine.IsLoaded)
		{
			var ffmpegPath = Path.Combine(AppContext.BaseDirectory, "Assets", "FFmpeg");
			Engine.Start(new EngineConfig
			{
				UIRefresh = false,
				FFmpegPath = ffmpegPath,
			});
		}

		var config = new FlyleafLib.Config();
		config.Playback.AutoPlay = false;
		config.Playback.ThreadPriority = System.Threading.ThreadPriority.AboveNormal;
		config.Playback.MinBufferDuration = TimeSpan.FromSeconds(6).Ticks;
		config.Demuxer.BufferDuration = TimeSpan.FromSeconds(10).Ticks;
		FlyleafPlayer = new Player(config);
		FlyleafPlayer.Video.Enabled = false;
		FlyleafPlayer.Audio.Enabled = true;

		SMTCSetup();

		_windowsBackend = new WindowsMediaBackend(SMTCPlayer);
		_flyleafBackend = new FlyleafMediaBackend(FlyleafPlayer);

		ActivateBackend(BackendType.Windows);
		TrackChanged += OnTrackChanged;
	}

	private void CancelTrackChangeTagDebounce()
	{
		lock (_trackChangeTagDebounceLock)
		{
			_trackChangeTagDebounceCts?.Cancel();
			_trackChangeTagDebounceCts = null;
		}
	}

	private async void OnTrackChanged(object? sender, string newSongPath)
	{
		var cts = new CancellationTokenSource();
		lock (_trackChangeTagDebounceLock)
		{
			_trackChangeTagDebounceCts?.Cancel();
			_trackChangeTagDebounceCts = cts;
		}

		try
		{
			await Task.Delay(TimeSpan.FromSeconds(2), cts.Token);
			await ProcessPendingTagWritesAsync(isExiting: false);
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception)
		{
		}
		finally
		{
			lock (_trackChangeTagDebounceLock)
			{
				if (ReferenceEquals(_trackChangeTagDebounceCts, cts))
					_trackChangeTagDebounceCts = null;
			}
			cts.Dispose();
		}
	}

	/// <summary>
	/// Gets the singleton instance of the MusicPlayer.
	/// </summary>
	public static MusicPlayer Instance
	{
		get
		{
			_instance ??= new MusicPlayer();
			return _instance;
		}
	}

	// ─────────────────────────────────────────────────────────
	//  Backend switching
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Activates the specified backend type for audio playback.
	/// </summary>
	/// <param name="type">The backend type to activate.</param>
	private void ActivateBackend(BackendType type)
	{
		if (_activeBackend != null)
		{
			_activeBackend.StateChanged -= OnBackendStateChanged;
			_activeBackend.OpenCompleted -= OnBackendOpenCompleted;
			_activeBackend.PositionChanged -= OnBackendPositionChanged;
		}

		_activeBackendType = type;
		_activeBackend = type == BackendType.Flyleaf ? (IMediaBackend)_flyleafBackend : _windowsBackend;

		// When Flyleaf is active, keep SMTCPlayer silent (SMTC-only dummy)
		// When Windows is active, SMTCPlayer outputs real audio — volume handled by Play/Pause
		if (type == BackendType.Flyleaf)
			SMTCPlayer.Volume = 0;

		_activeBackend.StateChanged += OnBackendStateChanged;
		_activeBackend.OpenCompleted += OnBackendOpenCompleted;
		_activeBackend.PositionChanged += OnBackendPositionChanged;
	}

	/// <summary>
	/// Handles state changes from the active backend.
	/// </summary>
	/// <param name="s">The event sender.</param>
	/// <param name="e">The playback state change arguments.</param>
	private void OnBackendStateChanged(object? s, PlaybackStateChangedArgs e) => PlaybackStateChanged?.Invoke(this, e);

	/// <summary>
	/// Handles completion of song opening from the active backend.
	/// </summary>
	/// <param name="s">The event sender.</param>
	/// <param name="e">The event arguments.</param>
	private void OnBackendOpenCompleted(object? s, EventArgs e) => OpenCompleted?.Invoke(this, e);

	/// <summary>
	/// Handles position changes from the active backend.
	/// </summary>
	/// <param name="s">The event sender.</param>
	/// <param name="ticks">The current position in ticks.</param>
	private void OnBackendPositionChanged(object? s, long ticks) => PositionChanged?.Invoke(this, ticks);

	// ─────────────────────────────────────────────────────────
	//  SMTC setup
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Sets up the System Media Transport Controls for media playback.
	/// </summary>
	private void SMTCSetup()
	{
		SMTCPlayer = new MediaPlayer();
		SMTCPlayer.AutoPlay = false;
		SMTCPlayer.AudioCategory = MediaPlayerAudioCategory.Media;
		SMTCPlayer.Volume = 0;
		SMTCPlayer.CommandManager.IsEnabled = false;
		SMTC = SMTCPlayer.SystemMediaTransportControls;
		SMTC.IsPlayEnabled = true;
		SMTC.IsPauseEnabled = true;
		SMTC.IsNextEnabled = true;
		SMTC.IsPreviousEnabled = true;
		SMTC.IsEnabled = true;
	}

	// ─────────────────────────────────────────────────────────
	//  Playlist loading
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Loads a playlist into the music player from a list of song file paths and optionally starts playback.
	/// This method also allows resuming from the currently playing song without reloading, or specifying a song to start playback.
	/// </summary>
	/// <param name="songPaths">A list of file paths representing the songs in the playlist.</param>
	/// <param name="startingSong">
	/// An optional parameter specifying the file path of the song to start playback.
	/// If null, playback starts from the first song in the playlist.
	/// </param>
	/// <param name="play">
	/// A boolean indicating whether playback should start immediately after loading the playlist.
	/// Defaults to true.
	/// </param>
	/// <param name="dontReloadCurrent">
	/// A boolean indicating whether to avoid reloading the currently playing song if it's part of the new playlist.
	/// Defaults to false.
	/// </param>
	public async void LoadPlaylist(List<string> songPaths, string? startingSong = null, bool play = true, bool dontReloadCurrent = false, PlayOrigin origin = PlayOrigin.AutoAdvance)
	{
		if (Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString() != "ExternalSelection")
			_ = DatabaseHelper.Instance.ClearExternalSongsAsync();

		CancelSkipUnplayableSongs();
		var firstSong = startingSong ?? songPaths[0];
		bool loaded = await TryLoadSong(
			firstSong,
			play,
			dontReloadCurrent: dontReloadCurrent,
			origin: origin,
			isManualChange: !dontReloadCurrent,
			forceReload: origin == PlayOrigin.Replay);
		await Task.Run(() =>
		{
			OriginalPlaylist = new List<string>(songPaths);
			ShuffleSongs(startingSong);
		});
		// Skip only once the new playlist is in place, so it moves on within this playlist, not the previous one.
		if (!loaded) await SkipUnplayableSongs(firstSong, play, isManualChange: !dontReloadCurrent);
	}

	/// <summary>
	/// Loads a music playlist based on the user's configuration and preferences.
	/// The method determines the appropriate playlist or custom playlists and prepares it for playback. Optionally, starts playback from the specified starting song.
	/// </summary>
	/// <param name="startingSong">The path of the song to start playback from, or null to start with the default song.</param>
	/// <param name="play">Indicates whether to start playback automatically after loading the playlist. Default is true.</param>
	/// <param name="dontReloadCurrent">If true, prevents reloading the current playing song if it is already loaded. Default is false.</param>
	/// <param name="startup">Indicates whether this is a startup load operation. Default is false.</param>
	public async void LoadPlaylist(string? startingSong, bool play = true, bool dontReloadCurrent = false, bool startup = false, PlayOrigin origin = PlayOrigin.AutoAdvance)
	{
		CancelSkipUnplayableSongs();
		PlayOrigin effectiveOrigin = startup ? PlayOrigin.AutoAdvance : origin;
		bool isManual = !startup && !dontReloadCurrent;
		bool loaded = await TryLoadSong(
			startingSong,
			play,
			dontReloadCurrent: dontReloadCurrent,
			startup: startup,
			origin: effectiveOrigin,
			isManualChange: isManual,
			forceReload: !startup && effectiveOrigin == PlayOrigin.Replay);

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		var currentList = localSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString();
		if (!startup && currentList != "ExternalSelection")
			await DatabaseHelper.Instance.ClearExternalSongsAsync();

		List<string> list = new();

		switch (currentList)
		{
			case "ExternalSelection":
				list = (await DatabaseHelper.Instance.GetExternalPlaySessionSongs()).Select(s => s.Path).ToList();
				if (startup && (list.Count == 0 || list.All(p => !File.Exists(p))))
				{
					bool hadMissingTracks = list.Count > 0;
					list.Clear();
					OriginalPlaylist = [];
					ActualPlaylist = [];
					localSettings.Values.Remove(nameof(LocalSave.CurrentPlayinglist));
					localSettings.Values.Remove(nameof(LocalSave.LastPlayedTrack));
					localSettings.Values.Remove(nameof(LocalSave.PlayBackPosition));
					DatabaseHelper.Instance.SetActiveExternalPlaybackPath(null);
					await DatabaseHelper.Instance.ClearExternalSongsAsync();
					if (hadMissingTracks)
						GlobalNotification.Warning("Previous external playback files are no longer available.", subTitle: "Playback", duration: TimeSpan.FromSeconds(6), key: "playback-error");
					return;
				}
				break;
			case "AllSongsViewPage":
				list = (await DatabaseHelper.Instance.LoadSongsFromDB(
					orderBy: Enum.Parse<SongProperty>(localSettings.Values[nameof(LocalSave.AllSongViewSortBy)]?.ToString() ?? "Title"),
					ascending: (localSettings.Values[nameof(LocalSave.AllSongViewSortOrder)]?.ToString() ?? "Ascending") == "Ascending"))
					.Select(s => s.Path).ToList();
				break;

			case var artist when artist?.StartsWith("ArtistGroup>") == true:
				list = (await DatabaseHelper.Instance.GetSongsByArtist(
					artistName: artist!["ArtistGroup>".Length..] == "Unknown" ? "Unknown Artist" : artist!["ArtistGroup>".Length..],
					orderBy: Enum.Parse<SongProperty>(localSettings.Values[nameof(LocalSave.ArtistDetailViewSortBy)]?.ToString() ?? "Title"),
					ascending: (localSettings.Values[nameof(LocalSave.ArtistDetailViewSortOrder)]?.ToString() ?? "Ascending") == "Ascending"))
					.Select(s => s.Path).ToList();
				break;

			case var album when album?.StartsWith("AlbumGroup>") == true:
				list = (await DatabaseHelper.Instance.LoadSongsFromDB(
					orderBy: Enum.Parse<SongProperty>(localSettings.Values[nameof(LocalSave.AlbumDetailViewSortBy)]?.ToString() ?? "Title"),
					ascending: (localSettings.Values[nameof(LocalSave.AlbumDetailViewSortOrder)]?.ToString() ?? "Ascending") == "Ascending",
					whereCondition: $"{SongProperty.Album.ToString()} = '{(album?.Substring("AlbumGroup>".Length) == "Unknown" ? "Unknown Album" : album?.Substring("AlbumGroup>".Length))?.Replace("'", "''").Replace("\\", "\\\\").Replace("\"", "\\\"")}'"
				)).Select(s => s.Path).ToList();
				break;

			case var genre when genre?.StartsWith("GenreGroup>") == true:
				list = (await DatabaseHelper.Instance.LoadSongsFromDB(
					orderBy: Enum.Parse<SongProperty>(localSettings.Values[nameof(LocalSave.GenreDetailViewSortBy)]?.ToString() ?? "Title"),
					ascending: (localSettings.Values[nameof(LocalSave.GenreDetailViewSortOrder)]?.ToString() ?? "Ascending") == "Ascending",
					whereCondition: $"{SongProperty.Genre.ToString()} = '{(genre?.Substring("GenreGroup>".Length) == "Unknown" ? "Unknown Genre" : genre?.Substring("GenreGroup>".Length))?.Replace("'", "''").Replace("\\", "\\\\").Replace("\"", "\\\"")}'"
				)).Select(s => s.Path).ToList();
				break;

			case var year when year?.StartsWith("YearGroup>") == true:
				list = (await DatabaseHelper.Instance.LoadSongsFromDB(
					orderBy: Enum.Parse<SongProperty>(localSettings.Values[nameof(LocalSave.YearDetailViewSortBy)]?.ToString() ?? "Title"),
					ascending: (localSettings.Values[nameof(LocalSave.YearDetailViewSortOrder)]?.ToString() ?? "Ascending") == "Ascending",
					whereCondition: $"{SongProperty.Year.ToString()} = '{(year?.Substring("YearGroup>".Length) == "Unknown" ? "Unknown Year" : year?.Substring("YearGroup>".Length))}'"
				)).Select(s => s.Path).ToList();
				break;

			case "MostPlayed":
				var mostPlayedMaxLimit = localSettings.Values[nameof(LocalSave.MostPlayedMaxLimit)]?.ToString() ?? "100";
				list = (await DatabaseHelper.Instance.LoadSongsFromDB(
					orderBy: SongProperty.PlayCount, ascending: false,
					limit: mostPlayedMaxLimit == "Unlimited" ? 0 : int.Parse(mostPlayedMaxLimit),
					whereCondition: $"{SongProperty.PlayCount.ToString()} > 0"))
					.Select(s => s.Path).ToList();
				break;

			case "RecentlyPlayed":
				var recentlyPlayedMaxLimit = localSettings.Values[nameof(LocalSave.RecentlyPlayedMaxLimit)]?.ToString() ?? "100";
				list = (await DatabaseHelper.Instance.LoadSongsFromDB(
					orderBy: SongProperty.DateLastPlayed, ascending: false,
					limit: recentlyPlayedMaxLimit == "Unlimited" ? 0 : int.Parse(recentlyPlayedMaxLimit),
					whereCondition: $"{SongProperty.DateLastPlayed.ToString()} NOT NULL"))
					.Select(s => s.Path).ToList();
				break;

			case "RecentlyAdded":
				var recentlyAddedMaxLimit = Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.RecentlyAddedMaxLimit)]?.ToString() ?? "100";
				list = (await DatabaseHelper.Instance.LoadSongsFromDB(
					orderBy: SongProperty.DateAdded, ascending: false,
					limit: recentlyAddedMaxLimit == "Unlimited" ? 0 : int.Parse(recentlyAddedMaxLimit)))
					.Select(s => s.Path).ToList();
				break;

			case var playlist when playlist?.StartsWith("CustomPlaylist__") == true:
				list = (await DatabaseHelper.Instance.GetSongsInPlaylist(playlist.Substring("CustomPlaylist__".Length)))
					.Select(s => s.Path).ToList();
				break;
		}
		await Task.Run(() =>
		{
			OriginalPlaylist = new List<string>(list);
			ShuffleSongs(startingSong);
		});
		if (!loaded) await SkipUnplayableSongs(startingSong, play, isManualChange: isManual);
	}

	// ─────────────────────────────────────────────────────────
	//  Shuffle / Repeat
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Toggles the shuffle mode of the music player by setting the shuffle status.
	/// If the music player has an active playlist, it reshuffles the songs starting from the current song.
	/// </summary>
	/// <param name="mode">
	/// The desired shuffle mode to set. Use <see cref="ShuffleMode.On"/> to enable shuffle mode,
	/// or <see cref="ShuffleMode.Off"/> to disable it.
	/// </param>
	public void ToggleShuffle(ShuffleMode mode)
	{
		ShuffleStatus = mode;
		if (ActualPlaylist?.Count > 0) ShuffleSongs(ActualPlaylist[currentIndex]);
	}

	/// <summary>
	/// Sets the repeat mode of the music player to the specified value.
	/// Updates the player's repeat status according to the provided mode.
	/// </summary>
	/// <param name="mode">
	/// The repeat mode to apply. Possible values are:
	/// None - Repeat mode is turned off.
	/// One - The first track of playlist will repeat after the playlists ends.
	/// All - The entire playlist will repeat after the playlists ends.
	/// </param>
	public void SetRepeatMode(RepeatMode mode)
	{
		RepeatStatus = mode;
	}

	// ─────────────────────────────────────────────────────────
	//  Core song loading
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Loads a song into the music player and optionally starts playback.
	/// </summary>
	/// <param name="songPath">The path of the song to load.</param>
	/// <param name="play">Indicates whether to start playback after loading. Default is true.</param>
	/// <param name="fadeType">The type of fade to apply during transition. Default is null.</param>
	/// <param name="dontReloadCurrent">If true, prevents reloading the current song if it's already loaded. Default is false.</param>
	/// <param name="startup">Indicates whether this is a startup load operation. Default is false.</param>
	/// <remarks>If the song cannot be loaded, playback skips forward to the next song that can.</remarks>
	public async Task LoadSong(string? songPath, bool play = true, FadeType? fadeType = null, bool dontReloadCurrent = false, bool startup = false, PlayOrigin origin = PlayOrigin.AutoAdvance)
	{
		CancelSkipUnplayableSongs();
		PlayOrigin effectiveOrigin = startup ? PlayOrigin.AutoAdvance : origin;
		bool isManual = !startup && !dontReloadCurrent;
		if (!await TryLoadSong(
			songPath,
			play,
			fadeType,
			dontReloadCurrent,
			startup,
			origin: effectiveOrigin,
			isManualChange: isManual,
			forceReload: !startup && effectiveOrigin == PlayOrigin.Replay))
			await SkipUnplayableSongs(songPath, play, isManualChange: isManual);
	}

	/// <summary>
	/// Loads a song into the music player without any recovery if it fails.
	/// </summary>
	/// <returns>False if the song could not be loaded.</returns>
	private async Task<bool> TryLoadSong(
		string? songPath,
		bool play = true,
		FadeType? fadeType = null,
		bool dontReloadCurrent = false,
		bool startup = false,
		int? pauseGeneration = null,
		PlayOrigin origin = PlayOrigin.AutoAdvance,
		bool isManualChange = false,
		bool isUnplayableFailure = false,
		bool forceReload = false)
	{
		try
		{
			if (string.IsNullOrWhiteSpace(songPath))
			{
				TrackTransitionCanceled?.Invoke(this, EventArgs.Empty);
				return true;
			}
			int loadId = Interlocked.Increment(ref _loadGeneration);
			int capturedPauseGeneration = pauseGeneration ?? Volatile.Read(ref _sleepTimerPauseGeneration);

			var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
			var position = MusicControl._instance?.ViewModel?.ProgressBarValue ?? 0;

			var playerType = await DatabaseHelper.Instance.GetPlayerTypeByPath(songPath);
			var requiredBackend = playerType == "Windows" ? BackendType.Windows : BackendType.Flyleaf;

			bool isConfirmedCurrent = !string.IsNullOrEmpty(_lastConfirmedSong) &&
				string.Equals(songPath, _lastConfirmedSong, StringComparison.OrdinalIgnoreCase);
			bool isActiveTarget = string.Equals(songPath, CurrentSong, StringComparison.OrdinalIgnoreCase);
			bool isSameTrackRestart = false;
			if (isConfirmedCurrent)
			{
				if (dontReloadCurrent)
				{
					if (isActiveTarget)
					{
						if (!IsPlaying && play && capturedPauseGeneration == Volatile.Read(ref _sleepTimerPauseGeneration)) Play(playBackPosition: position);
						TrackTransitionCanceled?.Invoke(this, EventArgs.Empty);
						return true;
					}
					// Another song is pending in the backend; reopen the confirmed song instead of reusing its source.
					origin = PlayOrigin.AutoAdvance;
				}
				else
				{
					bool restartOnSelection = bool.Parse(localSettings.Values[nameof(LocalSave.RestartTrackOnSelectionStatus)]?.ToString() ?? "false");
					if (forceReload || restartOnSelection)
					{
						isSameTrackRestart = true;
						if (origin == PlayOrigin.DirectPick && restartOnSelection)
							origin = PlayOrigin.Replay;
					}
					else if (isActiveTarget)
					{
						if (!IsPlaying && play && capturedPauseGeneration == Volatile.Read(ref _sleepTimerPauseGeneration)) Play();
						TrackTransitionCanceled?.Invoke(this, EventArgs.Empty);
						return true;
					}
					else
					{
						// Another song is pending in the backend; reopen the confirmed song instead of calling Play() on the pending track.
						origin = PlayOrigin.AutoAdvance;
					}
				}
			}

			if (requiredBackend != _activeBackendType)
			{
				_activeBackend.Volume = 0;
				_activeBackend.Stop();
				ActivateBackend(requiredBackend);
			}

			if (requiredBackend == BackendType.Flyleaf)
				SMTCPlayer.Source = Windows.Media.Core.MediaSource.CreateFromUri(new Uri(songPath));

			var capturedSong = songPath;
			var capturedPlay = play;
			var capturedPosition = startup ? position : 0.0;

			// Windows backend: media isn't seekable until MediaOpened fires.
			// Store the startup position and apply it in OnMediaOpened instead.
			if (_activeBackendType == BackendType.Windows && capturedPosition > 0)
			{
				_windowsBackend.PendingStartPosition = capturedPosition;
				capturedPosition = 0.0;
			}

			/* NOTE When crossfade works then use this
				double selectedFadeTime = fadeType switch
				{
					FadeType.Manual      => double.Parse(localSettings.Values[nameof(LocalSave.ManualTrackChangeValue)]?.ToString() ?? "1000"),
					FadeType.AutoAdvance => double.Parse(localSettings.Values[nameof(LocalSave.AutoAdvanceValue)]?.ToString()    ?? "1000"),
					_ => 0
				};

				if (!capturedPlay)
				{
					await _activeBackend.OpenAsync(capturedSong);
				}
				else if (fadeType == FadeType.None)
				{
					await _activeBackend.OpenAsync(capturedSong);
					Play(capturedPosition);
				}
				else
				{
					await (fadeType == null && !IsPlaying
						? Task.Run(async () => { await _activeBackend.OpenAsync(capturedSong); Play(capturedPosition); })
						: CrossfadeTransition(capturedSong, selectedFadeTime));
				}*/

			var previousSong = CurrentSong;
			var previousOrigin = PendingOrigin;
			int previousSessionGeneration = Volatile.Read(ref _sessionLoadGeneration);
			CurrentSong = capturedSong;
			PendingOrigin = origin;
			Volatile.Write(ref _sessionLoadGeneration, Interlocked.Increment(ref _sessionLoadGenerationCounter));

			bool opened = await _activeBackend.OpenAsync(capturedSong);
			// A newer load started while this one was opening. It owns playback now, so this one
			// must neither start playing nor count as a failure.
			if (loadId != _loadGeneration) return true;
			if (!opened)
			{
				CurrentSong = previousSong;
				PendingOrigin = previousOrigin;
				Volatile.Write(ref _sessionLoadGeneration, previousSessionGeneration);
				return false;
			}

			var previousConfirmedSong = _lastConfirmedSong;
			if (isSameTrackRestart)
			{
				_lastConfirmedSong = capturedSong;
				DatabaseHelper.Instance.SetActiveExternalPlaybackPath(capturedSong);
				localSettings.Values[nameof(LocalSave.LastPlayedTrack)] = CurrentSong;

				if (capturedPlay && capturedPauseGeneration == Volatile.Read(ref _sleepTimerPauseGeneration)) Play(capturedPosition);

				TrackReplayed?.Invoke(this, capturedSong);
				return true;
			}

			if (!string.IsNullOrEmpty(previousConfirmedSong) &&
				!string.Equals(previousConfirmedSong, capturedSong, StringComparison.OrdinalIgnoreCase))
			{
				TrackLeaving?.Invoke(this, new TrackLeavingEventArgs(previousConfirmedSong, isManualChange, isUnplayableFailure));
			}

			_lastConfirmedSong = capturedSong;
			DatabaseHelper.Instance.SetActiveExternalPlaybackPath(capturedSong);
			if (!string.IsNullOrEmpty(previousConfirmedSong) &&
				!string.Equals(previousConfirmedSong, capturedSong, StringComparison.OrdinalIgnoreCase))
			{
				_ = DatabaseHelper.Instance.ClearExternalSongsAsync(includePlaySession: false);
			}

			localSettings.Values[nameof(LocalSave.LastPlayedTrack)] = CurrentSong;

			if (capturedPlay && capturedPauseGeneration == Volatile.Read(ref _sleepTimerPauseGeneration)) Play(capturedPosition);

			if (!string.Equals(capturedSong, previousConfirmedSong, StringComparison.OrdinalIgnoreCase))
				TrackChanged?.Invoke(this, capturedSong);

			return true;
		}
		catch (Exception)
		{
			return false;
		}
	}

	// ─────────────────────────────────────────────────────────
	//  Play / Pause (with fade support)
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Pauses the currently playing audio.
	/// </summary>
	public async void Pause()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;

		if (bool.Parse(localSettings.Values[nameof(LocalSave.PlayPauseStopFadeStatus)]?.ToString() ?? "false") && !isFading)
		{
			isFading = true;
			try
			{
				var fadeTime = int.Parse(localSettings.Values[nameof(LocalSave.PlayPauseStopFadeValue)]?.ToString() ?? "700");
				int steps = fadeTime / 10;
				for (int i = 0; i <= steps; i++)
				{
					double progress = (double)i / steps;
					_activeBackend.Volume = (int)(initialVolume * Math.Pow((1 - progress), 2));
					await Task.Delay(10);
				}
			}
			catch (Exception) { }
			finally { isFading = false; }
		}

		_activeBackend.Pause();

		if (_activeBackendType == BackendType.Flyleaf && SMTC != null)
			SMTC.PlaybackStatus = Windows.Media.MediaPlaybackStatus.Paused;
	}

	/// <summary>
	/// Resets playback position to the beginning after a track finishes naturally.
	/// </summary>
	internal void ResetEndedTrackPosition()
	{
		try { _activeBackend.CurTimeTicks = 0; } catch (Exception) { }
		PositionChanged?.Invoke(this, 0);
	}

	/// <summary>
	/// Pauses playback and synchronizes UI/SMTC state after a track naturally ends without advancing.
	/// </summary>
	internal void PauseAfterTrackEnded()
	{
		_activeBackend.Pause();
		ResetEndedTrackPosition();

		SMTC?.PlaybackStatus = Windows.Media.MediaPlaybackStatus.Paused;

		PlaybackStateChanged?.Invoke(this, new PlaybackStateChangedArgs(PlaybackState.Paused));
	}

	/// <summary>
	/// Plays the currently loaded audio.
	/// </summary>
	/// <param name="playBackPosition">The position to start playback from in seconds. Default is 0.</param>
	public async void Play(double playBackPosition = 0)
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		_activeBackend.IsMuted = false;

		if (bool.Parse(localSettings.Values[nameof(LocalSave.PlayPauseStopFadeStatus)]?.ToString() ?? "false") && !isFading)
		{
			isFading = true;
			try
			{
				_activeBackend.Volume = 0;
				// Windows: position BEFORE Play() to avoid blip. Flyleaf: position AFTER Play().
				if (_activeBackendType == BackendType.Windows && playBackPosition > 0)
					_activeBackend.CurTimeTicks = TimeSpan.FromSeconds(playBackPosition).Ticks;
				_activeBackend.Play();
				if (_activeBackendType == BackendType.Flyleaf && playBackPosition > 0)
					_activeBackend.CurTimeTicks = TimeSpan.FromSeconds(playBackPosition).Ticks;

				// Update SMTC without SMTCPlayer.Play() — avoids double-decode CPU waste
				if (_activeBackendType == BackendType.Flyleaf && SMTC != null)
					SMTC.PlaybackStatus = Windows.Media.MediaPlaybackStatus.Playing;

				var fadeTime = int.Parse(localSettings.Values[nameof(LocalSave.PlayPauseStopFadeValue)]?.ToString() ?? "700");
				int steps = fadeTime / 10;
				for (int i = 0; i <= steps; i++)
				{
					double progress = (double)i / steps;
					_activeBackend.Volume = (int)(initialVolume * Math.Pow(progress, 2));
					await Task.Delay(10);
				}
			}
			catch (Exception) { }
			finally
			{
				_activeBackend.Volume = initialVolume;
				isFading = false;
			}
		}
		else
		{
			_activeBackend.Volume = initialVolume;
			// Windows: position BEFORE Play() to avoid blip. Flyleaf: position AFTER Play().
			if (_activeBackendType == BackendType.Windows && playBackPosition > 0)
				_activeBackend.CurTimeTicks = TimeSpan.FromSeconds(playBackPosition).Ticks;
			_activeBackend.Play();
			if (_activeBackendType == BackendType.Flyleaf && playBackPosition > 0)
				_activeBackend.CurTimeTicks = TimeSpan.FromSeconds(playBackPosition).Ticks;

			// Update SMTC without SMTCPlayer.Play() — avoids double-decode CPU waste
			if (_activeBackendType == BackendType.Flyleaf && SMTC != null)
				SMTC.PlaybackStatus = Windows.Media.MediaPlaybackStatus.Playing;
		}
	}

	// ─────────────────────────────────────────────────────────
	//  Previous / Next (logic unchanged, use new surface)
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Plays the previous song in the playlist.
	/// </summary>
	public async Task Previous()
	{
		if (LibraryScanner.IsScanning)
		{
			TrackTransitionCanceled?.Invoke(this, EventArgs.Empty);
			return;
		}
		try
		{
			if (ActualPlaylist?.Count > 0)
			{
				CancelSkipUnplayableSongs();
				var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
				bool restartOnPrevious = bool.Parse(localSettings.Values[nameof(LocalSave.PreviousResetStatus)]?.ToString() ?? "false");

				string? songToPlay = null;
				bool isRestart = false;

				if (!restartOnPrevious || TimeSpan.FromTicks(CurTimeTicks).TotalSeconds < 5)
				{
					currentIndex = !SongQueue ? currentIndex == 0 ? RepeatStatus == RepeatMode.None ? 0 : OriginalPlaylist!.Count - 1 : currentIndex - 1 : currentIndex;
					songToPlay = ActualPlaylist[currentIndex];
				}
				else
				{
					songToPlay = CurrentSong;
					isRestart = true;
				}

				int pauseGeneration = Volatile.Read(ref _sleepTimerPauseGeneration);
				bool isPlaying = IsPlaying;
				bool manualCrossfadeEnabled = bool.Parse(localSettings.Values[nameof(LocalSave.ManualTrackChangeStatus)]?.ToString() ?? "false");
				PlayOrigin origin = isRestart ? PlayOrigin.Replay : PlayOrigin.AutoAdvance;
				bool isManualLeave = !isRestart;
				if (!await TryLoadSong(
					songToPlay,
					isPlaying,
					isPlaying && manualCrossfadeEnabled ? FadeType.Manual : FadeType.None,
					pauseGeneration: pauseGeneration,
					origin: origin,
					isManualChange: isManualLeave,
					forceReload: isRestart))
					await SkipUnplayableSongs(songToPlay, isPlaying && pauseGeneration == Volatile.Read(ref _sleepTimerPauseGeneration), backward: true, pauseGeneration: pauseGeneration, isManualChange: isManualLeave);
			}
			else
			{
				TrackTransitionCanceled?.Invoke(this, EventArgs.Empty);
				return;
			}
		}
		catch (Exception)
		{
			GlobalNotification.Error("Could not load previous song.", subTitle: "Playback", duration: TimeSpan.FromSeconds(15), key: "playback-error");
			await Next();
		}
	}

	/// <summary>
	/// Plays the next song in the playlist.
	/// </summary>
	/// <param name="autoChange">Indicates whether this is an automatic change. Default is false.</param>
	public async Task Next(bool autoChange = false)
	{
		if (autoChange && SleepTimerService.Instance.ConsumePendingEndOfTrack())
			return;

		if (LibraryScanner.IsScanning)
		{
			TrackTransitionCanceled?.Invoke(this, EventArgs.Empty);
			return;
		}

		try
		{
			CancelSkipUnplayableSongs();
			int pauseGeneration = Volatile.Read(ref _sleepTimerPauseGeneration);
			bool play = autoChange || IsPlaying;
			var result = await AdvanceAndLoad(autoChange, play, pauseGeneration);
			if (result is { Loaded: false })
				await SkipUnplayableSongs(result.Value.Path, play && pauseGeneration == Volatile.Read(ref _sleepTimerPauseGeneration), pauseGeneration: pauseGeneration, isManualChange: !autoChange);
		}
		catch (Exception)
		{
			GlobalNotification.Error("Could not load next song.", subTitle: "Playback", duration: TimeSpan.FromSeconds(15), key: "playback-error");
		}
	}

	/// <summary>
	/// The outcome of one attempt to move to the next song.
	/// </summary>
	/// <param name="Loaded">Whether the song was loaded.</param>
	/// <param name="Path">The song that was tried, or null if the failure happened before a song was picked.</param>
	private readonly record struct AdvanceResult(bool Loaded, string? Path, bool FromQueue = false);

	/// <summary>
	/// Moves to the next song (queue first, then playlist) and tries to load it once.
	/// </summary>
	/// <param name="autoChange">Whether the previous song ended on its own.</param>
	/// <param name="play">Whether the loaded song should start playing.</param>
	/// <returns>The outcome, or null if there is nothing left to play.</returns>
	private async Task<AdvanceResult?> AdvanceAndLoad(bool autoChange, bool play, int? pauseGeneration = null, bool isRecovery = false, bool isManualRecoveryOrigin = false)
	{
		try
		{
			int capturedPauseGeneration = pauseGeneration ?? Volatile.Read(ref _sleepTimerPauseGeneration);
			var queuedList = await DatabaseHelper.Instance.GetQueuedPlayingList();
			var fadeType = play
				? bool.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[autoChange ? nameof(LocalSave.AutoAdvanceStatus) : nameof(LocalSave.ManualTrackChangeStatus)]?.ToString() ?? "false")
					? (autoChange ? FadeType.AutoAdvance : FadeType.Manual) : FadeType.None
				: FadeType.None;
			bool isManualLeave = isRecovery ? isManualRecoveryOrigin : !autoChange;

			if (queuedList?.Count > 0)
			{
				var nextQueued = await DatabaseHelper.Instance.PeekNextQueuedItemAsync();
				var queuedPath = queuedList[0].Path;
				bool isManualPick = !isRecovery && (nextQueued?.IsManualPick ?? true);
				bool loaded = false;
				// Protect the queued track alongside the currently active track while dequeueing and loading,
				// so a failed load never deletes the current track's ExternalSongs metadata row.
				DatabaseHelper.Instance.SetPendingExternalPlaybackPath(queuedPath);
				try
				{
					// Take the song off the queue before trying it, so a song that fails isn't picked again.
					await DatabaseHelper.Instance.ClearFromQueue(queuedPath);
					loaded = await TryLoadSong(
						queuedPath,
						play,
						fadeType,
						pauseGeneration: capturedPauseGeneration,
						origin: isManualPick ? PlayOrigin.DirectPick : PlayOrigin.AutoAdvance,
						isManualChange: isManualLeave);
				}
				finally
				{
					DatabaseHelper.Instance.ClearPendingExternalPlaybackPath(queuedPath);
				}
				if (!loaded)
				{
					await DatabaseHelper.Instance.ClearExternalSongsAsync(includePlaySession: false);
				}
				if (!SongQueue) GlobalNotification.Success("Queue started.", subTitle: "Playback Queue", duration: TimeSpan.FromSeconds(3), key: "queue-status");
				SongQueue = true;
				return new AdvanceResult(loaded, queuedPath, FromQueue: true);
			}
			else
			{
				if (SongQueue) GlobalNotification.Success("Queue ended.", subTitle: "Playback Queue", duration: TimeSpan.FromSeconds(3), key: "queue-status");
				SongQueue = false;
			}

			if (OriginalPlaylist?.Count > 0)
			{
				bool isRepeatOneLoop = false;
				if (autoChange && RepeatStatus == RepeatMode.One)
				{
					// Song ended naturally + Repeat One -> replay the same song, don't advance.
					isRepeatOneLoop = true;
				}
				else if (currentIndex < OriginalPlaylist.Count - 1)
				{
					currentIndex++;
				}
				else
				{
					switch (RepeatStatus)
					{
						case RepeatMode.One:
						case RepeatMode.All:
							// Reshuffle for the next round, keeping this song first. This used to go through
							// LoadPlaylist, which also loaded the song, racing the load just below.
							if (ActualPlaylist?.Count > 0)
								ShuffleSongs(ActualPlaylist[0]);
							currentIndex = 0;
							break;
						case RepeatMode.None:
							if (autoChange) Pause();
							else TrackTransitionCanceled?.Invoke(this, EventArgs.Empty);
							return null;
					}
				}
				if (ActualPlaylist != null)
				{
					var path = ActualPlaylist[currentIndex];
					PlayOrigin origin = isRepeatOneLoop ? PlayOrigin.Replay : PlayOrigin.AutoAdvance;
					return new AdvanceResult(
						await TryLoadSong(
							path,
							play,
							fadeType,
							pauseGeneration: capturedPauseGeneration,
							origin: origin,
							isManualChange: isManualLeave,
							forceReload: isRepeatOneLoop),
						path);
				}
			}
			TrackTransitionCanceled?.Invoke(this, EventArgs.Empty);
			return null;
		}
		catch (Exception)
		{
			return new AdvanceResult(false, null);
		}
	}

	/// <summary>
	/// Moves to the previous song in the playlist and tries to load it once.
	/// </summary>
	/// <param name="play">Whether the loaded song should start playing.</param>
	/// <returns>The outcome, or null if there is no earlier song to try.</returns>
	private async Task<AdvanceResult?> RetreatAndLoad(bool play, int? pauseGeneration = null, bool isRecovery = false, bool isManualRecoveryOrigin = false)
	{
		try
		{
			if (!(ActualPlaylist?.Count > 0)) return null;
			if (currentIndex == 0 && RepeatStatus == RepeatMode.None) return null;

			currentIndex = currentIndex == 0 ? ActualPlaylist.Count - 1 : currentIndex - 1;
			var path = ActualPlaylist[currentIndex];
			return new AdvanceResult(
				await TryLoadSong(
					path,
					play,
					FadeType.None,
					pauseGeneration: pauseGeneration,
					origin: PlayOrigin.AutoAdvance,
					isManualChange: isRecovery ? isManualRecoveryOrigin : true),
				path);
		}
		catch (Exception)
		{
			return new AdvanceResult(false, null);
		}
	}

	private const int MaxSongsToSkip = 10;
	private readonly Lock _skipLock = new();
	private CancellationTokenSource? _skipCts;
	private volatile int _loadGeneration;
	private int _sessionLoadGeneration;
	private int _sessionLoadGenerationCounter;
	private int _sleepTimerPauseGeneration;

	/// <summary>
	/// Pauses playback if active and suppresses any in-flight track load from starting playback
	/// after the sleep timer expires during the gap between tracks.
	/// </summary>
	public void PauseOrSuppressPendingLoad()
	{
		Interlocked.Increment(ref _sleepTimerPauseGeneration);
		if (IsPlaying)
			Pause();
	}

	/// <summary>
	/// Cancels any in-flight unplayable song skip loop.
	/// </summary>
	public void CancelSkipUnplayableSongs()
	{
		lock (_skipLock)
		{
			if (_skipCts != null)
			{
				_skipCts.Cancel();
				_skipCts = null;
			}
		}
	}
	private string? _lastNotification;
	private DateTime _lastNotificationTime;

	/// <summary>
	/// Shows a playback error or warning, unless the same message was just shown.
	/// </summary>
	/// <remarks>
	/// Clicking a song twice quickly loads it twice. For a missing file, each load reaches the
	/// skip loop on its own, and the second message would be an exact copy of the first.
	/// </remarks>
	/// <param name="message">The message to show.</param>
	/// <param name="warning">True for a warning, false for an error.</param>
	private void NotifyOnce(string message, bool warning, NotificationAction[]? actions = null)
	{
		if (message == _lastNotification && DateTime.UtcNow - _lastNotificationTime < TimeSpan.FromSeconds(2)) return;
		_lastNotification = message;
		_lastNotificationTime = DateTime.UtcNow;

		if (warning)
			GlobalNotification.Warning(message, subTitle: "Playback", duration: TimeSpan.FromSeconds(8), key: "playback-error", actions: actions);
		else
			GlobalNotification.Error(message, subTitle: "Playback", duration: TimeSpan.FromSeconds(15), key: "playback-error", actions: actions);
	}

	/// <summary>
	/// After a song fails to load, keeps moving in the same direction until a song loads, and tells the user once.
	/// </summary>
	/// <remarks>
	/// Stops instead of skipping when the song's library folder itself is unreachable (an unplugged
	/// drive or a disconnected network share): every other song there would fail too, and a rescan
	/// at that moment would remove songs that are only temporarily unavailable.
	/// </remarks>
	/// <param name="failedPath">The song that failed, or null if it isn't known.</param>
	/// <param name="play">Whether the song that finally loads should start playing.</param>
	/// <param name="backward">
	/// True when the failure came from Previous. Skipping forward instead would land back on the song
	/// the user just left, so Previous could never get past a missing song.
	/// </param>
	private async Task SkipUnplayableSongs(string? failedPath, bool play, bool backward = false, int? pauseGeneration = null, bool isManualChange = false)
	{
		// Fallback tracks must never inherit DirectPick or Replay from the initial failed selection.
		PendingOrigin = PlayOrigin.AutoAdvance;

		int capturedPauseGeneration = pauseGeneration ?? Volatile.Read(ref _sleepTimerPauseGeneration);
		CancellationTokenSource cts;
		lock (_skipLock)
		{
			_skipCts?.Cancel();
			cts = new CancellationTokenSource();
			_skipCts = cts;
		}

		try
		{
			var token = cts.Token;
			var skipped = new List<string?> { failedPath };
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (!string.IsNullOrEmpty(failedPath))
				seen.Add(failedPath);

			while (true)
			{
				if (token.IsCancellationRequested) return;

				var unavailableFolder = await GetUnavailableLibraryFolder(failedPath, token);
				if (token.IsCancellationRequested) return;

				if (unavailableFolder != null)
				{
					Pause();
					TrackTransitionCanceled?.Invoke(this, EventArgs.Empty);
					NotifyOnce(
						$"Music folder is not available:\n{unavailableFolder}\nReconnect it and try again.",
						warning: false,
						actions:
						[
							new NotificationAction("Open Settings", () =>
							{
								MainWindow._instance?.RestoreFromTrayOrTaskbar();
								App.Current.NavService.NavigateTo(typeof(SettingsPage));
							})
						]);
					return;
				}

				if (skipped.Count >= MaxSongsToSkip)
				{
					Pause();
					TrackTransitionCanceled?.Invoke(this, EventArgs.Empty);
					NotifyOnce($"Stopped after {skipped.Count} songs in a row could not be played.\nIf files were moved or deleted, rescan your library.", warning: false);
					return;
				}

				// Always move on here, even with Repeat One; replaying the song that just failed would fail again.
				bool shouldPlay = play && capturedPauseGeneration == Volatile.Read(ref _sleepTimerPauseGeneration);
				var result = backward
					? await RetreatAndLoad(shouldPlay, capturedPauseGeneration, isRecovery: true, isManualRecoveryOrigin: isManualChange)
					: await AdvanceAndLoad(autoChange: false, shouldPlay, capturedPauseGeneration, isRecovery: true, isManualRecoveryOrigin: isManualChange);
				if (token.IsCancellationRequested) return;

				if (result == null)
				{
					Pause();
					TrackTransitionCanceled?.Invoke(this, EventArgs.Empty);
					break;
				}

				if (result.Value.Loaded) break;

				failedPath = result.Value.Path;
				if (!result.Value.FromQueue && !string.IsNullOrEmpty(failedPath) && !seen.Add(failedPath))
				{
					// Wrapped back to a track that already failed; stop instead of retrying the same missing file.
					Pause();
					TrackTransitionCanceled?.Invoke(this, EventArgs.Empty);
					break;
				}
				skipped.Add(failedPath);
			}

			if (token.IsCancellationRequested) return;

			if (skipped.Count == 1)
				NotifyOnce(skipped[0] != null ? $"Could not load song:\n{skipped[0]}" : "Could not load next song.", warning: false);
			else
				NotifyOnce($"Skipped {skipped.Count} songs that could not be played.", warning: true);
		}
		finally
		{
			lock (_skipLock)
			{
				if (_skipCts == cts)
				{
					_skipCts = null;
				}
			}
			cts.Dispose();
		}
	}

	/// <summary>
	/// Finds the library folder a song belongs to, if that folder can't be reached.
	/// </summary>
	/// <param name="songPath">The song to check.</param>
	/// <returns>The unreachable library folder, or null if it is reachable or the song isn't in a library.</returns>
	private static async Task<string?> GetUnavailableLibraryFolder(string? songPath, CancellationToken token = default)
	{
		if (string.IsNullOrEmpty(songPath) || token.IsCancellationRequested) return null;

		var libraries = await DatabaseHelper.Instance.GetAllLibraries();
		if (token.IsCancellationRequested) return null;

		var library = libraries
			.Select(l => l.Path)
			.Where(folder => IsInFolder(songPath, folder))
			.OrderByDescending(folder => folder.Length)
			.FirstOrDefault();
		if (library == null) return null;

		// Directory.Exists can take several seconds on a disconnected network path.
		try
		{
			bool reachable = await Task.Run(() => Directory.Exists(library), token);
			return reachable ? null : library;
		}
		catch (OperationCanceledException)
		{
			return null;
		}
	}

	/// <summary>
	/// Checks whether a path is inside a folder, without matching "D:\Music2" against "D:\Music".
	/// </summary>
	/// <param name="path">The file path.</param>
	/// <param name="folder">The folder path.</param>
	/// <returns>True if the path is inside the folder.</returns>
	private static bool IsInFolder(string path, string folder)
	{
		if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(folder))
			return false;

		try
		{
			string rel = Path.GetRelativePath(folder, path);
			return !rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel) && rel != ".";
		}
		catch
		{
			string normPath = path.Replace('/', '\\').TrimEnd('\\');
			string normFolder = folder.Replace('/', '\\').TrimEnd('\\');
			return normPath.StartsWith(normFolder + '\\', StringComparison.OrdinalIgnoreCase);
		}
	}

	/// <summary>
	/// Gets a list of upcoming songs in the playlist.
	/// </summary>
	/// <param name="count">The number of upcoming songs to retrieve. Default is 2.</param>
	/// <returns>A task that represents the asynchronous operation. The task result contains a list of upcoming songs or null if an error occurs.</returns>
	public async Task<List<Song>?> GetUpcomingSongs(int count = 2)
	{
		if (LibraryScanner.IsScanning) return null;

		try
		{
			async Task<List<string>?> BuildPathsAsync()
			{
				var paths = new List<string>();

				var queuedList = await DatabaseHelper.Instance.GetQueuedPlayingList();
				if (queuedList?.Count > 0)
				{
					foreach (var item in queuedList)
					{
						if (paths.Count >= count) break;
						paths.Add(item.Path);
					}
				}

				if (paths.Count < count && OriginalPlaylist?.Count > 0 && ActualPlaylist?.Count > 0)
				{
					int simulatedIndex = currentIndex;

					while (paths.Count < count)
					{
						if (simulatedIndex < OriginalPlaylist.Count - 1)
						{
							simulatedIndex++;
						}
						else
						{
							switch (RepeatStatus)
							{
								case RepeatMode.All:
								case RepeatMode.One:
									simulatedIndex = 0;
									break;

								case RepeatMode.None:
								default:
									return paths.Count > 0 ? paths : null;
							}
						}

						if (simulatedIndex >= 0 && simulatedIndex < ActualPlaylist.Count)
						{
							paths.Add(ActualPlaylist[simulatedIndex]);
						}
						else
						{
							break;
						}
					}
				}

				return paths.Count > 0 ? paths : null;
			}

			var paths = await BuildPathsAsync();
			if (paths == null || paths.Count == 0) return null;

			var songs = new List<Song>();
			foreach (var songPath in paths)
			{
				var song = await DatabaseHelper.Instance.GetSongByPath(songPath!);
				if (song != null) songs.Add(song);
			}

			return songs.Count > 0 ? songs : null;
		}
		catch (Exception)
		{
			return null;
		}
	}

	// ─────────────────────────────────────────────────────────
	//  Playlist helpers
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Reorders the playlist so that the specified starting song becomes the first song,
	/// followed by the remaining songs in their original order.
	/// </summary>
	/// <param name="startingSong">
	/// The path of the song that should be at the beginning of the reordered playlist.
	/// </param>
	private void ReorderPlaylist(string startingSong)
	{
		var selectedIndex = ActualPlaylist?.IndexOf(startingSong) ?? -1;
		if (selectedIndex > 0 && selectedIndex < ActualPlaylist?.Count)
		{
			var reordered = ActualPlaylist.Skip(selectedIndex)
										  .Concat(ActualPlaylist.Take(selectedIndex))
										  .ToList();
			ActualPlaylist = reordered;
		}
		currentIndex = 0;
	}

	/// <summary>
	/// Performs the shuffling of songs in the playlist based on the current shuffle mode,
	/// while optionally maintaining a specified starting song at the beginning of the playlist.
	/// This method updates the playback order dynamically.
	/// </summary>
	/// <param name="startingSong">
	/// An optional parameter specifying the song path that should remain as the first track
	/// in the shuffled playlist. If null, the shuffling starts from the current order.
	/// </param>
	private void ShuffleSongs(string? startingSong = null)
	{
		currentIndex = startingSong != null ? OriginalPlaylist?.IndexOf(startingSong) ?? 0 : 0;

		if (ShuffleStatus == ShuffleMode.On && OriginalPlaylist?.Count > 2)
		{
			Random rng = new Random();
			ActualPlaylist = OriginalPlaylist?.OrderBy(_ => rng.Next()).ToList();
			if (startingSong != null) ReorderPlaylist(startingSong);
		}
		else
		{
			ActualPlaylist = OriginalPlaylist?.ToList();
		}
	}

	// ─────────────────────────────────────────────────────────
	//  Persistence
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Saves the current playback position and processes all pending tag writes.
	/// This method is called on app exit to persist playback state and apply any deferred tag changes.
	/// </summary>
	public async Task<bool> SaveOnExitActionsAsync()
	{
		CancelTrackChangeTagDebounce();
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		localSettings.Values[nameof(LocalSave.PlayBackPosition)] = MusicControl._instance?.ViewModel?.ProgressBarValue ?? 0;

		if (MusicControl._instance?.ViewModel is { } vm)
			await vm.FlushListenSecondsAsync();

		return await ProcessPendingTagWritesAsync(isExiting: true);
	}

	/// <summary>
	/// Processes pending tag writes sequentially, either during live playback on track change or at app exit.
	/// On track change, entries matching <see cref="CurrentSong"/> are skipped and files still in use remain
	/// queued silently for retry on a subsequent track change or app exit.
	/// On app exit, playback is stopped and backends are disposed before flushing all remaining pending entries.
	/// </summary>
	/// <param name="isExiting">True when invoked during app shutdown; false when triggered by a track change.</param>
	/// <returns>True if at least one pending write was attempted on exit or succeeded during track change.</returns>
	private async Task<bool> ProcessPendingTagWritesAsync(bool isExiting)
	{
		await _pendingTagWriteLock.WaitAsync();
		try
		{
			var pendingPaths = await DatabaseHelper.Instance.GetAllPendingTagWrites();
			if (pendingPaths.Count == 0)
				return false;

			if (isExiting)
			{
				CancelSkipUnplayableSongs();
				Pause();
				Interlocked.Increment(ref _loadGeneration);
				_activeBackend.Stop();
				_activeBackend.Dispose();

				SMTCPlayer.Source = null;
				FlyleafPlayer.Dispose();
			}

			bool anyUpdated = false;
			bool anyDeleted = false;
			const int maxAttempts = 3;
			int retryDelayMs = isExiting ? 500 : 250;

			foreach (var path in pendingPaths)
			{
				await DatabaseHelper.Instance.RunWithPendingTagWriteLockAsync(path, async () =>
				{
					if (!isExiting && string.Equals(path, CurrentSong, StringComparison.OrdinalIgnoreCase))
						return;

					if (!File.Exists(path))
					{
						if (isExiting)
						{
							await DatabaseHelper.Instance.DeletePendingTagWrite(path);
							anyDeleted = true;
						}
						return;
					}

					var track = await DatabaseHelper.Instance.GetSongByPath(path);
					if (track == null)
					{
						if (isExiting)
						{
							await DatabaseHelper.Instance.DeletePendingTagWrite(path);
							anyDeleted = true;
						}
						return;
					}

					bool success = false;

					for (int attempt = 0; attempt < maxAttempts; attempt++)
					{
						if (!isExiting && string.Equals(path, CurrentSong, StringComparison.OrdinalIgnoreCase))
							break;

						try
						{
							await AudioTagSaveToFile(path, track);
							success = true;
							break;
						}
						catch (IOException)
						{
							if (attempt < maxAttempts - 1)
								await Task.Delay(retryDelayMs);
						}
						catch (Exception)
						{
							break;
						}
					}

					if (success)
					{
						anyUpdated = true;
						try
						{
							var fileInfo = new FileInfo(path);
							if (fileInfo.Exists)
								await DatabaseHelper.Instance.UpdateSongFileInfo(path, DatabaseHelper.FormatFileSize(fileInfo.Length), fileInfo.LastWriteTime);
						}
						catch (Exception) { }

						GlobalNotification.Success($"Updated metadata for:\n{path}", subTitle: "Tag Editor", duration: TimeSpan.FromSeconds(5), key: "pending-tag-write");
						await DatabaseHelper.Instance.DeletePendingTagWrite(path);
						anyDeleted = true;
					}
					else if (!isExiting)
					{
						// Leave queued silently during live playback so recoverable write errors can retry on later track changes or app exit.
					}
					else
					{
						GlobalNotification.Error($"Failed to update metadata for:\n{path}", subTitle: "Tag Editor", key: "pending-tag-write");
						await DatabaseHelper.Instance.DeletePendingTagWrite(path);
						anyDeleted = true;
					}
				});
			}

			if (anyDeleted)
				await DatabaseHelper.Instance.ClearExternalSongsAsync(includePlaySession: false);

			if (!isExiting && anyUpdated)
				MainPage._instance?.RefreshVisibleLibraryPage();

			return isExiting || anyUpdated;
		}
		finally
		{
			_pendingTagWriteLock.Release();
		}
	}

	/// <summary>
	/// Saves audio tags to a file.
	/// </summary>
	/// <param name="path">The path of the audio file.</param>
	/// <param name="track">The song data containing tag information.</param>
	private static async Task AudioTagSaveToFile(string path, Song track)
	{
		var DB = DatabaseHelper.Instance;
		using var audioModel = TagLib.File.Create(path);
		string? tempCoverToDelete = null;
		bool invalidateMainPlayerThumb = false;

		if (await DB.PendingTagWritesExist(path, "Cover") is int pendingTrack && pendingTrack > 0)
		{
			if (pendingTrack == 1)
			{
				var coverArtTempPath = Path.Combine(Constants.TemporaryFolder, Path.GetFileName(track.Cover));
				if (File.Exists(coverArtTempPath))
				{
					var picture = new TagLib.Picture(coverArtTempPath)
					{
						Type = TagLib.PictureType.FrontCover,
					};

					audioModel.Tag.Pictures = new IPicture[] { picture };
					tempCoverToDelete = coverArtTempPath;
				}
				invalidateMainPlayerThumb = CoverArtHelper.HasRealCover(track.Cover);
			}
			else
				audioModel.Tag.Pictures = Array.Empty<IPicture>();
		}

		if (await DB.PendingTagWritesExist(path, "Title") is int pendingTitle && pendingTitle > 0)
			audioModel.Tag.Title = pendingTitle == 1 ? track.Title : null;

		if (await DB.PendingTagWritesExist(path, "Artist") is int pendingArtist && pendingArtist > 0)
			audioModel.Tag.Performers = pendingArtist == 1 ? new[] { track.Artists } : Array.Empty<string>();

		if (await DB.PendingTagWritesExist(path, "Album") is int pendingAlbum && pendingAlbum > 0)
			audioModel.Tag.Album = pendingAlbum == 1 ? track.Album : null;

		if (await DB.PendingTagWritesExist(path, "Genre") is int pendingGenre && pendingGenre > 0)
			audioModel.Tag.Genres = pendingGenre == 1 ? new[] { track.Genre } : Array.Empty<string>();

		if (await DB.PendingTagWritesExist(path, "Year") is int pendingYear && pendingYear > 0)
			audioModel.Tag.Year = pendingYear == 1 && uint.TryParse(track.Year, out var parsedYear) ? parsedYear : 0;

		if (await DB.PendingTagWritesExist(path, "Track") is int pendingTrackTag && pendingTrackTag > 0)
			audioModel.Tag.Track = pendingTrackTag == 1 ? (uint)(track.Track ?? 0) : 0;

		if (await DB.PendingTagWritesExist(path, "Lyrics") > 0)
			audioModel.Tag.Lyrics = track.Lyrics;

		LibraryWatcherService.MarkSelfInitiated(path);
		try
		{
			audioModel.Save();
		}
		catch
		{
			LibraryWatcherService.ClearSelfInitiated(path);
			throw;
		}

		if (tempCoverToDelete != null)
		{
			try
			{
				if (File.Exists(tempCoverToDelete))
					File.Delete(tempCoverToDelete);
			}
			catch (Exception) { }
		}

		if (invalidateMainPlayerThumb)
		{
			try
			{
				var mainPlayerThumbPath = Path.Combine(Constants.ThumbnailsFolder, ThumbnailFolder.MainPlayer.ToString(), Path.GetFileName(track.Cover));
				if (File.Exists(mainPlayerThumbPath))
					File.Delete(mainPlayerThumbPath);
			}
			catch (Exception) { }
		}
	}

	// ─────────────────────────────────────────────────────────
	//  Reset / reload after scan or delete
	// ─────────────────────────────────────────────────────────
	/// <summary>
	/// Resets the music player state after a library scan. This includes determining if the current song
	/// is still valid, pausing playback if necessary, resetting playlists, and clearing playback-related
	/// settings and data. If the current song is identified, it reloads the appropriate playlist or track
	/// for continued playback.
	/// </summary>
	/// <param name="song">The song to reset to, or null to reset to default state.</param>
	public async void ResetOrReloadPlayer(Song? song = null)
	{
		var track = song ?? await DatabaseHelper.Instance.GetSongByPath(CurrentSong);
		if (track == null)
		{
			CancelSkipUnplayableSongs();
			Pause();
			var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
			ActualPlaylist = null;
			OriginalPlaylist = null;
			ActualPlaylist = OriginalPlaylist = new List<string>();
			var previousConfirmedSong = _lastConfirmedSong;
			_lastConfirmedSong = string.Empty;
			CurrentSong = "";
			Interlocked.Increment(ref _loadGeneration);
			_activeBackend.Stop();
			SMTCPlayer.Source = null;
			localSettings.Values.Remove(nameof(LocalSave.LastPlayedTrack));
			localSettings.Values.Remove(nameof(LocalSave.PlayBackPosition));
			localSettings.Values.Remove(nameof(LocalSave.CurrentPlayinglist));
			currentIndex = 0;

			MusicControl._instance?.ViewModel?.ResetCurrentSongFloatingWindow();

			if (!string.IsNullOrEmpty(previousConfirmedSong))
				TrackChanged?.Invoke(this, string.Empty);
		}
		else
		{
			LoadPlaylist(track.Path, IsPlaying, dontReloadCurrent: true);
		}
	}

	/// <summary>
	/// Handles actions required after a song is deleted from the device or database.
	/// This method ensures the music player's state is updated accordingly, such as
	/// determining the next playable track in the playlist and resetting or reloading the player
	/// to maintain a consistent playback experience.
	/// </summary>
	public async void HandleAfterDelete()
	{
		var track = await DatabaseHelper.Instance.GetSongByPath(CurrentSong);
		var initialIndex = currentIndex;

		if (track == null)
		{
			if (ActualPlaylist != null && ActualPlaylist.Count > 0)
			{
				do
				{
					if (++initialIndex == ActualPlaylist.Count) break;
					track = await DatabaseHelper.Instance.GetSongByPath(ActualPlaylist[initialIndex]);
				} while (track == null);

				initialIndex = currentIndex;
				while (track == null)
				{
					if (--initialIndex < 0) break;
					track = await DatabaseHelper.Instance.GetSongByPath(ActualPlaylist[initialIndex]);
				}
			}
		}
		ResetOrReloadPlayer(track);
	}

	/// <summary>
	/// Performs a crossfade transition between songs.
	/// </summary>
	/// <param name="songPath">The path of the song to transition to.</param>
	/// <param name="fadeTime">The duration of the fade in milliseconds.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	private async Task CrossfadeTransition(string songPath, double fadeTime)
	{
		/*
		 * Crossfade: fade out the current backend while fading in a second instance.
		 * For same-backend transitions this would need a second Player/MediaPlayer instance.
		 * Keeping the original logic here updated for the dual-backend surface:
		 *
		 * var steps = fadeTime / 10;
		 * // Start next song at volume 0
		 * // (would need a second IMediaBackend instance — not yet wired up)
		 * for (int i = 0; i <= steps; i++)
		 * {
		 *     double progress = (double)i / steps;
		 *     // nextBackend.Volume = (int)(initialVolume * Math.Pow(progress, 2));
		 *     _activeBackend.Volume = (int)(initialVolume * Math.Pow((1 - progress), 2));
		 *     await Task.Delay(10);
		 * }
		 * _activeBackend.Pause();
		 * _activeBackend.Volume = initialVolume;
		 * await _activeBackend.OpenAsync(songPath);
		 * // _activeBackend.CurTimeTicks = nextBackend position;
		 * Play();
		 * // nextBackend.Pause(); nextBackend.Dispose();
		 */
		await Task.CompletedTask;
	}
}
