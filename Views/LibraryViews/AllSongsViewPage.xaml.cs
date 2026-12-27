using System.Collections.ObjectModel;
using CommunityToolkit.WinUI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Documents;
using Tunetastic.Views.Common;

namespace Tunetastic.Views.LibraryViews;

/// <summary>
/// Represents a page in the application that displays a collection of all available songs.
/// </summary>
/// <remarks>
/// This class is a part of the library view system in the application and is designed to work with the application's song data.
/// It initializes a collection of songs upon construction and provides functionality to load the song collection as a playlist for playback.
/// </remarks>
public sealed partial class AllSongsViewPage : SongListPageBase
{
	/// <summary>
	/// Gets or sets the collection of all songs available in the application.
	/// </summary>
	/// <remarks>
	/// The <c>AllSongs</c> property holds an observable collection of <c>Song</c> objects, representing the full list
	/// of songs loaded from the application's data source. This property is primarily used to populate the user interface
	/// and manage interactions with the song list.
	/// The collection is initialized and populated when the page instance is created. This property is also bound to
	/// the <c>ListView</c> in the associated XAML to display the songs in the UI, allowing users to interact with
	/// individual items.
	/// </remarks>
	public ObservableCollection<Song> AllSongs => ViewModel.Songs;

	/// <inheritdoc/>
	protected override string PlaylistKey => "AllSongsViewPage";

	/// <inheritdoc/>
	protected override Button ShuffleAndPlayControl => ShuffleAndPlay;

	/// <inheritdoc/>
	protected override Button MoreButtonControl => MoreButton;

	/// <summary>
	/// Determines the currently selected view style for the song collection display.
	/// </summary>
	/// <remarks>
	/// This method identifies the active view style based on the selection in the view style menu
	/// and returns the corresponding ListView instance. The supported view styles include
	/// "List View" and "Compact View", with "Compact View" being the default.
	/// </remarks>
	/// <returns>
	/// The <see cref="ListView"/> instance corresponding to the currently selected view style.
	/// </returns>
	protected override ListView GetCurrentViewStyle() => CurrentViewStyleText() switch
	{

		"List View" => AllSongsListView,
		"Compact View" => AllSongsCompactView,
		_ => AllSongsCompactView
	};

	// Forwarding shims so existing XAML event wiring keeps working unchanged.
	private void PlayAllButton_OnClick(object sender, RoutedEventArgs e) => PlayAll_OnClick(sender, e);

	private void ShuffleAndPlayButton_OnClick(object sender, RoutedEventArgs e) => ShuffleAndPlay_OnClick(sender, e);

	private void ListView_SelectionChanged(object sender, SelectionChangedEventArgs e) => SongListView_SelectionChanged(sender, e);
	private string? _searchResult = null;

	/// <summary>
	/// Represents a page for displaying and managing all available songs in the application.
	/// </summary>
	/// <remarks>
	/// This class is responsible for initializing and displaying a collection of songs. It provides functionalities
	/// such as managing the song list and integrating it as a playlist for playback. The page's content is dynamically
	/// updated through asynchronous operations.
	/// </remarks>
	public AllSongsViewPage()
	{
		this.InitializeComponent();
		_ = RunScanningAwareInit();
	}

	/// <inheritdoc/>
	protected override void OnInitializingContent()
	{
		AddGoToSettingsMessage();
		AllSongsListViewGrid.Visibility = Visibility.Collapsed;
		AllSongsCompactViewGrid.Visibility = Visibility.Collapsed;
	}

	/// <inheritdoc/>
	protected override Page CreateFreshPage() => new AllSongsViewPage();

	/// <inheritdoc/>
	protected override Task OnLibraryReadyAsync()
	{
		ViewButton.Visibility = Visibility.Visible;
		SortDropDown.Visibility = Visibility.Visible;
		PageButtons.Visibility = Visibility.Visible;
		UpdateAsPerLastViewStyle();
		UpdateAsPerLastSorting();
		return Task.CompletedTask;
	}

	/// <inheritdoc/>
	protected override List<string> EmptyLibraryMessages => GoToMessages;
	/// <inheritdoc/>
	protected override string BuildAddToPlaylistTooltip(bool multiSelect, string playList) =>
		$"Add {(multiSelect ? "selected songs/tracks" : "this song/track")} to {playList} playlist";

	private void MenuFlyout_Opened(object sender, object e) => MenuFlyoutOpened(sender, e);

	/// <summary>
	/// Updates the sorting preferences for the song list displayed on the AllSongsViewPage.
	/// </summary>
	/// <remarks>
	/// This method determines the sorting criteria and order (e.g., by title, artist, album, duration.)
	/// based on the user's saved preferences in local settings. It also updates the selection status
	/// of the UI elements corresponding to the sorting options and triggers the list update.
	/// </remarks>
	private void UpdateAsPerLastSorting()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		var sortBy = localSettings.Values[nameof(LocalSave.AllSongViewSortBy)]?.ToString() ?? "Title";
		var sortOrder = localSettings.Values[nameof(LocalSave.AllSongViewSortOrder)]?.ToString() ?? "Ascending";
		switch (sortBy)
		{
			case "Artists":
				ArtistsSort.IsChecked = true;
				break;

			case "Album":
				AlbumSort.IsChecked = true;
				break;

			case "Duration":
				DurationSort.IsChecked = true;
				break;

			case "Track":
				TrackSort.IsChecked = true;
				break;

			case "Title":
			default:
				TitleSort.IsChecked = true;
				break;
		}
		switch (sortOrder)
		{
			case "Descending":
				Descending.IsChecked = true;
				break;

			case "Ascending":
			default:
				Ascending.IsChecked = true;
				break;
		}
		_ = UpdateListBasedOnSorting();
	}

	/// <summary>
	/// Updates the current view style of the song collection display using the last saved preference.
	/// </summary>
	/// <remarks>
	/// This method retrieves the previously saved view style setting from the application's local settings and
	/// applies it to the song collection display. Supported view styles include "List View", "Compact View", and "Card View".
	/// If no preference is found, the default view style is set to "Compact View".
	/// </remarks>
	private void UpdateAsPerLastViewStyle()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		var viewStyle = localSettings.Values[nameof(LocalSave.AllSongViewStyle)]?.ToString() ?? "Compact View";
		switch (viewStyle)
		{
			case "List View":
				ListViewStyle.IsChecked = true;
				break;

			case "Compact View":
			default:
				CompactViewStyle.IsChecked = true;
				break;
		}
		_ = UpdateListBasedOnViewStyle();
	}

	/// <summary>
	/// Updates the UI elements and layout to match the current view style selected for displaying songs.
	/// </summary>
	/// <remarks>
	/// This method dynamically adjusts the visibility of UI components depending on the selected view style,
	/// such as "List View" or "Compact View". It also persists the user's selection in local settings for future sessions.
	/// Additionally, it attempts to scroll to a previously selected song after applying the view style changes.
	/// </remarks>
	/// <returns>
	/// A Task representing the asynchronous operation of updating the view style and scrolling to a specific song.
	/// </returns>
	private async Task UpdateListBasedOnViewStyle()
	{
		var viewStyle = ViewStyle.Items.OfType<RadioMenuFlyoutItem>().Where(item => item.GroupName == "View" && item.IsChecked).Select(item => item.Text).FirstOrDefault() ?? "Compact View";
		string? glyph = null;
		switch (viewStyle)
		{
			case "List View":
				AllSongsListViewGrid.Visibility = Visibility.Visible;
				AllSongsCompactViewGrid.Visibility = Visibility.Collapsed;
				glyph = "\uE8FD";
				break;

			case "Compact View":
			default:
				AllSongsListViewGrid.Visibility = Visibility.Collapsed;
				AllSongsCompactViewGrid.Visibility = Visibility.Visible;
				glyph = "\uE71D";
				break;
		}
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AllSongViewStyle)] = viewStyle;
		ViewButton.Content = new FontIcon() { Glyph = glyph };
		ToolTipService.SetToolTip(ViewButton, viewStyle);
		await ScrollToSong(selectedSong);       //somehow this doesn't work
		await Task.Delay(500);
		await ScrollToSong(selectedSong);
	}

	/// <summary>
	/// Updates the list of songs based on the selected sorting criteria and order.
	/// </summary>
	/// <remarks>
	/// This method processes the current sorting preferences, such as the column to sort by (e.g., Title, Artists, Album, or Duration)
	/// and the order (Ascending or Descending). It modifies the displayed song list accordingly and ensures the current selection remains intact.
	/// Additional functionality includes updating the user interface with the sorting details and storing the preferences
	/// in local application settings for persistence. The alphabet navigation is also refreshed with relevant data based on the sorting criteria.
	/// </remarks>
	private async Task UpdateListBasedOnSorting()
	{
		var song = selectedSong;
		var sortBy = Sort.Items.OfType<RadioMenuFlyoutItem>().Where(item => item.GroupName == "SortBy" && item.IsChecked).Select(item => item.Text).FirstOrDefault() ?? "Title";
		var orderBy = Sort.Items.OfType<RadioMenuFlyoutItem>().Where(item => item.GroupName == "Order" && item.IsChecked).Select(item => item.Text).FirstOrDefault() ?? "Ascending";
		bool AscOrder = orderBy == "Ascending";

		var newList = await DatabaseHelper.Instance.LoadSongsFromDB(Enum.Parse<SongProperty>(sortBy), AscOrder);
		AllSongs.Clear();
		AllSongs.AddRange(newList);
		newList = null;

		NavigationPanelEvaluate();

		var sortDropdownContent = new TextBlock();
		sortDropdownContent.Inlines.Add(new Run { Text = "Sort By: " });
		sortDropdownContent.Inlines.Add(new Run { Text = sortBy, FontWeight = Microsoft.UI.Text.FontWeights.Bold });
		sortDropdownContent.Inlines.Add(new Run { Text = $" {(AscOrder ? "⬆️" : "⬇️")}" });

		var orderDropdownTooltip = new TextBlock();
		orderDropdownTooltip.Inlines.Add(new Run { Text = "The list is sorted by " });
		orderDropdownTooltip.Inlines.Add(new Run { Text = sortBy, FontWeight = Microsoft.UI.Text.FontWeights.Bold });
		orderDropdownTooltip.Inlines.Add(new Run { Text = $" column in " });
		orderDropdownTooltip.Inlines.Add(new Run { Text = orderBy, FontWeight = Microsoft.UI.Text.FontWeights.Bold });
		orderDropdownTooltip.Inlines.Add(new Run { Text = " order." });

		SortDropDown.Content = sortDropdownContent;
		ToolTipService.SetToolTip(SortDropDown, orderDropdownTooltip);

		song = AllSongs.Select(s => s).Where(s => s.Path == song?.Path).FirstOrDefault();

		await ScrollToSong(song);       //somehow this doesn't work
		await Task.Delay(1000);
		await ScrollToSong(song);
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		localSettings.Values[nameof(LocalSave.AllSongViewSortBy)] = sortBy;
		localSettings.Values[nameof(LocalSave.AllSongViewSortOrder)] = orderBy;
	}

	/// <summary>
	/// Handles the ItemClick event for the ListView control in the AllSongsViewPage.
	/// </summary>
	/// <param name="sender">The source of the event, typically the ListView control.</param>
	/// <param name="e">Provides data for the ItemClick event, including the clicked item.</param>
	/// <remarks>
	/// This method is triggered when a user clicks an item in the song list. It retrieves the clicked song,
	/// generates a playlist from the current collection of songs, and loads the clicked song into the music player for playback.
	/// The playlist is also saved as the current playlist in the application's local settings.
	/// </remarks>
	private void ListView_ItemClick(object sender, ItemClickEventArgs e)
	{
		var track = e.ClickedItem as Song;
		List<string> songPaths = AllSongs.Select(s => s.Path).ToList();
		MusicPlayer.Instance.LoadPlaylist(songPaths, track?.Path, origin: PlayOrigin.DirectPick);
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "AllSongsViewPage";
	}

	/// <summary>
	/// Handles the Loaded event for the AllSongsViewPage.
	/// </summary>
	/// <param name="sender">The source of the event, typically the page itself.</param>
	/// <param name="e">The event data associated with the Loaded event.</param>
	/// <remarks>
	/// This method is responsible for managing the initialization operations required when the page is loaded. It checks whether the current playlist corresponds to the "AllSongsViewPage" and retrieves the last played song from the application's local settings, if available. It then attempts to scroll to the position of the last played song in the song collection asynchronously with a minor delay.
	/// </remarks>
	private async void Page_Loaded(object sender, RoutedEventArgs e)
	{
		while (AllSongs == null || AllSongs.Count == 0)
		{
			await Task.Delay(100);
		}
		if (_searchResult is not null)
		{
			var split = _searchResult.Split("\n");
			var searchedSong = AllSongs.Select(s => s).Where(s => s.Title == split[0].Trim() && s.Artists == split[1].Trim()).FirstOrDefault();
			await ScrollToSong(searchedSong);
			await Task.Delay(1000);
			await ScrollToSong(searchedSong);
		}
		else
			ScrollToCurrentPlayingTrack();
	}

	protected override void OnNavigatedTo(NavigationEventArgs e)
	{
		base.OnNavigatedTo(e);

		if (e.Parameter is string param)
			_searchResult = param;
		else
			_searchResult = null;
	}

	/// <summary>
	/// Scrolls the view to the currently playing track if the current playlist corresponds to the "AllSongsViewPage".
	/// </summary>
	/// <remarks>
	/// This method checks the local application settings to determine if the "AllSongsViewPage" is the active playlist.
	/// If it is, the method retrieves the last played track based on its path from the saved settings and attempts to scroll
	/// the page to that specific song within the song collection.
	/// </remarks>
	private void ScrollToCurrentPlayingTrack()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		if (localSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString() == "AllSongsViewPage")
		{
			var SelectedSong = AllSongs.Select(s => s).Where(s => s.Path == localSettings.Values[nameof(LocalSave.LastPlayedTrack)]?.ToString()).FirstOrDefault();
			_ = ScrollToSong(SelectedSong);
		}
	}

	/// <summary>
	/// Handles the Sort button click event to update the song list based on the selected sorting criteria.
	/// </summary>
	/// <param name="sender">The control that triggered the event, typically a UI element like a menu flyout item.</param>
	/// <param name="e">Event data associated with the Sort button click.</param>
	private async void SortButton_OnClick(object sender, RoutedEventArgs e)
	{
		await UpdateListBasedOnSorting();
		await AdjustAlphabetSize();

		if (Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString() == "AllSongsViewPage")
		{
			List<string> songPaths = AllSongs.Select(s => s.Path).ToList();
			MusicPlayer.Instance.LoadPlaylist(songPaths, MusicPlayer.Instance.CurrentSong, MusicPlayer.Instance.IsPlaying, dontReloadCurrent: true);
		}
	}

	/// <summary>
	/// Handles the click event triggered by a view style button in the UI, updating the display style
	/// of the song collection based on the selected view style.
	/// </summary>
	/// <param name="sender">The source of the event, typically the view style button that was clicked.</param>
	/// <param name="e">The event data associated with the click event.</param>
	/// <remarks>
	/// This method is responsible for determining the selected view style (e.g., List View, Compact View, Card View),
	/// updating the visibility of UI elements accordingly, and persisting the selected view style for future use.
	/// It also performs additional UI adjustments such as resizing the alphabet display.
	/// </remarks>
	private async void ViewButton_OnClick(object sender, RoutedEventArgs e)
	{
		await UpdateListBasedOnViewStyle();
		await AdjustAlphabetSize();
	}

	/// <summary>
	/// Evaluates and updates the navigation panel based on the sorting and ordering preferences for the song list.
	/// </summary>
	/// <remarks>
	/// This method determines the sort criteria and order (e.g., by "Title", "Artists", or "Album" in ascending or descending order),
	/// evaluates the distinct starting characters of the relevant property for all songs, and identifies the presence of special characters.
	/// It then populates the alphabet navigation panel accordingly.
	/// </remarks>
	private void NavigationPanelEvaluate()
	{
		var sortBy = Sort.Items.OfType<RadioMenuFlyoutItem>().Where(item => item.GroupName == "SortBy" && item.IsChecked).Select(item => item.Text).FirstOrDefault() ?? "Title";
		var orderBy = Sort.Items.OfType<RadioMenuFlyoutItem>().Where(item => item.GroupName == "Order" && item.IsChecked).Select(item => item.Text).FirstOrDefault() ?? "Ascending";
		bool AscOrder = orderBy == "Ascending";

		IOrderedEnumerable<string>? availableLetters = null;
		bool hasSpecialCharacters = false;
		switch (sortBy)
		{
			case "Title":
				availableLetters = AllSongs.Select(song => FirstLetter(song.Title)).Where(c => c != "#").Distinct().OrderBy(c => c);
				hasSpecialCharacters = AllSongs.Any(song => FirstLetter(song.Title) == "#");
				break;
			case "Artists":
				availableLetters = AllSongs.Select(song => FirstLetter(song.Artists)).Where(c => c != "#").Distinct().OrderBy(c => c);
				hasSpecialCharacters = AllSongs.Any(song => FirstLetter(song.Artists) == "#");
				break;
			case "Album":
				availableLetters = AllSongs.Select(song => FirstLetter(song.Album)).Where(c => c != "#").Distinct().OrderBy(c => c);
				hasSpecialCharacters = AllSongs.Any(song => FirstLetter(song.Album) == "#");
				break;
		}

		PopulateAlphabetNavigation(availableLetters, AscOrder, sortBy, hasSpecialCharacters);
	}

	/// <summary>
	/// Scrolls the view to a specific section of the song list based on the specified letter and sorting criteria.
	/// </summary>
	/// <param name="letter">The starting letter of the section to scroll to, or "#" to scroll to non-alphabetic entries.</param>
	/// <param name="sortBy">The property by which the song list is currently sorted. Valid values include "Title", "Artists", and "Album".</param>
	/// <remarks>
	/// This method locates the first song in the collection that matches the specified starting letter and sorting property.
	/// If a matching song is found, the view scrolls to bring the song into focus.
	/// </remarks>
	protected override async void ScrollToSection(string letter, string sortBy)
	{
		Song? targetSong = null;
		switch (sortBy)
		{
			case "Title":
				targetSong = letter != "#" ? AllSongs.FirstOrDefault(song => song.Title.StartsWith(letter, StringComparison.OrdinalIgnoreCase)) : AllSongs.FirstOrDefault(song => FirstLetter(song.Title) == "#");
				break;

			case "Artists":
				targetSong = letter != "#" ? AllSongs.FirstOrDefault(song => song.Artists.StartsWith(letter, StringComparison.OrdinalIgnoreCase)) : AllSongs.FirstOrDefault(song => FirstLetter(song.Artists) == "#");
				break;

			case "Album":
				targetSong = letter != "#" ? AllSongs.FirstOrDefault(song => song.Album.StartsWith(letter, StringComparison.OrdinalIgnoreCase)) : AllSongs.FirstOrDefault(song => FirstLetter(song.Album) == "#");
				break;
		}
		if (targetSong != null)
		{
			var listView = GetCurrentViewStyle();
			try
			{
				await listView.SmoothScrollIntoViewWithItemAsync(targetSong, itemPlacement: ScrollItemPlacement.Top, disableAnimation: false, scrollIfVisible: false, additionalVerticalOffset: listView == AllSongsListView ? -40 : 0);
			}
			catch (Exception)
			{
			}
			listView.SelectedItem = targetSong;
			await Task.Delay(500);
			try
			{
				await listView.SmoothScrollIntoViewWithItemAsync(targetSong, itemPlacement: ScrollItemPlacement.Top, disableAnimation: false, scrollIfVisible: false, additionalVerticalOffset: listView == AllSongsListView ? -40 : 0);
			}
			catch (Exception)
			{
			}
		}
	}

	/// <summary>
	/// Maps a song to its alphabet section letter based on the active sort field.
	/// </summary>
	protected override string LetterForItem(object item)
	{
		var song = (Song)item;
		return _lastSortBy switch
		{
			"Artists" => FirstLetter(song.Artists),
			"Album" => FirstLetter(song.Album),
			_ => FirstLetter(song.Title)
		};
	}

	private void Page_SizeChanged(object sender, SizeChangedEventArgs e) => _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, async () => await AdjustAlphabetSize());

	/// <summary>
	/// Handles the event when the "Go to Settings" button is clicked.
	/// </summary>
	/// <param name="sender">The source of the event, typically the button being clicked.</param>
	/// <param name="e">The event data associated with the button click.</param>
	/// <remarks>
	/// This method navigates the application to the SettingsPage. It utilizes the application's navigation service (IJsonNavigationService)
	/// to redirect the user to the appropriate page.
	/// </remarks>
	private void GotoSettigsButton_Click(object sender, RoutedEventArgs e)
	{
		App.Current.NavService.NavigateTo(typeof(SettingsPage));
	}

	protected override async void NewPlaylist_Click(object sender, RoutedEventArgs e)
	{
		var result = await MainPage._instance!.ShowAddPlaylistDialog(songsToAddAfterCreate: true);

		if (result.Result != AddPlaylistResult.Cancelled)
		{
			string playlistName = result.Name!;
			var listView = GetCurrentViewStyle();
			if (listView.IsMultiSelectCheckBoxEnabled)
			{
				await AddSongsToPlayList(playlistName);
			}
			else
			{
				var song = (sender as MenuFlyoutItem)?.DataContext as Song;
				await AddSongToPlayList(playlistName, song);
			}
		}
	}

	/// <summary>
	/// Handles the logic for adding songs to a selected playlist from the current view.
	/// </summary>
	/// <param name="sender">The source of the event, typically the menu item representing a playlist.</param>
	/// <param name="e">Event data associated with the click action.</param>
	/// <remarks>
	/// This method is triggered when a user selects the "Add to Playlist" option for one or more songs.
	/// It determines the selected songs from the active view style and adds them to the chosen playlist.
	/// Uses asynchronous operations to interact with the database for playlist updates.
	/// </remarks>
	protected override async void AddToPlaylist_Click(object sender, RoutedEventArgs e)
	{
		var playlist = (sender as MenuFlyoutItem)?.Text;

		var listView = GetCurrentViewStyle();
		if (listView.IsMultiSelectCheckBoxEnabled)
		{
			await AddSongsToPlayList(playlist);
		}
		else
		{
			var song = (sender as MenuFlyoutItem)?.DataContext as Song;
			await AddSongToPlayList(playlist, song);
		}
	}

	private async Task AddSongToPlayList(string? playlist, Song? song)
	{
		if (playlist != null && song != null)
		{
			await DatabaseHelper.Instance.AddSongToPlaylist(playlist, song.Path);
			GlobalNotification.Success($"{song.Title} added to {playlist} playlist.", subTitle: "Playlist", duration: TimeSpan.FromSeconds(3), key: "playlist-add");
		}
	}

	private async Task AddSongsToPlayList(string? playlist)
	{
		var listView = GetCurrentViewStyle();
		var songs = listView.SelectedItems;
		List<string> songPaths = songs.Select(s => ((Song)s).Path).ToList();

		if (playlist != null)
		{
			await DatabaseHelper.Instance.AddSongsToPlaylist(playlist, songPaths);
			GlobalNotification.Success($"{songs.Count} songs added to {playlist} playlist.", subTitle: "Playlist", duration: TimeSpan.FromSeconds(3), key: "playlist-add");
		}
	}

	/// <summary>
	/// Handles the click event for the "Play" menu flyout item in the song list UI.
	/// </summary>
	/// <param name="sender">The source of the event, typically a menu flyout item associated with a song.</param>
	/// <param name="e">Provides event data for the click event.</param>
	/// <remarks>
	/// This method retrieves the selected song's data from the sender control and prepares a playlist with all available songs.
	/// The playlist is then passed to the application's music player for playback, starting with the selected song.
	/// Additionally, this method updates the application's local settings to store the current playlist context.
	/// </remarks>
	private void MenuFlyoutItemPlay_OnClick(object sender, RoutedEventArgs e)
	{
		var songData = (sender as MenuFlyoutItem)?.DataContext as Song;
		List<string> songPaths = AllSongs.Select(s => s.Path).ToList();
		MusicPlayer.Instance.LoadPlaylist(songPaths, songData?.Path, origin: PlayOrigin.DirectPick);
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "AllSongsViewPage";
	}

	/// <summary>
	/// Handles the click event for the "Add to queue" menu flyout item.
	/// </summary>
	/// <remarks>
	/// This method retrieves the associated song data from the menu item's data context
	/// and adds the song's file path to the queued playing list asynchronously.
	/// </remarks>
	/// <param name="sender">The source of the event, typically the MenuFlyoutItem that was clicked.</param>
	/// <param name="e">The event data associated with the routed event.</param>
	private async void MenuFlyoutItemAddToQueue_OnClick(object sender, RoutedEventArgs e)
	{
		var songData = (sender as MenuFlyoutItem)?.DataContext as Song;
		List<string> songPaths = new List<string> { songData?.Path ?? "" };
		await DatabaseHelper.Instance.AddSongsToQueuedPlayingList(songPaths);

		GlobalNotification.Success($"{songData?.Title} added to queue.", subTitle: "Queue", duration: TimeSpan.FromSeconds(3), key: "queue-add");
	}

	/// <summary>
	/// Handles the click event for the "Info/Tag" menu flyout item, displaying detailed song information.
	/// </summary>
	/// <param name="sender">The source of the event, typically the MenuFlyoutItem.</param>
	/// <param name="e">The event data associated with the click action.</param>
	/// <remarks>
	/// This method retrieves the song associated with the selected menu item, queries the song data from
	/// the database, and invokes the main page to display the song's detailed information.
	/// </remarks>
	private async void MenuFlyoutItemInfoTag_OnClick(object sender, RoutedEventArgs e)
	{
		var songData = (sender as MenuFlyoutItem)?.DataContext as Song;
		if (songData is not null) MainPage._instance?.ShowSongInfo(await DatabaseHelper.Instance.GetSongByPath(songData.Path));
	}

	private void MenuFlyoutItemOpenFolder_OnClick(object sender, RoutedEventArgs e)
	{
		var songData = (sender as MenuFlyoutItem)?.DataContext as Song;
		if (songData is not null && !string.IsNullOrWhiteSpace(songData.Path))
			TrackFileHelper.OpenFolderSelectingFile(songData.Path);
	}

	/// <summary>
	/// Handles the delete action when a menu flyout item is clicked, initiating a confirmation dialog and deleting the selected song.
	/// </summary>
	/// <param name="sender">The source of the event, typically a MenuFlyoutItem representing the delete option.</param>
	/// <param name="e">The event data associated with the click event.</param>
	/// <remarks>
	/// This method displays a confirmation dialog to the user with details about the song to be deleted. If the user confirms the
	/// action, it deletes the file from the local file system, removes the song entry from the database, and updates the collection
	/// of displayed songs to reflect the changes.
	/// </remarks>
	private async void MenuFlyoutItemDelete_OnClick(object sender, RoutedEventArgs e)
	{
		DeleteDialog.Visibility = Visibility.Visible;
		var songData = (sender as MenuFlyoutItem)?.DataContext as Song;

		if (songData != null)
		{
			DeleteDialogText.Text = $"Are you sure you want to delete this song/track from your system?" +
									$"\nTitle: {songData.Title}" +
									$"\nArtist: {songData.Artists}" +
									$"\nAlbum: {songData.Album}" +
									$"\nFile: {songData.Path}";

			MainWindow._instance.WindowResizePermission(false);
			var result = await DeleteDialog.ShowAsync();
			MainWindow._instance.WindowResizePermission(true);
			if (result == ContentDialogResult.Primary)
			{
				if (await TrackFileHelper.TryDeleteTrackFileAsync(songData.Path))
				{
					AllSongs.Remove(songData);
					MusicPlayer.Instance.HandleAfterDelete();
					GlobalNotification.Success("Song/Track deleted." +
												$"\nTitle: {songData.Title}" +
												$"\nArtist: {songData.Artists}" +
												$"\nAlbum: {songData.Album}" +
												$"\nFile: {songData.Path}",
												subTitle: "Delete Track",
												duration: TimeSpan.FromSeconds(6),
												key: "delete-track");
				}
			}
			if (await DatabaseHelper.Instance.GetSongsCount() <= 0)
			{
				GoToSettings.Visibility = Visibility.Visible;
				PageButtons.Visibility = Visibility.Collapsed;
			}
			else
				NavigationPanelEvaluate();
		}
	}

	/// <summary>
	/// Handles the click event for the MultiSelectButton to toggle between multi-select mode
	/// and single-select mode in the all songs page.
	/// </summary>
	/// <param name="sender">The source of the event, typically the MultiSelectButton.</param>
	/// <param name="e">The event data for the RoutedEventArgs associated with the click action.</param>
	/// <remarks>
	/// When the button is toggled, it switches the functionality of the song list view between multi-select
	/// and single-select modes. In multi-select mode, checkboxes are enabled for selecting multiple items,
	/// and certain UI elements such as context menus are disabled to prevent conflicts. In single-select
	/// mode, standard selection behavior is restored, and UI elements such as context menus are re-enabled.
	/// This method also adjusts the visibility and interactivity of related UI components (e.g., MoreButton,
	/// PlayAllButtonStackPanel) based on the current mode.
	/// </remarks>
	private void MultiSelectButton_Click(object sender, RoutedEventArgs e)
	{
		var view = GetCurrentViewStyle();
		if (MultiSelectButton.IsChecked == true)
		{
			MoreButton.Visibility = Visibility.Visible;
			MoreButton.IsEnabled = false;
			PlayAllButtonStackPanel.Visibility = Visibility.Collapsed;
			SortAndViewButtonPanel.Visibility = Visibility.Collapsed;
			ToolTipService.SetToolTip(MultiSelectButton, "Turn off multi-select mode");
			view.SelectionMode = ListViewSelectionMode.Multiple;
			view.IsItemClickEnabled = false;
			view.IsMultiSelectCheckBoxEnabled = true;
			view.IsRightTapEnabled = false;
			var ItemGrids = DevWinUI.DependencyObjectExtensions.FindDescendants(view);

			foreach (var item in ItemGrids)
			{
				if (item is UIElement uiElement)
				{
					uiElement.IsRightTapEnabled = false;
				}
			}
			if (view.Name == "AllSongsListView") Header.Margin = new Thickness(40, 0, 0, 0);
		}
		else
		{
			MoreButton.Visibility = Visibility.Collapsed;
			PlayAllButtonStackPanel.Visibility = Visibility.Visible;
			SortAndViewButtonPanel.Visibility = Visibility.Visible;
			ToolTipService.SetToolTip(MultiSelectButton, "Turn on multi-select mode");
			view.SelectionMode = ListViewSelectionMode.Single;
			view.IsItemClickEnabled = true;
			view.IsMultiSelectCheckBoxEnabled = false;
			view.IsRightTapEnabled = true;
			var ItemGrids = DevWinUI.DependencyObjectExtensions.FindDescendants(view);

			foreach (var item in ItemGrids)
			{
				if (item is UIElement uiElement)
				{
					uiElement.IsRightTapEnabled = true;
				}
			}
			if (view.Name == "AllSongsListView") Header.Margin = new Thickness(12, 0, 0, 0);
		}
	}

	/// <summary>
	/// Handles the click event for adding multiple selected songs from the menu flyout to the playing queue.
	/// </summary>
	/// <param name="sender">The source of the event, typically the menu flyout item.</param>
	/// <param name="e">The event data associated with the routed event.</param>
	/// <remarks>
	/// This method retrieves the selected items from the current song view style, extracts their file paths,
	/// and asynchronously adds them to the queued playing list using the <see cref="DatabaseHelper"/> instance.
	/// </remarks>
	private async void MenuFlyoutMultiItemAddToQueue_OnClick(object sender, RoutedEventArgs e)
	{
		var songs = GetCurrentViewStyle().SelectedItems;
		List<string> songPaths = songs.Cast<Song>().Select(s => s.Path).ToList();

		await DatabaseHelper.Instance.AddSongsToQueuedPlayingList(songPaths);

		GlobalNotification.Success($"{songPaths.Count} {(songPaths.Count > 1 ? "songs/tracks" : "song/track")} added to the queue.", subTitle: "Queue", duration: TimeSpan.FromSeconds(3), key: "queue-add");
	}

	/// <summary>
	/// Handles the click event for the "Delete" menu flyout item, allowing the user to delete selected songs from the system.
	/// </summary>
	/// <remarks>
	/// This method retrieves the currently selected songs, prompts the user for confirmation through a dialog,
	/// and deletes the selected songs from both the file system and the application's database if confirmed.
	/// </remarks>
	/// <param name="sender">The source of the event, typically the menu flyout item.</param>
	/// <param name="e">Provides data for the routed event, including information about the source and state of the event.</param>
	private async void MenuFlyoutMultiItemDelete_OnClick(object sender, RoutedEventArgs e)
	{
		var songs = GetCurrentViewStyle().SelectedItems;

		List<Song> songList = new();
		foreach (var item in songs)
			songList.Add((Song)item);

		DeleteDialog.Visibility = Visibility.Visible;
		DeleteDialogText.Text = $"Are you sure you want to delete {(songList.Count > 1 ? "these" : "this")} {songList.Count} {(songList.Count > 1 ? "songs/tracks" : "song/track")} from your system?";

		MainWindow._instance.WindowResizePermission(false);
		var result = await DeleteDialog.ShowAsync();
		MainWindow._instance.WindowResizePermission(true);

		if (result == ContentDialogResult.Primary)
		{
			int deleted = 0;
			foreach (Song songData in songList)
			{
				if (await TrackFileHelper.TryDeleteTrackFileAsync(songData.Path))
				{
					AllSongs.Remove(songData);
					deleted++;
				}
			}
			if (deleted > 0)
			{
				MusicPlayer.Instance.HandleAfterDelete();
				GlobalNotification.Success($"{deleted} {(deleted > 1 ? "songs/tracks" : "song/track")} deleted.", subTitle: "Delete Track", duration: TimeSpan.FromSeconds(5), key: "delete-track");
			}
		}
		if (await DatabaseHelper.Instance.GetSongsCount() <= 0)
		{
			GoToSettings.Visibility = Visibility.Visible;
			PageButtons.Visibility = Visibility.Collapsed;
		}
		else
			NavigationPanelEvaluate();
	}

	/// <summary>
	/// Stores a collection of humorous or witty messages displayed when the user's song library is empty or unconfigured.
	/// </summary>
	/// <remarks>
	/// The <c>GoToMessages</c> field contains a predefined list of strings, each consisting of two lines of text split by a newline character.
	/// These messages are intended to provide a lighthearted and engaging user experience, encouraging users to either add tracks,
	/// configure their settings, or scan their music libraries. Each usage randomly selects a message from this list.
	/// </remarks>
	private readonly List<string> GoToMessages = new()
	{
		"“Even silence is asking for royalties.”\nAdd your tracks or this page starts selling ambient nothingness as NFTs.",
		"“Currently vibing to the sound of disappointment.”\nCheck your settings or this page starts humming passive-aggressively.",
		"“Even your fridge hums more rhythm than this.”\nAdd libraries before this page starts sampling appliance noises.",
		"“The silence here is louder than your uncle’s political opinions.”\nScan your tracks or this page starts hosting awkward family dinners.",
		"“This page is auditioning for the role of ‘nothing.’”\nCheck your settings before it wins an Oscar for best invisible performance.",
		"“It’s so quiet, I can hear your existential dread.”\nScan your songs or this page starts narrating your inner monologue.",
		"“Currently streaming: the sound of your hopes fading.”\nAdd libraries before this page starts writing breakup songs about you.",
		"“Even your ringtone has more musical ambition.”\nScan your tracks or this page starts remixing notification sounds.",
		"“The only thing playing here is your procrastination.”\nAdd libraries before this page starts giving productivity advice.",
		"“This page is so empty, it’s considering a career in minimalism.”\nScan your songs or it starts selling inspirational posters.",
		"“Even your cat walking across the keyboard made more noise.”\nCheck your settings before this page starts meowing in Morse code.",
		"“This is less ‘All Songs’ and more ‘Nope, None.’”\nScan your libraries or this page starts gaslighting your memory.",
		"“It’s so quiet, I thought I was in a museum.”\nAdd tracks before this page starts charging admission for silence.",
		"“This page is currently starring in a silent film.”\nScan your music or it starts winning awards for dramatic stillness.",
		"“Even your thoughts have a better beat.”\nCheck your settings before this page starts freestyle rapping your grocery list.",
	};
}
