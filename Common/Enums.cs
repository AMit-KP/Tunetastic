namespace Tunetastic.Common;

// ─────────────────────────────────────────────────────────────
//  Playback enums
// ─────────────────────────────────────────────────────────────

/// <summary>
/// Specifies the repeat modes that can be used by the music player.
/// This enum controls how playback behaves when the end of the playlist is reached.
/// It includes options for disabling repeat, repeating a single track, or repeating the entire playlist.
/// </summary>
public enum RepeatMode
{
	None,
	One,
	All
}

/// <summary>
/// Specifies the shuffle modes available for the music player.
/// This enum defines whether the playlist should be played in sequential order or in a randomized order.
/// The shuffle mode impacts the playback sequence when enabled.
/// </summary>
public enum ShuffleMode
{
	Off,
	On
}

/// <summary>
/// Identifies the trigger for a volume fade applied during a track transition in the music player.
/// It distinguishes between no fade, a user-initiated (manual) track change, and an automatic advance
/// when the current track ends, so the matching fade-duration setting can be selected for the transition.
/// </summary>
public enum FadeType
{
	None,
	Manual,
	AutoAdvance
}

// ─────────────────────────────────────────────────────────────
//  Backend enums
// ─────────────────────────────────────────────────────────────

/// <summary>
/// Unified playback state (replaces FlyleafLib.MediaPlayer.Status)
/// </summary>
public enum PlaybackState { Playing, Paused, Stopped, Ended }

/// <summary>
/// Backend type enum
/// </summary>
public enum BackendType { Windows, Flyleaf, Unsupported }

// ─────────────────────────────────────────────────────────────
//  Database/Search enums
// ─────────────────────────────────────────────────────────────

/// <summary>
/// Represents the categories of items that can be searched in the Tunetastic application.
/// This enumeration is used to specify the type of a search item, allowing differentiation
/// between titles, artists, and albums during search operations and result categorization.
/// </summary>
public enum SearchItemType
{
	Title,
	Artist,
	Album
}

/// <summary>
/// Represents the properties of a song that can be used for sorting or filtering operations.
/// </summary>
public enum SongProperty
{
	Title,
	Artists,
	Album,
	Path,
	Genre,
	Year,
	PlayCount,
	Cover,
	Duration,
	DateAdded,
	DateLastPlayed,
	Extension,
	Track
}

/// <summary>
/// Represents the types of rules that can be applied to manage artist-related data processing and categorization.
/// This enumeration is used within the application to distinguish between different types of artist handling rules,
/// such as splitting artists or marking exceptions in the processing workflow.
/// </summary>
public enum ArtistRuleType
{
	Splitter,
	Exception
}

/// <summary>
/// Specifies which song fields a search query is restricted to.
/// Used by the search API to scope full-text matching to titles, artists or albums,
/// or to search all indexed fields (including genre and year) when no restriction is desired.
/// </summary>
public enum SearchScope
{
	All,
	Title,
	Artist,
	Album
}

// ─────────────────────────────────────────────────────────────
//  Overlay enums
// ─────────────────────────────────────────────────────────────

/// <summary>
/// The visual theme applied to the overlay grid.
/// </summary>
public enum OverlayTheme
{
	Dark,
	Light
}

/// <summary>
/// All available overlay layout styles.
/// Each value has a display name used in user-facing dropdowns.
/// </summary>
public enum OverlayLayout
{
	CompactPill,
	HoverReveal,
	WaveformEdge,
	MarqueeTicker,
	LeftPill,
	RightDock,
	FullArtBar,
	WaveformOnly,
	AccentAncientScroll,
	IconStrip,
	StackedInfo,
	CenteredPill,
	TopAccentStripe,
	BottomAccentStripe,
	AlbumTint,
	TextOnly,
	TextOnlyReversed,
	ArcRing,
	QueuePreview,
	ArtistBadge,
	TopAlbumAccentStripe,
	AlbumTintProgress
}

// ─────────────────────────────────────────────────────────────
//  Infrastructure enums
// ─────────────────────────────────────────────────────────────

/// <summary>
/// Detected storage media category, ordered from slowest to fastest.
/// </summary>
public enum DiskKind
{
	Unknown,
	HDD,
	SataSSD,
	NvmeSSD,
}

/// <summary>
/// Identifies the kind of single file-system change detected in the music libraries —
/// a file was created, modified, deleted or renamed. Forwarded by the library watcher and the
/// auto-scan reconciler to the file-change handler for incremental database updates outside a full scan.
/// </summary>
public enum FileChangeType
{
	Created,
	Modified,
	Deleted,
	Renamed
}

// ─────────────────────────────────────────────────────────────
//  Helper enums
// ─────────────────────────────────────────────────────────────

/// <summary>
/// Represents the folder locations where thumbnail images are stored.
/// </summary>
public enum ThumbnailFolder
{
	AllSongView,
	MainPlayer
}

/// <summary>
/// Enum representing the keys for storing and retrieving local settings or preferences within the application.
/// These values are utilized to save user-defined configurations and application data in persistent storage.
/// </summary>
public enum LocalSave
{
	IgnoreDuplicateEnabled,
	ScanAtStartup,
	IgnoreTracksBelowDuration,
	PlayPauseStopFadeStatus,
	PlayPauseStopFadeValue,
	AutoAdvanceStatus,
	AutoAdvanceValue,
	ManualTrackChangeStatus,
	ManualTrackChangeValue,
	PreviousResetStatus,
	RestartTrackOnSelectionStatus,
	UseSystemVolumeStatus,
	PauseOnMuteStatus,
	ResumeOnUnmuteStatus,
	AutoStartStatus,
	MainPlayerBGBlurValue,
	LastPlayedTrack,
	PlayBackPosition,
	CurrentIndex,
	CurrentPlayinglist,
	ShuffleStatus,
	RepeatStatus,
	Backdrop,
	Theme,
	BackdropTintColorStatus,
	BackdropTintColorA,
	BackdropTintColorR,
	BackdropTintColorG,
	BackdropTintColorB,
	RainbowFrameStatus,
	RainbowFrameSpeed,
	RainbowOnlyDuringPlayback,
	AllSongViewSortBy,
	AllSongViewSortOrder,
	AllSongViewStyle,
	MinimizeToTray,
	RecentlyAddedSongViewStyle,
	RecentlyAddedMaxLimit,
	MostPlayedSongViewStyle,
	MostPlayedMaxLimit,
	RecentlyAddedSongTimeStyle,
	duplicateQueueAllowed,
	RecentlyPlayedSongViewStyle,
	RecentlyPlayedMaxLimit,
	RecentlyPlayedSongTimeStyle,
	ArtistsEnabled,
	AlbumsEnabled,
	GenresEnabled,
	YearsEnabled,
	RecentlyAddedEnabled,
	RecentlyPlayedEnabled,
	MostPlayedEnabled,
	YearsViewSortOrder,
	YearDetailViewSortBy,
	YearDetailViewSortOrder,
	YearDetailViewStyle,
	SelectedYear,
	GenresViewSortOrder,
	GenreDetailViewSortBy,
	GenreDetailViewSortOrder,
	GenreDetailViewStyle,
	SelectedGenre,
	AlbumsViewSortOrder,
	AlbumDetailViewSortBy,
	AlbumDetailViewSortOrder,
	AlbumDetailViewStyle,
	SelectedAlbum,
	ArtistsViewSortOrder,
	ArtistDetailViewSortBy,
	ArtistDetailViewSortOrder,
	ArtistDetailViewStyle,
	SelectedArtist,
	FoldersEnabled,
	FoldersViewMode,
	FoldersViewSortOrder,
	FolderDetailViewSortBy,
	FolderDetailViewSortOrder,
	FolderDetailViewStyle,
	SelectedFolder,
	CheckForUpdatesAtStatup,
	CheckForPreReleaseUpdates,
	ShowVersionInfoWithTitle,
	ForwardRewindButtonVisibility,
	GivenStoreRating,
	TaskBarOverlayStatus,
	TaskBarOverlaySide,
	TaskBarOverlayTheme,
	TaskBarOverlayDesign,
	LRCOffsetSOfficialtandard,
	AutoScanEnabled,
	AutoScanBulkThreshold,
	ScanResult_LibraryCount,
	ScanResult_SongsCount,
	ScanResult_FolderCount,
	ScanResult_Time,
	ScanResult_Message,
	PostUpdateScanDoneVersion,
	SystemTrayIconStyle,
	CLIOutputColorEnabled,
	WhatsNewDoneVersion,
	CommunityTranslationNoticeShown,
	CommunityTranslationNavDismissed,
	ShowSleepTimerOnTitleBar,
	SleepTimerWaitForSongEnd,
	SleepTimerCloseAppOnEnd,
	BackupLocation,
	AutoBackupEnabled,
	AutoBackupSections,
	AutoBackupPinEnabled,
	AutoBackupProtectedPin,
	AutoBackupFrequency,
	AutoBackupMaxCount,
	AutoBackupLastExitFailure,
	NotificationMonitor,
	DetailedStatsStartDate,
	ShowLyricsIndicators,
	NavPaneIsOpen
}

public enum SystemTrayIconStyle
{
	FullColor,
	MonochromeAuto,
	Dark,
	Light
}

public enum AddPlaylistResult
{
	Cancelled,
	Created
}

/// <summary>
/// Specifies the input mode used to configure the sleep timer.
/// </summary>
public enum SleepTimerInputMode
{
	Timer,
	ClockTime
}

/// <summary>
/// Specifies how often automatic backups are created.
/// </summary>
public enum AutoBackupFrequency
{
	Every15Minutes,
	Every30Minutes,
	Every1Hour,
	Every2Hours,
	BeforeClosing
}

/// <summary>
/// Identifies how a track playback session was initiated so activity counters
/// can distinguish intentional picks and replays from automatic queue/shuffle advances.
/// </summary>
public enum PlayOrigin
{
	AutoAdvance,
	DirectPick,
	Replay
}

/// <summary>
/// Bitmask indicating which lyrics sources are available for a track.
/// </summary>
[Flags]
public enum LyricsFlags
{
	None = 0,
	Unsynced = 1,
	Synced = 2,
	ExternalLrc = 4
}

/// <summary>
/// Winning lyrics source displayed for a track, matching playback precedence
/// (<see cref="Synced"/> → <see cref="ExternalLrc"/> → <see cref="Unsynced"/> → <see cref="None"/>).
/// </summary>
public enum PrimaryLyricsKind
{
	None = 0,
	Unsynced = 1,
	ExternalLrc = 2,
	Synced = 3
}

/// <summary>
/// Display style for lyrics availability indicators shown in library and playlist views.
/// </summary>
public enum LyricsIndicatorStyle
{
	Off,
	Full,
	Compact
}

/// <summary>
/// Distinguishes confirmed absence/invalidity of an external <c>.lrc</c> sidecar file
/// from a transient read error (such as an editor lock without read sharing).
/// </summary>
public enum ExternalLrcReadStatus
{
	AbsentOrInvalid,
	Valid,
	ReadFailed
}

