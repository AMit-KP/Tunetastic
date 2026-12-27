using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Documents;
using Tunetastic.Views.Common;

namespace Tunetastic.Views.PlaylistViews;

/// <summary>
/// Represents a page designed to display and manage a playlist within the application.
/// </summary>
/// <remarks>
/// Provides functionality to handle playlist data, including initialization, navigation events, and managing playlist content.
/// </remarks>
public sealed partial class PlayListTemplate : SongListPageBase
{
	[GeneratedRegex(@"\s+")]
	private static partial Regex WhitespaceRegex();

	[GeneratedRegex(@"\p{Cs}")]
	private static partial Regex SurrogateCharRegex();
	/// <summary>
	/// Gets or sets the collection of songs that are added to the respective playlist.
	/// </summary>
	public ObservableCollection<Song> PlayListSongs => ViewModel.Songs;

	public static readonly DependencyProperty IsReorderModeProperty =
		DependencyProperty.Register(
			nameof(IsReorderMode),
			typeof(bool),
			typeof(PlayListTemplate),
			new PropertyMetadata(false));

	/// <summary>
	/// Gets or sets a value indicating whether track reordering mode is currently active.
	/// </summary>
	public bool IsReorderMode
	{
		get => (bool)GetValue(IsReorderModeProperty);
		set => SetValue(IsReorderModeProperty, value);
	}

	/// <inheritdoc/>
	protected override string PlaylistKey => "CustomPlaylist__" + PlaylistHeader.Text;

	/// <summary>
	/// Gets the current playlist name displayed in the header.
	/// </summary>
	public string PlaylistName => PlaylistHeader.Text;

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

		"List View" => PlayListSongsListView,
		"Compact View" => PlayListSongsCompactView,
		_ => PlayListSongsCompactView
	};

	// Forwarding shims so existing XAML event wiring keeps working unchanged.
	private void PlayAllButton_OnClick(object sender, RoutedEventArgs e) => PlayAll_OnClick(sender, e);

	private void ShuffleAndPlayButton_OnClick(object sender, RoutedEventArgs e) => ShuffleAndPlay_OnClick(sender, e);

	private void ListView_SelectionChanged(object sender, SelectionChangedEventArgs e) => SongListView_SelectionChanged(sender, e);

	public PlayListTemplate()
	{
		this.InitializeComponent();
		_ = RunScanningAwareInit();
	}

	/// <summary>
	/// Invoked when the page is navigated to, allowing for parameters to be passed and handled during navigation.
	/// </summary>
	/// <param name="e">An object that provides data about the navigation event, including the navigation parameter.</param>
	protected override void OnNavigatedTo(NavigationEventArgs e)
	{
		if (e.Parameter is string title)
		{
			PlaylistHeader.Text = title;
		}
	}

	/// <summary>
	/// Handles the click event for deleting a playlist, removing it from the navigation service,
	/// internal data storage, and the UI navigation menu.
	/// </summary>
	/// <param name="sender">The source of the event, typically the button that was clicked.</param>
	/// <param name="e">An object containing event data.</param>
	private async void DeletePlayList_Click(object sender, RoutedEventArgs e)
	{
		var playListName = PlaylistHeader.Text;
		DeleteDialog.Visibility = Visibility.Visible;
		DeleteDialogText.Inlines.Clear();
		DeleteDialogText.Inlines.Add(new Run { Text = "Are you sure you want to delete " });
		DeleteDialogText.Inlines.Add(new Run { Text = playListName, FontWeight = Microsoft.UI.Text.FontWeights.Bold });
		DeleteDialogText.Inlines.Add(new Run { Text = " PlayList?" });

		MainWindow._instance.WindowResizePermission(false);
		var result = await DeleteDialog.ShowAsync();
		MainWindow._instance.WindowResizePermission(true);

		if (result == ContentDialogResult.Primary)
		{
			var playListTag = "Tunetastic.Views.PlaylistViews." + WhitespaceRegex().Replace(playListName, "_") + "CustomPlaylist";

			await DatabaseHelper.Instance.RemovePlaylist(playListName);

			NavigationPageMappings.PageDictionary.Remove(playListTag);

			var playlistsGroup = App.Current.NavService.MenuItems![2] as NavigationViewItem;
			if (playlistsGroup != null)
			{
				foreach (NavigationViewItem item in playlistsGroup.MenuItems)
				{
					if (item.Tag?.ToString() == playListTag)
					{
						playlistsGroup.MenuItems.Remove(item);
						break;
					}
				}
			}
			GlobalNotification.Success($"{playListName} PlayList deleted.", subTitle: "Playlists", duration: TimeSpan.FromSeconds(4));
			var currentPlaylist = Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString() ?? "";
			if (currentPlaylist.StartsWith("CustomPlaylist__") && currentPlaylist.Substring("CustomPlaylist__".Length) == playListName)
			{
				MusicPlayer.Instance.CurrentSong = "";
				MusicPlayer.Instance.ResetOrReloadPlayer();
			}

			// Purge all entries for this playlist (and any orphaned/null-parameter entries) from history FIRST
			MainPage._instance?.RemovePageFromHistory(playListName);

			// Ensure the top of BackStack does not point to a deleted/non-existent playlist
			while (Frame?.BackStack.Count > 0)
			{
				var topEntry = Frame.BackStack[Frame.BackStack.Count - 1];
				if (topEntry.SourcePageType == typeof(PlayListTemplate))
				{
					var topPlaylistName = topEntry.Parameter?.ToString();
					bool playlistExists = !string.IsNullOrEmpty(topPlaylistName) &&
						playlistsGroup?.MenuItems.OfType<NavigationViewItem>().Any(item => (item.DataContext as DataGroup)?.Title == topPlaylistName) == true;

					if (!playlistExists)
					{
						Frame.BackStack.RemoveAt(Frame.BackStack.Count - 1);
						continue;
					}
				}
				break;
			}

			if (Frame?.CanGoBack == true)
			{
				var targetEntry = Frame.BackStack[Frame.BackStack.Count - 1];
				App.Current.NavService.GoBack();

				if (targetEntry.SourcePageType == typeof(PlayListTemplate) && targetEntry.Parameter is string targetPlaylistTitle)
				{
					var matchingItem = playlistsGroup?.MenuItems.OfType<NavigationViewItem>()
						.FirstOrDefault(item => (item.DataContext as DataGroup)?.Title == targetPlaylistTitle);
					if (matchingItem != null)
					{
						MainPage._instance?.SelectNavigationItem(matchingItem);
					}
				}
				else
				{
					App.Current.NavService.EnsureNavigationSelection(targetEntry.SourcePageType.FullName);
				}
			}
			else
			{
				App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.LibraryViews.AllSongsViewPage");
				App.Current.NavService.NavigateTo("Tunetastic.Views.LibraryViews.AllSongsViewPage");
			}
		}
	}

	/// <inheritdoc/>
	protected override void OnInitializingContent()
	{
		AddGoToSettingsMessage();
		PlayListSongsListViewGrid.Visibility = Visibility.Collapsed;
		PlayListSongsCompactViewGrid.Visibility = Visibility.Collapsed;
	}

	/// <inheritdoc/>
	protected override Page CreateFreshPage() => new PlayListTemplate();

	/// <inheritdoc/>
	protected override Task OnLibraryReadyAsync()
	{
		ViewButton.Visibility = Visibility.Visible;
		PageButtons.Visibility = Visibility.Visible;
		UpdateAsPerLastViewStyle();
		LoadPlayListSongs();
		return Task.CompletedTask;
	}

	/// <inheritdoc/>
	protected override List<string> EmptyLibraryMessages => GoToMessages;
	/// <inheritdoc/>
	protected override string BuildAddToPlaylistTooltip(bool multiSelect, string playList) =>
		$"Add {(multiSelect ? "selected songs/tracks" : "this song/track")} to {playList} playlist";

	private void MenuFlyout_Opened(object sender, object e)
	{
		MenuFlyoutOpened(sender, e);

		if (sender is MenuFlyout menu)
		{
			var moveSubItem = menu.Items.OfType<MenuFlyoutSubItem>().FirstOrDefault(item => item.Text == "Move");
			if (moveSubItem != null && moveSubItem.Items.Count >= 4)
			{
				if ((menu.Target as FrameworkElement)?.DataContext is Song song)
				{
					// Single-track context menu
					int index = PlayListSongs.IndexOf(song);
					moveSubItem.Items[0].IsEnabled = index > 0;
					moveSubItem.Items[1].IsEnabled = index > 0;
					moveSubItem.Items[2].IsEnabled = index >= 0 && index < PlayListSongs.Count - 1;
					moveSubItem.Items[3].IsEnabled = index >= 0 && index < PlayListSongs.Count - 1;
				}
				else
				{
					// Multi-select corner menu (MoreButton)
					var selectedSongs = GetCurrentViewStyle().SelectedItems.OfType<Song>().ToList();
					if (selectedSongs.Count == 0)
					{
						moveSubItem.IsEnabled = false;
					}
					else
					{
						moveSubItem.IsEnabled = true;
						var selectedIndices = selectedSongs.Select(s => PlayListSongs.IndexOf(s)).Where(idx => idx >= 0).OrderBy(idx => idx).ToList();
						bool canMoveUp = selectedIndices.Count > 0 && selectedIndices.Any(idx => idx > 0 && !selectedIndices.Contains(idx - 1));
						bool canMoveDown = selectedIndices.Count > 0 && selectedIndices.Any(idx => idx < PlayListSongs.Count - 1 && !selectedIndices.Contains(idx + 1));
						bool canMoveToTop = selectedIndices.Count > 0 && !selectedIndices.SequenceEqual(Enumerable.Range(0, selectedIndices.Count));
						bool canMoveToBottom = selectedIndices.Count > 0 && !selectedIndices.SequenceEqual(Enumerable.Range(PlayListSongs.Count - selectedIndices.Count, selectedIndices.Count));

						moveSubItem.Items[0].IsEnabled = canMoveToTop;
						moveSubItem.Items[1].IsEnabled = canMoveUp;
						moveSubItem.Items[2].IsEnabled = canMoveDown;
						moveSubItem.Items[3].IsEnabled = canMoveToBottom;
					}
				}
			}
		}
	}

	private async void LoadPlayListSongs()
	{
		var list = await DatabaseHelper.Instance.GetSongsInPlaylist(PlaylistHeader.Text);
		PlayListSongs.Clear();
		PlayListSongs.AddRange(list);
		HandleEmptyPlayList(scrollToSelectedItem: true);
	}

	/// <summary>
	/// Manages the visibility and accessibility of UI elements related to the playlist view,
	/// based on whether the playlist contains any songs.
	/// </summary>
	private async void HandleEmptyPlayList(bool scrollToSelectedItem = false)
	{
		if (PlayListSongs.Count > 0)
		{
			NoResultsGrid.Visibility = Visibility.Collapsed;
			ReorderButton.Visibility = Visibility.Visible;
			MultiSelectButton.Visibility = Visibility.Visible;
			PlayAllButtonStackPanel.Visibility = Visibility.Visible;
			ViewButton.Visibility = Visibility.Visible;
			SortPlayList.IsEnabled = true;
			ExportPlayList.IsEnabled = true;
			if (scrollToSelectedItem)
			{
				var song = PlayListSongs.Select(s => s).Where(s => s.Path == selectedSong?.Path).FirstOrDefault();
				if (song != null)
				{
					await ScrollToSong(song);
					await Task.Delay(1000);
					await ScrollToSong(song);
				}
			}
		}
		else
		{
			NoResultsGrid.Visibility = Visibility.Visible;
			AddNoResultsMessage();
			ReorderButton.Visibility = Visibility.Collapsed;
			ReorderButton.IsChecked = false;
			IsReorderMode = false;
			MultiSelectButton.Visibility = Visibility.Collapsed;
			PlayAllButtonStackPanel.Visibility = Visibility.Collapsed;
			ViewButton.Visibility = Visibility.Collapsed;
			SortPlayList.IsEnabled = false;
			ExportPlayList.IsEnabled = false;
		}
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
		var viewStyle = localSettings.Values[WhitespaceRegex().Replace(PlaylistHeader.Text, "_") + "_Playlist_ViewStyle"]?.ToString() ?? "Compact View";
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
				PlayListSongsListViewGrid.Visibility = Visibility.Visible;
				PlayListSongsCompactViewGrid.Visibility = Visibility.Collapsed;
				glyph = "\uE8FD";
				if (MultiSelectButton.IsChecked == true) Header.Margin = new Thickness(40, 0, 0, 0);
				else if (IsReorderMode) Header.Margin = new Thickness(38, 0, 0, 0);
				else Header.Margin = new Thickness(12, 0, 0, 0);
				break;

			case "Compact View":
			default:
				PlayListSongsListViewGrid.Visibility = Visibility.Collapsed;
				PlayListSongsCompactViewGrid.Visibility = Visibility.Visible;
				glyph = "\uE71D";
				break;
		}
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[WhitespaceRegex().Replace(PlaylistHeader.Text, "_") + "_Playlist_ViewStyle"] = viewStyle;
		ViewButton.Content = new FontIcon() { Glyph = glyph };
		ToolTipService.SetToolTip(ViewButton, viewStyle);
		SyncCustomScrollbar();
		await ScrollToSong(selectedSong);       //somehow this doesn't work
		await Task.Delay(500);
		await ScrollToSong(selectedSong);
	}

	/// <summary>
	/// Handles the ItemClick event for the ListView control in the PlayListPage.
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
		List<string> songPaths = PlayListSongs.Select(s => s.Path).ToList();
		MusicPlayer.Instance.LoadPlaylist(songPaths, track?.Path, origin: PlayOrigin.DirectPick);
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "CustomPlaylist__" + PlaylistHeader.Text;
	}

	/// <summary>
	/// Handles the Loaded event for the PlayList Page.
	/// </summary>
	/// <param name="sender">The source of the event, typically the page itself.</param>
	/// <param name="e">The event data associated with the Loaded event.</param>
	/// <remarks>
	/// This method is responsible for managing the initialization operations required when the page is loaded. It checks whether the current playlist corresponds to the "PlayListPage" and retrieves the last played song from the application's local settings, if available. It then attempts to scroll to the position of the last played song in the song collection asynchronously with a minor delay.
	/// </remarks>
	private async void Page_Loaded(object sender, RoutedEventArgs e)
	{
		while (PlayListSongs == null || PlayListSongs.Count == 0)
		{
			await Task.Delay(100);
		}
		ScrollToCurrentPlayingTrack();
	}

	/// <summary>
	/// Scrolls the view to the currently playing track if the current playlist corresponds to the "PlayList Page".
	/// </summary>
	/// <remarks>
	/// This method checks the local application settings to determine if the "PlayList Page" is the active playlist.
	/// If it is, the method retrieves the last played track based on its path from the saved settings and attempts to scroll
	/// the page to that specific song within the song collection.
	/// </remarks>
	private void ScrollToCurrentPlayingTrack()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		var currentPlaylist = localSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString() ?? "";
		if (currentPlaylist.StartsWith("CustomPlaylist__") && currentPlaylist.Substring("CustomPlaylist__".Length) == PlaylistHeader.Text)
		{
			var SelectedSong = PlayListSongs.Select(s => s).Where(s => s.Path == localSettings.Values[nameof(LocalSave.LastPlayedTrack)]?.ToString()).FirstOrDefault();
			_ = ScrollToSong(SelectedSong);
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
	}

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
		List<string> songPaths = PlayListSongs.Select(s => s.Path).ToList();
		MusicPlayer.Instance.LoadPlaylist(songPaths, songData?.Path, origin: PlayOrigin.DirectPick);
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "CustomPlaylist__" + PlaylistHeader.Text;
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
					PlayListSongs.Remove(songData);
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
	/// <summary>
	/// Handles the click event for the ReorderButton to toggle playlist track reorder mode.
	/// When enabled, drag-and-drop is allowed and reorder handle icons appear on each tile.
	/// </summary>
	/// <param name="sender">The source of the event, typically the ReorderButton.</param>
	/// <param name="e">The event data associated with the click action.</param>
	private void ReorderButton_Click(object sender, RoutedEventArgs e)
	{
		bool isReordering = ReorderButton.IsChecked == true;
		IsReorderMode = isReordering;

		PlayListSongsListView.CanReorderItems = isReordering;
		PlayListSongsListView.CanDragItems = isReordering;
		PlayListSongsListView.AllowDrop = isReordering;

		PlayListSongsCompactView.CanReorderItems = isReordering;
		PlayListSongsCompactView.CanDragItems = isReordering;
		PlayListSongsCompactView.AllowDrop = isReordering;

		if (isReordering)
		{
			ToolTipService.SetToolTip(ReorderButton, "Done reordering");
			MultiSelectButton.Visibility = Visibility.Collapsed;
			PlayAllButtonStackPanel.Visibility = Visibility.Collapsed;
			ViewButton.Visibility = Visibility.Collapsed;
			SettingsButton.Visibility = Visibility.Collapsed;
			if (GetCurrentViewStyle().Name == "PlayListSongsListView") Header.Margin = new Thickness(38, 0, 0, 0);
		}
		else
		{
			ToolTipService.SetToolTip(ReorderButton, "Reorder playlist tracks");
			MultiSelectButton.Visibility = Visibility.Visible;
			PlayAllButtonStackPanel.Visibility = Visibility.Visible;
			ViewButton.Visibility = Visibility.Visible;
			SettingsButton.Visibility = Visibility.Visible;
			if (GetCurrentViewStyle().Name == "PlayListSongsListView") Header.Margin = new Thickness(12, 0, 0, 0);
		}
	}

	private void MultiSelectButton_Click(object sender, RoutedEventArgs e)
	{
		var view = GetCurrentViewStyle();
		if (MultiSelectButton.IsChecked == true)
		{
			MoreButton.Visibility = Visibility.Visible;
			MoreButton.IsEnabled = false;
			ReorderButton.Visibility = Visibility.Collapsed;
			PlayAllButtonStackPanel.Visibility = Visibility.Collapsed;
			ViewButton.Visibility = Visibility.Collapsed;
			SettingsButton.Visibility = Visibility.Collapsed;
			ToolTipService.SetToolTip(MultiSelectButton, "Turn off multi-select mode");
			view.SelectionMode = ListViewSelectionMode.Multiple;
			view.IsItemClickEnabled = false;
			view.IsMultiSelectCheckBoxEnabled = true;
			view.IsRightTapEnabled = false;
			view.CanReorderItems = false;
			view.CanDragItems = false;
			view.AllowDrop = false;
			var ItemGrids = DevWinUI.DependencyObjectExtensions.FindDescendants(view);

			foreach (var item in ItemGrids)
			{
				if (item is UIElement uiElement)
				{
					uiElement.IsRightTapEnabled = false;
				}
			}
			if (view.Name == "PlayListSongsListView") Header.Margin = new Thickness(40, 0, 0, 0);
		}
		else
		{
			MoreButton.Visibility = Visibility.Collapsed;
			ReorderButton.Visibility = Visibility.Visible;
			PlayAllButtonStackPanel.Visibility = Visibility.Visible;
			ViewButton.Visibility = Visibility.Visible;
			SettingsButton.Visibility = Visibility.Visible;
			ToolTipService.SetToolTip(MultiSelectButton, "Turn on multi-select mode");
			view.SelectionMode = ListViewSelectionMode.Single;
			view.IsItemClickEnabled = true;
			view.IsMultiSelectCheckBoxEnabled = false;
			view.IsRightTapEnabled = true;
			view.CanReorderItems = IsReorderMode;
			view.CanDragItems = IsReorderMode;
			view.AllowDrop = IsReorderMode;
			var ItemGrids = DevWinUI.DependencyObjectExtensions.FindDescendants(view);

			foreach (var item in ItemGrids)
			{
				if (item is UIElement uiElement)
				{
					uiElement.IsRightTapEnabled = true;
				}
			}
			if (view.Name == "PlayListSongsListView") Header.Margin = new Thickness(IsReorderMode ? 38 : 12, 0, 0, 0);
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
		List<string> songPaths = songs.Select(s => ((Song)s).Path).ToList();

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
					PlayListSongs.Remove(songData);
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
	}

	/// <summary>
	/// Handles the click event of the "Remove" menu flyout item, removing the selected song from the playlist and updating the data store.
	/// </summary>
	/// <param name="sender">The source of the event, typically the MenuFlyoutItem that was clicked.</param>
	/// <param name="e">The event data containing information about the routed event.</param>
	private async void MenuFlyoutItemRemove_OnClick(object sender, RoutedEventArgs e)
	{
		var songData = (sender as MenuFlyoutItem)?.DataContext as Song;
		if (songData != null)
		{
			var index = songData.Path == MusicPlayer.Instance.CurrentSong ? PlayListSongs.IndexOf(songData) : -1;
			PlayListSongs.Remove(songData);

			List<string> songPaths = new List<string> { songData?.Path ?? "" };
			await DatabaseHelper.Instance.RemoveSongsFromPlaylist(PlaylistHeader.Text, songPaths);

			GlobalNotification.Info($"Song/Track removed from {PlaylistHeader.Text}." +
									$"\nTitle: {songData!.Title}" +
									$"\nArtist: {songData!.Artists}" +
									$"\nAlbum: {songData!.Album}" +
									$"\nFile: {songData!.Path}",
									subTitle: "Playlist",
									duration: TimeSpan.FromSeconds(4),
									key: "playlist-remove");

			HandleAfterRemove(index);
		}
	}

	/// <summary>
	/// Handles the click event for removing multiple selected items from the playlist menu,
	/// updates the playlist by removing the selected songs, displays a notification,
	/// and performs post-removal actions.
	/// </summary>
	/// <param name="sender">The source of the event, typically a menu flyout item.</param>
	/// <param name="e">Event data that provides details about the routed event.</param>
	private async void MenuFlyoutMultiItemRemove_OnClick(object sender, RoutedEventArgs e)
	{
		var songs = GetCurrentViewStyle().SelectedItems;
		List<Song> songList = new();
		foreach (var item in songs)
			songList.Add((Song)item);

		List<string> songPaths = songs.Select(s => ((Song)s).Path).ToList();

		int index = songPaths.Contains(MusicPlayer.Instance.CurrentSong) ? PlayListSongs.Select((s, idx) => new { Song = s, Index = idx })
																						.Where(x => x.Song.Path == MusicPlayer.Instance.CurrentSong)
																						.Select(x => x.Index)
																						.FirstOrDefault()
																		: -1;

		await DatabaseHelper.Instance.RemoveSongsFromPlaylist(PlaylistHeader.Text, songPaths);

		GlobalNotification.Info($"{songList.Count} {(songList.Count > 1 ? "songs/tracks" : "song/track")} removed from {PlaylistHeader.Text}.", subTitle: "Playlist", duration: TimeSpan.FromSeconds(4), key: "playlist-remove");

		foreach (Song song in songList)
		{
			PlayListSongs.Remove(song);
			await Task.Delay(10);
		}

		HandleAfterRemove(index);
	}

	/// <summary>
	/// Performs necessary operations after a song or multiple songs are removed from the playlist.
	/// Updates the playlist's current state, reloads the player as required, and handles empty playlist scenarios.
	/// </summary>
	/// <param name="index">The index of the removed song if applicable, or -1 if the removed song is not playing.</param>
	private void HandleAfterRemove(int index)
	{
		var currentPlaylist = Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString() ?? "";
		if (currentPlaylist.StartsWith("CustomPlaylist__") && currentPlaylist.Substring("CustomPlaylist__".Length) == PlaylistHeader.Text)
		{
			if (PlayListSongs.Count > 0)
			{
				string track = "";
				if (index == -1)
				{
					track = MusicPlayer.Instance.CurrentSong;
				}
				else
				{
					if (index < PlayListSongs.Count)
						track = PlayListSongs[index].Path;
					else
						track = PlayListSongs[PlayListSongs.Count - 1].Path;
				}

				List<string> songPaths = PlayListSongs.Select(s => s.Path).ToList();
				MusicPlayer.Instance.LoadPlaylist(songPaths, track, MusicPlayer.Instance.IsPlaying, dontReloadCurrent: true);
			}
			else
			{
				MusicPlayer.Instance.CurrentSong = "";
				MusicPlayer.Instance.ResetOrReloadPlayer();
			}
		}

		HandleEmptyPlayList(scrollToSelectedItem: true);
	}

	/// <summary>
	/// Handles the sorting of playlist songs based on the selected sorting criteria from the menu.
	/// </summary>
	/// <param name="sender">The source of the event, typically a MenuFlyoutItem, containing the sorting criterion in its Tag property.</param>
	/// <param name="e">Event data that provides information about the Click event.</param>
	private async void SortPlayList_Click(object sender, RoutedEventArgs e)
	{
		var orderWay = (sender as MenuFlyoutItem)?.Tag?.ToString() switch
		{
			"TitleAsc" => (SongProperty.Title, true),
			"TitleDesc" => (SongProperty.Title, false),
			"ArtistsAsc" => (SongProperty.Artists, true),
			"ArtistsDesc" => (SongProperty.Artists, false),
			"AlbumAsc" => (SongProperty.Album, true),
			"AlbumDesc" => (SongProperty.Album, false),
			"YearAsc" => (SongProperty.Year, true),
			"YearDesc" => (SongProperty.Year, false),
			"DurationAsc" => (SongProperty.Duration, true),
			"DurationDesc" => (SongProperty.Duration, false),
			"TrackAsc" => (SongProperty.Track, true),
			"TrackDesc" => (SongProperty.Track, false),
			"PlayCountAsc" => (SongProperty.PlayCount, true),
			"PlayCountDesc" => (SongProperty.PlayCount, false),
			"ModifiedTimeAsc" => (SongProperty.DateAdded, true),
			"ModifiedTimeDesc" => (SongProperty.DateAdded, false),
			_ => (SongProperty.Title, true)
		};

		await DatabaseHelper.Instance.SortPlaylistSongs(PlaylistHeader.Text, orderWay.Item1, orderWay.Item2);
		LoadPlayListSongs();

		var currentPlaylist = Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString() ?? "";
		if (currentPlaylist.StartsWith("CustomPlaylist__") && currentPlaylist.Substring("CustomPlaylist__".Length) == PlaylistHeader.Text)
		{
			List<string> songPaths = PlayListSongs.Select(s => s.Path).ToList();
			MusicPlayer.Instance.LoadPlaylist(songPaths, MusicPlayer.Instance.CurrentSong, MusicPlayer.Instance.IsPlaying, dontReloadCurrent: true);
		}

		GlobalNotification.Success($"Playlist {PlaylistHeader.Text} sorted.", subTitle: "Playlists", duration: TimeSpan.FromSeconds(3), key: "playlist-sort");
	}

	/// <summary>
	/// Persists the current order of <see cref="PlayListSongs"/> to the database
	/// and updates the active MusicPlayer playlist order if this is the currently playing playlist.
	/// </summary>
	private async Task PersistPlaylistOrderAsync()
	{
		List<string> orderedPaths = PlayListSongs.Select(s => s.Path).ToList();
		await DatabaseHelper.Instance.ReorderPlaylistSongs(PlaylistHeader.Text, orderedPaths);

		var currentPlaylist = Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString() ?? "";
		if (currentPlaylist.StartsWith("CustomPlaylist__") && currentPlaylist.Substring("CustomPlaylist__".Length) == PlaylistHeader.Text)
		{
			MusicPlayer.Instance.LoadPlaylist(orderedPaths, MusicPlayer.Instance.CurrentSong, MusicPlayer.Instance.IsPlaying, dontReloadCurrent: true);
		}

		GlobalNotification.Success("Playlist order saved.", subTitle: PlaylistHeader.Text, duration: TimeSpan.FromSeconds(2.5), key: "playlist-reorder");
	}

	/// <summary>
	/// Handles completion of a drag-reorder operation on the playlist ListView.
	/// Persists the new track order to the database.
	/// </summary>
	private async void ListView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
	{
		await PersistPlaylistOrderAsync();
	}

	/// <summary>
	/// Moves the selected song to the top (first position) of the playlist.
	/// </summary>
	private async void MoveToTop_Click(object sender, RoutedEventArgs e)
	{
		var song = (sender as MenuFlyoutItem)?.DataContext as Song;
		if (song == null) return;
		int index = PlayListSongs.IndexOf(song);
		if (index <= 0) return;
		PlayListSongs.Move(index, 0);
		await PersistPlaylistOrderAsync();
	}

	/// <summary>
	/// Moves the selected song up by one position in the playlist.
	/// </summary>
	private async void MoveUp_Click(object sender, RoutedEventArgs e)
	{
		var song = (sender as MenuFlyoutItem)?.DataContext as Song;
		if (song == null) return;
		int index = PlayListSongs.IndexOf(song);
		if (index <= 0) return;
		PlayListSongs.Move(index, index - 1);
		await PersistPlaylistOrderAsync();
	}

	/// <summary>
	/// Moves the selected song down by one position in the playlist.
	/// </summary>
	private async void MoveDown_Click(object sender, RoutedEventArgs e)
	{
		var song = (sender as MenuFlyoutItem)?.DataContext as Song;
		if (song == null) return;
		int index = PlayListSongs.IndexOf(song);
		if (index < 0 || index >= PlayListSongs.Count - 1) return;
		PlayListSongs.Move(index, index + 1);
		await PersistPlaylistOrderAsync();
	}

	/// <summary>
	/// Moves the selected song to the bottom (last position) of the playlist.
	/// </summary>
	private async void MoveToBottom_Click(object sender, RoutedEventArgs e)
	{
		var song = (sender as MenuFlyoutItem)?.DataContext as Song;
		if (song == null) return;
		int index = PlayListSongs.IndexOf(song);
		if (index < 0 || index >= PlayListSongs.Count - 1) return;
		PlayListSongs.Move(index, PlayListSongs.Count - 1);
		await PersistPlaylistOrderAsync();
	}

	/// <summary>
	/// Moves all selected songs to the top of the playlist, preserving their relative order.
	/// </summary>
	private async void MoveMultiToTop_Click(object sender, RoutedEventArgs e)
	{
		var view = GetCurrentViewStyle();
		var selectedSet = view.SelectedItems.OfType<Song>().ToHashSet();
		if (selectedSet.Count == 0) return;

		var orderedSelected = PlayListSongs.Where(s => selectedSet.Contains(s)).ToList();
		for (int i = 0; i < orderedSelected.Count; i++)
		{
			var song = orderedSelected[i];
			int currentIndex = PlayListSongs.IndexOf(song);
			if (currentIndex != i)
			{
				PlayListSongs.Move(currentIndex, i);
			}
		}

		foreach (var song in orderedSelected)
		{
			if (!view.SelectedItems.Contains(song))
			{
				view.SelectedItems.Add(song);
			}
		}

		if (orderedSelected.Count > 0)
		{
			view.ScrollIntoView(orderedSelected[0]);
		}

		await PersistPlaylistOrderAsync();
	}

	/// <summary>
	/// Moves all selected songs up by one position in the playlist.
	/// </summary>
	private async void MoveMultiUp_Click(object sender, RoutedEventArgs e)
	{
		var view = GetCurrentViewStyle();
		var selectedSet = view.SelectedItems.OfType<Song>().ToHashSet();
		if (selectedSet.Count == 0) return;

		var orderedSelected = PlayListSongs.Where(s => selectedSet.Contains(s)).ToList();
		for (int i = 0; i < orderedSelected.Count; i++)
		{
			var song = orderedSelected[i];
			int currentIndex = PlayListSongs.IndexOf(song);
			if (currentIndex > 0 && !selectedSet.Contains(PlayListSongs[currentIndex - 1]))
			{
				PlayListSongs.Move(currentIndex, currentIndex - 1);
			}
		}

		foreach (var song in orderedSelected)
		{
			if (!view.SelectedItems.Contains(song))
			{
				view.SelectedItems.Add(song);
			}
		}

		if (orderedSelected.Count > 0)
		{
			view.ScrollIntoView(orderedSelected[0]);
		}

		await PersistPlaylistOrderAsync();
	}

	/// <summary>
	/// Moves all selected songs down by one position in the playlist.
	/// </summary>
	private async void MoveMultiDown_Click(object sender, RoutedEventArgs e)
	{
		var view = GetCurrentViewStyle();
		var selectedSet = view.SelectedItems.OfType<Song>().ToHashSet();
		if (selectedSet.Count == 0) return;

		var orderedSelected = PlayListSongs.Where(s => selectedSet.Contains(s)).Reverse().ToList();
		for (int i = 0; i < orderedSelected.Count; i++)
		{
			var song = orderedSelected[i];
			int currentIndex = PlayListSongs.IndexOf(song);
			if (currentIndex < PlayListSongs.Count - 1 && !selectedSet.Contains(PlayListSongs[currentIndex + 1]))
			{
				PlayListSongs.Move(currentIndex, currentIndex + 1);
			}
		}

		var normalOrdered = PlayListSongs.Where(s => selectedSet.Contains(s)).ToList();
		foreach (var song in normalOrdered)
		{
			if (!view.SelectedItems.Contains(song))
			{
				view.SelectedItems.Add(song);
			}
		}

		if (normalOrdered.Count > 0)
		{
			view.ScrollIntoView(normalOrdered[^1]);
		}

		await PersistPlaylistOrderAsync();
	}

	/// <summary>
	/// Moves all selected songs to the bottom of the playlist, preserving their relative order.
	/// </summary>
	private async void MoveMultiToBottom_Click(object sender, RoutedEventArgs e)
	{
		var view = GetCurrentViewStyle();
		var selectedSet = view.SelectedItems.OfType<Song>().ToHashSet();
		if (selectedSet.Count == 0) return;

		var orderedSelected = PlayListSongs.Where(s => selectedSet.Contains(s)).ToList();
		for (int i = orderedSelected.Count - 1; i >= 0; i--)
		{
			var song = orderedSelected[i];
			int currentIndex = PlayListSongs.IndexOf(song);
			int targetIndex = PlayListSongs.Count - 1 - (orderedSelected.Count - 1 - i);
			if (currentIndex != targetIndex)
			{
				PlayListSongs.Move(currentIndex, targetIndex);
			}
		}

		foreach (var song in orderedSelected)
		{
			if (!view.SelectedItems.Contains(song))
			{
				view.SelectedItems.Add(song);
			}
		}

		if (orderedSelected.Count > 0)
		{
			view.ScrollIntoView(orderedSelected[^1]);
		}

		await PersistPlaylistOrderAsync();
	}


	/// <summary>
	/// Represents a collection of playlist names retrieved from the data source.
	/// </summary>
	private List<string>? playLists;

	/// <summary>
	/// Handles the click event triggered for renaming a playlist.
	/// Shows a dialog where the user can enter a new name for the playlist, performs the renaming
	/// operation in the database, and updates the playlist header and navigation structure.
	/// </summary>
	/// <param name="sender">The source of the event, typically the MenuFlyoutItem that is clicked.</param>
	/// <param name="e">The event-specific data for the click action.</param>
	private async void RenamePlayList_Click(object sender, RoutedEventArgs e)
	{
		RenamePlaylistDialog.Visibility = Visibility.Visible;
		RenamePlaylistDialog.RequestedTheme = App.Current.ThemeService.ElementTheme;
		PlaylistNameBox.Text = PlaylistHeader.Text;
		playLists = await DatabaseHelper.Instance.GetAllPlaylistNames();
		OnPlaylistNameChanged(null, null);

		MainWindow._instance.WindowResizePermission(false);
		ContentDialogResult result = await RenamePlaylistDialog.ShowAsync();
		MainWindow._instance.WindowResizePermission(true);

		if (result == ContentDialogResult.Primary)
		{
			var playlistsGroup = App.Current.NavService.MenuItems![2] as NavigationViewItem;
			var tag = "Tunetastic.Views.PlaylistViews." + WhitespaceRegex().Replace(PlaylistNameBox.Text.Trim(), "_") + "CustomPlaylist";
			if (playlistsGroup != null)
			{
				DataGroup dataGroup = new();
				dataGroup.UniqueId = tag;
				dataGroup.Title = PlaylistNameBox.Text.Trim();

				var playListNavigationItem = playlistsGroup.MenuItems.Select(x => x as NavigationViewItem).FirstOrDefault(x => x?.Tag.ToString() == "Tunetastic.Views.PlaylistViews." + WhitespaceRegex().Replace(PlaylistHeader.Text, "_") + "CustomPlaylist");
				if (playListNavigationItem != null)
				{
					var oldTag = playListNavigationItem.Tag.ToString();
					if (oldTag != null) NavigationPageMappings.PageDictionary.Remove(oldTag);

					playListNavigationItem.Content = new TextBlock
					{
						Text = dataGroup.Title,
						TextTrimming = TextTrimming.CharacterEllipsis
					};
					playListNavigationItem.Tag = tag;
					playListNavigationItem.DataContext = dataGroup;
					ToolTipService.SetToolTip(playListNavigationItem, dataGroup.Title);
				}
			}
			var oldPlaylistName = PlaylistHeader.Text;
			var newPlaylistName = PlaylistNameBox.Text.Trim();
			await DatabaseHelper.Instance.RenamePlaylist(oldPlaylistName, newPlaylistName);
			PlaylistHeader.Text = newPlaylistName;
			MainPage._instance?.UpdatePageParameterInHistory(oldPlaylistName, newPlaylistName);

			var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
			var currentPlaylist = localSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString() ?? "";
			if (currentPlaylist.StartsWith("CustomPlaylist__") && currentPlaylist.Substring("CustomPlaylist__".Length) == oldPlaylistName)
			{
				localSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "CustomPlaylist__" + newPlaylistName;
			}

			AddNoResultsMessage();
			GlobalNotification.Success("Playlist renamed to " + PlaylistHeader.Text + ".", subTitle: "Playlists", duration: TimeSpan.FromSeconds(4));
		}
		playLists = null;
	}

	/// <summary>
	/// Handles the event triggered when the text in the playlist name input box changes.
	/// Updates the error message and enables/disables the primary button of the dialog based on validation rules.
	/// </summary>
	/// <param name="sender">The source of the event, typically the TextBox that contains the playlist name entered by the user.</param>
	/// <param name="e">Event data containing information about the text change, such as the new text value.</param>
	private void OnPlaylistNameChanged(object? sender, TextChangedEventArgs? e)
	{
		string name = PlaylistNameBox.Text.Trim();
		ErrorMessage.Text = "";
		RenamePlaylistDialog.IsPrimaryButtonEnabled = false;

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

		RenamePlaylistDialog.IsPrimaryButtonEnabled = ErrorMessage.Text == "";
	}

	/// <summary>
	/// Cleans a provided file name by removing invalid characters and trimming it to ensure compliance with file system constraints.
	/// </summary>
	/// <param name="name">The input file name to sanitize.</param>
	/// <returns>A sanitized string that can be safely used as a file name, or an empty string if the input is invalid.</returns>
	private static string SanitizeFileName(string name)
	{
		var invalidChars = Path.GetInvalidFileNameChars();
		var cleaned = new string(name.Where(ch => !invalidChars.Contains(ch)).ToArray());

		cleaned = SurrogateCharRegex().Replace(cleaned, "");

		cleaned = cleaned.Trim().TrimEnd('.');

		string downloadsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
		var maxlength = 255 - (downloadsPath.Length + 10);
		if (cleaned.Length > maxlength)
			cleaned = cleaned.Substring(0, maxlength);

		return string.IsNullOrWhiteSpace(cleaned) ? "" : cleaned;
	}

	/// <summary>
	/// Handles the click event for exporting the playlist, allowing the user to specify the file name and format for the exported playlist.
	/// </summary>
	/// <param name="sender">The source of the event, typically the menu item or button clicked by the user.</param>
	/// <param name="e">An object containing event data for the click event.</param>
	private async void ExportPlayList_Click(object sender, RoutedEventArgs e)
	{
		ExportDialog.Visibility = Visibility.Visible;
		ExportDialog.RequestedTheme = App.Current.ThemeService.ElementTheme;
		ExportTextBox.Text = SanitizeFileName(PlaylistHeader.Text);
		OnPlaylistExportNameChanged(null, null);
		ExportFormat.SelectedIndex = 0;

		MainWindow._instance.WindowResizePermission(false);
		ContentDialogResult result = await ExportDialog.ShowAsync();
		MainWindow._instance.WindowResizePermission(true);

		if (result == ContentDialogResult.Primary)
		{
			await ImportExportPlaylist.Export(ExportTextBox.Text.Trim(), (ExportFormat.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "M3U8", PlayListSongs.Select(x => x.Path).ToList());
		}
	}

	/// <summary>
	/// Handles changes to the playlist export name, validating the input and updating UI elements accordingly.
	/// </summary>
	/// <param name="sender">The source of the event, typically the TextBox where the user enters the playlist name.</param>
	/// <param name="e">An object containing information about the TextChanged event.</param>
	private void OnPlaylistExportNameChanged(object? sender, TextChangedEventArgs? e)
	{
		string name = ExportTextBox.Text.Trim();
		ExportErrorMessage.Text = "";
		ExportDialog.IsPrimaryButtonEnabled = false;

		string downloadsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
		var maxlength = 255 - (downloadsPath.Length + 10);

		ExportErrorMessage.Text = name switch
		{
			_ when string.IsNullOrWhiteSpace(name) => "Playlist name cannot be empty",
			_ when new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }.Contains(name.ToUpper()) => "This name is reserved by the system",
			_ when name.Any(c => Path.GetInvalidFileNameChars().Contains(c)) => "Name contains invalid characters: \\ / : * ? \" < > |",
			_ when name.EndsWith(" ") || name.EndsWith(".") => "Name cannot end with a period",
			_ when name.Length > maxlength => "Name is too long",
			_ when name.Any(c => CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Surrogate) => "Name cannot contain emojis or special symbols.",
			_ when name.Any(c => CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.OtherSymbol) => "Name cannot contain emojis or special symbols.",
			_ when name.Any(c => CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Control) => "Name cannot contain emojis or special symbols.",
			_ when name.Any(c => CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.PrivateUse) => "Name cannot contain emojis or special symbols.",
			_ when playLists != null && playLists.Contains(name) => "Playlist name already exists",
			_ => ""
		};

		ExportDialog.IsPrimaryButtonEnabled = ErrorMessage.Text == "";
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
		"“Your playlists are patiently waiting for music to exist.”\nCheck your settings—your library’s absence is making even silence hard to categorize.",
		"“Nothing to compile, nothing to shuffle—just a curator with nothing to curate.”\nAdd your songs and let this page fulfill its destiny as a sonic librarian.",
		"“We’d love to show your playlists—but the guest of honor (your tracks) hasn’t arrived.”\nScan your library or this page starts filing motivational quotes under ‘Jazz.’",
		"“This isn’t a music drought—it’s a library blackout.”\nEnsure your songs are added before it starts building playlists out of system alerts.",
		"“PlaylistPage is ready to organize your vibes. It just needs some actual vibes.”\nCheck your settings and give it something other than echo to alphabetize.",
		"“So many categories. So few candidates.”\nScan your tracks or this page starts sorting daydreams into folders.",
		"“The architecture is here. The records are missing.”\nAdd your songs before the page starts shelving empty labels with tragic optimism.",
		"“This canvas craves music. Right now, it’s just humming confusion.”\nScan your songs—this blankness is starting to sound like accidental performance art.",
		"“Playlists are lined up like shelves, waiting for meaning.”\nYour library needs scanning or this page starts labeling ambient voids as genres.",
		"“This page is like a party planner with zero RSVPs.”\nCheck your settings to invite music to the playlist festivities.",
	};

	/// <summary>
	/// Adds a formatted "No Results" message to the UI for scenarios where the most played songs list is empty.
	/// </summary>
	/// <remarks>
	/// This method randomly selects a message from a predefined list of witty "No Results" messages.
	/// It splits the selected message into lines, formats the first line with an italic font style,
	/// and then displays both lines in corresponding text blocks within the UI. This serves to provide
	/// a user-friendly notification while the data is unavailable or insufficient to populate the most played list.
	/// </remarks>
	private void AddNoResultsMessage()
	{
		string playlistName = PlaylistHeader.Text;
		string message = NoResultsMessages[Random.Shared.Next(NoResultsMessages.Count)];
		var lines = message.Split('\n');

		NoResultsTextBlock.Inlines.Clear();

		void AddFormattedLine(string line, Windows.UI.Text.FontStyle style)
		{
			const string placeholder = "{{PlaylistName}}";
			int index = line.IndexOf(placeholder);

			if (index == -1)
			{
				NoResultsTextBlock.Inlines.Add(new Run
				{
					Text = line,
					FontStyle = style
				});
				return;
			}

			if (index > 0)
			{
				NoResultsTextBlock.Inlines.Add(new Run
				{
					Text = line.Substring(0, index),
					FontStyle = style
				});
			}

			NoResultsTextBlock.Inlines.Add(new Run
			{
				Text = playlistName,
				FontWeight = FontWeights.ExtraBold,
				FontStyle = style
			});

			string after = line.Substring(index + placeholder.Length);
			if (!string.IsNullOrEmpty(after))
			{
				NoResultsTextBlock.Inlines.Add(new Run
				{
					Text = after,
					FontStyle = style
				});
			}
		}

		AddFormattedLine(lines[0], Windows.UI.Text.FontStyle.Italic);
		NoResultsTextBlock.Inlines.Add(new LineBreak());
		AddFormattedLine(lines[1], Windows.UI.Text.FontStyle.Normal);
	}

	/// <summary>
	/// Contains a collection of entertaining and motivational messages to display when no results are available on the page.
	/// </summary>
	/// <remarks>
	/// This collection is designed to engage the user in a playful and encouraging manner when the page has no data to show, such as
	/// when songs have not been played enough to meet the ranking criteria. Each message consists of two parts separated by a newline
	/// character and is intended to provide humor and incentive for deeper interaction with the music library.
	/// </remarks>
	private readonly List<string> NoResultsMessages = new()
	{
		"“This playlist tried to manifest music. It got static instead.”\nToss something into {{PlaylistName}} before it starts charging crystals.",
		"“This playlist is waiting like a puppy by the door.”\nDrop in a track before {{PlaylistName}} chews on your audio drivers out of boredom.",
		"“Right now, this playlist is just a suspiciously well-designed void.”\nFeed {{PlaylistName}} a song—or it rebrands as minimalist confusion.",
		"“This playlist currently identifies as ‘fictional.’”\nUpload a track before {{PlaylistName}} joins fantasy novels under ‘things that never happened.’",
		"“The vibes are immaculate. The sound? Imaginary.”\nSend music to {{PlaylistName}} before it starts hallucinating beats.",
		"“{{PlaylistName}} is technically a playlist. Emotionally, it’s a dating app profile with no matches.”\nSwipe in a song before it starts questioning its worth.",
		"“Even tumbleweeds are too loud for this playlist.”\nSneak in a track before {{PlaylistName}} installs a volume limiter on life.",
		"“This playlist dreams of greatness. It wakes up to awkward silence.”\nDrop a tune before {{PlaylistName}} writes a self-help book called Trackless But Trying.",
		"“If silence were an Olympic sport, this playlist would medal.”\nBreak the streak before {{PlaylistName}} starts coaching quiet.",
		"“This playlist got stood up by its own content.”\nRescue {{PlaylistName}} before it swipes left on every available genre.",
		"“Right now, this playlist is just a blank canvas throwing side-eye.”\nAdd some spice before {{PlaylistName}} starts painting passive-aggressive lyrics.",
		"“{{PlaylistName}} rehearsed its acceptance speech. There’s still no guest list.”\nInvite a few songs before it starts thanking imaginary fans.",
		"“The playlist brought emotional depth. The songs ghosted.”\nSend backup before {{PlaylistName}} starts texting punctuation marks for company.",
		"“There’s plenty of space. Just not enough courage to admit it’s lonely.”\nSlide a track into {{PlaylistName}} before it starts monologuing to loading indicators.",
		"“{{PlaylistName}} updated its status to: Emotionally buffering.”\nHit it with a beat before it starts posting vague lyrics as cries for help.",
		"“The playlist is holding auditions. Not a single artist showed.”\nSend talent before {{PlaylistName}} casts silence in a lead role.",
		"“This playlist is staring at you with blank intensity.”\nOffer a track before {{PlaylistName}} starts blinking in Morse code for help.",
		"“{{PlaylistName}} is dressed up, nowhere to go, and humming to itself.”\nFix that before it turns the ‘repeat’ button into a life philosophy.",
		"“The playlist tried to play itself. Even that didn’t work.”\nAdd a track before {{PlaylistName}} starts writing apology notes to its own UI.",
		"“It wanted drama, romance, and rhythm. It got abandoned at page one.”\nSend in something catchy before {{PlaylistName}} signs up for background actor roles in radio silence."
	};
}
