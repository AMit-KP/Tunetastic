using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using TagLib;
using Tunetastic.Common.Services.SettingsBackup;
using Tunetastic.Views.Common;
using Tunetastic.Views.LibraryViews;
using Tunetastic.Views.PlaylistViews;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Services.Store;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;
using File = System.IO.File;
using TextBox = Microsoft.UI.Xaml.Controls.TextBox;

namespace Tunetastic.Views;

/// <summary>
/// Represents the primary page of the application.
/// This page acts as the main navigation hub and entry point for user interaction.
/// </summary>
public sealed partial class MainPage : Page
{
	[GeneratedRegex(@"^Tunetastic\.Views\.PlaylistViews\.\S+CustomPlaylist$")]
	private static partial Regex CustomPlaylistTagRegex();

	[GeneratedRegex(@"\s+")]
	private static partial Regex WhitespaceRegex();

	[GeneratedRegex(@"\\b|\\s\+")]
	private static partial Regex EscapedWordOrSpaceRegex();
	public static MainPage? _instance;
	private bool _isUpdatingSlider = false;
	private bool _pausedByMute = false;
	private bool _pausedByVolume0 = false;
	private Song? _songData = null;
	private string? _frontCoverArtPath = null;
	private bool _hasOriginalCover = false;
	private SleepTimerInputMode _sleepTimerInputMode = SleepTimerInputMode.Timer;
	private bool _isUpdatingSleepTimerToggles = false;
	private ColumnDefinition? _titleBarRightPaddingColumn;
	private FrameworkElement? _titleBarContentPresenterGrid;
	private ContentPresenter? _titleBarContentPresenter;
	private FrameworkElement? _titleBarBackButton;
	private FrameworkElement? _titleBarPaneToggleButton;
	private AppWindow? _appWindow;
	private XamlRoot? _hookedXamlRoot;
	private RectInt32[] _lastPassthroughRects = [];
	private bool _isTitleBarUpdateQueued;

	private List<string> ArtistSuggestions { get; } = new();
	private List<ArtistSplitRule> ArtistSplitRules { get; } = new();
	private List<string> AlbumSuggestions { get; } = new();
	private List<string> GenreSuggestions { get; } = new();

	public record AddPlaylistDialogResult(AddPlaylistResult Result, string? Name = null);
	private TaskCompletionSource<AddPlaylistDialogResult>? _addPlaylistTcs;

	/// <summary>
	/// Event triggered when the main player page's visibility state changes.
	/// </summary>
	/// <remarks>
	/// This event allows subscribers to be notified whenever the user navigates to or away from
	/// the main player page, enabling components to adjust their behavior based on the navigation state.
	/// The event passes a boolean value indicating the new state: true if the main player page is opened, false otherwise.
	/// </remarks>
	public event EventHandler<bool>? MainPlayerPageOpened;

	private bool _isMainPlayerPageOpened = false;
	private bool _isDismissingTranslationNavItem = false;
	private bool _isCommunityTranslationInitialized = false;

	/// <summary>
	/// Indicates whether the main player page is currently opened.
	/// </summary>
	/// <value>
	/// A boolean value representing the visibility state of the main player page.
	/// Returns true if the main player page is currently active and visible, otherwise false.
	/// </value>
	/// <remarks>
	/// This property is used to track and respond to the navigation state of the application, particularly
	/// whether the user has navigated to the main player page. When the state changes, the
	/// <see cref="MainPlayerPageOpened"/> event is triggered, enabling observers to respond to page changes.
	/// </remarks>
	public bool IsMainPlayerPageOpened
	{
		get => _isMainPlayerPageOpened;
		set
		{
			if (_isMainPlayerPageOpened != value)
			{
				_isMainPlayerPageOpened = value;
				MainPlayerPageOpened?.Invoke(this, _isMainPlayerPageOpened);
			}
		}
	}

	/// <summary>
	/// Initializes a new instance of the MainPage class.
	/// </summary>
	/// <remarks>
	/// This constructor initializes the MainPage, configures the title bar, sets up navigation services, and handles page-specific configurations.
	/// It ensures integration with the application's window and navigation system, such as setting the title bar and initializing the music controls area.
	/// </remarks>
	public MainPage()
	{
		this.InitializeComponent();
		_instance = this;
		App.MainWindow.ExtendsContentIntoTitleBar = true;
		App.MainWindow.SetTitleBar(AppTitleBar);
		var mainWin = App.MainWindow as MainWindow;

		if (mainWin?.CurrentAppWindow != null)
		{
			mainWin.CurrentAppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
		}

		AppIcon.Source = new BitmapImage(new Uri(this.ActualTheme == ElementTheme.Dark ? "ms-appx:///Assets/Store/Logo_Dark.png" : "ms-appx:///Assets/Store/Logo_Light.png"));

		var navService = App.GetService<IJsonNavigationService>() as JsonNavigationService;
		navService?.Initialize(NavView, NavFrame, NavigationPageMappings.PageDictionary)
				   .ConfigureDefaultPage(typeof(MainPlayerPage))
				   .ConfigureSettingsPage(typeof(SettingsPage))
				   .ConfigureJsonFile("Assets/NavViewMenu/AppData.json")
				   .ConfigureTitleBar(AppTitleBar);
		MusicControlsArea.Navigate(typeof(MusicControl));
		NavFrame.Navigated += NavFrame_Navigated;

		InitializeCommunityTranslationNavItem();

		InitializeVolumeSliderAndService();

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		NavView.IsPaneOpen = bool.TryParse(localSettings.Values[nameof(LocalSave.NavPaneIsOpen)]?.ToString(), out bool isPaneOpen) && isPaneOpen;
		VersionInfo.Visibility = bool.Parse(localSettings.Values[nameof(LocalSave.ShowVersionInfoWithTitle)]?.ToString() ?? "true") ? Visibility.Visible : Visibility.Collapsed;
		SleepTimerButton.Visibility = bool.Parse(localSettings.Values[nameof(LocalSave.ShowSleepTimerOnTitleBar)]?.ToString() ?? "true") ? Visibility.Visible : Visibility.Collapsed;
		InitializeSleepTimer();

		WhatsNewService.ShowIfEligible();

		if (bool.Parse(localSettings.Values[nameof(LocalSave.CheckForUpdatesAtStatup)]?.ToString() ?? "true"))
			CheckForUpdate();

		if (!bool.Parse(localSettings.Values[nameof(LocalSave.GivenStoreRating)]?.ToString() ?? "false"))
			StoreRating();
	}

	/// <summary>
	/// Determines whether the search box in the main page is currently focused.
	/// </summary>
	/// <value>
	/// A boolean value indicating the focus state of the search box.
	/// Returns true if the currently focused element in the main page is a <see cref="Microsoft.UI.Xaml.Controls.TextBox"/>, otherwise false.
	/// </value>
	/// <remarks>
	/// This property is used to identify whether the search box is actively focused, allowing conditional logic based on user interaction
	/// with the search box. For instance, it is utilized to block specific key events, such as spacebar, when the search box is in focus.
	/// </remarks>
	public bool searchBoxFocused
	{
		get
		{
			return Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is TextBox;
		}
	}

	/// <summary>
	/// Handles the click event for the theme toggle button.
	/// </summary>
	/// <remarks>
	/// This method changes the application's theme dynamically without saving the selected theme preference.
	/// It interacts with the ThemeService to apply the theme change to the main application window.
	/// </remarks>
	/// <param name="sender">The source of the event, typically the ThemeButton.</param>
	/// <param name="e">The event data associated with the button click.</param>
	private async void ThemeButton_Click(object sender, RoutedEventArgs e)
	{
		await App.Current.ThemeService.SetElementThemeWithoutSaveAsync();
	}

	/// <summary>
	/// Handles changes in the text input of the AutoSuggestBox and updates its item source with relevant suggestions.
	/// </summary>
	/// <param name="sender">The AutoSuggestBox control that triggered the event.</param>
	/// <param name="args">Provides data about the TextChanged event, including the reason for the text change.</param>
	private async void OnTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
	{
		if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
			sender.ItemsSource = await GetSuggestions(sender.Text);
	}

	/// <summary>
	/// Handles the query submitted event from the AutoSuggestBox control.
	/// This method is triggered when the user finalizes their query, either by pressing enter or selecting a suggested item.
	/// </summary>
	/// <param name="sender">The source AutoSuggestBox control that triggered the event.</param>
	/// <param name="args">The event data containing the user's query text and details about the submitted query.</param>
	private async void OnQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
	{
		if (args.ChosenSuggestion is KeyValuePair<SearchItemType, string> keyValuePair)
		{
			HandleItemSelected(keyValuePair);
			sender.Text = keyValuePair.Value;
		}
		else
			sender.ItemsSource = await GetSuggestions(args.QueryText);
	}

	/// <summary>
	/// Handles the event when a suggestion is selected from the AutoSuggestBox.
	/// </summary>
	/// <param name="sender">The AutoSuggestBox control triggering the event.</param>
	/// <param name="args">Contains details about the selected suggestion, including its type and value.</param>
	/// <remarks>
	/// This method determines the type of the selected suggestion (e.g., title, artist, or album) and navigates
	/// the application to the corresponding detail page. After navigation, the search box's text is updated
	/// or cleared to maintain the search functionality's state.
	/// </remarks>
	private void SearchBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
	{
		var downState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Down);
		var upState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Up);

		bool arrowKeyHeld = downState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)
						  || upState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

		if (arrowKeyHeld)
			return;

		if (args.SelectedItem is KeyValuePair<SearchItemType, string> keyValuePair)
		{
			HandleItemSelected(keyValuePair);
			sender.Text = keyValuePair.Value;
		}
		else
			sender.Text = String.Empty;
	}

	/// <summary>
	/// Retrieves a list of search suggestions based on the provided search text.
	/// </summary>
	/// <param name="searchText">The text input used to generate search suggestions.</param>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result contains
	/// a list of key-value pairs where the key is the type of the search item and the value is its corresponding name or details.
	/// </returns>
	private static async Task<List<KeyValuePair<SearchItemType, string>>> GetSuggestions(string searchText)
	{
		var SuggestionList = new List<KeyValuePair<SearchItemType, string>>();

		var result = await DatabaseHelper.Instance.Search(searchText, limitPerCategory: 5);
		foreach (var item in result.Items)
		{
			switch (item.Type)
			{
				case SearchItemType.Title:
					SuggestionList.Add(new(SearchItemType.Title, item.Title!.Title + "\n" + item.Title.Artists));
					break;

				case SearchItemType.Artist:
					SuggestionList.Add(new(SearchItemType.Artist, item.Artist!));
					break;

				case SearchItemType.Album:
					SuggestionList.Add(new(SearchItemType.Album, item.Album!.Album));
					break;
			}
		}

		return SuggestionList;
	}

	private void HandleItemSelected(KeyValuePair<SearchItemType, string> keyValuePair)
	{
		switch (keyValuePair.Key)
		{
			case SearchItemType.Title:
				App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.LibraryViews.AllSongsViewPage");
				App.Current.NavService.NavigateTo("Tunetastic.Views.LibraryViews.AllSongsViewPage", keyValuePair.Value);
				break;

			case SearchItemType.Artist:
				App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.LibraryViews.ArtistsViewPage");
				App.Current.NavService.NavigateTo(typeof(ArtistDetailPage), keyValuePair.Value == "Unknown" ? "Unknown Artist" : keyValuePair.Value, false);
				break;

			case SearchItemType.Album:
				App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.LibraryViews.AlbumsViewPage");
				App.Current.NavService.NavigateTo(typeof(AlbumDetailPage), keyValuePair.Value == "Unknown" ? "Unknown Album" : keyValuePair.Value, false);
				break;
		}
	}

	private void SearchBox_GotFocus(object sender, RoutedEventArgs e)
	{
		SearchTeachingTipContent.Inlines.Clear();

		SearchTeachingTipContent.Inlines.Add(new Run { Text = "• Use " });
		SearchTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "+" });
		SearchTeachingTipContent.Inlines.Add(new Run { Text = " to combine terms — match results across title, artist, album, genre, and year together" });
		SearchTeachingTipContent.Inlines.Add(new LineBreak());

		SearchTeachingTipContent.Inlines.Add(new Run { Text = "• Use " });
		SearchTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = ";" });
		SearchTeachingTipContent.Inlines.Add(new Run { Text = " to search for either term — results matching any one of them" });

		SearchTeachingTip.IsOpen = true;
	}

	private void SearchBox_LostFocus(object sender, RoutedEventArgs e)
	{
		SearchTeachingTip.IsOpen = false;
	}

	private static readonly System.Reflection.FieldInfo? NavServiceLastParamField =
		typeof(JsonNavigationService).GetField("_lastParameterUsed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

	private static readonly System.Reflection.FieldInfo? NavServiceSuppressSelectionNavField =
		typeof(JsonNavigationService).GetField("_suppressSelectionNavigation", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

	/// <summary>
	/// Handles the Navigated event of the navigation frame to keep the NavigationView selected item in sync,
	/// particularly after backward navigation across custom playlists or library views.
	/// </summary>
	private void NavFrame_Navigated(object sender, NavigationEventArgs e)
	{
		if (e.NavigationMode == NavigationMode.Back)
		{
			if (App.Current.NavService is JsonNavigationService navService)
			{
				NavServiceLastParamField?.SetValue(navService, e.Parameter);
			}

			if (e.SourcePageType == typeof(PlayListTemplate) && e.Parameter is string playlistTitle)
			{
				var playlistsGroup = App.Current.NavService?.MenuItems?[2] as NavigationViewItem;
				var matchingItem = playlistsGroup?.MenuItems.OfType<NavigationViewItem>()
					.FirstOrDefault(item => (item.DataContext as DataGroup)?.Title == playlistTitle);
				if (matchingItem != null && !ReferenceEquals(NavView.SelectedItem, matchingItem))
				{
					if (App.Current.NavService is JsonNavigationService nav)
					{
						NavServiceSuppressSelectionNavField?.SetValue(nav, true);
						try
						{
							NavView.SelectedItem = matchingItem;
						}
						finally
						{
							NavServiceSuppressSelectionNavField?.SetValue(nav, false);
						}
					}
					else
					{
						NavView.SelectedItem = matchingItem;
					}
				}
			}
			else if (e.SourcePageType != null && e.SourcePageType != typeof(PlayListTemplate))
			{
				string? targetUniqueId = e.SourcePageType switch
				{
					Type t when t == typeof(Tunetastic.Views.LibraryViews.FolderDetailPage) => "Tunetastic.Views.LibraryViews.FoldersViewPage",
					Type t when t == typeof(Tunetastic.Views.LibraryViews.ArtistDetailPage) => "Tunetastic.Views.LibraryViews.ArtistsViewPage",
					Type t when t == typeof(Tunetastic.Views.LibraryViews.AlbumDetailPage) => "Tunetastic.Views.LibraryViews.AlbumsViewPage",
					Type t when t == typeof(Tunetastic.Views.LibraryViews.GenreDetailPage) => "Tunetastic.Views.LibraryViews.GenresViewPage",
					Type t when t == typeof(Tunetastic.Views.LibraryViews.YearDetailPage) => "Tunetastic.Views.LibraryViews.YearsViewPage",
					_ => e.SourcePageType.FullName
				};

				if (!string.IsNullOrEmpty(targetUniqueId) && App.Current.NavService is JsonNavigationService nav)
				{
					NavServiceSuppressSelectionNavField?.SetValue(nav, true);
					try
					{
						nav.EnsureNavigationSelection(targetUniqueId);
					}
					finally
					{
						NavServiceSuppressSelectionNavField?.SetValue(nav, false);
					}
				}
			}
		}

		ScheduleTitleBarUpdate();
	}

	private void NavView_PaneOpened(NavigationView sender, object args)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.NavPaneIsOpen)] = true;
	}

	private void NavView_PaneClosed(NavigationView sender, object args)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.NavPaneIsOpen)] = false;
	}

	/// <summary>
	/// Handles the selection changed event of the NavigationView component.
	/// </summary>
	/// <param name="sender">The NavigationView that raised the event.</param>
	/// <param name="args">The event data containing details about the selection change, such as the selected item.</param>
	/// <remarks>
	/// This method determines the tag of the selected NavigationViewItem and updates the state of the IsMainPlayerPageOpened property accordingly.
	/// It ensures that the application correctly tracks whether the MainPlayerPage is opened based on the selection.
	/// </remarks>
	private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
	{
		if (args.SelectedItem is NavigationViewItem selectedItem)
		{
			string? selectedTag = selectedItem.Tag?.ToString();
			if (selectedTag == "CommunityTranslation" || (selectedItem.DataContext as DataItem)?.UniqueId == "CommunityTranslation")
			{
				selectedItem.IsSelected = false;
				return;
			}
			IsMainPlayerPageOpened = (selectedTag == "Library") || (selectedTag == "Playlists") || (selectedTag == "AddNewPlaylist") ? IsMainPlayerPageOpened : selectedTag == "Tunetastic.Views.MainPlayerPage";
		}
		if (args.SelectedItemContainer is NavigationViewItem navigationViewItem &&
			navigationViewItem.Tag?.ToString() is string tag &&
			CustomPlaylistTagRegex().IsMatch(tag))
		{
			if (navigationViewItem.DataContext is DataGroup dataGroup)
			{
				if (NavFrame.Content is PlayListTemplate currentTemplate && currentTemplate.PlaylistName == dataGroup.Title)
				{
					return;
				}
				App.Current.NavService.NavigateTo(typeof(PlayListTemplate), dataGroup.Title);
			}
		}
	}

	/// <summary>
	/// Handles the ItemInvoked event triggered by the NavigationView.
	/// </summary>
	/// <remarks>
	/// This method is invoked when an item in the NavigationView is selected by the user.
	/// It checks the invoked item's text and performs an action if it matches a specific condition,
	/// such as showing a dialog for adding a new playlist.
	/// </remarks>
	/// <param name="sender">The NavigationView control that raised the event.</param>
	/// <param name="args">Event arguments containing details of the invoked item.</param>
	private async void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
	{
		if (args.InvokedItem is string itemText && itemText == "Help Translate"
			|| (args.InvokedItemContainer as NavigationViewItem)?.Tag?.ToString() == "CommunityTranslation"
			|| ((args.InvokedItemContainer as NavigationViewItem)?.Tag as DataItem)?.UniqueId == "CommunityTranslation")
		{
			if (args.InvokedItemContainer is NavigationViewItem nvi)
			{
				nvi.SelectsOnInvoked = false;
				nvi.IsSelected = false;
			}
			if (_isDismissingTranslationNavItem)
			{
				_isDismissingTranslationNavItem = false;
				return;
			}
			await Windows.System.Launcher.LaunchUriAsync(new Uri("https://amit-kp.github.io/Tunetastic/"));
			return;
		}

		if (args.InvokedItem is string text && text == "Add New Playlist")
		{
			await ShowAddPlaylistDialog();
		}
	}

	private List<string>? playLists;

	/// <summary>
	/// Displays the custom Add Playlist overlay dialog.
	/// </summary>
	/// <remarks>
	/// The overlay is a custom in-window dialog instead of a ContentDialog so that its drop zone can receive
	/// file drops — modal popups in WinUI 3 are hosted in separate input islands that never receive shell
	/// drag-and-drop. This method makes the overlay visible and configures its properties, including the
	/// theme, primary button's state, and the drop zone visuals. It resets the input field and retrieves
	/// the existing playlist names from persistent storage.
	/// </remarks>
	public async Task<AddPlaylistDialogResult> ShowAddPlaylistDialog(bool songsToAddAfterCreate = false)
	{
		if (_addPlaylistTcs is { Task.IsCompleted: false })
			return await _addPlaylistTcs.Task;

		_addPlaylistTcs = new TaskCompletionSource<AddPlaylistDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);

		AddPlaylistOverlay.Visibility = Visibility.Visible;
		AddPlaylistOverlay.RequestedTheme = App.Current.ThemeService.ElementTheme;
		PlaylistNameBox.Text = string.Empty;
		ErrorMessage.Text = "";
		AddPlaylistCreateButton.Content = "Create";
		AddPlaylistCreateButton.IsEnabled = false;
		var desc = new TextBlock();
		desc.Inlines.Add(new Run() { Text = "You can also select an existing playlist file." });
		desc.Inlines.Add(new LineBreak());
		desc.Inlines.Add(new Run() { Text = "Supported formats: M3U, M3U8, PLS, WPL, ZPL" });
		AddPlaylistDialogDescription.Text = desc.Text;
		ResetDropZoneVisual();
		playLists = await DatabaseHelper.Instance.GetAllPlaylistNames();

		AddPlaylistSongsNote.Visibility = songsToAddAfterCreate ? Visibility.Visible : Visibility.Collapsed;

		MainWindow._instance.WindowResizePermission(false);
		PlaylistNameBox.Focus(FocusState.Programmatic);

		return await _addPlaylistTcs.Task;
	}

	/// <summary>
	/// Handles the click event of the Create button in the Add Playlist overlay.
	/// </summary>
	/// <param name="sender">The source of the event, the Create button.</param>
	/// <param name="e">The event data associated with the button click.</param>
	/// <remarks>
	/// Validates and creates the new playlist. When a playlist file was imported into the overlay, the
	/// songs found in it are added to the newly created playlist as well.
	/// </remarks>
	private async void AddPlaylistCreateButton_Click(object sender, RoutedEventArgs e)
	{
		var outcome = AddPlaylistResult.Cancelled;
		var name = PlaylistNameBox.Text.Trim();   // capture before closing/clearing

		if (CreateNewPlaylist(name))
		{
			await DatabaseHelper.Instance.CreatePlaylist(name);
			GlobalNotification.Success($"{name} Playlist created.", subTitle: "Playlists", duration: TimeSpan.FromSeconds(4));
			outcome = AddPlaylistResult.Created;
		}

		if (AddPlaylistCreateButton.Content.ToString() == "Add Playlist" && PlaylistFileSongs.Count > 0)
		{
			await DatabaseHelper.Instance.AddSongsToPlaylist(name, PlaylistFileSongs);
			GlobalNotification.Success($"{name} Playlist added with {PlaylistFileSongs.Count} {(PlaylistFileSongs.Count > 1 ? "songs/tracks" : "song/track")}.");
			outcome = AddPlaylistResult.Created;
		}

		CloseAddPlaylistOverlay(new AddPlaylistDialogResult(
			outcome,
			outcome == AddPlaylistResult.Cancelled ? null : name));
	}

	/// <summary>
	/// Handles the click event of the Cancel button in the Add Playlist overlay.
	/// </summary>
	/// <param name="sender">The source of the event, the Cancel button.</param>
	/// <param name="e">The event data associated with the button click.</param>
	private void AddPlaylistCancelButton_Click(object sender, RoutedEventArgs e)
	{
		CloseAddPlaylistOverlay(new AddPlaylistDialogResult(AddPlaylistResult.Cancelled));
	}

	/// <summary>
	/// Handles the Escape keyboard accelerator of the Add Playlist overlay by closing it.
	/// </summary>
	/// <param name="sender">The keyboard accelerator that was invoked.</param>
	/// <param name="args">The event data associated with the accelerator invocation.</param>
	private void AddPlaylistOverlay_Escape(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
	{
		if (AddPlaylistOverlay.Visibility != Visibility.Visible)
			return;

		args.Handled = true;
		CloseAddPlaylistOverlay(new AddPlaylistDialogResult(AddPlaylistResult.Cancelled));
	}

	/// <summary>
	/// Handles the Enter key in the playlist name box by invoking the Create button, matching the
	/// default-button behaviour of a ContentDialog.
	/// </summary>
	/// <param name="sender">The source of the event, the playlist name box.</param>
	/// <param name="e">The event data associated with the key press.</param>
	private void PlaylistNameBox_KeyDown(object sender, KeyRoutedEventArgs e)
	{
		if (e.Key == VirtualKey.Enter && AddPlaylistCreateButton.IsEnabled)
		{
			AddPlaylistCreateButton_Click(AddPlaylistCreateButton, new RoutedEventArgs());
		}
	}

	/// <summary>
	/// Closes the Add Playlist overlay and restores window interactions.
	/// </summary>
	private void CloseAddPlaylistOverlay(AddPlaylistDialogResult result)
	{
		AddPlaylistSongsNote.Visibility = Visibility.Collapsed;
		AddPlaylistOverlay.Visibility = Visibility.Collapsed;
		MainWindow._instance.WindowResizePermission(true);
		playLists = null;

		_addPlaylistTcs?.TrySetResult(result);
	}

	/// <summary>
	/// Handles the event triggered when the text in the playlist name input box changes.
	/// </summary>
	/// <param name="sender">The object that raised the event, typically the PlaylistNameBox TextBox control.</param>
	/// <param name="e">Arguments that describe the change in the text content of the TextBox.</param>
	/// <remarks>
	/// This method validates the input for the playlist name based on several criteria, such as:
	/// ensuring the name is not empty,
	/// avoiding reserved system names,
	/// disallowing invalid characters,
	/// checking for maximum length, and
	/// verifying that the name does not already exist in the list of playlists.
	/// If validation fails, an appropriate error message will be displayed and the "Add" button
	/// in the playlist creation dialog will be disabled. Otherwise, the "Add" button will be enabled.
	/// </remarks>
	private void OnPlaylistNameChanged(object sender, TextChangedEventArgs e)
	{
		string name = PlaylistNameBox.Text.Trim();
		ErrorMessage.Text = "";
		AddPlaylistCreateButton.IsEnabled = false;

		ErrorMessage.Text = name switch
		{
			_ when string.IsNullOrWhiteSpace(name) => "Playlist name cannot be empty",
			_ when new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }.Contains(name.ToUpper()) => "This name is reserved by the system",
			_ when name.Any(c => Path.GetInvalidFileNameChars().Contains(c)) => "Name contains invalid characters: \\ / : * ? \" < > |",
			_ when name.EndsWith(" ") || name.EndsWith(".") => "Name cannot end with a period",
			_ when name.Length > 255 => "Name is too long",
			_ when playLists != null && playLists.Contains(name) => "Playlist name already exists",
			_ => ""
		};

		AddPlaylistCreateButton.IsEnabled = ErrorMessage.Text == "";
	}

	/// <summary>
	/// Creates a new playlist with the specified name and adds it to the navigation menu.
	/// </summary>
	/// <param name="playlistName">The name of the playlist to be created. It is used as the display label and navigation tag for the playlist.</param>
	/// <returns>
	/// A boolean value indicating whether the playlist was successfully created and added to the navigation menu.
	/// Returns true if the playlist is successfully added; otherwise, returns false.
	/// </returns>
	private bool CreateNewPlaylist(string playlistName)
	{
		var playlistsGroup = App.Current.NavService?.MenuItems?[2] as NavigationViewItem;
		var tag = "Tunetastic.Views.PlaylistViews." + WhitespaceRegex().Replace(playlistName, "_") + "CustomPlaylist";
		if (playlistsGroup != null)
		{
			DataGroup dataGroup = new();
			dataGroup.UniqueId = tag;
			dataGroup.Title = playlistName;

			NavigationViewItem newItem = new NavigationViewItem
			{
				Content = new TextBlock
				{
					Text = playlistName,
					TextTrimming = TextTrimming.CharacterEllipsis
				},
				Tag = tag,
				Icon = new FontIcon { Glyph = "\uE728" },
				DataContext = dataGroup
			};
			ToolTipService.SetToolTip(newItem, playlistName);

			var lastItem = playlistsGroup.MenuItems[playlistsGroup.MenuItems.Count - 1];
			playlistsGroup.MenuItems.Remove(lastItem);
			playlistsGroup.MenuItems.Add(newItem);
			playlistsGroup.MenuItems.Add(lastItem);

			return true;
		}
		return false;
	}

	/// <summary>
	/// Dynamically generates and adds playlist navigation items to the navigation menu.
	/// </summary>
	/// <remarks>
	/// This method retrieves playlist names from the database using the `DatabaseHelper` class
	/// and creates corresponding navigation view items for each playlist. It ensures that
	/// navigation items are properly integrated with relevant page mappings through
	/// the navigation system. If an exception occurs during execution, the method retries
	/// after a brief delay to ensure stability.
	/// </remarks>
	public async void AddPlayLists()
	{
		try
		{
			var playLists = await DatabaseHelper.Instance.GetAllPlaylistNames();

			var playlistsGroup = App.Current.NavService?.MenuItems?[2] as NavigationViewItem;
			if (playlistsGroup != null)
			{
				var existingCustomItems = playlistsGroup.MenuItems
					.OfType<NavigationViewItem>()
					.Where(item => item.Tag?.ToString() is string t && t.EndsWith("CustomPlaylist", StringComparison.Ordinal))
					.ToList();
				foreach (var existingItem in existingCustomItems)
					playlistsGroup.MenuItems.Remove(existingItem);

				var lastItem = playlistsGroup.MenuItems[playlistsGroup.MenuItems.Count - 1];
				playlistsGroup.MenuItems.Remove(lastItem);

				foreach (var playlistName in playLists)
				{
					var tag = "Tunetastic.Views.PlaylistViews." + WhitespaceRegex().Replace(playlistName, "_") + "CustomPlaylist";
					DataGroup dataGroup = new();
					dataGroup.UniqueId = tag;
					dataGroup.Title = playlistName;

					NavigationViewItem newItem = new NavigationViewItem
					{
						Content = new TextBlock
						{
							Text = playlistName,
							TextTrimming = TextTrimming.CharacterEllipsis
						},
						Tag = tag,
						Icon = new FontIcon { Glyph = "\uE728" },
						DataContext = dataGroup
					};
					ToolTipService.SetToolTip(newItem, playlistName);
					playlistsGroup.MenuItems.Add(newItem);
				}
				playlistsGroup.MenuItems.Add(lastItem);
			}
		}
		catch (Exception)
		{
			await Task.Delay(100);
			AddPlayLists();
		}
	}

	/// <summary>
	/// Handles the Loaded event for the page.
	/// </summary>
	/// <param name="sender">The source of the event, typically the page itself.</param>
	/// <param name="e">The event data associated with the Loaded event.</param>
	/// <remarks>
	/// This method is triggered when the page is fully loaded and initializes page-specific configurations,
	/// such as dynamically adding playlists to the navigation menu through the AddPlayLists method.
	/// It ensures that the page is adequately prepared for user interaction upon loading.
	/// </remarks>
	private async void Page_Loaded(object sender, RoutedEventArgs e)
	{
		AddPlayLists();
		HidePreDefinedPlayLists();
		HidePreDefinedLibraries();
		InitializeCommunityTranslationNavItem();

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		NavView.PaneOpened -= NavView_PaneOpened;
		NavView.PaneClosed -= NavView_PaneClosed;
		NavView.IsPaneOpen = bool.TryParse(localSettings.Values[nameof(LocalSave.NavPaneIsOpen)]?.ToString(), out bool isPaneOpen) && isPaneOpen;
		NavView.PaneOpened += NavView_PaneOpened;
		NavView.PaneClosed += NavView_PaneClosed;
		localSettings.Values.Remove("PendingNewLibraryScanPrompt");
		localSettings.Values.Remove("PendingNewLibraryScanFolder");

		var unscannedLibraries = await DatabaseHelper.Instance.GetUnscannedLibraries();
		if (unscannedLibraries.Count > 0)
		{
			string msg = unscannedLibraries.Count == 1
				? $"Folder \"{unscannedLibraries[0].Name}\" added. Run a Full Scan to include its tracks."
				: $"Folders ({string.Join(", ", unscannedLibraries.Select(l => l.Name))}) added. Run a Full Scan to include their tracks.";
			ShowNewLibraryScanNotification(msg);
		}

		var exitBackupFailure = AutoBackupService.ConsumePendingExitFailure();
		if (!string.IsNullOrEmpty(exitBackupFailure))
		{
			GlobalNotification.Error(
				$"{exitBackupFailure}\nCheck your backup folder/PIN settings or run a manual backup.",
				subTitle: "Auto-Backup",
				duration: TimeSpan.FromSeconds(30),
				key: "auto-backup",
				actions:
				[
					new NotificationAction("Open Settings", () =>
					{
						MainWindow._instance?.RestoreFromTrayOrTaskbar();
						App.Current.NavService.NavigateTo(typeof(SettingsPage));
					})
				]);
		}

		_externalActivationsReady = true;
		await DrainExternalActivationsAsync();
	}

	/// <summary>
	/// Hides predefined library views based on the user's saved preferences.
	/// </summary>
	/// <remarks>
	/// This method retrieves the library visibility preferences stored in application settings and hides the corresponding libraries in the UI.
	/// It checks whether libraries such as "Artists", "Albums", "Genres", and "Years" are enabled, and if not, calls the <c>HideLibrary</c> method to remove them from view.
	/// </remarks>
	private void HidePreDefinedLibraries()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;

		if (!bool.Parse(localSettings.Values[nameof(LocalSave.ArtistsEnabled)]?.ToString() ?? "true")) HideLibrary("Artists");
		if (!bool.Parse(localSettings.Values[nameof(LocalSave.AlbumsEnabled)]?.ToString() ?? "true")) HideLibrary("Albums");
		if (!bool.Parse(localSettings.Values[nameof(LocalSave.GenresEnabled)]?.ToString() ?? "true")) HideLibrary("Genres");
		if (!bool.Parse(localSettings.Values[nameof(LocalSave.YearsEnabled)]?.ToString() ?? "true")) HideLibrary("Years");
		if (!bool.Parse(localSettings.Values[nameof(LocalSave.FoldersEnabled)]?.ToString() ?? "true")) HideLibrary("Folders");
	}

	/// <summary>
	/// Hides predefined playlists based on user preferences stored in application settings.
	/// </summary>
	/// <remarks>
	/// This method checks the local application settings to determine which predefined playlists
	/// (e.g., "Recently Added", "Recently Played", "Most Played") should be hidden. If the corresponding
	/// settings indicate that a playlist is disabled, it invokes the <c>HidePlayList</c> method to hide the playlist.
	/// </remarks>
	private void HidePreDefinedPlayLists()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;

		if (!bool.Parse(localSettings.Values[nameof(LocalSave.RecentlyAddedEnabled)]?.ToString() ?? "true")) HidePlayList("Recently Added");
		if (!bool.Parse(localSettings.Values[nameof(LocalSave.RecentlyPlayedEnabled)]?.ToString() ?? "true")) HidePlayList("Recently Played");
		if (!bool.Parse(localSettings.Values[nameof(LocalSave.MostPlayedEnabled)]?.ToString() ?? "true")) HidePlayList("Most Played");
	}

	/// <summary>
	/// Hides a specific library from the application's navigation view.
	/// </summary>
	/// <param name="libraryName">
	/// The name of the library to be hidden. This should correspond to the tag of the navigation item representing the library.
	/// </param>
	/// <remarks>
	/// This method attempts to locate the navigation item corresponding to the specified library in the application's navigation menu and sets its visibility to collapsed.
	/// It also removes the associated page from the navigation history.
	/// In case of an exception during this process, the method retries after a brief delay.
	/// </remarks>
	private async void HideLibrary(string libraryName)
	{
		try
		{
			var librariesGroup = App.Current.NavService?.MenuItems?[1] as NavigationViewItem;
			var libraryNavigationItem = librariesGroup?.MenuItems.Select(x => x as NavigationViewItem).FirstOrDefault(x => x?.Tag.ToString() == $"Tunetastic.Views.LibraryViews.{libraryName}ViewPage");
			libraryNavigationItem?.Visibility = Visibility.Collapsed;
			RemovePageFromHistory(libraryName);
		}
		catch (Exception)
		{
			await Task.Delay(100);
			HideLibrary(libraryName);
		}
	}

	/// <summary>
	/// Hides the specified playlist from the navigation menu.
	/// </summary>
	/// <param name="playlistName">The name of the playlist to be hidden.</param>
	/// <remarks>
	/// This method locates the specified playlist in the navigation menu and sets its visibility to collapsed.
	/// It also removes the playlist's page from the navigation history.
	/// If an exception occurs, a retry mechanism is implemented with a delay.
	/// </remarks>
	private async void HidePlayList(string playlistName)
	{
		try
		{
			var playlistsGroup = App.Current.NavService?.MenuItems?[2] as NavigationViewItem;
			var playListNavigationItem = playlistsGroup?.MenuItems.Select(x => x as NavigationViewItem).FirstOrDefault(x => x?.Tag.ToString() == $"Tunetastic.Views.PlaylistViews.{playlistName.Replace(" ", "")}");
			playListNavigationItem?.Visibility = Visibility.Collapsed;
			RemovePageFromHistory(playlistName);
		}
		catch (Exception)
		{
			await Task.Delay(100);
			HidePlayList(playlistName);
		}
	}

	/// <summary>
	/// Removes a specified page from the navigation history (both backstack and forwardstack).
	/// </summary>
	/// <param name="pageName">
	/// The name of the page to be removed from the navigation backstack. This should match the parameter used when the page was originally navigated to.
	/// </param>
	/// <remarks>
	/// This method iterates through the navigation backstack and forwardstack and removes any entry that matches the provided page name.
	/// This is typically used to ensure that certain pages are not accessible via navigation once they are hidden or disabled in the UI.
	/// </remarks>
	public void RemovePageFromHistory(string pageName)
	{
		var history = NavFrame.BackStack;
		for (int i = history.Count - 1; i >= 0; i--)
		{
			var entry = history[i];
			bool isNullParamPlaylist = entry.SourcePageType == typeof(PlayListTemplate) && (entry.Parameter == null || string.IsNullOrWhiteSpace(entry.Parameter.ToString()));
			bool matchesParam = entry.Parameter?.ToString() == pageName;
			bool matchesPageType = entry.SourcePageType.FullName == pageName || entry.SourcePageType.Name == pageName || entry.SourcePageType.Name == $"{pageName}ViewPage" || (pageName == "Folders" && entry.SourcePageType == typeof(Tunetastic.Views.LibraryViews.FolderDetailPage));

			if (isNullParamPlaylist || matchesParam || matchesPageType)
			{
				history.RemoveAt(i);
			}
		}

		var forward = NavFrame.ForwardStack;
		for (int i = forward.Count - 1; i >= 0; i--)
		{
			var entry = forward[i];
			bool isNullParamPlaylist = entry.SourcePageType == typeof(PlayListTemplate) && (entry.Parameter == null || string.IsNullOrWhiteSpace(entry.Parameter.ToString()));
			bool matchesParam = entry.Parameter?.ToString() == pageName;
			bool matchesPageType = entry.SourcePageType.FullName == pageName || entry.SourcePageType.Name == pageName || entry.SourcePageType.Name == $"{pageName}ViewPage" || (pageName == "Folders" && entry.SourcePageType == typeof(Tunetastic.Views.LibraryViews.FolderDetailPage));

			if (isNullParamPlaylist || matchesParam || matchesPageType)
			{
				forward.RemoveAt(i);
			}
		}
	}

	/// <summary>
	/// Selects the specified navigation item in the navigation view.
	/// </summary>
	/// <param name="item">The navigation view item to select.</param>
	public void SelectNavigationItem(NavigationViewItem item)
	{
		if (!ReferenceEquals(NavView.SelectedItem, item))
		{
			NavView.SelectedItem = item;
		}
	}

	/// <summary>
	/// Updates the parameter of pages in navigation history when a playlist or entity is renamed.
	/// </summary>
	/// <param name="oldParameter">The old parameter value to search for.</param>
	/// <param name="newParameter">The new parameter value to replace it with.</param>
	public void UpdatePageParameterInHistory(string oldParameter, string newParameter)
	{
		var history = NavFrame.BackStack;
		for (int i = 0; i < history.Count; i++)
		{
			if (history[i].Parameter?.ToString() == oldParameter)
			{
				history[i] = new PageStackEntry(history[i].SourcePageType, newParameter, history[i].NavigationTransitionInfo);
			}
		}

		var forward = NavFrame.ForwardStack;
		for (int i = 0; i < forward.Count; i++)
		{
			if (forward[i].Parameter?.ToString() == oldParameter)
			{
				forward[i] = new PageStackEntry(forward[i].SourcePageType, newParameter, forward[i].NavigationTransitionInfo);
			}
		}
	}

	/// <summary>
	/// A collection of file paths corresponding to songs in the currently processed playlist.
	/// </summary>
	/// <remarks>
	/// This property holds a list of song paths that are selected from a playlist file during the import operation.
	/// It is primarily used when creating or updating a playlist to store the songs extracted from the imported playlist file.
	/// The content of this list gets updated dynamically based on user actions, such as importing a playlist through a file picker.
	/// </remarks>
	private List<string> PlaylistFileSongs { get; } = new();

	/// <summary>
	/// The file extensions of the playlist formats supported for import, via the file picker or drag-and-drop.
	/// </summary>
	private static readonly string[] PlaylistExtensions = [".m3u", ".m3u8", ".pls", ".wpl", ".zpl"];

	/// <summary>
	/// Handles the click event of the Browse button within the Add Playlist dialog.
	/// </summary>
	/// <param name="sender">The source of the event, typically the Browse button.</param>
	/// <param name="e">The event data associated with the button click.</param>
	/// <remarks>
	/// This method opens a file picker for the user to select a playlist file. It filters the file types to common playlist formats
	/// such as `.m3u`, `.m3u8`, `.pls`, `.wpl`, and `.zpl`. Once a file is selected, the method imports playlist details, including the
	/// name, total track count, and list of tracks found in the user's library. The imported information is then populated in the
	/// Add Playlist dialog for confirmation or further action by the user.
	/// </remarks>
	private async void BrowseButton_Click(object sender, RoutedEventArgs e)
	{
		var picker = new FileOpenPicker((sender as Button)!.XamlRoot.ContentIslandEnvironment.AppWindowId);

		picker.FileTypeChoices.Add("Playlist Files", new List<string>(PlaylistExtensions));

		picker.Title = "Select Playlist File";

		picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
		picker.CommitButtonText = "Import Playlist";

		var file = await picker.PickSingleFileAsync();
		if (file != null)
		{
			await ImportPlaylistFileAsync(file.Path);
		}
	}

	/// <summary>
	/// Highlights the drop zone when a drag operation containing files enters it.
	/// </summary>
	/// <param name="sender">The source of the event, the drop zone.</param>
	/// <param name="e">The event data associated with the drag operation.</param>
	private void PlaylistDropZone_DragEnter(object sender, DragEventArgs e)
	{
		if (e.DataView.Contains(StandardDataFormats.StorageItems))
			PlaylistDropZone.BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
	}

	/// <summary>
	/// Accepts file drags over the drop zone so the cursor reflects a valid drop target.
	/// </summary>
	/// <param name="sender">The source of the event, the drop zone.</param>
	/// <param name="e">The event data associated with the drag operation.</param>
	/// <remarks>
	/// The data view must not be read here (e.g. to filter file extensions) — reading it before the Drop
	/// event breaks the drag pipeline. Only a format availability check is allowed at this point.
	/// </remarks>
	private void PlaylistDropZone_DragOver(object sender, DragEventArgs e)
	{
		e.AcceptedOperation = e.DataView.Contains(StandardDataFormats.StorageItems)
			? DataPackageOperation.Copy
			: DataPackageOperation.None;
		e.DragUIOverride.Caption = "Drop to import playlist";
		e.DragUIOverride.IsCaptionVisible = e.AcceptedOperation == DataPackageOperation.Copy;
		e.Handled = true;
	}

	/// <summary>
	/// Restores the drop zone visuals when a drag operation leaves it.
	/// </summary>
	/// <param name="sender">The source of the event, the drop zone.</param>
	/// <param name="e">The event data associated with the drag operation.</param>
	private void PlaylistDropZone_DragLeave(object sender, DragEventArgs e)
	{
		ResetDropZoneVisual();
	}

	/// <summary>
	/// Handles the Drop event of the drop zone by importing the dropped playlist file.
	/// </summary>
	/// <param name="sender">The source of the event, the drop zone.</param>
	/// <param name="e">The event data associated with the drop operation.</param>
	/// <remarks>
	/// Imports the first dropped file with a supported playlist extension and populates the overlay with its
	/// details, matching the Browse flow. If none of the dropped files is a supported playlist, an error is shown.
	/// </remarks>
	private async void PlaylistDropZone_Drop(object sender, DragEventArgs e)
	{
		ResetDropZoneVisual();
		var deferral = e.GetDeferral();
		try
		{
			if (!e.DataView.Contains(StandardDataFormats.StorageItems))
				return;

			var items = await e.DataView.GetStorageItemsAsync();
			var file = items.OfType<IStorageFile>().FirstOrDefault(f => PlaylistExtensions.Contains(Path.GetExtension(f.Name), StringComparer.OrdinalIgnoreCase));

			if (file is null)
			{
				ErrorMessage.Text = "Not a supported playlist file";
				return;
			}

			await ImportPlaylistFileAsync(file.Path);
		}
		finally
		{
			deferral.Complete();
		}
	}

	/// <summary>
	/// Restores the drop zone's default border.
	/// </summary>
	private void ResetDropZoneVisual()
	{
		PlaylistDropZone.BorderBrush = (Brush)Application.Current.Resources["ControlStrokeColorSecondaryBrush"];
	}

	/// <summary>
	/// Imports the playlist file at the given path and populates the Add Playlist overlay with its details.
	/// </summary>
	/// <param name="path">The full path of the playlist file to import.</param>
	/// <remarks>
	/// Shared by the Browse button and the drop zone. Parses the playlist, prefills the playlist name, shows the
	/// track summary, and stores the found songs so they are added when the user confirms the overlay.
	/// </remarks>
	private async Task ImportPlaylistFileAsync(string path)
	{
		var (name, totalcount, songList) = await ImportExportPlaylist.ImportData(path);

		AddPlaylistDialogDescription.Inlines.Clear();
		AddPlaylistDialogDescription.Inlines.Add(new Run() { Text = "Do you want to import this playlist?" });
		AddPlaylistDialogDescription.Inlines.Add(new LineBreak());
		AddPlaylistDialogDescription.Inlines.Add(new Run() { FontWeight = Microsoft.UI.Text.FontWeights.Bold, Text = "Playlist:" });
		AddPlaylistDialogDescription.Inlines.Add(new Run() { Text = $" {path}" });
		AddPlaylistDialogDescription.Inlines.Add(new LineBreak());
		AddPlaylistDialogDescription.Inlines.Add(new Run() { FontWeight = Microsoft.UI.Text.FontWeights.Bold, Text = "Tracks:" });
		AddPlaylistDialogDescription.Inlines.Add(new Run() { Text = $" {songList.Count} out of {totalcount} found in library" });

		PlaylistNameBox.Text = name;
		AddPlaylistCreateButton.Content = "Add Playlist";
		PlaylistFileSongs.Clear();
		PlaylistFileSongs.AddRange(songList);
	}

	/// <summary>
	/// Handles the theme change event for the page.
	/// </summary>
	/// <param name="sender">The <see cref="FrameworkElement"/> that triggered the event.</param>
	/// <param name="args">The event data associated with the theme change.</param>
	/// <remarks>
	/// This method updates the caption buttons and adjusts the application icon source to reflect the new theme.
	/// It ensures that the icon dynamically switches between light and dark mode assets depending on the current theme.
	/// </remarks>
	private void Page_ActualThemeChanged(FrameworkElement sender, object args)
	{
		AppIcon.Source = new BitmapImage(new Uri(sender.ActualTheme == ElementTheme.Dark ? "ms-appx:///Assets/Store/Logo_Dark.png" : "ms-appx:///Assets/Store/Logo_Light.png"));
	}

	/// <summary>
	/// Toggles the animation state of the application title.
	/// </summary>
	/// <param name="startAnimation">A boolean indicating whether the animation should begin (true) or stop (false).</param>
	/// <remarks>
	/// This method adjusts the title's visual appearance by changing its stroke thickness and animation state.
	/// When <paramref name="startAnimation"/> is set to true, the title's stroke thickness is increased, and the animation is enabled, enhancing the visual effect.
	/// When set to false, the stroke thickness is reset, and the animation is disabled.
	/// </remarks>
	public void AnimateTitle(bool startAnimation)
	{
		AppTitle.StrokeThickness = startAnimation ? 1 : 0;
		AppTitle.Animate = startAnimation;
	}

	private static FrameworkElement CreateCoverArtPreview(ImageSource? imageSource)
	{
		return new Border
		{
			Width = 64,
			Height = 64,
			CornerRadius = new CornerRadius(6),
			BorderThickness = new Thickness(1),
			BorderBrush = Application.Current.Resources.TryGetValue("CardStrokeColorDefaultBrush", out var stroke) ? stroke as Brush : null,
			Background = Application.Current.Resources.TryGetValue("CardBackgroundFillColorDefaultBrush", out var bg) ? bg as Brush : null,
			HorizontalAlignment = HorizontalAlignment.Left,
			Child = new Image
			{
				Source = imageSource,
				Stretch = Stretch.UniformToFill,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center
			}
		};
	}

	/// <summary>
	/// Builds a before/after table of the pending tag changes, one row per changed field.
	/// </summary>
	/// <param name="changes">The changes to display, as (field name, previous value, new value) tuples.</param>
	/// <remarks>
	/// Each text cell wraps to at most two lines; longer values are trimmed with an ellipsis so the dialog stays compact.
	/// </remarks>
	private static Grid BuildTagChangesTable(List<(string Field, object Before, object After)> changes)
	{
		var table = new Grid
		{
			ColumnSpacing = 16,
			RowSpacing = 8,
			Margin = new Thickness(0, 2, 16, 2)
		};

		table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

		void AddCell(int row, int column, object content, bool header = false, string field = "", bool isAfter = false)
		{
			FrameworkElement cell;
			if (content is FrameworkElement fe)
			{
				cell = fe;
			}
			else
			{
				string text = content?.ToString() ?? "";
				bool isPlaceholder = false;

				if (string.IsNullOrWhiteSpace(text))
				{
					isPlaceholder = true;
					text = isAfter ? "Removed" : (field == "Cover Art" ? "No cover art" : $"No {field.ToLower()}");
				}
				else if (text.Equals("No cover art", StringComparison.OrdinalIgnoreCase) ||
						 text.Equals("No cover", StringComparison.OrdinalIgnoreCase) ||
						 text.Equals("Removed", StringComparison.OrdinalIgnoreCase))
				{
					isPlaceholder = true;
				}

				cell = new TextBlock
				{
					Text = text,
					TextWrapping = TextWrapping.Wrap,
					MaxLines = 2,
					TextTrimming = TextTrimming.CharacterEllipsis,
					FontWeight = header ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
					FontStyle = isPlaceholder ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
					Opacity = header ? 0.65 : (isPlaceholder ? 0.75 : 1.0),
					VerticalAlignment = VerticalAlignment.Center,
					Padding = new Thickness(0, 0, 6, 0)
				};
			}

			Grid.SetRow(cell, row);
			Grid.SetColumn(cell, column);
			table.Children.Add(cell);
		}

		table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		AddCell(0, 0, "Field", header: true);
		AddCell(0, 1, "Before", header: true);
		AddCell(0, 2, "After", header: true);

		for (int i = 0; i < changes.Count; i++)
		{
			table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			AddCell(i + 1, 0, changes[i].Field);
			AddCell(i + 1, 1, changes[i].Before, field: changes[i].Field, isAfter: false);
			AddCell(i + 1, 2, changes[i].After, field: changes[i].Field, isAfter: true);
		}

		return table;
	}

	private const string ExternalEditDisabledTooltipText = "Tag editing is disabled for external tracks. Add this track to a library or playlist to edit it.";
	private bool _songInfoIsExternal;
	private ToolTip? _songInfoEditDisabledToolTip;
	private FrameworkElement? _songInfoCommandSpace;
	private Button? _songInfoPrimaryButton;

	private static Button? FindDialogPrimaryButton(ContentDialog dialog)
	{
		static Button? SearchRoot(DependencyObject root)
		{
			if (DevWinUI.DependencyObjectExtensions.FindDescendant(root, "PrimaryButton") is Button byName)
				return byName;

			foreach (var item in DevWinUI.DependencyObjectExtensions.FindDescendants(root))
			{
				if (item is Button btn &&
					Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(btn) == "PrimaryButton")
				{
					return btn;
				}
			}
			return null;
		}

		if (SearchRoot(dialog) is Button direct)
			return direct;

		if (dialog.XamlRoot != null)
		{
			foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(dialog.XamlRoot))
			{
				if (popup.Child != null && SearchRoot(popup.Child) is Button popupBtn)
					return popupBtn;
			}
		}

		return null;
	}

	private void OnSongInfoOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
	{
		var primaryButton = FindDialogPrimaryButton(SongInfo);
		if (primaryButton == null)
		{
			DispatcherQueue.TryEnqueue(() => ApplySongInfoPrimaryButtonState(FindDialogPrimaryButton(SongInfo)));
			return;
		}

		ApplySongInfoPrimaryButtonState(primaryButton);
	}

	private void ApplySongInfoPrimaryButtonState(Button? primaryButton)
	{
		if (primaryButton == null)
			return;

		_songInfoPrimaryButton = primaryButton;
		string? disabledTooltip = _songInfoIsExternal ? ExternalEditDisabledTooltipText : null;
		ToolTipService.SetToolTip(primaryButton, disabledTooltip);
		Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(primaryButton, disabledTooltip ?? string.Empty);

		if (primaryButton.Parent is FrameworkElement commandSpace)
		{
			if (!ReferenceEquals(_songInfoCommandSpace, commandSpace))
			{
				if (_songInfoCommandSpace != null)
				{
					_songInfoCommandSpace.PointerMoved -= OnSongInfoCommandSpacePointerMoved;
					_songInfoCommandSpace.PointerExited -= OnSongInfoCommandSpacePointerExited;
				}
				_songInfoCommandSpace = commandSpace;
				_songInfoCommandSpace.PointerMoved += OnSongInfoCommandSpacePointerMoved;
				_songInfoCommandSpace.PointerExited += OnSongInfoCommandSpacePointerExited;
			}
		}
	}

	private void OnSongInfoClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
	{
		if (_songInfoEditDisabledToolTip != null)
			_songInfoEditDisabledToolTip.IsOpen = false;
	}

	private void OnSongInfoCommandSpacePointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
	{
		if (!_songInfoIsExternal || _songInfoCommandSpace == null || _songInfoPrimaryButton == null)
		{
			if (_songInfoEditDisabledToolTip != null)
				_songInfoEditDisabledToolTip.IsOpen = false;
			return;
		}

		var point = e.GetCurrentPoint(_songInfoCommandSpace).Position;
		var bounds = _songInfoPrimaryButton.TransformToVisual(_songInfoCommandSpace)
			.TransformBounds(new Windows.Foundation.Rect(0, 0, _songInfoPrimaryButton.ActualWidth, _songInfoPrimaryButton.ActualHeight));

		bool isOverPrimary = point.X >= bounds.Left && point.X <= bounds.Right &&
							 point.Y >= bounds.Top && point.Y <= bounds.Bottom;

		if (isOverPrimary)
		{
			_songInfoEditDisabledToolTip ??= new ToolTip
			{
				Content = ExternalEditDisabledTooltipText,
				Placement = Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Top
			};
			_songInfoEditDisabledToolTip.PlacementTarget = _songInfoPrimaryButton;
			_songInfoEditDisabledToolTip.IsOpen = true;
		}
		else if (_songInfoEditDisabledToolTip != null)
		{
			_songInfoEditDisabledToolTip.IsOpen = false;
		}
	}

	private void OnSongInfoCommandSpacePointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
	{
		if (_songInfoEditDisabledToolTip != null)
			_songInfoEditDisabledToolTip.IsOpen = false;
	}

	public async void ShowSongInfo(Song? songData)
	{
		if (songData != null)
		{
			bool isExternal = await DatabaseHelper.Instance.IsExternalSongAsync(songData.Path);
			_songInfoIsExternal = isExternal;
			SongInfo.PrimaryButtonText = "Edit Details";
			SongInfo.IsPrimaryButtonEnabled = !isExternal;
			SongInfo.Opened -= OnSongInfoOpened;
			SongInfo.Opened += OnSongInfoOpened;
			SongInfo.Closing -= OnSongInfoClosing;
			SongInfo.Closing += OnSongInfoClosing;

			SongTitle.Text = songData.Title;
			SongArtists.Text = songData.Artists;
			SongAlbum.Text = songData.Album;

			_hasOriginalCover = CoverArtHelper.HasRealCover(songData.Cover);

			var thumbnailFilePath = Path.Combine(Constants.ThumbnailsFolder, ThumbnailFolder.MainPlayer.ToString(), Path.GetFileName(songData.Cover));
			if (!File.Exists(thumbnailFilePath))
			{
				if (_hasOriginalCover)
				{
					try
					{
						using var audioModel = TagLib.File.Create(songData.Path);
						thumbnailFilePath = CoverArtHelper.CreateThumbnailImage(ThumbnailFolder.MainPlayer, audioModel.Tag.Pictures, Path.GetFileName(songData.Cover));
					}
					catch
					{
						thumbnailFilePath = CoverArtHelper.GetOrCreateDefaultCover(ThumbnailFolder.MainPlayer);
					}
				}
				else
				{
					thumbnailFilePath = CoverArtHelper.GetOrCreateDefaultCover(ThumbnailFolder.MainPlayer);
				}
			}

			StorageFile file = await StorageFile.GetFileFromPathAsync(thumbnailFilePath);
			BitmapImage bitmapImage;
			using (IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read))
			{
				bitmapImage = new BitmapImage();
				await bitmapImage.SetSourceAsync(stream);
				SongCoverImage.Source = bitmapImage;
			}
			SongGenre.Text = songData.Genre;
			SongYear.Text = songData.Year;
			SongTrack.Text = songData.Track is > 0 ? songData.Track.Value.ToString() : "-";
			SongDuration.Text = new DurationToFullTimeConverter().Convert(songData.Duration, null, null, null).ToString();
			SongSize.Text = songData.FileSize;
			SongAdded.Text = new DateFormatConverter().Convert(songData.DateAdded, null, "ddd, dd MMM, yyyy", null).ToString() + " at " + new DateFormatConverter().Convert(songData.DateAdded, null, "T", null).ToString();
			SongPath.Text = songData.Path;
			SongChannel.Text = songData.AudioChannels;
			SongBitrate.Text = songData.AudioBitrate ?? string.Empty;
			SongSampleRate.Text = songData.AudioSampleRate ?? string.Empty;
			SongCodecDescription.Text = songData.AudioCodecDescription ?? string.Empty;
			SongPlayCount.Text = songData.PlayCount.ToString() ?? "0";

			if (!string.IsNullOrEmpty(songData.Lyrics))
			{
				if (LrcParser.IsSyncedLyrics(songData.Lyrics))
					SongInfo.TitleTemplate = (DataTemplate)SongInfo.Resources["SyncedLyricsTitleTemplate"];
				else
					SongInfo.TitleTemplate = (DataTemplate)SongInfo.Resources["LyricsTitleTemplate"];
			}
			else
				SongInfo.TitleTemplate = (DataTemplate)SongInfo.Resources["DefaultTitleTemplate"];

			if (songData.DateLastPlayed != null)
				SongLastPlayed.Text = new DateFormatConverter().Convert(songData.DateLastPlayed, null, "ddd, dd MMM, yyyy", null).ToString() + " at " + new DateFormatConverter().Convert(songData.DateLastPlayed, null, "T", null).ToString();
			else
				SongLastPlayed.Text = "Never";

			ClearButton.Visibility = (!isExternal && SongPlayCount.Text != "0" && SongLastPlayed.Text != "Never")
				? Visibility.Visible
				: Visibility.Collapsed;

			MainWindow._instance.WindowResizePermission(false);
			var result = await SongInfo.ShowAsync();
			MainWindow._instance.WindowResizePermission(true);

			if (result == ContentDialogResult.Primary)
			{
				if (isExternal)
					return;

				_songData = songData;
				_frontCoverArtPath = null;

				if (_hasOriginalCover)
				{
					var coverArtImagePixelWidth = bitmapImage.PixelWidth;
					var coverArtImagePixelHeight = bitmapImage.PixelHeight;
					var coverArtAspectRatio = coverArtImagePixelWidth > 0 && coverArtImagePixelHeight > 0 ? (double)coverArtImagePixelWidth / coverArtImagePixelHeight : 1.0;
					double targetHeight = 250;
					double targetWidth = coverArtAspectRatio * targetHeight;

					CoverArtImage.Height = targetHeight;
					CoverArtImage.Width = targetWidth;
					CoverArtImage.Source = bitmapImage;
					CoverArtImage.Visibility = Visibility.Visible;
					CoverArtPlaceholder.Visibility = Visibility.Collapsed;
				}
				else
				{
					CoverArtImage.Visibility = Visibility.Collapsed;
					CoverArtImage.Source = null;
					CoverArtPlaceholder.Visibility = Visibility.Visible;
				}

				CoverArtChanged.Visibility = Visibility.Collapsed;

				TitleTextBox.Text = songData.Title;
				TitleChanged.Visibility = Visibility.Collapsed;

				ArtistTextBox.Text = songData.Artists;
				ArtistChanged.Visibility = Visibility.Collapsed;

				AlbumTextBox.Text = songData.Album;
				AlbumChanged.Visibility = Visibility.Collapsed;

				GenreAutoSuggestBox.Text = songData.Genre;
				GenreChanged.Visibility = Visibility.Collapsed;

				YearNumberBox.Text = _songData.Year;
				YearChanged.Visibility = Visibility.Collapsed;

				TrackNumberBox.Text = _songData.Track > 0 ? _songData.Track.Value.ToString() : string.Empty;
				TrackChanged.Visibility = Visibility.Collapsed;

				LyricsTextBox.Text = songData.Lyrics;
				LyricsChanged.Visibility = Visibility.Collapsed;

				EditSongInfo.IsPrimaryButtonEnabled = false;

				ArtistSuggestions.Clear();
				ArtistSplitRules.Clear();
				AlbumSuggestions.Clear();
				GenreSuggestions.Clear();

				ArtistSuggestions.AddRange(await DatabaseHelper.Instance.GetAllArtists());
				ArtistSplitRules.AddRange(await DatabaseHelper.Instance.GetArtistSplitRules());
				AlbumSuggestions.AddRange(await DatabaseHelper.Instance.GetAllAlbums());
				GenreSuggestions.AddRange(await DatabaseHelper.Instance.GetAllGenres());

				PopulateArtistTeachingTip(ArtistSplitRules);

ShowEditSongInfo:
				MainWindow._instance.WindowResizePermission(false);
				var editResult = await EditSongInfo.ShowAsync();
				MainWindow._instance.WindowResizePermission(true);

				if (editResult == ContentDialogResult.Primary)
				{
					var changes = new List<(string Field, object Before, object After)>();

					if (CoverArtChanged.Visibility == Visibility.Visible)
					{
						object before = _hasOriginalCover
							? CreateCoverArtPreview(bitmapImage)
							: "No cover art";

						object after = _frontCoverArtPath is not null
							? CreateCoverArtPreview(CoverArtImage.Source)
							: "Removed";

						changes.Add(("Cover Art", before, after));
					}
					if (TitleChanged.Visibility == Visibility.Visible)
						changes.Add(("Title", songData.Title, TitleTextBox.Text));
					if (ArtistChanged.Visibility == Visibility.Visible)
						changes.Add(("Artist", songData.Artists, ArtistTextBox.Text));
					if (AlbumChanged.Visibility == Visibility.Visible)
						changes.Add(("Album", songData.Album, AlbumTextBox.Text));
					if (GenreChanged.Visibility == Visibility.Visible)
						changes.Add(("Genre", songData.Genre, GenreAutoSuggestBox.Text));
					if (YearChanged.Visibility == Visibility.Visible)
						changes.Add(("Year", songData.Year, YearNumberBox.Text));
					if (TrackChanged.Visibility == Visibility.Visible)
						changes.Add(("Track", songData.Track > 0 ? songData.Track.Value.ToString() : "", TrackNumberBox.Text));
					if (LyricsChanged.Visibility == Visibility.Visible)
						changes.Add(("Lyrics", songData.Lyrics ?? "", LyricsTextBox.Text ?? ""));

					var content = changes.Count > 0
						? new StackPanel
						{
							Spacing = 12,
							MinWidth = 420,
							Children =
							{
									new TextBlock
									{
										Text = $"The following change{(changes.Count > 1 ? "s" : "")} will be written to the file:",
										TextWrapping = TextWrapping.WrapWholeWords
									},
									CustomScrollbar.Wrap(new ScrollViewer
									{
										MaxHeight = 340,
										Padding = new Thickness(0, 0, 16, 0),
										Content = BuildTagChangesTable(changes)
									})
							}
						}
						: (object)new TextBlock { Text = "Are you sure you want to make these changes?" };

					ContentDialog confirmationDialog = new ContentDialog()
					{
						Title = "Confirm Changes",
						CloseButtonText = "No",
						PrimaryButtonText = "Yes",

						Content = content,

						DefaultButton = ContentDialogButton.Primary,
						RequestedTheme = App.Current.ThemeService.ActualTheme,
						XamlRoot = App.MainWindow.Content.XamlRoot
					};

					MainWindow._instance.WindowResizePermission(false);
					ContentDialogResult confirmationResult = await confirmationDialog.ShowAsync();
					MainWindow._instance.WindowResizePermission(true);

					if (confirmationResult != ContentDialogResult.Primary)
					{
						await Task.Delay(100);
						goto ShowEditSongInfo;
					}
					else
					{
						await DatabaseHelper.Instance.RunWithPendingTagWriteLockAsync(songData.Path, async () =>
						{
							using var audioModel = TagLib.File.Create(songData.Path);

							int PendingCover = 0;
							int PendingTitle = 0;
							int PendingArtist = 0;
							int PendingAlbum = 0;
							int PendingGenre = 0;
							int PendingYear = 0;
							int PendingLyrics = 0;
							int PendingTrack = 0;

							string? previousCover = null;
							string? oldCoverToDelete = null;
							byte[]? stagedCoverBytes = null;
							if (CoverArtChanged.Visibility == Visibility.Visible)
							{
								previousCover = (await DatabaseHelper.Instance.GetSongByPath(songData.Path))?.Cover ?? songData.Cover;
								oldCoverToDelete = previousCover;
								if (_frontCoverArtPath is not null)
								{
									if (!File.Exists(_frontCoverArtPath))
										GlobalNotification.Error($"File not found: {_frontCoverArtPath}");

									var picture = new TagLib.Picture(_frontCoverArtPath)
									{
										Type = TagLib.PictureType.FrontCover,
									};

									stagedCoverBytes = picture.Data.Data;
									audioModel.Tag.Pictures = new IPicture[] { picture };
									PendingCover = 1;
									songData.Cover = CoverArtHelper.CreateThumbnailImage(ThumbnailFolder.AllSongView, audioModel.Tag.Pictures, 300);
								}
								else
								{
									audioModel.Tag.Pictures = Array.Empty<IPicture>();
									PendingCover = 2;
									songData.Cover = CoverArtHelper.GetOrCreateDefaultCover(ThumbnailFolder.AllSongView, 300);
								}
							}
							if (TitleChanged.Visibility == Visibility.Visible)
							{
								var title = string.IsNullOrEmpty(TitleTextBox.Text) ? null : TitleTextBox.Text;
								audioModel.Tag.Title = title;
								songData.Title = title ?? Path.GetFileNameWithoutExtension(songData.Path);
								PendingTitle = title != null ? 1 : 2;
							}
							if (ArtistChanged.Visibility == Visibility.Visible)
							{
								var artist = string.IsNullOrEmpty(ArtistTextBox.Text) ? null : ArtistTextBox.Text;
								audioModel.Tag.Performers = artist != null ? new[] { artist } : Array.Empty<string>();
								songData.Artists = artist ?? "Unknown Artist";
								PendingArtist = artist != null ? 1 : 2;
							}
							if (AlbumChanged.Visibility == Visibility.Visible)
							{
								var album = string.IsNullOrEmpty(AlbumTextBox.Text) ? null : AlbumTextBox.Text;
								songData.Album = album ?? "Unknown Album";
								audioModel.Tag.Album = album;
								PendingAlbum = album != null ? 1 : 2;
							}
							if (GenreChanged.Visibility == Visibility.Visible)
							{
								var genre = string.IsNullOrEmpty(GenreAutoSuggestBox.Text) ? null : GenreAutoSuggestBox.Text;
								audioModel.Tag.Genres = genre != null ? new[] { genre } : Array.Empty<string>();
								songData.Genre = genre ?? "Unknown Genre";
								PendingGenre = genre != null ? 1 : 2;
							}
							if (YearChanged.Visibility == Visibility.Visible)
							{
								var year = string.IsNullOrEmpty(YearNumberBox.Text) ? 0 : uint.Parse(YearNumberBox.Text);
								audioModel.Tag.Year = year;
								songData.Year = year <= 0 ? "Unknown Year" : year.ToString();
								PendingYear = year > 0 ? 1 : 2;
							}
							if (TrackChanged.Visibility == Visibility.Visible)
							{
								var track = string.IsNullOrEmpty(TrackNumberBox.Text) ? 0 : uint.Parse(TrackNumberBox.Text);
								audioModel.Tag.Track = track;
								songData.Track = (int)track;
								PendingTrack = track > 0 ? 1 : 2;
							}
							if (LyricsChanged.Visibility == Visibility.Visible)
							{
								var lyrics = string.IsNullOrEmpty(LyricsTextBox.Text) ? null : LyricsTextBox.Text;
								audioModel.Tag.Lyrics = lyrics;
								songData.Lyrics = lyrics;
								PendingLyrics = 1;
							}

							bool savedToFile = false;
							bool queuePendingOnError = false;
							try
							{
								LibraryWatcherService.MarkSelfInitiated(songData.Path);
								try
								{
									audioModel.Save();
								}
								catch
								{
									LibraryWatcherService.ClearSelfInitiated(songData.Path);
									throw;
								}
								savedToFile = true;
								await DatabaseHelper.Instance.ClearPendingTagWriteFields(
									songData.Path,
									clearCover: PendingCover > 0,
									clearTitle: PendingTitle > 0,
									clearArtist: PendingArtist > 0,
									clearAlbum: PendingAlbum > 0,
									clearGenre: PendingGenre > 0,
									clearYear: PendingYear > 0,
									clearLyrics: PendingLyrics > 0,
									clearTrack: PendingTrack > 0);

								if (PendingCover > 0 && CoverArtHelper.HasRealCover(previousCover))
								{
									try
									{
										var stagedTempCover = Path.Combine(Constants.TemporaryFolder, Path.GetFileName(previousCover!));
										if (File.Exists(stagedTempCover))
											File.Delete(stagedTempCover);
									}
									catch (Exception) { }
								}

								GlobalNotification.Success($"Updated metadata for \"{songData.Title}\".", subTitle: "Tag Editor", duration: TimeSpan.FromSeconds(4), key: "tag-edit");
							}
							catch (IOException)
							{
								if (PendingCover == 1)
								{
									try
									{
										var coverArtTempPath = Path.Combine(Constants.TemporaryFolder, Path.GetFileName(songData.Cover));
										var directoryName = Path.GetDirectoryName(coverArtTempPath);
										if (directoryName != null) Directory.CreateDirectory(directoryName);

										if (stagedCoverBytes is { Length: > 0 })
											await File.WriteAllBytesAsync(coverArtTempPath, stagedCoverBytes);
										else if (_frontCoverArtPath is not null)
											File.Copy(_frontCoverArtPath, coverArtTempPath, overwrite: true);
										else
											throw new FileNotFoundException("Cover art image data is unavailable.");
									}
									catch (Exception ex)
									{
										PendingCover = 0;
										CoverArtHelper.DeleteThumbnailFiles(songData.Cover);
										GlobalNotification.Error($"Could not stage cover art changes: {ex.Message}", subTitle: "Tag Editor", duration: TimeSpan.FromSeconds(15), key: "tag-edit-cover");
									}
								}

								bool hasAnyPending = PendingCover > 0 || PendingTitle > 0 || PendingArtist > 0 || PendingAlbum > 0 || PendingGenre > 0 || PendingYear > 0 || PendingLyrics > 0 || PendingTrack > 0;
								if (hasAnyPending)
									queuePendingOnError = true;
							}
							catch (Exception ex)
							{
								GlobalNotification.Error($"Could not save tag changes: {ex.Message}", subTitle: "Tag Editor", duration: TimeSpan.FromSeconds(15), key: "tag-edit");
								if (!savedToFile)
								{
									if (PendingCover == 1 && !string.Equals(songData.Cover, previousCover, StringComparison.OrdinalIgnoreCase))
										CoverArtHelper.DeleteThumbnailFiles(songData.Cover);
									return;
								}
							}

							string? updatedFileSize = null;
							DateTime? updatedDateAdded = null;
							if (savedToFile)
							{
								var fileInfo = new FileInfo(songData.Path);
								if (fileInfo.Exists)
								{
									updatedFileSize = DatabaseHelper.FormatFileSize(fileInfo.Length);
									updatedDateAdded = fileInfo.LastWriteTime;
								}
							}

							bool persistedChanges = await DatabaseHelper.Instance.UpdateSongEditedTags(
								songData.Path,
								cover: songData.Cover, updateCover: PendingCover > 0,
								title: songData.Title, updateTitle: PendingTitle > 0,
								artists: songData.Artists, updateArtists: PendingArtist > 0,
								album: songData.Album, updateAlbum: PendingAlbum > 0,
								genre: songData.Genre, updateGenre: PendingGenre > 0,
								year: songData.Year, updateYear: PendingYear > 0,
								track: songData.Track, updateTrack: PendingTrack > 0,
								lyrics: songData.Lyrics, updateLyrics: PendingLyrics > 0,
								fileSize: updatedFileSize, dateAdded: updatedDateAdded,
								queuePending: queuePendingOnError,
								pendingCover: PendingCover, pendingTitle: PendingTitle, pendingArtist: PendingArtist, pendingAlbum: PendingAlbum,
								pendingGenre: PendingGenre, pendingYear: PendingYear, pendingTrack: PendingTrack, pendingLyrics: PendingLyrics);

							if (queuePendingOnError)
							{
								if (persistedChanges)
								{
									GlobalNotification.Warning("File is in use. Tag changes will be applied on track change or app exit.", subTitle: "Tag Editor", duration: TimeSpan.FromSeconds(8), key: "tag-edit");
								}
								else
								{
									if (PendingCover == 1)
									{
										CoverArtHelper.DeleteThumbnailFiles(songData.Cover);
										try
										{
											var tempCover = Path.Combine(Constants.TemporaryFolder, Path.GetFileName(songData.Cover));
											if (File.Exists(tempCover))
												File.Delete(tempCover);
										}
										catch (Exception) { }
									}
									GlobalNotification.Error("Could not queue tag changes because this track is no longer in your library or active queue. Reopen or re-add the track and try again.", subTitle: "Tag Editor", duration: TimeSpan.FromSeconds(15), key: "tag-edit");
								}
							}

							if ((savedToFile || (persistedChanges && PendingCover > 0)) && oldCoverToDelete != null)
								CoverArtHelper.DeleteThumbnailFiles(oldCoverToDelete);
						});
					}
					// Refresh the visible library/playlist page's song list so the edited metadata is reflected immediately
					if (NavFrame.Content is TunetasticPageBase visibleView)
						await visibleView.RefreshListAsync();
				}

				_songData = null;
				_frontCoverArtPath = null;
				_hasOriginalCover = false;
			}
		}
	}

	private int _libraryRefreshInProgress = 0;

	/// <summary>
	/// Refreshes the currently visible library/playlist page after auto-scan has
	/// processed file changes and written them to the database. Safe to call from
	/// background threads — marshals to the UI thread, coalesces bursts of changes
	/// into a single refresh and prevents concurrent refreshes from overlapping.
	/// </summary>
	public void RefreshVisibleLibraryPage()
	{
		if (LibraryScanner.IsScanning) return; // scan-aware page init handles that case
		if (Interlocked.CompareExchange(ref _libraryRefreshInProgress, 1, 0) != 0) return;

		App.MainWindow.DispatcherQueue.TryEnqueue(async () =>
		{
			try
			{
				await Task.Delay(300); // merge adjacent rename/flush raises into one refresh
				if (NavFrame.Content is TunetasticPageBase visibleView)
					await visibleView.RefreshListAsync();
			}
			finally
			{
				Interlocked.Exchange(ref _libraryRefreshInProgress, 0);
			}
		});
	}

	/// <summary>
	/// Refreshes the currently visible page after an external playlist picker import.
	/// Reloads a <see cref="PlayListTemplate"/> only when it matches <paramref name="playlistName"/>,
	/// and reloads other library views when external tracks were added to the library.
	/// </summary>
	public void RefreshVisiblePageAfterPlaylistImport(string playlistName, bool hasExternal)
	{
		if (NavFrame.Content is PlayListTemplate playlistPage)
		{
			if (string.Equals(playlistPage.PlaylistName, playlistName, StringComparison.Ordinal))
				RefreshVisibleLibraryPage();
		}
		else if (hasExternal && NavFrame.Content is TunetasticPageBase)
		{
			RefreshVisibleLibraryPage();
		}
	}

	private async void ClearButton_Click(object sender, RoutedEventArgs e)
	{
		await DatabaseHelper.Instance.ResetPlayCount(SongPath.Text);
		await DatabaseHelper.Instance.ResetDateLastPlayed(SongPath.Text);
		SongPlayCount.Text = "0";
		SongLastPlayed.Text = "Never";
		ClearButton.Flyout?.Hide();
		ClearButton.Visibility = Visibility.Collapsed;
		GlobalNotification.Success("Playback history cleared for this track.", subTitle: "Song Info", duration: TimeSpan.FromSeconds(3), key: "song-history-clear");
	}

	private async void InitializeCommunityTranslationNavItem()
	{
		if (_isCommunityTranslationInitialized)
			return;

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		bool isDismissed = bool.Parse(localSettings.Values[nameof(LocalSave.CommunityTranslationNavDismissed)]?.ToString() ?? "false");

		NavigationViewItem? translationItem = null;
		for (int i = 0; i < 40; i++)
		{
			translationItem = NavView.FooterMenuItems
				.OfType<NavigationViewItem>()
				.FirstOrDefault(item => (item.Tag as DataItem)?.UniqueId == "CommunityTranslation"
									 || item.Tag?.ToString() == "CommunityTranslation"
									 || (item.DataContext as DataItem)?.UniqueId == "CommunityTranslation"
									 || item.Content?.ToString() == "Help Translate");

			if (translationItem != null)
				break;

			await Task.Delay(100);
		}

		if (translationItem is null)
			return;

		_isCommunityTranslationInitialized = true;
		translationItem.SelectsOnInvoked = false;
		translationItem.HorizontalContentAlignment = HorizontalAlignment.Stretch;
		translationItem.InfoBadge = null;

		if (isDismissed)
		{
			translationItem.Visibility = Visibility.Collapsed;
			return;
		}

		var dismissButton = new Button
		{
			Content = new FontIcon { Glyph = "\uE711", FontSize = 10 },
			Width = 24,
			Height = 24,
			Margin = new Thickness(0, 0, -14.5, 0),
			Padding = new Thickness(0),
			BorderThickness = new Thickness(0),
			Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
			CornerRadius = new CornerRadius(12),
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Center
		};
		ToolTipService.SetToolTip(dismissButton, "Dismiss button. It will never appear here again.");

		dismissButton.Tapped += (s, e) => e.Handled = true;
		dismissButton.Click += (s, e) =>
		{
			_isDismissingTranslationNavItem = true;
			localSettings.Values[nameof(LocalSave.CommunityTranslationNavDismissed)] = true;
			translationItem.Visibility = Visibility.Collapsed;
			GlobalNotification.Info("You can still access Community Localization anytime from Settings → Appearance & Behavior → App language.");
		};

		var grid = new Grid
		{
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Center
		};
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

		var textBlock = new TextBlock
		{
			Text = "Help Translate",
			VerticalAlignment = VerticalAlignment.Center,
			TextTrimming = TextTrimming.CharacterEllipsis
		};

		Grid.SetColumn(textBlock, 0);
		Grid.SetColumn(dismissButton, 1);

		grid.Children.Add(textBlock);
		grid.Children.Add(dismissButton);

		translationItem.Content = grid;
	}

	private async void CheckForUpdate()
	{
		try
		{
			if (AppUpdateService.IsStoreInstall)
			{
				var context = StoreContext.GetDefault();

				WinRT.Interop.InitializeWithWindow.Initialize(context,
					WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));

				var updates = await context.GetAppAndOptionalStorePackageUpdatesAsync();

				if (updates.Count != 0)
					await MessageBox.ShowInfoAsync("App update is available.\n\nOpen Settings. Click 'Check for New Version' under About section to install it. Or open Microsoft Store to install it.", "Update check",
						buttons: MessageBoxButtons.OK);
			}
			else
			{
				var result = await AppUpdateService.CheckForGitHubUpdateAsync(AppUpdateService.IncludePreReleases);

				if (result.Status == UpdateCheckStatus.UpdateAvailable
					&& result.Release?.MsixDownloadUrl is not null)
				{
					// Wait briefly if called during early window startup before XamlRoot is attached
					var xamlRoot = App.MainWindow.Content?.XamlRoot;
					if (xamlRoot is null)
					{
						await Task.Delay(500);
						xamlRoot = App.MainWindow.Content?.XamlRoot;
					}

					if (xamlRoot is not null)
						await AppUpdateService.ShowGitHubUpdateDialogAsync(result.Release, xamlRoot);
				}
			}
		}
		catch
		{
			// Fail silently on startup when offline or if update services are unavailable
		}
	}

	public void SetVersionInfoVisibility(bool visible)
	{
		VersionInfo.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
	}

	public void SetSleepTimerButtonVisibility(bool visible)
	{
		SleepTimerButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
		UpdateDragRects();
	}

	private void InitializeSleepTimer()
	{
		SleepTimerService.Instance.PropertyChanged += OnSleepTimerPropertyChanged;
		SleepTimerButton.Loaded += (s, e) => UpdateDragRects();
		SleepTimerButton.SizeChanged += (s, e) => UpdateDragRects();
		SyncSleepTimerToggles();
		UpdateSleepTimerButtonState();
	}

	private void SyncSleepTimerToggles()
	{
		_isUpdatingSleepTimerToggles = true;
		SleepTimerWaitForSongToggle.IsOn = SleepTimerService.Instance.WaitForSongEnd;
		SleepTimerCloseAppToggle.IsOn = SleepTimerService.Instance.CloseAppOnEnd;
		_isUpdatingSleepTimerToggles = false;
	}

	private void OnSleepTimerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
	{
		DispatcherQueue.TryEnqueue(UpdateSleepTimerButtonState);
	}

	private void SleepTimerModeSelector_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
	{
		if (sender.SelectedItem?.Tag is string tag && Enum.TryParse<SleepTimerInputMode>(tag, out var mode))
		{
			_sleepTimerInputMode = mode;
			SleepTimerTimerPanel?.Visibility = mode == SleepTimerInputMode.Timer ? Visibility.Visible : Visibility.Collapsed;
			SleepTimerClockPanel?.Visibility = mode == SleepTimerInputMode.ClockTime ? Visibility.Visible : Visibility.Collapsed;
		}
	}

	private void SleepTimerFlyout_Opening(object? sender, object e)
	{
		SyncSleepTimerToggles();

		if (!SleepTimerService.Instance.IsActive)
		{
			var defaultTime = DateTime.Now.AddMinutes(30);
			SleepTimerClockPicker.SelectedTime = new TimeSpan(defaultTime.Hour, defaultTime.Minute, 0);
		}
		else if (SleepTimerService.Instance.TargetEndTime is DateTimeOffset targetEnd)
		{
			SleepTimerClockPicker.SelectedTime = new TimeSpan(targetEnd.Hour, targetEnd.Minute, 0);
		}

		UpdateSleepTimerClockPreview();
	}

	private void SleepTimerClockPicker_SelectedTimeChanged(TimePicker sender, TimePickerSelectedValueChangedEventArgs args)
	{
		UpdateSleepTimerClockPreview();
	}

	private void UpdateSleepTimerClockPreview()
	{
		if (SleepTimerClockPreviewText == null)
			return;

		var selectedTime = SleepTimerClockPicker.SelectedTime ?? SleepTimerClockPicker.Time;
		var nowLocal = DateTime.Now;
		var targetLocal = nowLocal.Date.Add(selectedTime);
		bool isTomorrow = targetLocal <= nowLocal;
		if (isTomorrow)
			targetLocal = targetLocal.AddDays(1);

		var remaining = targetLocal - nowLocal;
		int totalMinutes = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
		int hours = totalMinutes / 60;
		int minutes = totalMinutes % 60;

		string durationText = hours > 0
			? (minutes > 0 ? $"{hours}h {minutes}m" : $"{hours}h")
			: $"{minutes}m";

		SleepTimerClockPreviewText.Text = isTomorrow
			? $"Triggers in {durationText} (tomorrow)"
			: $"Triggers in {durationText}";
	}

	private void SleepTimerClockStartButton_Click(object sender, RoutedEventArgs e)
	{
		var selectedTime = SleepTimerClockPicker.SelectedTime ?? SleepTimerClockPicker.Time;
		SleepTimerService.Instance.StartAtClockTime(selectedTime);
		SleepTimerFlyout.Hide();
	}

	private void SleepTimerPresetButton_Click(object sender, RoutedEventArgs e)
	{
		if (sender is Button button && int.TryParse(button.Tag?.ToString(), out int minutes) && minutes > 0)
		{
			SleepTimerMinutesBox.Value = minutes;
			SleepTimerService.Instance.StartTimer(TimeSpan.FromMinutes(minutes));
			SleepTimerFlyout.Hide();
		}
	}

	private void SleepTimerStartButton_Click(object sender, RoutedEventArgs e)
	{
		double rawMinutes = SleepTimerMinutesBox.Value;
		if (double.IsNaN(rawMinutes) || rawMinutes < 1)
		{
			SleepTimerMinutesBox.Value = 1;
			rawMinutes = 1;
		}

		int minutes = Math.Clamp((int)Math.Round(rawMinutes), 1, 1440);
		SleepTimerMinutesBox.Value = minutes;
		SleepTimerService.Instance.StartTimer(TimeSpan.FromMinutes(minutes));
		SleepTimerFlyout.Hide();
	}

	private void SleepTimerWaitForSongToggle_Toggled(object sender, RoutedEventArgs e)
	{
		if (_isUpdatingSleepTimerToggles)
			return;

		SleepTimerService.Instance.WaitForSongEnd = SleepTimerWaitForSongToggle.IsOn;
	}

	private void SleepTimerCloseAppToggle_Toggled(object sender, RoutedEventArgs e)
	{
		if (_isUpdatingSleepTimerToggles)
			return;

		SleepTimerService.Instance.CloseAppOnEnd = SleepTimerCloseAppToggle.IsOn;
	}

	private void SleepTimerReduceButton_Click(object sender, RoutedEventArgs e)
	{
		SleepTimerService.Instance.Reduce(TimeSpan.FromMinutes(5));
	}

	private void SleepTimerExtendButton_Click(object sender, RoutedEventArgs e)
	{
		SleepTimerService.Instance.Extend(TimeSpan.FromMinutes(5));
	}

	private void SleepTimerCancelButton_Click(object sender, RoutedEventArgs e)
	{
		SleepTimerService.Instance.Cancel();
	}

	private void UpdateSleepTimerButtonState()
	{
		var sleepTimer = SleepTimerService.Instance;
		bool isActive = sleepTimer.IsActive;

		SleepTimerTitleBarText.Text = sleepTimer.TitleBarText;
		SleepTimerTitleBarText.Visibility = isActive && !string.IsNullOrEmpty(sleepTimer.TitleBarText)
			? Visibility.Visible
			: Visibility.Collapsed;

		var styleKey = isActive ? "AccentButtonStyle" : "SubtleButtonStyle";
		if (Application.Current.Resources.TryGetValue(styleKey, out var styleObj) && styleObj is Style style)
		{
			SleepTimerButton.Style = style;
		}

		ToolTipService.SetToolTip(
			SleepTimerButton,
			isActive
				? (sleepTimer.IsWaitingForSongEnd ? "Sleep Timer: Waiting for current song to end" : $"Sleep Timer: {sleepTimer.CountdownText} remaining")
				: "Sleep Timer");

		if (SleepTimerActivePanel != null)
		{
			SleepTimerActivePanel.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
			if (isActive)
			{
				string actionVerb = sleepTimer.CloseAppOnEnd ? "close app" : "pause playback";
				if (sleepTimer.IsWaitingForSongEnd)
				{
					SleepTimerActiveStatusText.Text = "Waiting for current song...";
					SleepTimerActiveSubtitleText.Text = $"Will {actionVerb} after this song ends";
					SleepTimerReduceButton.Visibility = Visibility.Collapsed;
					SleepTimerExtendButton.Visibility = Visibility.Collapsed;
				}
				else
				{
					SleepTimerActiveStatusText.Text = $"{sleepTimer.CountdownText} remaining";
					string targetTimeText = sleepTimer.TargetEndTime?.ToString("t") ?? string.Empty;
					SleepTimerActiveSubtitleText.Text = string.IsNullOrEmpty(targetTimeText)
						? $"Will {actionVerb}"
						: $"Will {actionVerb} at {targetTimeText}";
					SleepTimerReduceButton.Visibility = Visibility.Visible;
					SleepTimerReduceButton.IsEnabled = sleepTimer.RemainingTime > TimeSpan.FromMinutes(5);
					SleepTimerExtendButton.Visibility = Visibility.Visible;
					SleepTimerExtendButton.IsEnabled = sleepTimer.RemainingTime < SleepTimerService.MaxDuration;
				}
			}
		}
	}

	private void InitializeVolumeSliderAndService()
	{
		if (bool.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.UseSystemVolumeStatus)]?.ToString() ?? "true"))
			SwitchToSystemVolumeSliderControl();
		else
			SwitchToAppVolumeSliderControl();

		// Volume/mute notifications only fire on an actual level change, not on a device switch, so
		// without this the slider keeps showing the old device's volume after the output changes.
		App.Current.AudioService.DeviceChanged += RefreshVolumeSliderFromService;

		VolumeSlider.ValueChanged += VolumeSlider_ValueChanged;
		_appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(App.Hwnd));
		_appWindow.Changed -= OnAppWindowChanged;
		_appWindow.Changed += OnAppWindowChanged;
		VolumeSlider.Loaded += (s, e) => UpdateDragRects();
	}

	private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
	{
		if (args.DidSizeChange || args.DidPresenterChange || args.DidVisibilityChange)
		{
			ScheduleTitleBarUpdate();
		}
	}

	private void ScheduleTitleBarUpdate()
	{
		if (_isTitleBarUpdateQueued)
			return;

		_isTitleBarUpdateQueued = true;
		DispatcherQueue.TryEnqueue(() =>
		{
			_isTitleBarUpdateQueued = false;
			if (!IsWindowReadyForTitleBarUpdates())
				return;

			UpdateTitleBarPadding();
			UpdateTitleBarLayout();
			UpdateDragRects();
		});
	}

	private bool IsWindowReadyForTitleBarUpdates()
	{
		if (_appWindow == null || AppTitleBar.XamlRoot == null)
			return false;

		try
		{
			if (!_appWindow.IsVisible)
				return false;

			if (_appWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped &&
			    ((OverlappedPresenter)_appWindow.Presenter).State == OverlappedPresenterState.Minimized)
				return false;
		}
		catch (System.Runtime.InteropServices.COMException)
		{
			return false;
		}

		return true;
	}

	private void AppTitleBar_Loaded(object sender, RoutedEventArgs e)
	{
		if (VisualTreeHelper.GetChildrenCount(AppTitleBar) > 0 &&
		    VisualTreeHelper.GetChild(AppTitleBar, 0) is FrameworkElement layoutRoot)
		{
			_titleBarRightPaddingColumn = layoutRoot.FindName("RightPaddingColumn") as ColumnDefinition;
			_titleBarContentPresenterGrid = layoutRoot.FindName("PART_ContentPresenterGrid") as FrameworkElement;
			_titleBarContentPresenter = layoutRoot.FindName("PART_ContentPresenter") as ContentPresenter;
			_titleBarBackButton = layoutRoot.FindName("PART_BackButton") as FrameworkElement;
			_titleBarPaneToggleButton = layoutRoot.FindName("PART_PaneToggleButton") as FrameworkElement;
		}

		if (AppTitleBar.XamlRoot != null && !ReferenceEquals(_hookedXamlRoot, AppTitleBar.XamlRoot))
		{
			if (_hookedXamlRoot != null)
				_hookedXamlRoot.Changed -= OnTitleBarXamlRootChanged;
			_hookedXamlRoot = AppTitleBar.XamlRoot;
			_hookedXamlRoot.Changed += OnTitleBarXamlRootChanged;
		}

		ScheduleTitleBarUpdate();
	}

	private void AppTitleBar_SizeChanged(object sender, SizeChangedEventArgs e)
	{
		ScheduleTitleBarUpdate();
	}

	private void OnTitleBarXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
	{
		ScheduleTitleBarUpdate();
	}

	private void TitleBarContentHost_SizeChanged(object sender, SizeChangedEventArgs e)
	{
		ScheduleTitleBarUpdate();
	}

	private void SearchBox_SizeChanged(object sender, SizeChangedEventArgs e)
	{
		ScheduleTitleBarUpdate();
	}

	private void TitleBarRightControls_SizeChanged(object sender, SizeChangedEventArgs e)
	{
		ScheduleTitleBarUpdate();
	}

	private void UpdateTitleBarPadding()
	{
		if (!IsWindowReadyForTitleBarUpdates() || _appWindow == null || AppTitleBar.XamlRoot == null)
			return;

		// WinUI 3 TitleBar can enter Compact state and reset HorizontalAlignment to Left; keep it stretched.
		if (_titleBarContentPresenter != null && _titleBarContentPresenter.HorizontalAlignment != HorizontalAlignment.Stretch)
			_titleBarContentPresenter.HorizontalAlignment = HorizontalAlignment.Stretch;

		// Workaround for WinUI 3 TitleBar high-DPI RightPaddingColumn over-reservation (microsoft-ui-xaml#10344).
		if (_titleBarRightPaddingColumn != null)
		{
			double scale = AppTitleBar.XamlRoot.RasterizationScale;
			int rightInset = _appWindow.TitleBar.RightInset;
			if (scale > 0 && rightInset >= 0)
			{
				double expectedWidth = rightInset / scale;
				if (!_titleBarRightPaddingColumn.Width.IsAbsolute ||
				    Math.Abs(_titleBarRightPaddingColumn.Width.Value - expectedWidth) > 0.5)
				{
					_titleBarRightPaddingColumn.Width = new GridLength(expectedWidth);
				}
			}
		}
	}

	private void UpdateTitleBarLayout()
	{
		if (!IsWindowReadyForTitleBarUpdates())
			return;

		double titleBarWidth = AppTitleBar.ActualWidth;
		double hostWidth = _titleBarContentPresenterGrid?.ActualWidth > 0
			? _titleBarContentPresenterGrid.ActualWidth
			: TitleBarContentHost.ActualWidth;
		double searchWidth = SearchBox.ActualWidth;
		double controlsWidth = TitleBarRightControls.ActualWidth;

		if (titleBarWidth <= 0 || hostWidth <= 0 || searchWidth <= 0 || controlsWidth <= 0)
			return;

		const double minGap = 8;
		const double rightEdgeBuffer = 8;

		// Center SearchBox relative to the content area to the right of the closed navigation pane.
		double hostOffsetX = TitleBarContentHost.TransformToVisual(AppTitleBar).TransformPoint(new Point(0, 0)).X;
		double closedPaneWidth = NavView.CompactPaneLength;
		double contentCenterX = closedPaneWidth + ((titleBarWidth - closedPaneWidth) / 2);
		double centeredSearchLeft = Math.Max(0, contentCenterX - (searchWidth / 2) - hostOffsetX);
		double maxSearchLeft = Math.Max(0, hostWidth - rightEdgeBuffer - controlsWidth - minGap - searchWidth);
		double searchLeft = Math.Min(centeredSearchLeft, maxSearchLeft);

		double searchRight = searchLeft + searchWidth;
		double availableRightSpace = hostWidth - searchRight;
		double idealControlsLeft = searchRight + (availableRightSpace - controlsWidth) / 2;
		double maxControlsLeft = Math.Max(searchRight, hostWidth - rightEdgeBuffer - controlsWidth);
		double controlsLeft = Math.Clamp(idealControlsLeft, Math.Min(searchRight + minGap, maxControlsLeft), maxControlsLeft);

		if (Math.Abs(SearchBox.Margin.Left - searchLeft) > 0.5)
			SearchBox.Margin = new Thickness(searchLeft, 0, 0, 0);

		if (Math.Abs(TitleBarRightControls.Margin.Left - controlsLeft) > 0.5)
			TitleBarRightControls.Margin = new Thickness(controlsLeft, 0, 0, 0);
	}

	public void SwitchToSystemVolumeSliderControl()
	{
		var audioService = App.Current.AudioService;

		audioService.SystemVolumeChanged -= OnVolumeChanged;
		audioService.AppVolumeChanged -= OnVolumeChanged;

		audioService.SystemVolumeChanged += OnVolumeChanged;

		RefreshVolumeSliderFromService();
	}

	public void SwitchToAppVolumeSliderControl()
	{
		var audioService = App.Current.AudioService;

		audioService.SystemVolumeChanged -= OnVolumeChanged;
		audioService.AppVolumeChanged -= OnVolumeChanged;

		audioService.AppVolumeChanged += OnVolumeChanged;

		RefreshVolumeSliderFromService();
	}

	private void RefreshVolumeSliderFromService()
	{
		DispatcherQueue.TryEnqueue(() =>
		{
			var audioService = App.Current.AudioService;
			var useSystemVolume = bool.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.UseSystemVolumeStatus)]?.ToString() ?? "true");

			var volume = useSystemVolume ? audioService.GetVolume() : audioService.GetAppVolume();
			var isMuted = useSystemVolume ? audioService.IsMuted() : audioService.IsAppMuted();

			_isUpdatingSlider = true;
			VolumeSlider.Value = volume;
			_isUpdatingSlider = false;

			VolumeButtonGlyph.Glyph = isMuted ? "\uE74F" : volume <= 0 ? "\uE992" : volume < 33 ? "\uE993" : volume < 66 ? "\uE994" : "\uE995";
		});
	}

	private void UpdateDragRects()
	{
		if (!IsWindowReadyForTitleBarUpdates() || AppTitleBar.XamlRoot == null)
			return;

		var xamlRoot = AppTitleBar.XamlRoot;
		var scale = xamlRoot.RasterizationScale;
		if (scale <= 0 || double.IsNaN(scale) || double.IsInfinity(scale))
			return;

		int maxWidth = (int)Math.Ceiling(xamlRoot.Size.Width * scale);
		int maxHeight = (int)Math.Ceiling(xamlRoot.Size.Height * scale);
		if (maxWidth <= 0 || maxHeight <= 0)
			return;

		var rects = new List<RectInt32>();

		void AddIfVisible(FrameworkElement? element)
		{
			if (element != null &&
			    element.Visibility == Visibility.Visible &&
			    element.ActualWidth > 0 &&
			    element.ActualHeight > 0 &&
			    TryGetRectForElement(element, scale, maxWidth, maxHeight, out var rect))
			{
				rects.Add(rect);
			}
		}

		AddIfVisible(_titleBarBackButton);
		AddIfVisible(_titleBarPaneToggleButton);
		AddIfVisible(SearchBox);
		AddIfVisible(ThemeButton);
		AddIfVisible(SleepTimerButton);
		AddIfVisible(volumeMuteButton);
		AddIfVisible(VolumeSlider);

		var rectArray = rects.ToArray();
		if (rectArray.AsSpan().SequenceEqual(_lastPassthroughRects))
			return;

		_lastPassthroughRects = rectArray;
		try
		{
			var nonClientSource = InputNonClientPointerSource.GetForWindowId(Win32Interop.GetWindowIdFromWindow(App.Hwnd));
			if (rectArray.Length == 0)
				nonClientSource.ClearRegionRects(NonClientRegionKind.Passthrough);
			else
				nonClientSource.SetRegionRects(NonClientRegionKind.Passthrough, rectArray);
		}
		catch (System.Runtime.InteropServices.COMException)
		{
			// Ignore transient windowing errors during teardown or state transitions.
		}
	}

	private static bool TryGetRectForElement(FrameworkElement element, double scale, int maxWidth, int maxHeight, out RectInt32 rect)
	{
		rect = default;
		var transform = element.TransformToVisual(null);
		var bounds = transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

		if (double.IsNaN(bounds.X) || double.IsNaN(bounds.Y) || double.IsNaN(bounds.Width) || double.IsNaN(bounds.Height) ||
		    double.IsInfinity(bounds.X) || double.IsInfinity(bounds.Y) || double.IsInfinity(bounds.Width) || double.IsInfinity(bounds.Height))
			return false;

		int left = Math.Clamp((int)Math.Floor(bounds.X * scale), 0, maxWidth);
		int top = Math.Clamp((int)Math.Floor(bounds.Y * scale), 0, maxHeight);
		int right = Math.Clamp((int)Math.Ceiling((bounds.X + bounds.Width) * scale), 0, maxWidth);
		int bottom = Math.Clamp((int)Math.Ceiling((bounds.Y + bounds.Height) * scale), 0, maxHeight);

		int width = right - left;
		int height = bottom - top;
		if (width <= 0 || height <= 0)
			return false;

		rect = new RectInt32(left, top, width, height);
		return true;
	}

	private void VolumeMuteButton_Click(object sender, RoutedEventArgs e)
	{
		var audioService = App.Current.AudioService;

		if (bool.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.UseSystemVolumeStatus)]?.ToString() ?? "true"))
			audioService.SetMute(!audioService.IsMuted());
		else
			audioService.SetAppMute(!audioService.IsAppMuted());
	}

	private void VolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
	{
		if (_isUpdatingSlider) return;

		var slider = sender as Slider;
		if (slider == null) return;

		if (bool.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.UseSystemVolumeStatus)]?.ToString() ?? "true"))
			App.Current.AudioService.SetVolume(slider.Value);
		else
			App.Current.AudioService.SetAppVolume(slider.Value);
	}

	private void OnVolumeChanged(double volume, bool isMuted)
	{
		DispatcherQueue.TryEnqueue(() =>
		{
			_isUpdatingSlider = true;
			VolumeSlider.Value = volume;
			_isUpdatingSlider = false;

			VolumeButtonGlyph.Glyph = isMuted ? "\uE74F" : volume <= 0 ? "\uE992" : volume < 33 ? "\uE993" : volume < 66 ? "\uE994" : "\uE995";

			if (!bool.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.PauseOnMuteStatus)]?.ToString() ?? "true"))
				return;

			if (isMuted && MusicPlayer.Instance.IsPlaying && !_pausedByVolume0)
			{
				_pausedByMute = true;
				MusicPlayer.Instance.Pause();
				return;
			}

			if (volume == 0 && MusicPlayer.Instance.IsPlaying && !_pausedByMute)
			{
				_pausedByVolume0 = true;
				MusicPlayer.Instance.Pause();
				return;
			}

			if (!bool.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.ResumeOnUnmuteStatus)]?.ToString() ?? "true"))
				return;

			if ((!isMuted && _pausedByMute) || (volume > 0 && _pausedByVolume0))
			{
				_pausedByMute = false;
				_pausedByVolume0 = false;
				MusicPlayer.Instance.Play();
				return;
			}
		});
	}

	private void ArtistTextBox_GotFocus(object sender, RoutedEventArgs e)
	{
		ArtistTeachingTip.IsOpen = true;
	}

	private void ArtistTextBox_LostFocus(object sender, RoutedEventArgs e)
	{
		ArtistTeachingTip.IsOpen = false;
	}

	private void EditInfoSaveButtonEnableUpdate()
	{
		EditSongInfo.IsPrimaryButtonEnabled = CoverArtChanged.Visibility == Visibility.Visible ||
											  TitleChanged.Visibility == Visibility.Visible ||
											  ArtistChanged.Visibility == Visibility.Visible ||
											  AlbumChanged.Visibility == Visibility.Visible ||
											  GenreChanged.Visibility == Visibility.Visible ||
											  YearChanged.Visibility == Visibility.Visible ||
											  TrackChanged.Visibility == Visibility.Visible ||
											  LyricsChanged.Visibility == Visibility.Visible;
	}

	private async void BrowseCoverArtButton_Click(object sender, RoutedEventArgs e)
	{
		var filePicker = new FileOpenPicker((sender as Button)!.XamlRoot.ContentIslandEnvironment.AppWindowId);
		filePicker.ViewMode = PickerViewMode.Thumbnail;
		filePicker.SuggestedStartLocation = PickerLocationId.Downloads;
		filePicker.CommitButtonText = "Select Cover Art";
		filePicker.Title = "Select Cover Art";

		filePicker.FileTypeChoices.Add("Image Files", new List<string>() { ".jpg", ".jpeg", ".png", ".gif" });
		filePicker.FileTypeChoices.Add("JPEG Images", new List<string>() { ".jpg", ".jpeg" });
		filePicker.FileTypeChoices.Add("PNG Images", new List<string>() { ".png" });
		filePicker.FileTypeChoices.Add("GIF Images", new List<string>() { ".gif" });

		var imageFile = await filePicker.PickSingleFileAsync();
		if (imageFile != null)
		{
			StorageFile file = await StorageFile.GetFileFromPathAsync(imageFile.Path);
			BitmapImage bitmapImage;
			using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read);
			bitmapImage = new BitmapImage();
			await bitmapImage.SetSourceAsync(stream);

			var coverArtImagePixelWidth = bitmapImage.PixelWidth;
			var coverArtImagePixelHeight = bitmapImage.PixelHeight;
			var coverArtAspectRatio = coverArtImagePixelWidth > 0 && coverArtImagePixelHeight > 0 ? (double)coverArtImagePixelWidth / coverArtImagePixelHeight : 1.0;
			double targetHeight = 250;
			double targetWidth = coverArtAspectRatio * targetHeight;

			CoverArtImage.Height = targetHeight;
			CoverArtImage.Width = targetWidth;
			CoverArtImage.Source = bitmapImage;
			CoverArtImage.Visibility = Visibility.Visible;
			CoverArtPlaceholder.Visibility = Visibility.Collapsed;
			CoverArtChanged.Visibility = Visibility.Visible;

			_frontCoverArtPath = imageFile.Path;

			EditInfoSaveButtonEnableUpdate();
		}
	}

	private void RemoveCoverArtButton_Click(object sender, RoutedEventArgs e)
	{
		CoverArtImage.Visibility = Visibility.Collapsed;
		CoverArtImage.Source = null;
		CoverArtPlaceholder.Visibility = Visibility.Visible;
		_frontCoverArtPath = null;
		CoverArtChanged.Visibility = _hasOriginalCover ? Visibility.Visible : Visibility.Collapsed;
		EditInfoSaveButtonEnableUpdate();
	}

	private void TitleTextBox_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (_songData is not null)
		{
			TitleChanged.Visibility = TitleTextBox.Text != _songData.Title ? Visibility.Visible : Visibility.Collapsed;
			EditInfoSaveButtonEnableUpdate();
		}
	}

	private void ArtistTextBox_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (_songData is not null)
		{
			ArtistChanged.Visibility = ArtistTextBox.Text != _songData.Artists ? Visibility.Visible : Visibility.Collapsed;
			EditInfoSaveButtonEnableUpdate();
		}
	}

	private void AlbumTextBox_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (_songData is not null)
		{
			AlbumChanged.Visibility = AlbumTextBox.Text != _songData.Album ? Visibility.Visible : Visibility.Collapsed;
			EditInfoSaveButtonEnableUpdate();
		}
	}

	private void GenreAutoSuggestBox_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (_songData is not null)
		{
			GenreChanged.Visibility = GenreAutoSuggestBox.Text != _songData.Genre ? Visibility.Visible : Visibility.Collapsed;
			EditInfoSaveButtonEnableUpdate();
		}
	}

	private void LyricsTextBox_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (_songData is not null)
		{
			LyricsChanged.Visibility = LyricsTextBox.Text != _songData.Lyrics ? Visibility.Visible : Visibility.Collapsed;
			EditInfoSaveButtonEnableUpdate();
		}
	}

	private void YearNumberBox_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (sender is TextBox textBox)
		{
			string newText = textBox.Text;

			string filtered = new string(newText.Where(char.IsDigit).ToArray());

			if (filtered.Length > 4)
				filtered = filtered.Substring(0, 4);

			if (newText != filtered)
			{
				int caretPos = textBox.SelectionStart;
				textBox.Text = filtered;

				textBox.SelectionStart = Math.Min(caretPos, filtered.Length);
			}

			if (_songData is not null)
			{
				YearChanged.Visibility = YearNumberBox.Text != _songData.Year && (YearNumberBox.Text.Length == 4 || string.IsNullOrEmpty(YearNumberBox.Text)) ? Visibility.Visible : Visibility.Collapsed;
				EditInfoSaveButtonEnableUpdate();
			}
		}
	}

	private void TrackNumberBox_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (sender is TextBox textBox)
		{
			string newText = textBox.Text;

			string filtered = new string(newText.Where(char.IsDigit).ToArray());

			if (filtered.Length > 4)
				filtered = filtered.Substring(0, 4);

			if (newText != filtered)
			{
				int caretPos = textBox.SelectionStart;
				textBox.Text = filtered;

				textBox.SelectionStart = Math.Min(caretPos, filtered.Length);
			}

			if (_songData is not null)
			{
				var originalTrack = _songData.Track > 0 ? _songData.Track.Value.ToString() : string.Empty;
				TrackChanged.Visibility = TrackNumberBox.Text != originalTrack ? Visibility.Visible : Visibility.Collapsed;
				EditInfoSaveButtonEnableUpdate();
			}
		}
	}

	private async void OpenContainingFolderButton_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			StorageFile file = await StorageFile.GetFileFromPathAsync(SongPath.Text);
			var options = new FolderLauncherOptions();
			options.ItemsToSelect.Add(file);

			StorageFolder folder = await file.GetParentAsync();
			await Launcher.LaunchFolderAsync(folder, options);
		}
		catch (Exception)
		{
			GlobalNotification.Error("Could not open containing folder. The file may have been moved or deleted.", subTitle: "File Explorer", duration: TimeSpan.FromSeconds(12));
		}
	}

	private void AlbumTextBox_GotFocus(object sender, RoutedEventArgs e)
	{
		AlbumTeachingTipContent.Inlines.Clear();

		AlbumTeachingTipContent.Inlines.Add(new Run { Text = "• " });
		AlbumTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Type" });
		AlbumTeachingTipContent.Inlines.Add(new Run { Text = " and/or Press " });
		AlbumTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Right Arrow (→)" });
		AlbumTeachingTipContent.Inlines.Add(new Run { Text = " to preview suggestions." });
		AlbumTeachingTipContent.Inlines.Add(new LineBreak());

		AlbumTeachingTipContent.Inlines.Add(new Run { Text = "• Press " });
		AlbumTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Up (↑)" });
		AlbumTeachingTipContent.Inlines.Add(new Run { Text = " / " });
		AlbumTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Down (↓)" });
		AlbumTeachingTipContent.Inlines.Add(new Run { Text = " to cycle suggestions." });
		AlbumTeachingTipContent.Inlines.Add(new LineBreak());

		AlbumTeachingTipContent.Inlines.Add(new Run { Text = "• Press " });
		AlbumTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Right Arrow (→)" });
		AlbumTeachingTipContent.Inlines.Add(new Run { Text = " to accept." });

		AlbumTeachingTip.IsOpen = true;
	}

	private void AlbumTextBox_LostFocus(object sender, RoutedEventArgs e)
	{
		AlbumTeachingTip.IsOpen = false;
	}

	private void GenreAutoSuggestBox_GotFocus(object sender, RoutedEventArgs e)
	{
		GenreTeachingTipContent.Inlines.Clear();

		GenreTeachingTipContent.Inlines.Add(new Run { Text = "• " });
		GenreTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Type" });
		GenreTeachingTipContent.Inlines.Add(new Run { Text = " and/or Press " });
		GenreTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Right Arrow (→)" });
		GenreTeachingTipContent.Inlines.Add(new Run { Text = " to preview suggestions." });
		GenreTeachingTipContent.Inlines.Add(new LineBreak());

		GenreTeachingTipContent.Inlines.Add(new Run { Text = "• Press " });
		GenreTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Up (↑)" });
		GenreTeachingTipContent.Inlines.Add(new Run { Text = " / " });
		GenreTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Down (↓)" });
		GenreTeachingTipContent.Inlines.Add(new Run { Text = " to cycle suggestions." });
		GenreTeachingTipContent.Inlines.Add(new LineBreak());

		GenreTeachingTipContent.Inlines.Add(new Run { Text = "• Press " });
		GenreTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Right Arrow (→)" });
		GenreTeachingTipContent.Inlines.Add(new Run { Text = " to accept." });

		GenreTeachingTip.IsOpen = true;
	}

	private void GenreAutoSuggestBox_LostFocus(object sender, RoutedEventArgs e)
	{
		GenreTeachingTip.IsOpen = false;
	}

	private void PopulateArtistTeachingTip(List<ArtistSplitRule> splitters)
	{
		var activeDelimiters = splitters
			.Where(s => s.Active == true)
			.Select(s => s.IsRegex == true ? ToReadable(s.Pattern) : s.Pattern)
			.ToList();

		ArtistTeachingTipContent.Inlines.Clear();

		ArtistTeachingTipContent.Inlines.Add(new Run { Text = "• " });
		ArtistTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Type" });
		ArtistTeachingTipContent.Inlines.Add(new Run { Text = " and/or Press " });
		ArtistTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Right Arrow (→)" });
		ArtistTeachingTipContent.Inlines.Add(new Run { Text = " to preview suggestions." });
		ArtistTeachingTipContent.Inlines.Add(new LineBreak());

		ArtistTeachingTipContent.Inlines.Add(new Run { Text = "• Press " });
		ArtistTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Up (↑)" });
		ArtistTeachingTipContent.Inlines.Add(new Run { Text = " / " });
		ArtistTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Down (↓)" });
		ArtistTeachingTipContent.Inlines.Add(new Run { Text = " to cycle suggestions." });
		ArtistTeachingTipContent.Inlines.Add(new LineBreak());

		ArtistTeachingTipContent.Inlines.Add(new Run { Text = "• Press " });
		ArtistTeachingTipContent.Inlines.Add(new Run { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "Right Arrow (→)" });
		ArtistTeachingTipContent.Inlines.Add(new Run { Text = " to accept." });
		ArtistTeachingTipContent.Inlines.Add(new LineBreak());


		ArtistTeachingTipContent.Inlines.Add(new LineBreak());
		ArtistTeachingTipContent.Inlines.Add(new Run { Text = "For multiple artists, separate with:" });

		int row = 0;
		for (int i = 0; i < activeDelimiters.Count; i++)
		{
			int col = i % 2;
			if (col == 0)
			{
				DelimitersGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			}

			var tb = new TextBlock();
			tb.Inlines.Add(new Run { Text = "•  " });
			tb.Inlines.Add(new Run { Text = activeDelimiters[i], FontWeight = Microsoft.UI.Text.FontWeights.Bold });

			Grid.SetRow(tb, row);
			Grid.SetColumn(tb, col);
			DelimitersGrid.Children.Add(tb);

			if (col == 1) row++;
		}
	}

	private string ToReadable(string regexPattern)
	{
		// \bfeat\.?\s+ → "feat."  |  \band\b → "and"  |  \bx\b → "x"
		var result = EscapedWordOrSpaceRegex().Replace(regexPattern, "").Trim();
		result = result.Replace(@"\.", ".");   // keep the actual dot
		result = result.Replace(@"?", "");     // remove regex quantifier ?
		return result;
	}

	public async void StoreRating(bool userInvoked = false)
	{
		try
		{
			if (!userInvoked && !await DatabaseHelper.Instance.CheckIfTotalPlayTimeIsAbove1Hour())
				return;

			var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
			var _storeContext = StoreContext.GetDefault();

			WinRT.Interop.InitializeWithWindow.Initialize(_storeContext, App.Hwnd);

			var result = await _storeContext.RequestRateAndReviewAppAsync();

			if (result.Status == StoreRateAndReviewStatus.Error || result.Status == StoreRateAndReviewStatus.NetworkError)
				await LaunchStoreFallbackAsync();
			else if (result.Status == StoreRateAndReviewStatus.Succeeded)
				localSettings.Values[nameof(LocalSave.GivenStoreRating)] = true;
			else if (result.Status == StoreRateAndReviewStatus.CanceledByUser)
				localSettings.Values[nameof(LocalSave.GivenStoreRating)] = false;
		}
		catch
		{
			await LaunchStoreFallbackAsync();
		}
	}

	private static async Task LaunchStoreFallbackAsync()
	{
		await Windows.System.Launcher.LaunchUriAsync(new Uri("https://apps.microsoft.com/detail/9PCCNQZTD6PX?mode=full"));
	}

	private bool _externalActivationsReady;
	private bool _isDrainingExternalActivations;

	/// <summary>
	/// Drains buffered and incoming external activations strictly in FIFO order.
	/// Must be called on the UI thread.
	/// </summary>
	public async Task DrainExternalActivationsAsync()
	{
		if (!_externalActivationsReady || _isDrainingExternalActivations)
			return;

		_isDrainingExternalActivations = true;
		try
		{
			while (App.TryDequeueExternalActivation(out var pending))
			{
				try
				{
					await HandleExternalActivationAsync(pending.Action, pending.Paths);
				}
				catch (Exception ex)
				{
					System.Diagnostics.Debug.WriteLine($"External activation '{pending.Action}' failed: {ex.Message}");
				}
			}
		}
		finally
		{
			_isDrainingExternalActivations = false;
		}
	}

	/// <summary>
	/// Handles external activations forwarded from File Explorer context menu actions.
	/// </summary>
	public async Task HandleExternalActivationAsync(string action, string[] paths)
	{
		if (paths.Length == 0 && action != "OPEN")
			return;

		switch (action)
		{
			case "PLAY":
			{
				var files = await ResolveAudioFilesAsync(paths);
				if (files.Count == 0)
				{
					GlobalNotification.Warning("No supported audio files found in selection.", subTitle: "Play with Tunetastic");
					return;
				}
				await EnsureExternalSongsSavedAsync(files, forPlaySession: true);
				Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "ExternalSelection";
				MusicPlayer.Instance.LoadPlaylist(files, files[0], play: true, origin: files.Count == 1 ? PlayOrigin.DirectPick : PlayOrigin.AutoAdvance);
				break;
			}
			case "QUEUE":
			{
				var files = await ResolveAudioFilesAsync(paths);
				if (files.Count == 0)
				{
					GlobalNotification.Warning("No supported audio files found in selection.", subTitle: "Add to Queue");
					return;
				}
				var existingInDb = (await DatabaseHelper.Instance.FilterExistingSongs(files))
					.ToHashSet(StringComparer.OrdinalIgnoreCase);
				var externalFiles = files.Where(f => !existingInDb.Contains(f)).ToList();

				await EnsureExternalSongsSavedAsync(externalFiles, forPlaySession: false);
				await DatabaseHelper.Instance.AddSongsToQueuedPlayingList(
					files.Select(f => (f, !existingInDb.Contains(f))));

				GlobalNotification.Info($"Added {files.Count} track(s) to queue.", subTitle: "Queue");
				break;
			}
			case "ADD_LIBRARY":
			{
				await AddFoldersToLibraryAsync(paths);
				break;
			}
		}
	}

	private static async Task<List<string>> ResolveAudioFilesAsync(string[] paths)
	{
		var enabledExtensions = (await LibraryScanner.GetEnabledExtensions())
			.ToHashSet(StringComparer.OrdinalIgnoreCase);

		var result = new List<string>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var options = new EnumerationOptions
		{
			RecurseSubdirectories = true,
			IgnoreInaccessible = true,
			MaxRecursionDepth = 128
		};

		foreach (var raw in paths)
		{
			if (string.IsNullOrWhiteSpace(raw))
				continue;

			if (File.Exists(raw))
			{
				if (enabledExtensions.Contains(Path.GetExtension(raw)) && seen.Add(raw))
					result.Add(raw);
			}
			else if (Directory.Exists(raw))
			{
				try
				{
					foreach (var file in Directory.EnumerateFiles(raw, "*.*", options))
					{
						if (enabledExtensions.Contains(Path.GetExtension(file)) && seen.Add(file))
							result.Add(file);
					}
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					GlobalNotification.Warning($"Skipped folder \"{raw}\": {ex.Message}", subTitle: "External Activation");
				}
			}
		}

		return result;
	}

	private static async Task EnsureExternalSongsSavedAsync(List<string> filePaths, bool forPlaySession)
	{
		if (filePaths.Count == 0)
			return;

		var existing = (await DatabaseHelper.Instance.FilterExistingSongs(filePaths))
			.ToHashSet(StringComparer.OrdinalIgnoreCase);

		var toImport = new List<Song>();
		var librarySessionMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var path in filePaths)
		{
			if (existing.Contains(path))
			{
				if (forPlaySession)
				{
					librarySessionMarkers.Add(path);
					toImport.Add(new Song { Path = path });
				}
				continue;
			}

			try
			{
				var import = await CliMetadataReader.ReadAsync(path);
				toImport.Add(import.Song);
			}
			catch
			{
				// Skip unreadable files.
			}
		}

		if (toImport.Count > 0)
			await DatabaseHelper.Instance.UpsertExternalSongsAsync(toImport, forPlaySession, librarySessionMarkers);
	}

	public static async Task AddFoldersToLibraryAsync(string[] paths)
	{
		var existing = await DatabaseHelper.Instance.GetAllLibraries();
		var addedNames = new List<string>();

		foreach (var raw in paths)
		{
			if (!Directory.Exists(raw))
				continue;

			string normalized = Path.GetFullPath(raw);
			bool exists = existing.Any(l => string.Equals(Path.GetFullPath(l.Path), normalized, StringComparison.OrdinalIgnoreCase));
			if (!exists)
			{
				string folderName = DatabaseHelper.GetFolderDisplayName(normalized);
				await DatabaseHelper.Instance.AddOrUpdateLibrary(new LibraryModel { Name = folderName, Path = normalized });
				addedNames.Add(folderName);
			}
		}

		if (addedNames.Count > 0)
		{
			string message = addedNames.Count == 1
				? $"Folder \"{addedNames[0]}\" added. Run a Full Scan to include its tracks."
				: $"Folders ({string.Join(", ", addedNames)}) added. Run a Full Scan to include their tracks.";
			ShowNewLibraryScanNotification(message);
		}
		else
		{
			GlobalNotification.Info("Folder is already in your Tunetastic library.", subTitle: "Library");
		}
	}

	/// <summary>
	/// Shows a warning notification when external track(s) are added to a playlist,
	/// offering buttons to add their folder(s) to the library or ignore.
	/// </summary>
	public static void ShowExternalPlaylistAddedWarning(string message, string[] folderPaths)
	{
		var validFolders = folderPaths
			.Where(f => !string.IsNullOrWhiteSpace(f) && Directory.Exists(f))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToArray();

		NotificationAction[]? actions = validFolders.Length > 0
			? [
				new NotificationAction("Add Library Folder", () => _ = AddFoldersToLibraryAsync(validFolders), IsAccent: true),
				new NotificationAction("Ignore", () => { })
			]
			: [new NotificationAction("Ignore", () => { })];

		GlobalNotification.Warning(
			message,
			subTitle: "External Track Added",
			duration: TimeSpan.FromSeconds(15),
			key: "playlist-add",
			actions: actions);
	}

	public static void ShowNewLibraryScanNotification(string message = "New library folder added. Run a Full Scan to include its tracks.")
	{
		GlobalNotification.Attention(
			message,
			subTitle: "Library Scan Required",
			duration: TimeSpan.FromMinutes(1),
			key: "full-scan-needed",
			actions:
			[
				new NotificationAction("Scan Now", () => _ = LibraryScanner.RunFullScanAsync(), IsAccent: true)
			]);
	}
}
