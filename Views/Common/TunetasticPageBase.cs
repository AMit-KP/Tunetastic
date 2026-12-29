using CommunityToolkit.WinUI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Shapes;

namespace Tunetastic.Views.Common;

/// <summary>
/// Common root for library and playlist pages. Owns the scanning-aware initialization flow,
/// the empty-library message rotation and shared named-control resolution.
/// </summary>
public abstract partial class TunetasticPageBase : Page
{
	/// <summary>
	/// Dispatcher queue of the UI thread this page was created on.
	/// </summary>
	protected readonly DispatcherQueue _dispatcherQueue = DispatcherQueue.GetForCurrentThread();

	private StackPanel? _goToSettingsPrompt;
	private StackPanel? _loadingProgressIndicator;
	private Rectangle? _progressFillRectangle;
	private TextBlock? _progressFillLabel;
	private StackPanel? _pageButtonsPanel;
	private ToggleButton? _multiSelectToggle;
	private Grid? _contentAreaGrid;
	private AlphabetScrubber? _scrubber;

	private T RequiredControl<T>(string name) where T : FrameworkElement =>
		(T)(FindName(name) ?? throw new InvalidOperationException($"Control '{name}' was not found on {GetType().Name}."));

	/// <summary>The "go to settings" prompt shown while the library is empty or scanning.</summary>
	protected StackPanel GoToSettingsPrompt => _goToSettingsPrompt ??= RequiredControl<StackPanel>("GoToSettings");

	/// <summary>The container hosting the scan progress animation.</summary>
	protected StackPanel LoadingProgressIndicator => _loadingProgressIndicator ??= RequiredControl<StackPanel>("LoadingProgress");

	/// <summary>The fill bar visualizing scan progress.</summary>
	protected Rectangle ProgressFillRectangle => _progressFillRectangle ??= RequiredControl<Rectangle>("ProgressFill");

	/// <summary>The percentage label of the scan progress animation.</summary>
	protected TextBlock ProgressFillLabel => _progressFillLabel ??= RequiredControl<TextBlock>("ProgressFillText");

	/// <summary>The action bar shown once the page has content to work with.</summary>
	protected StackPanel PageButtonsPanel => _pageButtonsPanel ??= RequiredControl<StackPanel>("PageButtons");

	/// <summary>The toggle switching the song/tile views between single and multi selection.</summary>
	protected ToggleButton MultiSelectToggle => _multiSelectToggle ??= RequiredControl<ToggleButton>("MultiSelectButton");

	/// <summary>The root content area used for layout measurements.</summary>
	protected Grid ContentAreaGrid => _contentAreaGrid ??= RequiredControl<Grid>("ContentGrid");

	/// <summary>The Android-style A–Z scrubber control. Only present on pages that show it.</summary>
	protected AlphabetScrubber Scrubber => _scrubber ??= RequiredControl<AlphabetScrubber>("AlphabetScrubber");

	/// <summary>
	/// Returns the uppercase first character of a value as its alphabet-section key ("A"–"Z"), or "#"
	/// for non-letter, empty or null values — safe against empty strings.
	/// </summary>
	protected static string FirstLetter(string? value)
	{
		var c = value?.Trim().FirstOrDefault() ?? '\0';
		return char.IsLetter(c) ? char.ToUpperInvariant(c).ToString() : "#";
	}

	// ── Scrubber scroll-highlight feed ───────────────────────────

	private readonly HashSet<string> _visibleLetterScratch = new();
	private readonly HashSet<string> _lastHighlightedLetters = new();
	private ListViewBase? _resolvedScrubberTarget;
	private bool _scrubberTargetValid;

	/// <summary>
	/// The list the scrubber's scroll highlights are computed from. The page bases override this to
	/// point at their active list (the current song view style, or the tile grid).
	/// </summary>
	protected virtual ListViewBase? ScrubberTarget => null;

	/// <summary>
	/// Maps a displayed item to its alphabet section letter ("A"–"Z" or "#"). The page bases override
	/// the default to key off their active sort field.
	/// </summary>
	/// <param name="item">The item whose section letter is needed.</param>
	protected virtual string LetterForItem(object item) => "#";

	/// <summary>
	/// Invalidates the cached scrubber target and highlight set. Call after the rail is rebuilt
	/// (<c>SetLetters</c>) or re-targeted at a different list (view-style switch), so the next scroll
	/// frame recomputes and re-publishes the highlights from scratch.
	/// </summary>
	protected void InvalidateScrubberHighlightFeed()
	{
		_scrubberTargetValid = false;
		_resolvedScrubberTarget = null;
		_lastHighlightedLetters.Clear();
	}

	/// <summary>
	/// Feeds the scrubber from list scrolling: highlights every letter that currently has items on
	/// screen. Only realized (on-screen) containers are inspected, so it stays cheap for any list
	/// length; the scratch buffer and change-detection keep the per-frame cost near zero.
	/// </summary>
	/// <param name="offset">The list's current vertical scroll offset.</param>
	/// <param name="viewport">The list's viewport height.</param>
	protected void OnScrubberScrollProgress(double offset, double viewport)
	{
		if (!_scrubberTargetValid)
		{
			_resolvedScrubberTarget = ScrubberTarget;
			_scrubberTargetValid = true;
		}

		var view = _resolvedScrubberTarget;
		_visibleLetterScratch.Clear();
		if (view != null && viewport > 0)
		{
			var panel = view.ItemsPanelRoot;
			if (panel != null)
			{
				foreach (var container in panel.Children)
				{
					if (container is not FrameworkElement element) continue;
					var slot = LayoutInformation.GetLayoutSlot(element);
					if (slot.Bottom <= offset || slot.Top >= offset + viewport) continue;

					var item = view.ItemFromContainer(element);
					if (item != null)
						_visibleLetterScratch.Add(LetterForItem(item));
				}
			}
		}

		if (_visibleLetterScratch.SetEquals(_lastHighlightedLetters))
			return;

		_lastHighlightedLetters.Clear();
		_lastHighlightedLetters.UnionWith(_visibleLetterScratch);
		Scrubber.SetHighlightedLetters(_visibleLetterScratch);
	}

	/// <summary>
	/// Runs the shared initialization flow: shows the settings prompt, lets the page collapse its content views,
	/// plays the scan progress animation while a library scan is running (recreating the page afterwards),
	/// otherwise hands over to <see cref="OnLibraryReadyAsync"/> once songs exist.
	/// </summary>
	/// <returns>A task representing the asynchronous initialization.</returns>
	protected async Task RunScanningAwareInit()
	{
		GoToSettingsPrompt.Visibility = Visibility.Visible;
		OnInitializingContent();
		PageButtonsPanel.Visibility = Visibility.Collapsed;

		if (LibraryScanner.IsScanning)
		{
			GoToSettingsPrompt.Visibility = Visibility.Collapsed;
			LoadingProgressIndicator.Opacity = 0;
			LoadingProgressIndicator.Visibility = Visibility.Visible;

			for (double i = 0; i <= 1; i += 0.05)
			{
				LoadingProgressIndicator.Opacity = i;
				await Task.Delay(1);
			}

			while (LibraryScanner.IsScanning)
			{
				ProgressFillRectangle.Width = LibraryScanner.ScanProgress * 4;
				ProgressFillLabel.Text = $"{LibraryScanner.ScanProgress.ToString()}%";
				await Task.Delay(1);
			}

			for (double i = 1; i >= 0; i -= 0.05)
			{
				LoadingProgressIndicator.Opacity = i;
				await Task.Delay(1);
			}
			LoadingProgressIndicator.Visibility = Visibility.Collapsed;
			await _dispatcherQueue.EnqueueAsync(() =>
			{
				this.Content = CreateFreshPage();
			});
			return;
		}

		if (await DatabaseHelper.Instance.GetSongsCount() > 0)
		{
			GoToSettingsPrompt.Visibility = Visibility.Collapsed;
			await OnLibraryReadyAsync();
		}
	}

	/// <summary>
	/// Re-runs this page's data load: re-queries the database, re-applies the saved sort/order/limit,
	/// repopulates the song list/tiles and rebuilds the A-Z navigation — without recreating the page
	/// or touching its chrome. Used after in-place data changes such as edited song metadata.
	/// </summary>
	/// <returns>A task representing the asynchronous refresh.</returns>
	public Task RefreshListAsync() => OnLibraryReadyAsync();

	/// <summary>Collapses this page's content views and performs other pre-initialization setup.</summary>
	protected abstract void OnInitializingContent();

	/// <summary>Creates a fresh instance of this page, used to reload content after a scan completes.</summary>
	protected abstract Page CreateFreshPage();

	/// <summary>Shows page controls and loads data after the library is confirmed non-empty.</summary>
	/// <returns>A task representing the asynchronous data load.</returns>
	protected abstract Task OnLibraryReadyAsync();

	/// <summary>Displays a random empty-library quip from <see cref="EmptyLibraryMessages"/> next to the settings prompt.</summary>
	protected void AddGoToSettingsMessage()
	{
		var messages = EmptyLibraryMessages;
		if (messages.Count == 0) return;

		var lines = LocalizationService.GetRandomEmptyLibraryQuote();
		if (string.IsNullOrEmpty(lines.Line1))
		{
			string message = messages[Random.Shared.Next(messages.Count)];
			var fallback = message.Split('\n');
			lines = (fallback[0], fallback.Length > 1 ? fallback[1] : string.Empty);
		}

		var textBlock = RequiredControl<TextBlock>("GoToSettingsTextBlock");
		textBlock.Inlines.Clear();
		textBlock.Inlines.Add(new Run
		{
			Text = lines.Line1,
			FontStyle = Windows.UI.Text.FontStyle.Italic
		});

		textBlock.Inlines.Add(new LineBreak());

		textBlock.Inlines.Add(new Run
		{
			Text = lines.Line2
		});
	}

	/// <summary>The witty empty-library messages shown by <see cref="AddGoToSettingsMessage"/>. Empty by default.</summary>
	protected virtual List<string> EmptyLibraryMessages { get; } = new();
}
