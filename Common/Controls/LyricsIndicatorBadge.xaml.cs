using Windows.Storage;

namespace Tunetastic.Common.Controls;

/// <summary>
/// Displays a monochrome micro-text pill badge representing a song's winning lyrics source
/// (<c>SYNC</c> for synced embedded, <c>LRC</c> for valid external <c>.lrc</c>,
/// <c>TEXT</c> for unsynced embedded), respecting the global
/// <see cref="LocalSave.ShowLyricsIndicators"/> setting and updating automatically with theme changes.
/// </summary>
public sealed partial class LyricsIndicatorBadge : UserControl
{
	private static bool? _isFeatureEnabled;

	/// <summary>
	/// Raised when <see cref="LocalSave.ShowLyricsIndicators"/> changes so mounted badges update immediately.
	/// </summary>
	public static event Action<bool>? FeatureEnabledChanged;

	/// <summary>
	/// Gets whether lyrics availability indicators are enabled in Settings (defaults to <see langword="true"/>).
	/// </summary>
	public static bool IsFeatureEnabled
	{
		get
		{
			if (_isFeatureEnabled.HasValue)
				return _isFeatureEnabled.Value;

			var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.ShowLyricsIndicators)]?.ToString();
			bool enabled = !bool.TryParse(raw, out bool parsed) || parsed;
			_isFeatureEnabled = enabled;
			return enabled;
		}
	}

	/// <summary>
	/// Updates the cached enabled state and notifies all mounted badges.
	/// </summary>
	public static void SetFeatureEnabled(bool enabled)
	{
		_isFeatureEnabled = enabled;
		FeatureEnabledChanged?.Invoke(enabled);
	}

	/// <summary>
	/// Identifies the <see cref="LyricsKind"/> dependency property.
	/// </summary>
	public static readonly DependencyProperty LyricsKindProperty = DependencyProperty.Register(
		nameof(LyricsKind),
		typeof(PrimaryLyricsKind),
		typeof(LyricsIndicatorBadge),
		new PropertyMetadata(PrimaryLyricsKind.None, OnLyricsKindChanged));

	/// <summary>
	/// Gets or sets the winning lyrics source to display for this row.
	/// </summary>
	public PrimaryLyricsKind LyricsKind
	{
		get => (PrimaryLyricsKind)GetValue(LyricsKindProperty);
		set => SetValue(LyricsKindProperty, value);
	}

	public LyricsIndicatorBadge()
	{
		this.InitializeComponent();
	}

	private static void OnLyricsKindChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
	{
		if (d is LyricsIndicatorBadge badge)
			badge.UpdateVisualState();
	}

	private void OnLoaded(object sender, RoutedEventArgs e)
	{
		FeatureEnabledChanged += OnFeatureEnabledChanged;
		UpdateVisualState();
	}

	private void OnUnloaded(object sender, RoutedEventArgs e)
	{
		FeatureEnabledChanged -= OnFeatureEnabledChanged;
	}

	private void OnFeatureEnabledChanged(bool _)
	{
		if (DispatcherQueue.HasThreadAccess)
			UpdateVisualState();
		else
			DispatcherQueue.TryEnqueue(UpdateVisualState);
	}

	private void UpdateVisualState()
	{
		var kind = IsFeatureEnabled ? LyricsKind : PrimaryLyricsKind.None;

		SyncedPill.Visibility = kind == PrimaryLyricsKind.Synced ? Visibility.Visible : Visibility.Collapsed;
		ExternalLrcPill.Visibility = kind == PrimaryLyricsKind.ExternalLrc ? Visibility.Visible : Visibility.Collapsed;
		UnsyncedPill.Visibility = kind == PrimaryLyricsKind.Unsynced ? Visibility.Visible : Visibility.Collapsed;

		Visibility = kind == PrimaryLyricsKind.None ? Visibility.Collapsed : Visibility.Visible;

		var tooltip = kind switch
		{
			PrimaryLyricsKind.Synced => "Has synced lyrics",
			PrimaryLyricsKind.ExternalLrc => "Has external .lrc file",
			PrimaryLyricsKind.Unsynced => "Has unsynced lyrics",
			_ => null
		};
		ToolTipService.SetToolTip(this, tooltip);
	}
}
