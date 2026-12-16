using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Tunetastic.Common.Controls;

/// <summary>
/// Custom theme-aware overlay scrollbar for <see cref="ListViewBase"/>, <see cref="ScrollView"/>, and
/// <see cref="ScrollViewer"/> targets. Stays subtly visible at rest when content overflows, widens and
/// brightens on hover or drag, and smoothly jumps to clicked track positions.
/// </summary>
public sealed partial class CustomScrollbar : UserControl
{
	private const double MinThumbHeight = 40.0;
	private const double RestScaleX = 0.65;         // ~9px of 14px thumb width
	private const double HoverScaleX = 0.9;         // ~12.6px
	private const double DragScaleX = 1.0;          // 14px
	private const double RestThumbOpacity = 0.44;
	private const double HoverThumbOpacity = 0.78;
	private const double DragThumbOpacity = 1.0;
	private const double HoverTrackOpacity = 0.12;
	private const double DragTrackOpacity = 0.18;
	private const double VisualEaseTau = 55.0;      // ms — smooth hover/drag/color transitions
	private const double DragThreshold = 2.0;       // px before a track-press becomes a drag

	private readonly DispatcherQueue _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
	private readonly SolidColorBrush _thumbBrush = new(Colors.White);
	private readonly SolidColorBrush _trackBrush = new(Colors.White);

	private Color _neutralColor = Colors.White;
	private Color _accentColor = Colors.White;

	private ListViewBase? _targetList;
	private ScrollViewer? _targetScrollViewer;
	private ScrollView? _targetScrollView;
	private ScrollViewer? _resolvedListScrollViewer;
	private FrameworkElement? _scrollViewerContent;
	private FrameworkElement? _scrollViewContent;

	private bool _ticking;
	private bool _containerRefreshScheduled;
	private long _lastTickTimestamp;

	private double _currentScaleX = RestScaleX;
	private double _currentThumbOpacity = RestThumbOpacity;
	private double _currentTrackOpacity;
	private double _currentAccentBlend;

	private double _thumbY;
	private double _thumbHeight = MinThumbHeight;
	private double _appliedThumbHeight = -1;

	private bool _hovered;
	private bool _pressed;
	private bool _dragMoved;
	private bool _pendingDragScroll;
	private double _pendingDragFraction;
	private double _pressY;
	private double _dragOffsetY;

	/// <summary>
	/// Initializes a new instance of the <see cref="CustomScrollbar"/> class.
	/// </summary>
	public CustomScrollbar()
	{
		InitializeComponent();
		HorizontalAlignment = HorizontalAlignment.Right;
		VerticalAlignment = VerticalAlignment.Stretch;

		Thumb.Background = _thumbBrush;
		Track.Background = _trackBrush;

		ApplyTheme();
		ActualThemeChanged += (_, _) => ApplyTheme();

		Root.PointerEntered += Root_PointerEntered;
		Root.PointerExited += Root_PointerExited;
		Root.PointerPressed += Root_PointerPressed;
		Root.PointerMoved += Root_PointerMoved;
		Root.PointerReleased += Root_PointerReleased;
		Root.PointerCanceled += Root_PointerReleased;
		Root.PointerCaptureLost += Root_PointerCaptureLost;
		Root.PointerWheelChanged += Root_PointerWheelChanged;
		Root.SizeChanged += (_, _) =>
		{
			RetryTargetResolution();
			UpdateThumbGeometry();
		};
		SizeChanged += (_, _) =>
		{
			RetryTargetResolution();
			UpdateThumbGeometry();
		};
		Loaded += (_, _) =>
		{
			ApplyTheme();
			RetryTargetResolution();
			UpdateThumbGeometry();
		};
		Unloaded += (_, _) => StopTickingAndResetPointer();
	}

	// ── Public API ────────────────────────────────────────────────

	/// <summary>
	/// A <see cref="ListViewBase"/> whose inner <see cref="ScrollViewer"/> this scrollbar drives.
	/// </summary>
	public ListViewBase? TargetList
	{
		get => _targetList;
		set
		{
			if (ReferenceEquals(_targetList, value)) return;
			DetachListTarget();
			_targetList = value;
			if (_targetList != null)
			{
				DetachDirectTargets();
				_targetList.SizeChanged += OnTargetLayoutChanged;
				_targetList.ContainerContentChanging += OnTargetContainerContentChanging;
				ResolveListScrollViewer();
			}
			UpdateThumbGeometry();
		}
	}

	/// <summary>
	/// A WinUI 3 <see cref="ScrollView"/> directly driven by this scrollbar.
	/// </summary>
	public ScrollView? TargetScrollView
	{
		get => _targetScrollView;
		set
		{
			if (ReferenceEquals(_targetScrollView, value)) return;
			DetachScrollViewTarget();
			_targetScrollView = value;
			if (_targetScrollView != null)
			{
				DetachListTarget();
				DetachScrollViewerTarget();
				_targetScrollView.ViewChanged += OnScrollViewViewChanged;
				_targetScrollView.ExtentChanged += OnScrollViewExtentChanged;
				_targetScrollView.SizeChanged += OnTargetLayoutChanged;
				AttachScrollViewContent(_targetScrollView.Content as FrameworkElement);
			}
			UpdateThumbGeometry();
		}
	}

	/// <summary>
	/// A <see cref="ScrollViewer"/> directly driven by this scrollbar.
	/// </summary>
	public ScrollViewer? TargetScrollViewer
	{
		get => _targetScrollViewer;
		set
		{
			if (ReferenceEquals(_targetScrollViewer, value)) return;
			DetachScrollViewerTarget();
			_targetScrollViewer = value;
			if (_targetScrollViewer != null)
			{
				DetachListTarget();
				DetachScrollViewTarget();
				_targetScrollViewer.ViewChanged += OnScrollViewerViewChanged;
				_targetScrollViewer.SizeChanged += OnTargetLayoutChanged;
				AttachScrollViewerContent(_targetScrollViewer.Content as FrameworkElement);
			}
			UpdateThumbGeometry();
		}
	}

	/// <summary>
	/// Hides the native scrollbar on <paramref name="viewer"/> and wraps it in a <see cref="Grid"/>
	/// overlaid with a <see cref="CustomScrollbar"/>.
	/// </summary>
	public static Grid Wrap(ScrollViewer viewer, Thickness? scrollbarMargin = null)
	{
		viewer.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
		if (viewer.Padding.Right < 22)
			viewer.Padding = new Thickness(viewer.Padding.Left, viewer.Padding.Top, 22, viewer.Padding.Bottom);

		var scrollbar = new CustomScrollbar
		{
			TargetScrollViewer = viewer,
			Margin = scrollbarMargin ?? new Thickness(0, 4, 2, 4)
		};

		var host = new Grid();
		host.Children.Add(viewer);
		host.Children.Add(scrollbar);
		return host;
	}

	// ── Target plumbing ───────────────────────────────────────────

	private ScrollViewer? ActiveScrollViewer => _resolvedListScrollViewer ?? _targetScrollViewer;

	private void DetachDirectTargets()
	{
		DetachScrollViewTarget();
		DetachScrollViewerTarget();
	}

	private void DetachListTarget()
	{
		if (_resolvedListScrollViewer != null)
		{
			_resolvedListScrollViewer.ViewChanged -= OnScrollViewerViewChanged;
			_resolvedListScrollViewer.SizeChanged -= OnTargetLayoutChanged;
			_resolvedListScrollViewer = null;
		}
		if (_targetList != null)
		{
			_targetList.SizeChanged -= OnTargetLayoutChanged;
			_targetList.ContainerContentChanging -= OnTargetContainerContentChanging;
			_targetList = null;
		}
	}

	private void DetachScrollViewTarget()
	{
		AttachScrollViewContent(null);
		if (_targetScrollView != null)
		{
			_targetScrollView.ViewChanged -= OnScrollViewViewChanged;
			_targetScrollView.ExtentChanged -= OnScrollViewExtentChanged;
			_targetScrollView.SizeChanged -= OnTargetLayoutChanged;
			_targetScrollView = null;
		}
	}

	private void DetachScrollViewerTarget()
	{
		AttachScrollViewerContent(null);
		if (_targetScrollViewer != null)
		{
			_targetScrollViewer.ViewChanged -= OnScrollViewerViewChanged;
			_targetScrollViewer.SizeChanged -= OnTargetLayoutChanged;
			_targetScrollViewer = null;
		}
	}

	private void AttachScrollViewerContent(FrameworkElement? content)
	{
		if (ReferenceEquals(_scrollViewerContent, content)) return;
		if (_scrollViewerContent != null)
			_scrollViewerContent.SizeChanged -= OnTargetLayoutChanged;
		_scrollViewerContent = content;
		if (_scrollViewerContent != null)
			_scrollViewerContent.SizeChanged += OnTargetLayoutChanged;
	}

	private void AttachScrollViewContent(FrameworkElement? content)
	{
		if (ReferenceEquals(_scrollViewContent, content)) return;
		if (_scrollViewContent != null)
			_scrollViewContent.SizeChanged -= OnTargetLayoutChanged;
		_scrollViewContent = content;
		if (_scrollViewContent != null)
			_scrollViewContent.SizeChanged += OnTargetLayoutChanged;
	}

	private void ResolveListScrollViewer()
		=> _dispatcherQueue.TryEnqueue(() =>
		{
			if (_targetList == null) return;
			var resolved = _targetList.FindDescendant<ScrollViewer>();
			if (resolved == null) return;

			if (!ReferenceEquals(_resolvedListScrollViewer, resolved))
			{
				if (_resolvedListScrollViewer != null)
				{
					_resolvedListScrollViewer.ViewChanged -= OnScrollViewerViewChanged;
					_resolvedListScrollViewer.SizeChanged -= OnTargetLayoutChanged;
				}
				_resolvedListScrollViewer = resolved;
				_resolvedListScrollViewer.ViewChanged += OnScrollViewerViewChanged;
				_resolvedListScrollViewer.SizeChanged += OnTargetLayoutChanged;
			}
			UpdateThumbGeometry();
		});

	private void RetryTargetResolution()
	{
		if (_targetList != null && _resolvedListScrollViewer == null)
			ResolveListScrollViewer();
	}

	private void OnTargetLayoutChanged(object? sender, SizeChangedEventArgs e)
	{
		if (_targetScrollViewer != null)
			AttachScrollViewerContent(_targetScrollViewer.Content as FrameworkElement);
		if (_targetScrollView != null)
			AttachScrollViewContent(_targetScrollView.Content as FrameworkElement);
		UpdateThumbGeometry();
	}

	private void OnTargetContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
	{
		if (_containerRefreshScheduled) return;
		_containerRefreshScheduled = true;
		_dispatcherQueue.TryEnqueue(() =>
		{
			_containerRefreshScheduled = false;
			UpdateThumbGeometry();
		});
	}

	private void OnScrollViewerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
		=> UpdateThumbGeometry();

	private void OnScrollViewViewChanged(ScrollView sender, object args)
		=> UpdateThumbGeometry();

	private void OnScrollViewExtentChanged(ScrollView sender, object args)
		=> UpdateThumbGeometry();

	private bool TryGetMetrics(out double viewport, out double scrollable, out double offset)
	{
		if (_targetScrollView != null)
		{
			viewport = _targetScrollView.ViewportHeight;
			scrollable = _targetScrollView.ScrollableHeight;
			offset = _targetScrollView.VerticalOffset;
			return true;
		}

		if (ActiveScrollViewer is { } viewer)
		{
			viewport = viewer.ViewportHeight;
			scrollable = viewer.ScrollableHeight;
			offset = viewer.VerticalOffset;
			return true;
		}

		viewport = 0;
		scrollable = 0;
		offset = 0;
		return false;
	}

	private void ScrollToOffset(double offset, bool animate)
	{
		if (_targetScrollView != null)
		{
			var clamped = Math.Clamp(offset, 0, Math.Max(0, _targetScrollView.ScrollableHeight));
			_targetScrollView.ScrollTo(
				_targetScrollView.HorizontalOffset,
				clamped,
				new ScrollingScrollOptions(animate ? ScrollingAnimationMode.Enabled : ScrollingAnimationMode.Disabled));
			return;
		}

		if (ActiveScrollViewer is { } viewer)
		{
			var clamped = Math.Clamp(offset, 0, Math.Max(0, viewer.ScrollableHeight));
			viewer.ChangeView(null, clamped, null, disableAnimation: !animate);
		}
	}

	// ── Geometry & layout ─────────────────────────────────────────

	private void UpdateThumbGeometry()
	{
		if (!TryGetMetrics(out var viewport, out var scrollable, out var offset) || viewport <= 0 || scrollable <= 0.5)
		{
			Root.Visibility = Visibility.Collapsed;
			_pressed = false;
			_dragMoved = false;
			_pendingDragScroll = false;
			_hovered = false;
			return;
		}

		Root.Visibility = Visibility.Visible;

		var trackHeight = Root.ActualHeight > 0 ? Root.ActualHeight : ActualHeight;
		if (trackHeight <= 0) return;

		var contentHeight = viewport + scrollable;
		_thumbHeight = Math.Clamp(viewport / contentHeight * trackHeight, MinThumbHeight, trackHeight);
		if (Math.Abs(_thumbHeight - _appliedThumbHeight) > 0.25)
		{
			_appliedThumbHeight = _thumbHeight;
			Thumb.Height = _thumbHeight;
		}

		// While actively dragging, PointerMoved positions ThumbTransform directly for zero visual lag.
		if (_pressed && _dragMoved) return;

		var maxThumbY = Math.Max(0, trackHeight - _thumbHeight);
		_thumbY = maxThumbY > 0 ? Math.Clamp(offset / scrollable, 0, 1) * maxThumbY : 0;
		ThumbTransform.Y = _thumbY;
	}

	// ── Pointer interaction ───────────────────────────────────────

	private void Root_PointerEntered(object sender, PointerRoutedEventArgs e)
	{
		_hovered = true;
		EnsureTicking();
	}

	private void Root_PointerExited(object sender, PointerRoutedEventArgs e)
	{
		_hovered = false;
		if (!_pressed)
			EnsureTicking();
	}

	private void Root_PointerPressed(object sender, PointerRoutedEventArgs e)
	{
		if (!TryGetMetrics(out _, out var scrollable, out _) || scrollable <= 0.5) return;

		var y = e.GetCurrentPoint(Root).Position.Y;
		var trackHeight = Math.Max(1, Root.ActualHeight);
		var maxThumbY = Math.Max(1, trackHeight - _thumbHeight);

		_pressed = true;
		_dragMoved = false;
		_pendingDragScroll = false;
		_pressY = y;
		Root.CapturePointer(e.Pointer);

		if (y >= _thumbY && y <= _thumbY + _thumbHeight)
		{
			// Grabbed directly on the thumb: preserve relative grab point.
			_dragOffsetY = y - _thumbY;
		}
		else
		{
			// Clicked empty track: smooth-jump so the thumb centers at the click point.
			var targetThumbY = Math.Clamp(y - _thumbHeight / 2.0, 0, maxThumbY);
			_dragOffsetY = _thumbHeight / 2.0;
			ScrollToOffset((targetThumbY / maxThumbY) * scrollable, animate: true);
		}

		EnsureTicking();
		e.Handled = true;
	}

	private void Root_PointerMoved(object sender, PointerRoutedEventArgs e)
	{
		if (!_pressed) return;
		if (!TryGetMetrics(out _, out var scrollable, out _) || scrollable <= 0.5) return;

		var y = e.GetCurrentPoint(Root).Position.Y;
		if (!_dragMoved && Math.Abs(y - _pressY) > DragThreshold)
			_dragMoved = true;

		if (_dragMoved)
		{
			var trackHeight = Math.Max(1, Root.ActualHeight);
			var maxThumbY = Math.Max(1, trackHeight - _thumbHeight);
			var targetThumbY = Math.Clamp(y - _dragOffsetY, 0, maxThumbY);

			// Move the thumb immediately with the cursor and coalesce the scroll call per rendered frame.
			_thumbY = targetThumbY;
			ThumbTransform.Y = _thumbY;
			_pendingDragFraction = targetThumbY / maxThumbY;
			_pendingDragScroll = true;
			EnsureTicking();
		}

		e.Handled = true;
	}

	private void Root_PointerReleased(object sender, PointerRoutedEventArgs e)
	{
		if (!_pressed) return;
		if (_pendingDragScroll && TryGetMetrics(out _, out var scrollable, out _) && scrollable > 0.5)
		{
			_pendingDragScroll = false;
			ScrollToOffset(_pendingDragFraction * scrollable, animate: false);
		}
		_pressed = false;
		_dragMoved = false;
		Root.ReleasePointerCapture(e.Pointer);
		UpdateThumbGeometry();
		EnsureTicking();
		e.Handled = true;
	}

	private void Root_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
	{
		if (!_pressed) return;
		_pressed = false;
		_dragMoved = false;
		_pendingDragScroll = false;
		UpdateThumbGeometry();
		EnsureTicking();
	}

	private void Root_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
	{
		if (!TryGetMetrics(out var viewport, out var scrollable, out var offset) || scrollable <= 0.5) return;

		var delta = e.GetCurrentPoint(Root).Properties.MouseWheelDelta;
		if (delta == 0) return;

		var step = Math.Max(48.0, viewport * 0.18);
		ScrollToOffset(offset - (delta / 120.0) * step, animate: true);
		e.Handled = true;
	}

	// ── Visual easing loop ────────────────────────────────────────

	private void EnsureTicking()
	{
		if (_ticking) return;
		_ticking = true;
		_lastTickTimestamp = Stopwatch.GetTimestamp();
		CompositionTarget.Rendering += OnRenderingTick;
	}

	private void OnRenderingTick(object? sender, object e)
	{
		var now = Stopwatch.GetTimestamp();
		var deltaMs = Math.Min(100.0, (now - _lastTickTimestamp) * 1000.0 / Stopwatch.Frequency);
		_lastTickTimestamp = now;

		if (_pendingDragScroll && TryGetMetrics(out _, out var scrollable, out _) && scrollable > 0.5)
		{
			_pendingDragScroll = false;
			ScrollToOffset(_pendingDragFraction * scrollable, animate: false);
		}

		if (Tick(deltaMs)) return;
		_ticking = false;
		CompositionTarget.Rendering -= OnRenderingTick;
	}

	private bool Tick(double deltaMs)
	{
		var targetScaleX = _pressed ? DragScaleX : _hovered ? HoverScaleX : RestScaleX;
		var targetThumbOpacity = _pressed ? DragThumbOpacity : _hovered ? HoverThumbOpacity : RestThumbOpacity;
		var targetTrackOpacity = _pressed ? DragTrackOpacity : _hovered ? HoverTrackOpacity : 0.0;
		var targetAccentBlend = _pressed ? 1.0 : 0.0;

		var move = 1 - Math.Exp(-deltaMs / VisualEaseTau);
		_currentScaleX += (targetScaleX - _currentScaleX) * move;
		_currentThumbOpacity += (targetThumbOpacity - _currentThumbOpacity) * move;
		_currentTrackOpacity += (targetTrackOpacity - _currentTrackOpacity) * move;
		_currentAccentBlend += (targetAccentBlend - _currentAccentBlend) * move;

		var active =
			_pendingDragScroll ||
			Math.Abs(targetScaleX - _currentScaleX) > 0.003 ||
			Math.Abs(targetThumbOpacity - _currentThumbOpacity) > 0.005 ||
			Math.Abs(targetTrackOpacity - _currentTrackOpacity) > 0.005 ||
			Math.Abs(targetAccentBlend - _currentAccentBlend) > 0.005;

		if (!active)
		{
			_currentScaleX = targetScaleX;
			_currentThumbOpacity = targetThumbOpacity;
			_currentTrackOpacity = targetTrackOpacity;
			_currentAccentBlend = targetAccentBlend;
		}

		ThumbScale.ScaleX = _currentScaleX;
		Thumb.Opacity = _currentThumbOpacity;
		Track.Opacity = _currentTrackOpacity;
		_thumbBrush.Color = LerpColor(_neutralColor, _accentColor, _currentAccentBlend);

		return active;
	}

	private void StopTickingAndResetPointer()
	{
		if (_ticking)
		{
			_ticking = false;
			CompositionTarget.Rendering -= OnRenderingTick;
		}
		_pressed = false;
		_dragMoved = false;
		_pendingDragScroll = false;
		_hovered = false;
	}

	// ── Theming ───────────────────────────────────────────────────

	private void ApplyTheme()
	{
		var dark = ActualTheme == ElementTheme.Dark;
		_neutralColor = dark ? Colors.White : Colors.Black;
		_trackBrush.Color = _neutralColor;

		if (Application.Current?.Resources != null &&
			Application.Current.Resources.TryGetValue("SystemAccentColor", out var accentObj) &&
			accentObj is Color accentColor)
		{
			_accentColor = accentColor;
		}
		else
		{
			_accentColor = _neutralColor;
		}

		_thumbBrush.Color = LerpColor(_neutralColor, _accentColor, _currentAccentBlend);
	}

	private static Color LerpColor(Color from, Color to, double t)
	{
		var clamped = Math.Clamp(t, 0, 1);
		return Color.FromArgb(
			(byte)Math.Round(from.A + (to.A - from.A) * clamped),
			(byte)Math.Round(from.R + (to.R - from.R) * clamped),
			(byte)Math.Round(from.G + (to.G - from.G) * clamped),
			(byte)Math.Round(from.B + (to.B - from.B) * clamped));
	}
}
