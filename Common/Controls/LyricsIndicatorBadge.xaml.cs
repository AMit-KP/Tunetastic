using Windows.Storage;

namespace Tunetastic.Common.Controls;

/// <summary>
/// Displays a theme-reactive monochrome badge representing a song's winning lyrics source in either
/// <see cref="LyricsIndicatorStyle.Full"/> micro-text pill mode (<c>SYNC</c> / <c>LRC</c> / <c>TEXT</c>)
/// or <see cref="LyricsIndicatorStyle.Compact"/> letter monogram mode (<c>S</c> / <c>L</c> / <c>T</c>),
/// respecting the global <see cref="LocalSave.ShowLyricsIndicators"/> setting.
/// </summary>
public sealed partial class LyricsIndicatorBadge : UserControl
{
	private static LyricsIndicatorStyle? _currentStyle;

	/// <summary>
	/// Raised when <see cref="LocalSave.ShowLyricsIndicators"/> changes so mounted badges update immediately.
	/// </summary>
	public static event Action<LyricsIndicatorStyle>? StyleChanged;

	/// <summary>
	/// Gets the active lyrics indicator display style (defaults to <see cref="LyricsIndicatorStyle.Full"/>).
	/// </summary>
	public static LyricsIndicatorStyle CurrentStyle
	{
		get
		{
			if (_currentStyle.HasValue)
				return _currentStyle.Value;

			var raw = ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.ShowLyricsIndicators)]?.ToString();
			LyricsIndicatorStyle style;
			if (Enum.TryParse<LyricsIndicatorStyle>(raw, ignoreCase: true, out var parsedStyle))
				style = parsedStyle;
			else if (bool.TryParse(raw, out bool legacyEnabled))
				style = legacyEnabled ? LyricsIndicatorStyle.Full : LyricsIndicatorStyle.Off;
			else
				style = LyricsIndicatorStyle.Full;

			_currentStyle = style;
			return style;
		}
	}

	/// <summary>
	/// Updates the cached indicator style and notifies all mounted badges.
	/// </summary>
	public static void SetStyle(LyricsIndicatorStyle style)
	{
		_currentStyle = style;
		StyleChanged?.Invoke(style);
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
		StyleChanged += OnStyleChanged;
		UpdateVisualState();
	}

	private void OnUnloaded(object sender, RoutedEventArgs e)
	{
		StyleChanged -= OnStyleChanged;
	}

	private void OnStyleChanged(LyricsIndicatorStyle _)
	{
		if (DispatcherQueue.HasThreadAccess)
			UpdateVisualState();
		else
			DispatcherQueue.TryEnqueue(UpdateVisualState);
	}

	private void UpdateVisualState()
	{
		var style = CurrentStyle;
		var kind = style == LyricsIndicatorStyle.Off ? PrimaryLyricsKind.None : LyricsKind;

		bool showFull = style == LyricsIndicatorStyle.Full;
		bool showCompact = style == LyricsIndicatorStyle.Compact;

		SyncedPill.Visibility = showFull && kind == PrimaryLyricsKind.Synced ? Visibility.Visible : Visibility.Collapsed;
		ExternalLrcPill.Visibility = showFull && kind == PrimaryLyricsKind.ExternalLrc ? Visibility.Visible : Visibility.Collapsed;
		UnsyncedPill.Visibility = showFull && kind == PrimaryLyricsKind.Unsynced ? Visibility.Visible : Visibility.Collapsed;

		SyncedCircle.Visibility = showCompact && kind == PrimaryLyricsKind.Synced ? Visibility.Visible : Visibility.Collapsed;
		ExternalLrcCircle.Visibility = showCompact && kind == PrimaryLyricsKind.ExternalLrc ? Visibility.Visible : Visibility.Collapsed;
		UnsyncedCircle.Visibility = showCompact && kind == PrimaryLyricsKind.Unsynced ? Visibility.Visible : Visibility.Collapsed;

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
