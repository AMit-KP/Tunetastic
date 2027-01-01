using MessagePack;

namespace Tunetastic.Common.Services.SettingsBackup;

/// <summary>
/// Bitmask flags identifying which categories of data are included in a backup or selected for restore.
/// </summary>
[Flags]
public enum BackupSections : ushort
{
	None = 0,
	AppSettings = 1 << 0,
	PageSettings = 1 << 1,
	Libraries = 1 << 2,
	MusicFormats = 1 << 3,
	ArtistSplitRules = 1 << 4,
	PlayHistory = 1 << 5,
	Playlists = 1 << 6,

	All = AppSettings | PageSettings | Libraries | MusicFormats | ArtistSplitRules | PlayHistory | Playlists
}

/// <summary>
/// Controls how restored data is applied when the target database or settings already contain entries.
/// </summary>
public enum RestoreConflictMode
{
	/// <summary>Replaces existing entries in the selected sections with the backup's state.</summary>
	Replace,

	/// <summary>Merges backup entries with existing entries, preserving existing items and combining play counts.</summary>
	Merge
}

/// <summary>
/// Typed wrapper for a single <c>ApplicationData.Current.LocalSettings.Values</c> entry so WinRT property types
/// (<see cref="bool"/>, <see cref="int"/>, <see cref="long"/>, <see cref="double"/>, <see cref="string"/>)
/// survive MessagePack round-trips without runtime reflection or type ambiguity.
/// </summary>
[MessagePackObject(keyAsPropertyName: true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
public partial class BackupSettingValue
{
	/// <summary>Type tag: <c>"b"</c> (bool), <c>"i"</c> (int), <c>"l"</c> (long), <c>"d"</c> (double), or <c>"s"</c> (string).</summary>
	public string Type { get; set; } = "s";

	/// <summary>Invariant string representation of the setting value.</summary>
	public string? Raw { get; set; }
}

/// <summary>
/// Represents a configured music library folder in the backup payload.
/// Its index in <see cref="BackupPayload.Libraries"/> is referenced by <see cref="SongRefBackupEntry.LibraryIndex"/>
/// and <see cref="SongHistoryBackupEntry.LibraryIndex"/>.
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public partial class LibraryBackupEntry
{
	public string Name { get; set; } = string.Empty;
	public string Path { get; set; } = string.Empty;
}

/// <summary>
/// Represents the enabled/disabled state of an audio file extension from the <c>MusicFormats</c> table.
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public partial class FormatBackupEntry
{
	public string Extension { get; set; } = string.Empty;
	public bool Enabled { get; set; }
}

/// <summary>
/// Represents an artist splitter or exception rule from the <c>ArtistSplitRules</c> table.
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public partial class ArtistRuleBackupEntry
{
	public string Type { get; set; } = string.Empty;
	public string Pattern { get; set; } = string.Empty;
	public bool IsRegex { get; set; }
	public bool Active { get; set; } = true;
	public bool IsBuiltIn { get; set; }
}

/// <summary>
/// Monthly playback activity bucket for a song (<c>SongActivity</c>).
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public partial class MonthlySongStatBackupEntry
{
	/// <summary>Month bucket key in <c>yyyy-MM</c> format (e.g., <c>"2026-12"</c>) or <c>"0000-00"</c> for legacy plays.</summary>
	public string YearMonth { get; set; } = string.Empty;
	public int PlayCount { get; set; }
	public int SkipCount { get; set; }
	public int DirectPickCount { get; set; }
	public int ReplayCount { get; set; }
	public double ListenSeconds { get; set; }
}

/// <summary>
/// Compact song playback history record. Intentionally omits Title, Artist, Album, and Duration;
/// matches songs by library-relative path (<see cref="LibraryIndex"/> &gt;= 0) or full path (<see cref="LibraryIndex"/> == -1).
/// </summary>
[MessagePackObject(keyAsPropertyName: true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
public partial class SongHistoryBackupEntry
{
	public int LibraryIndex { get; set; } = -1;
	public string Path { get; set; } = string.Empty;
	public int PlayCount { get; set; }
	public long? DateLastPlayedUtcTicks { get; set; }

	// Extensible monthly SongActivity buckets (null/empty in legacy backups; safe via string-keyed MessagePack maps).
	public List<MonthlySongStatBackupEntry>? MonthlyStats { get; set; }
}

/// <summary>
/// Compact reference to a song in a playlist, relative to <see cref="BackupPayload.Libraries"/> when possible.
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public partial class SongRefBackupEntry
{
	public int LibraryIndex { get; set; } = -1;
	public string Path { get; set; } = string.Empty;
}

/// <summary>
/// Represents a user-created playlist and its ordered track references.
/// </summary>
[MessagePackObject(keyAsPropertyName: true)]
public partial class PlaylistBackupEntry
{
	public string Name { get; set; } = string.Empty;
	public List<SongRefBackupEntry> Songs { get; set; } = [];
}

/// <summary>
/// Root MessagePack payload serialized inside the <c>TTBK</c> binary container.
/// </summary>
[MessagePackObject(keyAsPropertyName: true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
public partial class BackupPayload
{
	public int PayloadSchemaVersion { get; set; } = 1;
	public Dictionary<string, BackupSettingValue> AppSettings { get; set; } = [];
	public Dictionary<string, BackupSettingValue> PageSettings { get; set; } = [];
	public List<LibraryBackupEntry> Libraries { get; set; } = [];
	public List<FormatBackupEntry> MusicFormats { get; set; } = [];
	public List<ArtistRuleBackupEntry> ArtistSplitRules { get; set; } = [];
	public List<SongHistoryBackupEntry> PlayHistory { get; set; } = [];
	public List<PlaylistBackupEntry> Playlists { get; set; } = [];
	/// <summary>Exact local date (<c>yyyy-MM-dd</c>) when detailed <c>SongActivity</c> tracking began.</summary>
	public string? DetailedStatsStartDate { get; set; }
}

/// <summary>
/// In-memory snapshot of per-song <c>SongActivity</c> rows read from the database during backup.
/// </summary>
public sealed class ExtendedSongStatsSnapshot
{
	public List<MonthlySongStatBackupEntry>? MonthlyStats { get; init; }
}

/// <summary>
/// Resolved song playback restore item ready to be applied to <c>tunetastic.db3</c>.
/// </summary>
public sealed class ResolvedSongHistoryRestoreItem
{
	public string ResolvedPath { get; init; } = string.Empty;
	public int PlayCount { get; init; }
	public DateTime? DateLastPlayed { get; init; }
	public List<MonthlySongStatBackupEntry>? MonthlyStats { get; init; }
}

