using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using Tunetastic.Common.Infrastructure;
using Tunetastic.Common.Services.TaskbarOverlay;
using Tunetastic.Overlay;
using Windows.Services.Store;
using Windows.UI;

namespace Tunetastic.Views;

/// <summary>
/// Represents the settings page in the application, allowing users to manage and modify various application settings.
/// </summary>
/// <remarks>
/// The <c>SettingsPage</c> is a UI page that provides options to configure application behaviors such as track preferences,
/// scanning options on startup, audio controls, and UI enhancements. It uses data binding and user interactions to reflect
/// changes dynamically in the application settings.
/// </remarks>
public sealed partial class SettingsPage : Page
{
	/// <summary>Runs a UI action on this page's dispatcher thread and awaits its completion.</summary>
	private Task RunOnUiThreadAsync(Action action)
	{
		if (DispatcherQueue.HasThreadAccess)
		{
			action();
			return Task.CompletedTask;
		}

		var completion = new TaskCompletionSource<object?>();
		if (!DispatcherQueue.TryEnqueue(() =>
		{
			try
			{
				action();
				completion.SetResult(null);
			}
			catch (Exception ex)
			{
				completion.SetException(ex);
			}
		}))
		{
			completion.SetException(new InvalidOperationException("Unable to enqueue UI action."));
		}
		return completion.Task;
	}

	public ObservableCollection<LibraryModel> Libraries
	{
		get; set;
	} = new();

	public ObservableCollection<MusicFormatModel> AllFormats
	{
		get; set;
	} = new();

	public ObservableCollection<MusicFormatCategoryModel> CategorizedFormats
	{
		get; set;
	} = new();

	public MusicFormatCategoryModel? SelectedCategory { get; set; }

	public SettingViewModel ViewModel { get; }

	private int clickCounter;

	public SettingsPage()
	{
		ViewModel = App.GetService<SettingViewModel>();
		this.InitializeComponent();

		ApplyLocalizedToggleSwitchLabels();
		this.Loaded += (s, e) => ApplyLocalizedToggleSwitchLabels();

		LoadAppearanceAndBehaviourSettings();

		_ = LoadLibrarySettings();

		LoadAudioAndPlayBackSettings();

		UpdateExtentionListOnUI();

		LoadAboutSectionSettings();

		if (LibraryScanner.IsScanning) ScanButton_Click(null, null);
		Page_ActualThemeChanged(null, null);

		clickCounter = 5;
	}

	/// <summary>
	/// Handles the event when the "Add New Folder" button is clicked.
	/// This method is responsible for initiating the process of creating a new folder
	/// in the application's user interface or file system as applicable.
	/// </summary>
	/// <param name="sender">The source of the event, typically the "Add New Folder" button.</param>
	/// <param name="e">An instance of EventArgs containing the event data.</param>

	private void ApplyLocalizedToggleSwitchLabels()
	{
		string onText = LocalizationService.GetString("ToggleSwitch_On");
		string offText = LocalizationService.GetString("ToggleSwitch_Off");

		ToggleSwitch?[] switches = [
			IgnoreDup, ScanAtStart, AutoSyncSwitch,
			ArtistsToggle, AlbumsToggle, GenresToggle, YearsToggle,
			RecentlyAddedToggle, RecentlyPlayedToggle, MostPlayedToggle,
			PlayPauseStopFadeSwitch, AutoAdvanceSwitch, ManualTrackChangeSwitch,
			PreviousReset, RestartTrackOnSelection, UseSystemVolume,
			PauseOnMute, ResumeOnUnmute, AutoStart, ForwardRewindButtonVisibility,
			RainbowToggle, RainbowOnlyDuringPlayback, MinimizeToTray,
			TaskBarOverlay, CheckForUpdatesStartupToggle, VersionInfoToggle
		];

		foreach (var sw in switches)
		{
			if (sw != null)
			{
				sw.OnContent = onText;
				sw.OffContent = offText;
			}
		}
	}

	private async void AddNewFolder_ButtonClick(object sender, RoutedEventArgs e)
	{
		var picker = new FolderPicker((sender as Button)!.XamlRoot.ContentIslandEnvironment.AppWindowId);
		picker.CommitButtonText = LocalizationService.GetString("FolderPicker_AddFolderCommit");
		picker.SuggestedStartLocation = PickerLocationId.MusicLibrary;

		try
		{
			var musicfolder = await picker.PickSingleFolderAsync();

			if (musicfolder != null)
			{
				var libraryModel = new LibraryModel
				{
					Name = Path.GetFileName(musicfolder.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
					Path = musicfolder.Path
				};

				await DatabaseHelper.Instance.AddOrUpdateLibrary(libraryModel);

				Libraries?.Clear();
				Libraries?.AddRange(await DatabaseHelper.Instance.GetAllLibraries());

				LibraryFolders.IsExpanded = true;
				GlobalNotification.Info(LocalizationService.GetString("Settings_Notify_PleaseFullScan"));

				await Task.Delay(300);
				FullScanButton.Highlight(pulses: 3, pulseDurationMs: 1000);
			}
		}
		catch (Exception)
		{
			GlobalNotification.Error(LocalizationService.GetString("Settings_Notify_ErrorAddingFolder"));
		}
	}

	/// <summary>
	/// Removes a folder from the list of user-specified libraries.
	/// This method is triggered when the "Remove Folder" button is clicked,
	/// and it updates the list of libraries and saves the updated list to a binary file.
	/// </summary>
	/// <param name="sender">The source of the event, typically a Button control.</param>
	/// <param name="e">The event data associated with the button click event.</param>
	private async void RemoveFolder_ButtonClick(object sender, RoutedEventArgs e)
	{
		var button = sender as Button;

		if (button!.CommandParameter is LibraryModel library)
		{
			await DatabaseHelper.Instance.RemoveLibrary(library);
			Libraries.Remove(library);

			if (Libraries.Count == 0)
			{
				AutoSyncSwitch.IsOn = false;
				GlobalNotification.Warning(LocalizationService.GetString("Settings_Notify_AllLibrariesRemoved"));
			}
			else
			{
				GlobalNotification.Info(LocalizationService.GetString("Settings_Notify_PleaseFullScan"));
				await Task.Delay(300);
				FullScanButton.Highlight(pulses: 3, pulseDurationMs: 1000);
			}
		}
	}

	/// <summary>
	/// Handles the click event for the Scan button.
	/// Triggers the process of scanning the music library, updates scan progress visuals
	/// in the UI, and ensures the button's state reflects the scanning activity.
	/// </summary>
	/// <param name="sender">The source of the event, generally the Scan button.</param>
	/// <param name="e">Event data associated with the button click event.</param>
	private async void ScanButton_Click(object? sender, RoutedEventArgs? e)
	{
		if (LibraryScanner.IsScanning)
		{
			await RunOnUiThreadAsync(() =>
			{
				CustomProgressBar.Visibility = Visibility.Visible;
				FullScan.IsEnabled = false;
			});

			while (LibraryScanner.IsScanning)
			{
				await RunOnUiThreadAsync(() =>
				{
					ProgressFill.Width = LibraryScanner.ScanProgress * 2;
					ProgressFillText.Text = $"{LibraryScanner.ScanProgress}%";
				});
				await Task.Delay(10);
			}

			for (double i = 1; i >= 0; i -= 0.02)
			{
				double opacity = i;
				await RunOnUiThreadAsync(() =>
				{
					CustomProgressBar.Opacity = opacity;
					ProgressFillText.Opacity = opacity;
				});
				await Task.Delay(1);
			}
			await RunOnUiThreadAsync(() =>
			{
				CustomProgressBar.Visibility = Visibility.Collapsed;
				FullScan.IsEnabled = true;
			});
			return;
		}

		var pendingTasks = await DatabaseHelper.Instance.GetAllPendingTagWrites();
		if (pendingTasks.Count > 0)
		{
			Windows.Foundation.IAsyncOperation<ContentDialogResult>? showOperation = null;
			await RunOnUiThreadAsync(() =>
			{
				var dialog = new ContentDialog
				{
					Title = LocalizationService.GetString("Settings_Dialog_ScanPendingWrites_Title"),
					PrimaryButtonText = LocalizationService.GetString("Settings_Dialog_ScanPendingWrites_Continue"),
					SecondaryButtonText = LocalizationService.GetString("Settings_Dialog_ScanPendingWrites_Cancel"),
					RequestedTheme = App.Current.ThemeService.ActualTheme,
					DefaultButton = ContentDialogButton.Primary,
					Content = new Grid
					{
						Children =
						{
							new TextBlock
							{
								Text = $"{LocalizationService.FormatPluralString("Settings_Dialog_ScanPendingWrites_Message", pendingTasks.Count)}\n\n{LocalizationService.GetString("Common_DoYouWantToContinue")}",
								TextWrapping = TextWrapping.WrapWholeWords
							}
						}
					},
					XamlRoot = this.Content.XamlRoot
				};
				MainWindow._instance?.WindowResizePermission(false);
				showOperation = dialog.ShowAsync();
			});
			var result = await showOperation!;
			await RunOnUiThreadAsync(() => MainWindow._instance?.WindowResizePermission(true));
			if (result != ContentDialogResult.Primary)
			{
				return;
			}
		}

		await RunOnUiThreadAsync(() =>
		{
			FullScan.IsEnabled = false;
			ProgressFill.Width = 0;
			CustomProgressBar.Opacity = 0;
			ProgressFillText.Opacity = 0;
			ProgressFillText.Text = "0%";
			CustomProgressBar.Visibility = Visibility.Visible;
		});
		await Task.Delay(2);

		await LibraryWatcherService.StopWatching(drainPending: false);
		await Task.Delay(5);
		_ = new LibraryScanner().UpdateMetaData();

		for (double i = 0; i <= 1; i += 0.1)
		{
			double opacity = i;
			await RunOnUiThreadAsync(() =>
			{
				CustomProgressBar.Opacity = opacity;
				ProgressFillText.Opacity = opacity;
			});
			await Task.Delay(1);
		}

		while (LibraryScanner.IsScanning)
		{
			await RunOnUiThreadAsync(() =>
			{
				ProgressFill.Width = LibraryScanner.ScanProgress * 2;
				ProgressFillText.Text = $"{LibraryScanner.ScanProgress}%";
			});
			await Task.Delay(10);
		}

		for (double i = 1; i >= 0; i -= 0.02)
		{
			double opacity = i;
			await RunOnUiThreadAsync(() =>
			{
				CustomProgressBar.Opacity = opacity;
				ProgressFillText.Opacity = opacity;
			});
			await Task.Delay(1);
		}
		await RunOnUiThreadAsync(() =>
		{
			CustomProgressBar.Visibility = Visibility.Collapsed;
			FullScan.IsEnabled = true;
		});
		await AutoScanService.ResumeIfEnabled();
	}

	/// <summary>	/// Handles the toggled event for the "Ignore Duplicate Tracks" setting.
	/// This method updates the application's settings to enable or disable
	/// ignoring duplicate tracks based on the user's choice.
	/// </summary>
	/// <param name="sender">The source of the event, typically the ToggleSwitch instance.</param>
	/// <param name="e">Event data containing information about the toggled event.</param>
	private void IgnoreDup_Toggled(object sender, RoutedEventArgs e)
	{
		if (sender is ToggleSwitch toggleSwitch)
			Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.IgnoreDuplicateEnabled)] = toggleSwitch.IsOn;
	}

	/// <summary>
	/// Handles the toggling action of the "Scan At Startup" setting.
	/// Updates the application's library settings to enable or disable
	/// scanning for tracks in the library during application startup.
	/// </summary>
	/// <param name="sender">The source of the event, typically the ToggleSwitch control.</param>
	/// <param name="e">Event data that provides information about the toggle action.</param>
	private void ScanAtStart_Toggled(object sender, RoutedEventArgs e)
	{
		if (sender is ToggleSwitch toggleSwitch)
			Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.ScanAtStartup)] = toggleSwitch.IsOn;
	}

	/// <summary>
	/// Handles the event triggered when the value of the NumberBox changes.
	/// This method is used to process or respond to the updated value entered by the user.
	/// </summary>
	/// <param name="sender">The source of the event, typically the NumberBox control.</param>
	/// <param name="e">An object containing the event data, which provides details about the value change.</param>
	private void NumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => DispatcherQueue.GetForCurrentThread().TryEnqueue(DispatcherQueuePriority.Normal, async () =>
	{
		var numberBox = sender as NumberBox;

		if (numberBox?.Value < 0 || double.IsNaN(numberBox!.Value))
		{
			numberBox.Value = 0;
		}
		IgnoreTrack.Description = LocalizationService.FormatPluralString("Settings_IgnoreShortTracks_Description", (int)(numberBox?.Value ?? 0));

		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.IgnoreTracksBelowDuration)] = numberBox?.Value;
	});

	/// <summary>
	/// Updates the list of file format extensions displayed on the user interface.
	/// This method retrieves the list of supported music file formats from the database,
	/// updates the internal collection of formats, and refreshes the UI description to
	/// reflect the enabled file extensions. If no file extensions are enabled, a default
	/// message indicating this is displayed on the UI.
	/// </summary>
	private async void UpdateExtentionListOnUI()
	{
		var formatList = await DatabaseHelper.Instance.GetAllMusicFormats();

		DispatcherQueue.TryEnqueue(() =>
		{
			AllFormats.Clear();
			AllFormats.AddRange(formatList);

			RebuildCategorizedFormats();

			ExtensionDescription();
		});
	}

	private static string GetLocalizedCategoryDescription(string category, string fallback)
	{
		return category switch
		{
			"Lossy" => LocalizationService.GetString("FormatCategory_Lossy_Desc"),
			"Lossless" => LocalizationService.GetString("FormatCategory_Lossless_Desc"),
			"Lossless / Container" => LocalizationService.GetString("FormatCategory_LosslessContainer_Desc"),
			"Lossless / Lossy / Container" => LocalizationService.GetString("FormatCategory_LosslessLossyContainer_Desc"),
			"Lossless / Lossy" => LocalizationService.GetString("FormatCategory_LosslessLossy_Desc"),
			"Lossless / Lossy / Legacy" => LocalizationService.GetString("FormatCategory_LosslessLossyLegacy_Desc"),
			"Container" => LocalizationService.GetString("FormatCategory_Container_Desc"),
			_ => fallback
		};
	}

	private void RebuildCategorizedFormats()
	{
		var grouped = AllFormats
			.GroupBy(f => f.Category)
			.Select(g => new MusicFormatCategoryModel
			{
				Category = g.Key,
				CategoryDescription = GetLocalizedCategoryDescription(g.Key, g.First().CategoryDescription),
				Items = new ObservableCollection<MusicFormatModel>(g)
			}).ToList();

		CategorizedFormats.Clear();
		CategorizedFormats.AddRange(grouped);

		foreach (var cat in grouped)
		{
			if (cat.Items != null)
				cat.CategoryEnabled = cat.Items.All(i => i.Enabled);
		}
	}

	private async void Ext_ToggleSwitch_OnToggled(object sender, RoutedEventArgs e)
	{
		var toggle = sender as ToggleSwitch;

		if (toggle == null) return;

		if (toggle.DataContext is MusicFormatModel format)
			format.Enabled = toggle.IsOn;

		RefreshCategoryHeaderCounts();

		await VerifyToggleStatusAgainstDB();

		await RunOnUiThreadAsync(ExtensionDescription);
	}

	/// <summary>
	/// Refreshes every category header so the accent pill badge (enabled/total extension count)
	/// stays up to date after individual extension toggles change.
	/// </summary>
	private void RefreshCategoryHeaderCounts()
	{
		foreach (var category in CategorizedFormats)
			category.RefreshCount();
	}

	private async Task VerifyToggleStatusAgainstDB()
	{
		var formatListFromDB = await DatabaseHelper.Instance.GetAllMusicFormats();

		var inSync = formatListFromDB.Zip(AllFormats, (db, ui) => db.Extension == ui.Extension && db.Enabled == ui.Enabled)
									 .All(match => match);

		await RunOnUiThreadAsync(() => ExtensionConfirmButton.Visibility = inSync ? Visibility.Collapsed : Visibility.Visible);
	}

	private void ExtensionDescription()
	{
		var enabledExtensions = AllFormats.Where(f => f.Enabled).Select(f => f.Extension.TrimStart('.')).ToList();

		var description = enabledExtensions.Any() ? LocalizationService.FormatString("Settings_FileExtensions_Allowed", string.Join(", ", enabledExtensions)) : LocalizationService.GetString("Settings_FileExtensions_None");

		FileExt.Description = description;
	}

	private async void ExtensionConfirmButton_Click(object sender, RoutedEventArgs e)
	{
		if (AllFormats.All(f => !f.Enabled))
		{
			GlobalNotification.Warning(LocalizationService.GetString("Settings_Notify_AtLeastOneFormat"));
			return;
		}

		foreach (var format in AllFormats)
			await DatabaseHelper.Instance.SetMusicFormatEnabled(extension: format.Extension, enabled: format.Enabled);

		await RunOnUiThreadAsync(() =>
		{
			ExtensionConfirmButton.Visibility = Visibility.Collapsed;
			GlobalNotification.Info(LocalizationService.GetString("Settings_Notify_PleaseFullScan"));
		});
		await Task.Delay(300);
		await RunOnUiThreadAsync(() => FullScanButton.HighlightAndBringIntoView(pulses: 3, pulseDurationMs: 1000));
	}

	private async void ConfigureCategoryButton_Click(object sender, RoutedEventArgs e)
	{
		var button = (Button)sender;
		var category = (MusicFormatCategoryModel)button.Tag;

		var ExtensionsDialog = new ContentDialog()
		{
			XamlRoot = App.MainWindow.Content.XamlRoot,
			RequestedTheme = App.Current.ThemeService.ActualTheme,
			PrimaryButtonText = LocalizationService.GetString("Settings_Dialog_ConfigureExtensions_Close"),
			DefaultButton = ContentDialogButton.Primary,
			MinWidth = 600,
			Height = 600,
		};

		ExtensionsDialog.Title = category.Category;

		var itemsControl = new ItemsControl { ItemsSource = category.Items };
		itemsControl.ItemTemplate = (DataTemplate)Resources["ExtensionCardTemplate"];

		ExtensionsDialog.Content = new ScrollViewer
		{
			Content = itemsControl
		};

		MainWindow._instance?.WindowResizePermission(false);
		await ExtensionsDialog.ShowAsync();
		await RunOnUiThreadAsync(() =>
		{
			MainWindow._instance?.WindowResizePermission(true);

			bool allEnabled = category.Items!.All(i => i.Enabled);
			category.CategoryEnabled = allEnabled;
			category.RefreshCount();

			var parentPanel = (StackPanel)button.Parent;
			var categoryToggle = parentPanel.Children.OfType<ToggleSwitch>().FirstOrDefault();
			if (categoryToggle != null)
			{
				categoryToggle.Toggled -= ExtCatToggleSwitch_Toggled;
				categoryToggle.IsOn = allEnabled;
				categoryToggle.Toggled += ExtCatToggleSwitch_Toggled;
			}
		});
	}

	private async void ExtCatToggleSwitch_Toggled(object sender, RoutedEventArgs e)
	{
		var toggle = (ToggleSwitch)sender;
		var category = (MusicFormatCategoryModel)toggle.Tag;

		if (category == null) return;

		foreach (var item in category.Items!)
			item.Enabled = toggle.IsOn;

		category.CategoryEnabled = toggle.IsOn;
		category.RefreshCount();

		await VerifyToggleStatusAgainstDB();

		await RunOnUiThreadAsync(ExtensionDescription);
	}

	/// <summary>
	/// Handles the toggled event for the Play/Pause/Stop Fade switch.
	/// This method updates the enabled state of the related fade slider
	/// and persists the toggle switch's state in the application settings.
	/// </summary>
	/// <param name="sender">The control that triggered the toggled event, typically a ToggleSwitch.</param>
	/// <param name="e">The event data for the toggled event, which may be null in some cases.</param>
	private void PlayPauseStopFadeSwitch_OnToggled(object sender, RoutedEventArgs? e)
	{
		var toggle = sender as ToggleSwitch;
		if (toggle != null)
			PlayPauseStopFadeSlider.IsEnabled = toggle.IsOn;
		else
			PlayPauseStopFadeSlider.IsEnabled = false;

		PlayPauseStopFadeSlider_OnIsEnabledChanged(PlayPauseStopFadeSwitch, null);
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.PlayPauseStopFadeStatus)] = PlayPauseStopFadeSwitch.IsOn;
	}

	/// <summary>
	/// Handles the event when the IsEnabled property of the PlayPauseStopFadeSlider control changes.
	/// Updates the slider value based on the persisted application settings and triggers the value changed event for further processing.
	/// </summary>
	/// <param name="sender">The source of the event, typically the PlayPauseStopFadeSlider control.</param>
	/// <param name="e">Event arguments containing details of the IsEnabled property change.</param>
	private void PlayPauseStopFadeSlider_OnIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs? e)
	{
		PlayPauseStopFadeSlider.Value = int.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.PlayPauseStopFadeValue)]?.ToString() ?? 700.ToString());
		PlayPauseStopFadeSlider_OnValueChanged(PlayPauseStopFadeSlider, null);
	}

	/// <summary>
	/// Handles the ValueChanged event for the PlayPauseStopFadeSlider.
	/// Saves the current slider value to local settings and updates the description of the
	/// PlayPauseStopFadeCard to reflect the fade time and its enablement status.
	/// </summary>
	/// <param name="sender">The slider control that triggered the event.</param>
	/// <param name="e">The event data containing the old and new values of the slider.</param>
	private void PlayPauseStopFadeSlider_OnValueChanged(object sender, RangeBaseValueChangedEventArgs? e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.PlayPauseStopFadeValue)] = PlayPauseStopFadeSlider.Value;
		PlayPauseStopFadeCard.Description = PlayPauseStopFadeSlider.IsEnabled ? LocalizationService.FormatString("Settings_FadePlayPauseStop_EnabledDescription", PlayPauseStopFadeSlider.Value) : LocalizationService.GetString("Settings_FadePlayPauseStop_DisabledDescription");
	}

	/// <summary>
	/// Handles the toggled event for the AutoAdvanceSwitch ToggleSwitch control.
	/// Adjusts the IsEnabled state of the associated AutoAdvanceSlider and updates
	/// the application's local settings to preserve the AutoAdvance status.
	/// </summary>
	/// <param name="sender">
	/// The source of the event, typically the AutoAdvanceSwitch ToggleSwitch control.
	/// </param>
	/// <param name="e">
	/// Event data that can provide additional information about the toggle action.
	/// </param>
	private void AutoAdvanceSwitch_OnToggled(object sender, RoutedEventArgs? e)
	{
		var toggle = sender as ToggleSwitch;
		AutoAdvanceSlider.IsEnabled = toggle != null && toggle.IsOn;

		AutoAdvanceSlider_OnIsEnabledChanged(AutoAdvanceSwitch, null);
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoAdvanceStatus)] = AutoAdvanceSwitch.IsOn;
	}

	/// <summary>
	/// Handles the event triggered when the <see cref="AutoAdvanceSlider"/> control's IsEnabled state changes.
	/// Updates the slider value to reflect the currently saved value for auto-advance timing and triggers the value change handling logic.
	/// </summary>
	/// <param name="sender">
	/// The source object of the event, generally the <see cref="AutoAdvanceSlider"/> control.
	/// </param>
	/// <param name="e">
	/// Contains the event data associated with the change in the IsEnabled property. Can be null if not provided.
	/// </param>
	private void AutoAdvanceSlider_OnIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs? e)
	{
		AutoAdvanceSlider.Value = int.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoAdvanceValue)]?.ToString() ?? 5000.ToString());
		AutoAdvanceSlider_OnValueChanged(AutoAdvanceSlider, null);
	}

	/// <summary>
	/// Handles the ValueChanged event for the AutoAdvanceSlider control.
	/// Updates the application's local settings with the new crossfade duration
	/// and sets the description text of the AutoAdvanceCard accordingly.
	/// </summary>
	/// <param name="sender">The source of the event, typically the AutoAdvanceSlider control.</param>
	/// <param name="e">The event data that provides information about the old and new values of the slider.</param>
	private void AutoAdvanceSlider_OnValueChanged(object sender, RangeBaseValueChangedEventArgs? e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoAdvanceValue)] = AutoAdvanceSlider.Value;
		AutoAdvanceCard.Description = AutoAdvanceSlider.IsEnabled ? LocalizationService.FormatString("Settings_AutoAdvance_EnabledDescription", AutoAdvanceSlider.Value) : LocalizationService.GetString("Settings_AutoAdvance_DisabledDescription");
	}

	/// <summary>
	/// Handles the Toggled event for the ManualTrackChangeSwitch toggle switch.
	/// This method updates the enabled state of the ManualTrackChangeSlider
	/// based on the toggle switch's state and persists the new state in the application's local settings.
	/// </summary>
	/// <param name="sender">The object that raised the event.</param>
	/// <param name="e">The event data associated with the Toggled event. Can be null.</param>
	private void ManualTrackChangeSwitch_OnToggled(object sender, RoutedEventArgs? e)
	{
		var toggle = sender as ToggleSwitch;
		ManualTrackChangeSlider.IsEnabled = toggle != null && toggle.IsOn;

		ManualTrackChangeSlider_OnIsEnabledChanged(ManualTrackChangeSwitch, null);
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.ManualTrackChangeStatus)] = ManualTrackChangeSwitch.IsOn;
	}

	/// <summary>
	/// Handles the event when the <see cref="ManualTrackChangeSlider"/>'s IsEnabled property changes.
	/// This method updates the value of the slider and triggers the appropriate value change logic.
	/// </summary>
	/// <param name="sender">The source object of the event, typically the <see cref="ManualTrackChangeSlider"/>.</param>
	/// <param name="e">Event data that contains information about the dependency property change, or null if not provided.</param>
	private void ManualTrackChangeSlider_OnIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs? e)
	{
		ManualTrackChangeSlider.Value = int.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.ManualTrackChangeValue)]?.ToString() ?? 2000.ToString());
		ManualTrackChangeSlider_OnValueChanged(ManualTrackChangeSlider, null);
	}

	/// <summary>
	/// Handles the event when the value of the Manual Track Change slider changes.
	/// Updates the stored application settings to reflect the new slider value and
	/// adjusts the description of the associated settings card to indicate the effect
	/// of the selected crossfade time or the disabled state.
	/// </summary>
	/// <param name="sender">The slider control that raised the ValueChanged event.</param>
	/// <param name="e">The event data associated with the value change, or null if unavailable.</param>
	private void ManualTrackChangeSlider_OnValueChanged(object sender, RangeBaseValueChangedEventArgs? e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.ManualTrackChangeValue)] = ManualTrackChangeSlider.Value;
		ManualTrackChangeCard.Description = ManualTrackChangeSlider.IsEnabled ? LocalizationService.FormatString("Settings_ManualTrackChange_EnabledDescription", ManualTrackChangeSlider.Value) : LocalizationService.GetString("Settings_ManualTrackChange_DisabledDescription");
	}

	/// <summary>
	/// Handles the toggled event for the "Previous button resets the current track" setting.
	/// Updates the application's local settings to reflect the user's preference for whether
	/// the previous button resets the track or not.
	/// </summary>
	/// <param name="sender">The source of the event, typically a ToggleSwitch.</param>
	/// <param name="e">Event data associated with the toggled event.</param>
	private void PreviousReset_OnToggled(object sender, RoutedEventArgs e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.PreviousResetStatus)] = PreviousReset.IsOn;
	}

	/// <summary>
	/// Handles the toggled event for the "Restart Track on Selection" setting.
	/// Updates the local settings to reflect the current state of the toggle switch,
	/// which determines whether the current track restarts when selected again.
	/// </summary>
	/// <param name="sender">The source of the event, typically the ToggleSwitch.</param>
	/// <param name="e">Event data that provides additional context for the toggle action.</param>
	private void RestartTrackOnSelection_OnToggled(object sender, RoutedEventArgs e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.RestartTrackOnSelectionStatus)] = RestartTrackOnSelection.IsOn;
	}

	/// <summary>
	/// Handles the toggled event for the `Use System Volume` toggle switch.
	/// Updates the local settings to reflect the current status of the `Use System Volume` option,
	/// allowing the application to either use or bypass the system's volume control for playback management.
	/// </summary>
	/// <param name="sender">The source of the event, typically the `ToggleSwitch` that was toggled.</param>
	/// <param name="e">Event data that provides information about the toggle event.</param>
	private void UseSystemVolume_OnToggled(object sender, RoutedEventArgs e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.UseSystemVolumeStatus)] = UseSystemVolume.IsOn;
		if (UseSystemVolume.IsOn)
			MainPage._instance?.SwitchToSystemVolumeSliderControl();
		else
			MainPage._instance?.SwitchToAppVolumeSliderControl();
	}

	/// <summary>
	/// Handles the toggled event for the "Pause on Mute" setting.
	/// Updates the application's local settings to reflect whether the track should
	/// be paused when the system volume is muted.
	/// </summary>
	/// <param name="sender">The source of the event, typically the ToggleSwitch control.</param>
	/// <param name="e">The event data associated with the toggle action.</param>
	private void PauseOnMute_OnToggled(object sender, RoutedEventArgs e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.PauseOnMuteStatus)] = PauseOnMute.IsOn;
		ResumeOnUnmuteSettings.IsEnabled = PauseOnMute.IsOn;
	}

	private void ResumeOnUnmute_Toggled(object sender, RoutedEventArgs e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.ResumeOnUnmuteStatus)] = ResumeOnUnmute.IsOn;
	}

	/// <summary>
	/// Handles the toggled event for the AutoStart toggle switch.
	/// Updates the local settings to reflect the current state of the AutoStart toggle,
	/// determining whether the application should automatically start playing the last track
	/// when the app is launched.
	/// </summary>
	/// <param name="sender">The source of the event, typically the control that triggered the event.</param>
	/// <param name="e">Contains event data specific to the toggled action.</param>
	private void AutoStart_OnToggled(object sender, RoutedEventArgs e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoStartStatus)] = AutoStart.IsOn;
	}

	/// <summary>
	/// Handles the event triggered when the value of the MainPlayerBlurSlider changes.
	/// Updates the main player's background blur value in the application's local settings
	/// with the new slider value.
	/// </summary>
	/// <param name="sender">The object that raised the event, typically the slider control.</param>
	/// <param name="e">The event data containing information about the old and new values of the slider.</param>
	private void MainPlayerBlurSlider_OnValueChanged(object sender, RangeBaseValueChangedEventArgs e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.MainPlayerBGBlurValue)] = MainPlayerBlurSlider.Value;
	}

	/// <summary>
	/// Handles the event triggered when the selection in the Theme ComboBox changes.
	/// Updates the application's theme based on the selected option and persists the
	/// chosen theme to local settings for future sessions.
	/// </summary>
	/// <param name="sender">The source of the event, typically the ComboBox object.</param>
	/// <param name="e">The event arguments containing details about the selection change.</param>
	/// <summary>
	/// Handles the event when the selected display language changes.
	/// Persists the language code and prompts the user to restart the application to apply the change.
	/// </summary>
	private async void AppLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (AppLanguage.SelectedItem is ComboBoxItem item && item.Tag is string langTag)
		{
			var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
			string currentSaved = localSettings.Values[nameof(LocalSave.AppLanguage)]?.ToString() ?? "en-US";

			if (currentSaved != langTag)
			{
				localSettings.Values[nameof(LocalSave.AppLanguage)] = langTag;
				Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = langTag;
				LocalizationService.Refresh();

				var dialog = new ContentDialog
				{
					Title = LocalizationService.GetString("Settings_Dialog_RestartRequired_Title"),
					Content = LocalizationService.GetString("Settings_Dialog_RestartRequired_Content"),
					PrimaryButtonText = LocalizationService.GetString("Settings_Dialog_RestartRequired_RestartNow"),
					CloseButtonText = LocalizationService.GetString("Settings_Dialog_RestartRequired_Later"),
					DefaultButton = ContentDialogButton.Primary,
					XamlRoot = this.XamlRoot
				};

				MainWindow._instance?.WindowResizePermission(false);
				var result = await dialog.ShowAsync();
				MainWindow._instance?.WindowResizePermission(true);
				if (result == ContentDialogResult.Primary)
				{
					Microsoft.Windows.AppLifecycle.AppInstance.Restart(string.Empty);
				}
				else
				{
					GlobalNotification.Info(LocalizationService.GetString("Settings_Notify_LanguageRestart"));
				}
			}
		}
	}

	private async void Theme_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		App.Current.ThemeService.OnThemeComboBoxSelectionChanged(sender);
		if (Theme.SelectedItem is ComboBoxItem ThemeItem)
		{
			Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.Theme)] = ThemeItem.Tag?.ToString();
		}

		if (TintSettings.Visibility == Visibility.Visible)
		{
			var actualTheme = App.Current.ThemeService.ActualTheme;
			Color color = actualTheme switch
			{
				ElementTheme.Light => Color.FromArgb(255, 223, 223, 223),
				ElementTheme.Dark => Color.FromArgb(255, 32, 32, 32),
				_ => Color.FromArgb(0, 0, 0, 0)
			};

			TintBox.Fill = new SolidColorBrush(color);
		}
	}

	/// <summary>
	/// Handles the event triggered when the backdrop selection is changed in the settings page.
	/// Updates the application's theme service and saves the selected backdrop option to local settings.
	/// </summary>
	/// <param name="sender">The source of the event, typically the ComboBox control.</param>
	/// <param name="e">The event data containing information about the selection change.</param>
	private void Backdrop_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		App.Current.ThemeService.OnBackdropComboBoxSelectionChanged(sender);
		if (Backdrop.SelectedItem is ComboBoxItem BackdropItem)
		{
			var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
			localSettings.Values[nameof(LocalSave.Backdrop)] = BackdropItem.Tag?.ToString();

			TintSettings.Visibility = BackdropItem.Tag?.ToString() == "Mica" ? Visibility.Visible : Visibility.Collapsed;

			if (TintSettings.Visibility == Visibility.Visible)
			{
				Color color = Color.FromArgb(0, 0, 0, 0);
				TintBox.Fill = new SolidColorBrush(color);
			}

			localSettings.Values[nameof(LocalSave.BackdropTintColorStatus)] = false.ToString();
			localSettings.Values.Remove(nameof(LocalSave.BackdropTintColorA));
			localSettings.Values.Remove(nameof(LocalSave.BackdropTintColorR));
			localSettings.Values.Remove(nameof(LocalSave.BackdropTintColorG));
			localSettings.Values.Remove(nameof(LocalSave.BackdropTintColorB));
		}
	}

	/// <summary>
	/// Handles the event when the color is changed on the ColorPicker.
	/// Updates the application UI tint, persists the selected color to local settings,
	/// and integrates the new color into the application's theme service.
	/// </summary>
	/// <param name="sender">The ColorPicker control triggering the event.</param>
	/// <param name="args">An instance of ColorChangedEventArgs containing the new color information.</param>
	private void OnColorChanged(ColorPicker sender, ColorChangedEventArgs args)
	{
		ApplyAndSaveTint(args.NewColor);
	}

	/// <summary>
	/// Handles the event when a color palette item is clicked.
	/// This method updates the application's theme and tint settings based on the selected color
	/// and modifies the UI accordingly.
	/// </summary>
	/// <param name="sender">The source of the event, typically the color palette control.</param>
	/// <param name="e">An instance of ItemClickEventArgs containing information about the clicked item, including the selected color.</param>
	private void ColorPalette_ColorChanged(object sender, ColorPaletteColorChangedEventArgs e)
	{
		var color = e.ColorPaletteItem;
		if (color != null)
			ApplyAndSaveTint(color.Color);
	}

	/// <summary>
	/// Applies the specified tint color to the application's background and updates the UI reflecting the new color.
	/// Additionally, the tint color values are saved into the application's local settings for persistence across sessions.
	/// </summary>
	/// <param name="color">The color to be applied as the background tint.</param>
	private void ApplyAndSaveTint(Color color)
	{
		App.Current.ThemeService.GetMicaSystemBackdrop().TintColor = color;
		TintBox.Fill = new SolidColorBrush(color);
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		localSettings.Values[nameof(LocalSave.BackdropTintColorStatus)] = true.ToString();
		localSettings.Values[nameof(LocalSave.BackdropTintColorA)] = color.A.ToString();
		localSettings.Values[nameof(LocalSave.BackdropTintColorR)] = color.R.ToString();
		localSettings.Values[nameof(LocalSave.BackdropTintColorG)] = color.G.ToString();
		localSettings.Values[nameof(LocalSave.BackdropTintColorB)] = color.B.ToString();
	}

	/// <summary>
	/// Loads and applies the appearance and behavior settings for the application.
	/// This includes configuring the theme, backdrop, tint color, and additional visual
	/// elements such as background blur values. The method retrieves these settings
	/// from local storage and applies them to the user interface elements accordingly.
	/// </summary>
	private void LoadAppearanceAndBehaviourSettings()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;

		AppLanguage.SelectedItem = AppLanguage.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == (localSettings.Values[nameof(LocalSave.AppLanguage)]?.ToString() ?? "en-US")) ?? AppLanguage.Items[0];
		Theme.SelectedItem = Theme.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == (localSettings.Values[nameof(LocalSave.Theme)]?.ToString() ?? "Default"));
		var backdrop = (localSettings.Values[nameof(LocalSave.Backdrop)]?.ToString() ?? "Acrylic");
		Backdrop.SelectedItem = Backdrop.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == backdrop);

		if (backdrop == "Mica")
		{
			TintSettings.Visibility = Visibility.Visible;
			Color color = Color.FromArgb(0, 0, 0, 0);
			if (bool.Parse(localSettings.Values[nameof(LocalSave.BackdropTintColorStatus)]?.ToString() ?? "false"))
			{
				color = Color.FromArgb(a: byte.Parse(localSettings.Values[nameof(LocalSave.BackdropTintColorA)]?.ToString() ?? "255"),
										   r: byte.Parse(localSettings.Values[nameof(LocalSave.BackdropTintColorR)]?.ToString() ?? "32"),
										   g: byte.Parse(localSettings.Values[nameof(LocalSave.BackdropTintColorG)]?.ToString() ?? "32"),
										   b: byte.Parse(localSettings.Values[nameof(LocalSave.BackdropTintColorB)]?.ToString() ?? "32"));
				App.Current.ThemeService.GetMicaSystemBackdrop().TintColor = color;
			}
			TintBox.Fill = new SolidColorBrush(color);
		}
		else
			TintSettings.Visibility = Visibility.Collapsed;

		MainPlayerBlurSlider.Value = int.Parse(localSettings.Values[nameof(LocalSave.MainPlayerBGBlurValue)]?.ToString() ?? 5.ToString());
		RainbowToggle.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.RainbowFrameStatus)]?.ToString() ?? "false");
		RainbowToggle_OnToggled(RainbowToggle, null);
		MinimizeToTray.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.MinimizeToTray)]?.ToString() ?? "true");
		SystemTrayIconStyle.SelectedItem = SystemTrayIconStyle.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == (localSettings.Values[nameof(LocalSave.SystemTrayIconStyle)]?.ToString() ?? "MonochromeAuto"));
		TaskBarOverlay.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.TaskBarOverlayStatus)]?.ToString() ?? "true");
		TaskBarOverlayDesign.SelectedItem = TaskBarOverlayDesign.Items.Cast<OverlayLayoutInfo>().FirstOrDefault(item => item.Layout == OverlayLayoutCatalog.FromSettingString(localSettings.Values[nameof(LocalSave.TaskBarOverlayDesign)]?.ToString())) ?? TaskBarOverlayDesign.Items.Cast<OverlayLayoutInfo>().FirstOrDefault();
		TaskBarOverlayTheme.SelectedItem = TaskBarOverlayTheme.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == (localSettings.Values[nameof(LocalSave.TaskBarOverlayTheme)]?.ToString() ?? "LightTBOL"));

		// TODO: set side options based on windows start position
		TaskBarOverlayPosition.SelectedItem = TaskBarOverlayPosition.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == (localSettings.Values[nameof(LocalSave.TaskBarOverlaySide)]?.ToString() ?? "RightTBOL"));

		AppLanguage.SelectionChanged += AppLanguage_SelectionChanged;
		Theme.SelectionChanged += Theme_SelectionChanged;
		Backdrop.SelectionChanged += Backdrop_SelectionChanged;
		MainPlayerBlurSlider.ValueChanged += MainPlayerBlurSlider_OnValueChanged;
		RainbowSpeedSlider.ValueChanged += RainbowSpeedSlider_OnValueChanged;
		SystemTrayIconStyle.SelectionChanged += SystemTrayIconStyle_SelectionChanged;
		TaskBarOverlayTheme.SelectionChanged += TaskBarOverlayTheme_SelectionChanged;
		TaskBarOverlayPosition.SelectionChanged += TaskBarOverlayPosition_SelectionChanged;
	}

	/// <summary>
	/// Loads and applies the library-related settings for the application.
	/// This includes retrieving the list of libraries, loading toggle states and values
	/// for options such as ignoring duplicate tracks and scanning libraries at startup,
	/// and updating UI components to reflect these settings.
	/// </summary>
	private async Task LoadLibrarySettings()
	{
		try
		{
			Libraries.AddRange(await DatabaseHelper.Instance.GetAllLibraries());
		}
		catch (Exception)
		{
			// ignored
		}

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;

		IgnoreDup.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.IgnoreDuplicateEnabled)]?.ToString() ?? "false");

		ScanAtStart.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.ScanAtStartup)]?.ToString() ?? "false");

		int ignoreDuration = int.TryParse(localSettings.Values[nameof(LocalSave.IgnoreTracksBelowDuration)]?.ToString(), out int dur) ? dur : 0;
		IgnoreTrack.Description = LocalizationService.FormatPluralString("Settings_IgnoreShortTracks_Description", ignoreDuration);

		IgnoretracksDuration.Value = double.Parse(localSettings.Values[nameof(LocalSave.IgnoreTracksBelowDuration)]?.ToString() ?? "0");

		AutoSyncSwitch.IsOn = bool.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.AutoScanEnabled)]?.ToString() ?? "false");

		ArtistsToggle.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.ArtistsEnabled)]?.ToString() ?? "true");

		AlbumsToggle.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.AlbumsEnabled)]?.ToString() ?? "true");

		GenresToggle.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.GenresEnabled)]?.ToString() ?? "true");

		YearsToggle.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.YearsEnabled)]?.ToString() ?? "true");

		FoldersToggle.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.FoldersEnabled)]?.ToString() ?? "true");

		RecentlyAddedToggle.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.RecentlyAddedEnabled)]?.ToString() ?? "true");

		RecentlyPlayedToggle.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.RecentlyPlayedEnabled)]?.ToString() ?? "true");

		MostPlayedToggle.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.MostPlayedEnabled)]?.ToString() ?? "true");

		ArtistsToggle.Toggled += ArtistsToggle_Toggled;
		AlbumsToggle.Toggled += AlbumsToggle_Toggled;
		GenresToggle.Toggled += GenresToggle_Toggled;
		YearsToggle.Toggled += YearsToggle_Toggled;
		FoldersToggle.Toggled += FoldersToggle_Toggled;
		RecentlyAddedToggle.Toggled += RecentlyAddedToggle_Toggled;
		RecentlyPlayedToggle.Toggled += RecentlyPlayedToggle_Toggled;
		MostPlayedToggle.Toggled += MostPlayedToggle_Toggled;
		IgnoretracksDuration.ValueChanged += NumberBox_ValueChanged;
		AutoSyncSwitch.Toggled += AutoSyncSwitch_Toggled;
		CLIOutputColor.SelectedItem = CLIOutputColor.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == (localSettings.Values[nameof(LocalSave.CLIOutputColorEnabled)]?.ToString() ?? "True"));
		CLIOutputColor.SelectionChanged += CLIOutputColor_SelectionChanged;
	}

	/// <summary>
	/// Loads the current audio and playback settings from the application's local storage
	/// and updates the corresponding UI elements with the retrieved values.
	/// This method initializes settings such as play/pause fade behavior, auto-advance playback,
	/// manual track change, resetting previous track, and other related preferences.
	/// </summary>
	private void LoadAudioAndPlayBackSettings()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;

		PlayPauseStopFadeSwitch.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.PlayPauseStopFadeStatus)]?.ToString() ?? "false");
		PlayPauseStopFadeSwitch_OnToggled(PlayPauseStopFadeSwitch, null);

		/* NOTE: Uncomment when crossfade is implemented properly
		AutoAdvanceSwitch.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.AutoAdvanceStatus)]?.ToString() ?? "false");
		AutoAdvanceSwitch_OnToggled(AutoAdvanceSwitch, null);

		ManualTrackChangeSwitch.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.ManualTrackChangeStatus)]?.ToString() ?? "false");
		ManualTrackChangeSwitch_OnToggled(ManualTrackChangeSwitch, null);*/

		PreviousReset.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.PreviousResetStatus)]?.ToString() ?? "false");

		RestartTrackOnSelection.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.RestartTrackOnSelectionStatus)]?.ToString() ?? "true");

		UseSystemVolume.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.UseSystemVolumeStatus)]?.ToString() ?? "true");

		PauseOnMute.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.PauseOnMuteStatus)]?.ToString() ?? "true");

		ResumeOnUnmuteSettings.IsEnabled = PauseOnMute.IsOn;

		ResumeOnUnmute.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.ResumeOnUnmuteStatus)]?.ToString() ?? "true");

		AutoStart.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.AutoStartStatus)]?.ToString() ?? "false");

		ForwardRewindButtonVisibility.IsOn = bool.Parse(localSettings.Values[nameof(LocalSave.ForwardRewindButtonVisibility)]?.ToString() ?? "true");

		var lrcOffsetStandard = bool.Parse(localSettings.Values[nameof(LocalSave.LRCOffsetSOfficialtandard)]?.ToString() ?? "false") ? "Official" : "Intuitive";
		LRCOffsetStandard.SelectedItem = LRCOffsetStandard.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == lrcOffsetStandard);

		LRCOffsetStandard.SelectionChanged += LRCOffsetStandard_SelectionChanged;
		PlayPauseStopFadeSlider.ValueChanged += PlayPauseStopFadeSlider_OnValueChanged;

		//NOTE Uncomment when crossfade is implemented properly
		//AutoAdvanceSlider.ValueChanged += AutoAdvanceSlider_OnValueChanged;
		//ManualTrackChangeSlider.ValueChanged += ManualTrackChangeSlider_OnValueChanged;
	}

	/// <summary>
	/// Handles the event triggered when the "RainbowToggle" is toggled.
	/// Manages the enabling or disabling of the rainbow frame feature in the application and updates UI components
	/// accordingly. Also persists the toggle state in application settings.
	/// </summary>
	/// <param name="sender">The source of the event, expected to be the "RainbowToggle" control.</param>
	/// <param name="e">An instance of RoutedEventArgs containing the event data, can be null.</param>
	private void RainbowToggle_OnToggled(object sender, RoutedEventArgs? e)
	{
		var toggle = sender as ToggleSwitch;
		if (toggle != null)
		{
			if (toggle.IsOn)
			{
				App.Current.RainbowFrame.StartRainbowFrame();
				RainbowOnlyDuringPlayback.IsOn = bool.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.RainbowOnlyDuringPlayback)]?.ToString() ?? "false");
				RainbowOnlyDuringPlayback_OnToggled(RainbowOnlyDuringPlayback, null);
				RainbowSpeedSlider.IsEnabled = true;
				RainbowOnlyDuringPlayback.IsEnabled = true;
			}
			else
			{
				App.Current.RainbowFrame.StopRainbowFrame();
				App.Current.RainbowFrame.ResetFrameColorToDefault();
				RainbowSpeedSlider.IsEnabled = false;
				RainbowOnlyDuringPlayback.IsEnabled = false;
			}
			RainbowSpeedSlider_OnIsEnabledChanged(RainbowSpeedSlider, null);
			Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.RainbowFrameStatus)] = toggle.IsOn.ToString();
		}
	}

	/// <summary>
	/// Handles the toggle event for the "Rainbow Only During Playback" feature.
	/// This method manages the activation or deactivation of the rainbow frame effect
	/// based on the toggle state and updates the corresponding application settings.
	/// </summary>
	/// <param name="sender">The source of the event, typically a toggle switch control.</param>
	/// <param name="e">An instance of <see cref="RoutedEventArgs"/> containing the event data, can be null.</param>
	private void RainbowOnlyDuringPlayback_OnToggled(object sender, RoutedEventArgs? e)
	{
		var toggle = sender as ToggleSwitch;
		if (toggle != null)
		{
			if (toggle.IsOn)
			{
				App.Current.RainbowFrame.StopRainbowFrame();
				App.Current.RainbowFrame.ResetFrameColorToDefault();
			}
			else App.Current.RainbowFrame.StartRainbowFrame();

			Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.RainbowOnlyDuringPlayback)] = toggle.IsOn.ToString();
		}
	}

	/// <summary>
	/// Handles the event when the "IsEnabled" property of the RainbowSpeedSlider changes.
	/// This method ensures the slider's value is updated based on the saved application settings
	/// and triggers further updates to reflect the change.
	/// </summary>
	/// <param name="sender">The source of the event, typically the RainbowSpeedSlider.</param>
	/// <param name="e">An instance of DependencyPropertyChangedEventArgs containing details about the property change, or null if not provided.</param>
	private void RainbowSpeedSlider_OnIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs? e)
	{
		RainbowSpeedSlider.Value = int.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.RainbowFrameSpeed)]?.ToString() ?? "31");
		RainbowSpeedSlider_OnValueChanged(RainbowSpeedSlider, null);
	}

	/// <summary>
	/// Handles the ValueChanged event for the RainbowSpeedSlider slider control.
	/// Updates the application settings with the new slider value and modifies the description
	/// text and visual effect speed accordingly.
	/// </summary>
	/// <param name="sender">The source of the event, typically the RainbowSpeedSlider control.</param>
	/// <param name="e">An instance of RangeBaseValueChangedEventArgs containing the event data, including the old and new values of the slider.</param>
	private void RainbowSpeedSlider_OnValueChanged(object sender, RangeBaseValueChangedEventArgs? e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.RainbowFrameSpeed)] = RainbowSpeedSlider.Value.ToString();
		RainbowSpeed.Description = RainbowSpeedSlider.IsEnabled ? LocalizationService.FormatString("Settings_RainbowSpeed_Current", RainbowSpeedSlider.Value) : LocalizationService.GetString("Settings_RainbowSpeed_Disabled");
		if (RainbowSpeedSlider.IsEnabled)
		{
			var effectSpeed = int.Parse(RainbowSpeedSlider.Value.ToString());

			App.Current.RainbowFrame.UpdateEffectSpeed(51 - effectSpeed);
		}
	}

	/// <summary>
	/// Handles the event triggered when the toggle switch for "Minimize to Tray" is toggled on the settings page.
	/// Updates the corresponding application setting and configures the minimize behavior of the main application window.
	/// </summary>
	/// <param name="sender">The source of the event, typically the toggle switch control named "MinimizeToTray".</param>
	/// <param name="e">An instance of RoutedEventArgs containing the event data.</param>
	private void MinimizeToTray_OnToggled(object sender, RoutedEventArgs e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.MinimizeToTray)] = MinimizeToTray.IsOn;
		MainWindow.SetMinimizeBehaviourStatic(MinimizeToTray.IsOn);
	}

	/// <summary>
	/// Handles the event triggered when the selection in the System Tray Icon Style ComboBox changes.
	/// Updates the application's tray icon style and persists the preference to local settings.
	/// </summary>
	/// <param name="sender">The source of the event, typically the SystemTrayIconStyle ComboBox.</param>
	/// <param name="e">Event data for the SelectionChanged event.</param>
	private void SystemTrayIconStyle_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (SystemTrayIconStyle.SelectedItem is ComboBoxItem selectedItem)
		{
			var style = selectedItem.Tag?.ToString() ?? "FullColor";
			TrayIconService.SetStyle(style);
		}
	}

	/// <summary>
	/// Prompts the user for confirmation if music is currently playing from the specified library section or playlist before disabling it.
	/// </summary>
	/// <param name="sectionName">The display name of the section or playlist (e.g. "Artists", "Albums").</param>
	/// <param name="isPlayingFrom">A predicate that tests whether the current playlist key belongs to this section.</param>
	/// <returns><c>true</c> if disabling should proceed (either not playing from this section, or the user confirmed); otherwise, <c>false</c>.</returns>
	private async Task<bool> ConfirmDisableWhenCurrentlyPlaying(string sectionName, Func<string?, bool> isPlayingFrom)
	{
		var currentList = Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString();
		if (!MusicPlayer.Instance.IsPlaying || !isPlayingFrom(currentList))
		{
			return true;
		}

		var dialog = new ContentDialog
		{
			Title = LocalizationService.FormatString("Settings_Dialog_DisableSection_Title", sectionName),
			PrimaryButtonText = LocalizationService.GetString("Settings_Dialog_DisableSection_Continue"),
			CloseButtonText = LocalizationService.GetString("Settings_Dialog_DisableSection_Cancel"),
			RequestedTheme = App.Current.ThemeService.ActualTheme,
			DefaultButton = ContentDialogButton.Primary,
			Content = new TextBlock
			{
				Text = $"{LocalizationService.FormatString("Settings_Dialog_DisableSection_Message", sectionName)}\n\n{LocalizationService.GetString("Common_DoYouWantToContinue")}",
				TextWrapping = TextWrapping.WrapWholeWords
			},
			XamlRoot = this.Content?.XamlRoot ?? App.MainWindow.Content.XamlRoot
		};

		try
		{
			MainWindow._instance?.WindowResizePermission(false);
			var result = await dialog.ShowAsync();
			return result == ContentDialogResult.Primary;
		}
		finally
		{
			MainWindow._instance?.WindowResizePermission(true);
		}
	}

	/// <summary>
	/// Handles the toggled event for the "Artists" toggle switch in the settings page.
	/// Updates the visibility of the "Artists" navigation library item in the application's menu,
	/// modifies associated application settings, and adjusts the behavior of the music player
	/// if the "Artists" view is currently active.
	/// </summary>
	/// <param name="sender">The source of the event, typically the "Artists" toggle switch.</param>
	/// <param name="e">An instance of RoutedEventArgs containing the event data.</param>
	private async void ArtistsToggle_Toggled(object sender, RoutedEventArgs e)
	{
		if (!ArtistsToggle.IsOn)
		{
			if (!await ConfirmDisableWhenCurrentlyPlaying("Artists", list => list?.StartsWith("ArtistGroup>") == true))
			{
				ArtistsToggle.Toggled -= ArtistsToggle_Toggled;
				ArtistsToggle.IsOn = true;
				ArtistsToggle.Toggled += ArtistsToggle_Toggled;
				return;
			}
		}

		var librariesGroup = App.Current.NavService.MenuItems![1] as NavigationViewItem;
		var libraryNavigationItem = librariesGroup?.MenuItems.Select(x => x as NavigationViewItem).FirstOrDefault(x => x?.Tag.ToString() == "Tunetastic.Views.LibraryViews.ArtistsViewPage");

		if (libraryNavigationItem != null) libraryNavigationItem.Visibility = ArtistsToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

		if (!ArtistsToggle.IsOn)
		{
			MainPage._instance?.RemovePageFromHistory("Artists");
			MainPage._instance?.RemovePageFromHistory("Tunetastic.Views.LibraryViews.ArtistDetailPage");
		}

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		localSettings.Values[nameof(LocalSave.ArtistsEnabled)] = ArtistsToggle.IsOn;

		if (localSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString()?.StartsWith("ArtistGroup>") == true)
		{
			localSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "AllSongsViewPage";
			MusicPlayer.Instance.ResetOrReloadPlayer();
		}
	}

	/// <summary>
	/// Handles the toggled event for the "Albums" toggle switch.
	/// This method is responsible for updating the visibility of the Albums library section in the UI,
	/// storing the toggle state in application settings, and updating the music player state
	/// if the Albums playlist is currently selected.
	/// </summary>
	/// <param name="sender">The source of the event, typically the "Albums" toggle switch.</param>
	/// <param name="e">An instance of RoutedEventArgs containing the event data.</param>
	private async void AlbumsToggle_Toggled(object sender, RoutedEventArgs e)
	{
		if (!AlbumsToggle.IsOn)
		{
			if (!await ConfirmDisableWhenCurrentlyPlaying("Albums", list => list?.StartsWith("AlbumGroup>") == true))
			{
				AlbumsToggle.Toggled -= AlbumsToggle_Toggled;
				AlbumsToggle.IsOn = true;
				AlbumsToggle.Toggled += AlbumsToggle_Toggled;
				return;
			}
		}

		var librariesGroup = App.Current.NavService!.MenuItems![1] as NavigationViewItem;
		var libraryNavigationItem = librariesGroup?.MenuItems.Select(x => x as NavigationViewItem).FirstOrDefault(x => x?.Tag.ToString() == "Tunetastic.Views.LibraryViews.AlbumsViewPage");

		if (libraryNavigationItem != null) libraryNavigationItem.Visibility = AlbumsToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

		if (!AlbumsToggle.IsOn)
		{
			MainPage._instance?.RemovePageFromHistory("Albums");
			MainPage._instance?.RemovePageFromHistory("Tunetastic.Views.LibraryViews.AlbumDetailPage");
		}

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		localSettings.Values[nameof(LocalSave.AlbumsEnabled)] = AlbumsToggle.IsOn;

		if (localSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString()?.StartsWith("AlbumGroup>") == true)
		{
			localSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "AllSongsViewPage";
			MusicPlayer.Instance.ResetOrReloadPlayer();
		}
	}

	/// <summary>
	/// Handles the toggled state change of the "Genres" toggle switch.
	/// This method updates the visibility of the "Genres" section in the library navigation,
	/// manages the application's internal state for the "Genres" feature, and resets
	/// the music player if the current playlist is set to "Genres".
	/// </summary>
	/// <param name="sender">The source of the event, typically the "Genres" toggle switch.</param>
	/// <param name="e">An instance of RoutedEventArgs containing the event data.</param>
	private async void GenresToggle_Toggled(object sender, RoutedEventArgs e)
	{
		if (!GenresToggle.IsOn)
		{
			if (!await ConfirmDisableWhenCurrentlyPlaying("Genres", list => list?.StartsWith("GenreGroup>") == true))
			{
				GenresToggle.Toggled -= GenresToggle_Toggled;
				GenresToggle.IsOn = true;
				GenresToggle.Toggled += GenresToggle_Toggled;
				return;
			}
		}

		var librariesGroup = App.Current.NavService!.MenuItems![1] as NavigationViewItem;
		var libraryNavigationItem = librariesGroup?.MenuItems.Select(x => x as NavigationViewItem).FirstOrDefault(x => x?.Tag.ToString() == "Tunetastic.Views.LibraryViews.GenresViewPage");

		if (libraryNavigationItem != null) libraryNavigationItem.Visibility = GenresToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

		if (!GenresToggle.IsOn)
		{
			MainPage._instance?.RemovePageFromHistory("Genres");
			MainPage._instance?.RemovePageFromHistory("Tunetastic.Views.LibraryViews.GenreDetailPage");
		}

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		localSettings.Values[nameof(LocalSave.GenresEnabled)] = GenresToggle.IsOn;

		if (localSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString()?.StartsWith("GenreGroup>") == true)
		{
			localSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "AllSongsViewPage";
			MusicPlayer.Instance.ResetOrReloadPlayer();
		}
	}

	/// <summary>
	/// Handles the toggled event of the "Years" toggle switch in the settings page.
	/// This method updates the visibility of the Years library navigation item,
	/// adjusts the application settings, and resets the music player if necessary.
	/// </summary>
	/// <param name="sender">The source of the event, typically the "Years" toggle switch.</param>
	/// <param name="e">An instance of RoutedEventArgs containing the event data.</param>
	private async void YearsToggle_Toggled(object sender, RoutedEventArgs e)
	{
		if (!YearsToggle.IsOn)
		{
			if (!await ConfirmDisableWhenCurrentlyPlaying("Years", list => list?.StartsWith("YearGroup>") == true))
			{
				YearsToggle.Toggled -= YearsToggle_Toggled;
				YearsToggle.IsOn = true;
				YearsToggle.Toggled += YearsToggle_Toggled;
				return;
			}
		}

		var librariesGroup = App.Current.NavService!.MenuItems![1] as NavigationViewItem;
		var libraryNavigationItem = librariesGroup?.MenuItems.Select(x => x as NavigationViewItem).FirstOrDefault(x => x?.Tag.ToString() == "Tunetastic.Views.LibraryViews.YearsViewPage");

		if (libraryNavigationItem != null) libraryNavigationItem.Visibility = YearsToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		if (!YearsToggle.IsOn)
		{
			MainPage._instance?.RemovePageFromHistory("Years");
			MainPage._instance?.RemovePageFromHistory("Tunetastic.Views.LibraryViews.YearDetailPage");
		}

		localSettings.Values[nameof(LocalSave.YearsEnabled)] = YearsToggle.IsOn;

		if (localSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString()?.StartsWith("YearGroup>") == true)
		{
			localSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "AllSongsViewPage";
			MusicPlayer.Instance.ResetOrReloadPlayer();
		}
	}

	/// <summary>
	/// Handles the toggled state change of the "Folders" toggle switch.
	/// </summary>
	private async void FoldersToggle_Toggled(object sender, RoutedEventArgs e)
	{
		if (!FoldersToggle.IsOn)
		{
			if (!await ConfirmDisableWhenCurrentlyPlaying("Folders", list => list?.StartsWith("FolderGroup>") == true))
			{
				FoldersToggle.Toggled -= FoldersToggle_Toggled;
				FoldersToggle.IsOn = true;
				FoldersToggle.Toggled += FoldersToggle_Toggled;
				return;
			}
		}

		var librariesGroup = App.Current.NavService!.MenuItems![1] as NavigationViewItem;
		var libraryNavigationItem = librariesGroup?.MenuItems.Select(x => x as NavigationViewItem).FirstOrDefault(x => x?.Tag.ToString() == "Tunetastic.Views.LibraryViews.FoldersViewPage");

		if (libraryNavigationItem != null) libraryNavigationItem.Visibility = FoldersToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		if (!FoldersToggle.IsOn)
		{
			MainPage._instance?.RemovePageFromHistory("Folders");
		}

		localSettings.Values[nameof(LocalSave.FoldersEnabled)] = FoldersToggle.IsOn;

		if (localSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString()?.StartsWith("FolderGroup>") == true)
		{
			localSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "AllSongsViewPage";
			MusicPlayer.Instance.ResetOrReloadPlayer();
		}
	}

	/// <summary>
	/// Handles the toggled state change of the "Recently Added" toggle switch.
	/// This method is responsible for updating the visibility of the "Recently Added" playlist UI element,
	/// saving the toggle state to local settings, and performing necessary updates to the music player
	/// based on the enabled or disabled state of the "Recently Added" feature.
	/// </summary>
	/// <param name="sender">The source of the event, typically the "Recently Added" toggle switch.</param>
	/// <param name="e">An instance of RoutedEventArgs containing the event data.</param>
	private async void RecentlyAddedToggle_Toggled(object sender, RoutedEventArgs e)
	{
		if (!RecentlyAddedToggle.IsOn)
		{
			if (!await ConfirmDisableWhenCurrentlyPlaying("Recently Added", list => list == "RecentlyAdded"))
			{
				RecentlyAddedToggle.Toggled -= RecentlyAddedToggle_Toggled;
				RecentlyAddedToggle.IsOn = true;
				RecentlyAddedToggle.Toggled += RecentlyAddedToggle_Toggled;
				return;
			}
		}

		var playlistsGroup = App.Current.NavService!.MenuItems![2] as NavigationViewItem;
		var playListNavigationItem = playlistsGroup?.MenuItems.Select(x => x as NavigationViewItem).FirstOrDefault(x => x?.Tag.ToString() == "Tunetastic.Views.PlaylistViews.RecentlyAdded");

		if (playListNavigationItem != null) playListNavigationItem.Visibility = RecentlyAddedToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

		if (!RecentlyAddedToggle.IsOn) MainPage._instance?.RemovePageFromHistory("Recently Added");

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		localSettings.Values[nameof(LocalSave.RecentlyAddedEnabled)] = RecentlyAddedToggle.IsOn;

		if (localSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString() == "RecentlyAdded")
		{
			localSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "AllSongsViewPage";
			MusicPlayer.Instance.ResetOrReloadPlayer();
		}
	}

	/// <summary>
	/// Handles the toggling event of the "Recently Played" toggle switch.
	/// This method enables or disables the visibility of the "Recently Played" playlist in the user interface
	/// and updates the application state accordingly.
	/// </summary>
	/// <param name="sender">The source of the event, typically the "Recently Played" toggle switch.</param>
	/// <param name="e">An instance of RoutedEventArgs containing the event data.</param>
	private async void RecentlyPlayedToggle_Toggled(object sender, RoutedEventArgs e)
	{
		if (!RecentlyPlayedToggle.IsOn)
		{
			if (!await ConfirmDisableWhenCurrentlyPlaying("Recently Played", list => list == "RecentlyPlayed"))
			{
				RecentlyPlayedToggle.Toggled -= RecentlyPlayedToggle_Toggled;
				RecentlyPlayedToggle.IsOn = true;
				RecentlyPlayedToggle.Toggled += RecentlyPlayedToggle_Toggled;
				return;
			}
		}

		var playlistsGroup = App.Current.NavService!.MenuItems![2] as NavigationViewItem;
		var playListNavigationItem = playlistsGroup?.MenuItems.Select(x => x as NavigationViewItem).FirstOrDefault(x => x?.Tag.ToString() == "Tunetastic.Views.PlaylistViews.RecentlyPlayed");

		if (playListNavigationItem != null) playListNavigationItem.Visibility = RecentlyPlayedToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

		if (!RecentlyPlayedToggle.IsOn) MainPage._instance?.RemovePageFromHistory("Recently Played");

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		localSettings.Values[nameof(LocalSave.RecentlyPlayedEnabled)] = RecentlyPlayedToggle.IsOn;

		if (localSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString() == "RecentlyPlayed")
		{
			localSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "AllSongsViewPage";
			MusicPlayer.Instance.ResetOrReloadPlayer();
		}
	}

	/// <summary>
	/// Handles the toggled event of the "Most Played" toggle switch.
	/// This method updates the visibility of the "Most Played" playlist in the application's navigation menu,
	/// manages local application settings related to the feature, and adjusts the media player accordingly.
	/// </summary>
	/// <param name="sender">The source of the event, typically the "Most Played" toggle switch.</param>
	/// <param name="e">An instance of RoutedEventArgs containing the event data.</param>
	private async void MostPlayedToggle_Toggled(object sender, RoutedEventArgs e)
	{
		if (!MostPlayedToggle.IsOn)
		{
			if (!await ConfirmDisableWhenCurrentlyPlaying("Most Played", list => list == "MostPlayed"))
			{
				MostPlayedToggle.Toggled -= MostPlayedToggle_Toggled;
				MostPlayedToggle.IsOn = true;
				MostPlayedToggle.Toggled += MostPlayedToggle_Toggled;
				return;
			}
		}

		var playlistsGroup = App.Current.NavService!.MenuItems![2] as NavigationViewItem;
		var playListNavigationItem = playlistsGroup?.MenuItems.Select(x => x as NavigationViewItem).FirstOrDefault(x => x?.Tag.ToString() == "Tunetastic.Views.PlaylistViews.MostPlayed");

		if (playListNavigationItem != null) playListNavigationItem.Visibility = MostPlayedToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

		if (!MostPlayedToggle.IsOn) MainPage._instance?.RemovePageFromHistory("Most Played");

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		localSettings.Values[nameof(LocalSave.MostPlayedEnabled)] = MostPlayedToggle.IsOn;

		if (localSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString() == "MostPlayed")
		{
			localSettings.Values[nameof(LocalSave.CurrentPlayinglist)] = "AllSongsViewPage";
			MusicPlayer.Instance.ResetOrReloadPlayer();
		}
	}

	private void Page_ActualThemeChanged(FrameworkElement? sender, object? args)
	{
		SourceCodeImage.Source = new BitmapImage(new Uri(App.Current.ThemeService.IsDark ? "ms-appx:///Assets/Store/GitHub_Invertocat_White.png" : "ms-appx:///Assets/Store/GitHub_Invertocat_Black.png"));
		MicrosoftStoreImage.Source = new BitmapImage(new Uri(App.Current.ThemeService.IsDark ? "ms-appx:///Assets/Store/MS_Dark.png" : "ms-appx:///Assets/Store/MS_Light.png"));
	}

	private async void CheckForUpdates_Click(object sender, RoutedEventArgs e)
	{
		CheckForUpdates.ProgressRingVisibility = Visibility.Visible;
			var context = StoreContext.GetDefault();

			WinRT.Interop.InitializeWithWindow.Initialize(context,
				WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));

			var updates = await context.GetAppAndOptionalStorePackageUpdatesAsync();

		if (updates.Count == 0)
		{
			CheckForUpdates.ProgressRingVisibility = Visibility.Collapsed;
			CheckForUpdates.IsChecked = false;
			await MessageBox.ShowSuccessAsync(LocalizationService.GetString("Update_UpToDate_Message"), LocalizationService.GetString("Update_Available_Title"), buttons: MessageBoxButtons.OK);
		}
		else
		{
			var result = await context.RequestDownloadAndInstallStorePackageUpdatesAsync(updates).AsTask();

			if (result.OverallState == StorePackageUpdateState.Completed)
			{
				CheckForUpdates.ProgressRingVisibility = Visibility.Collapsed;
				await MessageBox.ShowInfoAsync(LocalizationService.GetString("Update_Installed_Title"), LocalizationService.GetString("Update_Installed_Message"));
			}
			else
			{
				CheckForUpdates.ProgressRingVisibility = Visibility.Collapsed;
				CheckForUpdates.IsChecked = false;
			}
		}
	}

	private void LoadAboutSectionSettings()
	{
		CheckForUpdatesStartupToggle.IsOn = bool.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CheckForUpdatesAtStatup)]?.ToString() ?? "true");
		VersionInfoToggle.IsOn = bool.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.ShowVersionInfoOnTitleBar)]?.ToString() ?? "true");
	}

	private void CheckForUpdatesStartupToggle_Toggled(object sender, RoutedEventArgs e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CheckForUpdatesAtStatup)] = CheckForUpdatesStartupToggle.IsOn;
	}

	private void VersionInfoToggle_Toggled(object sender, RoutedEventArgs e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.ShowVersionInfoOnTitleBar)] = VersionInfoToggle.IsOn;
		MainPage._instance?.SetVersionInfoVisibility(VersionInfoToggle.IsOn);
	}

	private void ForwardRewindButtonVisibility_Toggled(object sender, RoutedEventArgs e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.ForwardRewindButtonVisibility)] = ForwardRewindButtonVisibility.IsOn;
		App.GetService<MusicControlViewModel>().Forward_Rewind_Visibility = ForwardRewindButtonVisibility.IsOn ? Visibility.Visible : Visibility.Collapsed;
	}

	private async void RateThisAppButton_Click(object sender, RoutedEventArgs e)
	{
		MainPage._instance?.StoreRating(userInvoked: true);
	}

	private async void GitHubIssues_Click(object sender, RoutedEventArgs e)
	{
		await Windows.System.Launcher.LaunchUriAsync(new Uri("https://github.com/AMit-KP/Tunetastic/issues"));
	}

	private async void BuyMeACoffee_Click(object sender, RoutedEventArgs e)
	{
		await Windows.System.Launcher.LaunchUriAsync(new Uri("https://ko-fi.com/tunetastic"));
	}

	private async void WhatsNewButton_Click(object sender, RoutedEventArgs e)
	{
		await WhatsNewService.ShowManualAsync();
	}

	private void TaskBarOverlay_Toggled(object sender, RoutedEventArgs e)
	{
		Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.TaskBarOverlayStatus)] = TaskBarOverlay.IsOn;
		TaskbarOverlayManager.SetVisible(TaskBarOverlay.IsOn);
		TaskBarOverlayPosition.IsEnabled = TaskBarOverlay.IsOn;
		TaskBarOverlayTheme.IsEnabled = TaskBarOverlay.IsOn;
		TaskBarOverlayDesign.IsEnabled = TaskBarOverlay.IsOn;
	}

	private void TaskBarOverlayPosition_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (TaskBarOverlayPosition.SelectedItem is ComboBoxItem selctedItem)
		{
			var side = selctedItem.Tag.ToString();
			Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.TaskBarOverlaySide)] = side;
			TaskbarOverlayManager.SetSide(side == "RightTBOL" ? OverlaySide.Right : OverlaySide.Left);
		}
	}

	private void TaskBarOverlayTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (TaskBarOverlayTheme.SelectedItem is ComboBoxItem selctedItem)
		{
			var theme = selctedItem.Tag.ToString();
			Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.TaskBarOverlayTheme)] = theme;
			MusicControl._instance?.ViewModel.SetupTaskbarOverlay();
		}
	}

	private void TaskBarOverlayDesign_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (TaskBarOverlayDesign.SelectedItem is OverlayLayoutInfo layoutInfo)
		{
			Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.TaskBarOverlayDesign)] = layoutInfo.Layout.ToString();
			TaskBarOverlayTheme.SelectedIndex = -1;
			TaskBarOverlayTheme.SelectedItem = TaskBarOverlayTheme.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == BestOverlayThemeBasedOnLayout(layoutInfo.Layout));

			TaskBarOverlayTheme.IsEnabled = !(layoutInfo.Layout == OverlayLayout.AlbumTint);
		}
	}

	private string BestOverlayThemeBasedOnLayout(OverlayLayout layout) => layout switch
	{
		OverlayLayout.CompactPill => "LightTBOL",
		OverlayLayout.HoverReveal => "DarkTBOL",
		OverlayLayout.RightDock => "LightTBOL",
		OverlayLayout.FullArtBar => "DarkTBOL",
		OverlayLayout.CenteredPill => "LightTBOL",
		OverlayLayout.TopAccentStripe => "LightTBOL",
		OverlayLayout.BottomAccentStripe => "DarkTBOL",
		OverlayLayout.ArcRing => "DarkTBOL",
		OverlayLayout.AccentAncientScroll => "LightTBOL",
		_ => "DefaultTBOL"
	};

	private void LRCOffsetStandard_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (LRCOffsetStandard.SelectedItem is ComboBoxItem selctedItem)
		{
			var isOfficial = selctedItem.Tag.ToString() == "Official";
			Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.LRCOffsetSOfficialtandard)] = isOfficial;
		}
	}

	private async void AutoSyncSwitch_Toggled(object sender, RoutedEventArgs e)
	{
		if (AutoSyncSwitch.IsOn)
		{
			if (!await AutoScanService.EnableAutoScan())
				AutoSyncSwitch.IsOn = false;
		}
		else
		{
			await AutoScanService.DisableAutoScan();
		}
	}

	private void CLIOutputColor_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (CLIOutputColor.SelectedItem is ComboBoxItem selectedItem)
			Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CLIOutputColorEnabled)] = selectedItem.Tag?.ToString() == "True";
	}

	private void MusicDownloader_Reveal(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
	{
		clickCounter--;
		if (clickCounter == 0)
		{
			MusicDownloadLink.Visibility = Visibility.Visible;
			ToolTipService.SetToolTip(MusicDownloader_Panel, LocalizationService.GetString("Settings_MusicDownloader_BotRevealed"));
			MusicDownloader_Description.Inlines.Clear();
			MusicDownloader_Description.Inlines.Add(new Run { Text = LocalizationService.GetString("Settings_MusicDownloader_AlternativeDesc") });
			MusicDownloader_Description.Inlines.Add(new LineBreak());
			MusicDownloader_Description.Inlines.Add(new Run { FontStyle = Windows.UI.Text.FontStyle.Italic, Text = LocalizationService.GetString("Settings_MusicDownloader_ThirdPartyNote") });
		}
		else
			ToolTipService.SetToolTip(MusicDownloader_Panel, LocalizationService.FormatPluralString("Settings_MusicDownloader_ClickToReveal", clickCounter, clickCounter));
	}

	private void ResetHistoryConfirm_Click(object sender, RoutedEventArgs e)
	{
		ResetHistoryFlyout.Hide();
	}

	private async void CommunityTranslation_Click(object sender, RoutedEventArgs e)
	{
		await Windows.System.Launcher.LaunchUriAsync(new Uri("https://amit-kp.github.io/Tunetastic/"));
	}
}
