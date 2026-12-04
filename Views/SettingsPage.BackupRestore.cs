using System.Text;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Tunetastic.Common.Services.SettingsBackup;

namespace Tunetastic.Views;

public sealed partial class SettingsPage
{
	private const string BackupExtension = ".tunetasticbackup";

	private async void BackupDataButton_Click(object sender, RoutedEventArgs e)
	{
		var options = await ShowBackupOptionsDialogAsync();
		if (options is null)
			return;

		var (sections, pinOrPassword) = options.Value;

		var savePicker = new FileSavePicker((sender as Button)!.XamlRoot.ContentIslandEnvironment.AppWindowId)
		{
			Title = "Save Tunetastic Backup",
			CommitButtonText = "Save Backup",
			DefaultFileExtension = BackupExtension,
			SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
			SuggestedFileName = $"Tunetastic_Backup_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}",
			ShowOverwritePrompt = true
		};
		savePicker.FileTypeChoices.Add("Tunetastic Backup", [BackupExtension]);

		var pickedFile = await savePicker.PickSaveFileAsync();
		if (pickedFile is null || string.IsNullOrWhiteSpace(pickedFile.Path))
			return;

		BackupDataButton.IsEnabled = false;
		try
		{
			var summary = await BackupRestoreService.CreateBackupAsync(pickedFile.Path, sections, pinOrPassword);
			GlobalNotification.Success($"Backup saved ({FormatBackupSize(summary.FileSizeBytes)}).");
		}
		catch (Exception ex)
		{
			GlobalNotification.Error($"Backup failed: {ex.Message}");
		}
		finally
		{
			BackupDataButton.IsEnabled = true;
		}
	}

	private async void RestoreDataButton_Click(object sender, RoutedEventArgs e)
	{
		var appWindowId = (sender as Button)!.XamlRoot.ContentIslandEnvironment.AppWindowId;

		var openPicker = new FileOpenPicker(appWindowId)
		{
			Title = "Select Tunetastic Backup",
			CommitButtonText = "Open Backup",
			SuggestedStartLocation = PickerLocationId.DocumentsLibrary
		};
		openPicker.FileTypeChoices.Add("Tunetastic Backup", [BackupExtension]);

		var pickedFile = await openPicker.PickSingleFileAsync();
		if (pickedFile is null || string.IsNullOrWhiteSpace(pickedFile.Path))
			return;

		BackupFileHeader header;
		try
		{
			header = await BackupRestoreService.InspectBackupAsync(pickedFile.Path);
		}
		catch (Exception ex)
		{
			GlobalNotification.Error($"Could not read backup file: {ex.Message}");
			return;
		}

		BackupPayload? payload;
		if (header.IsEncrypted)
		{
			payload = await PromptUnlockAndReadBackupAsync(pickedFile.Path, header);
			if (payload is null)
				return;
		}
		else
		{
			try
			{
				(_, payload) = await BackupRestoreService.ReadBackupAsync(pickedFile.Path);
			}
			catch (Exception ex)
			{
				GlobalNotification.Error($"Could not read backup payload: {ex.Message}");
				return;
			}
		}

		var restoreChoice = await ShowRestoreOptionsDialogAsync(header, payload);
		if (restoreChoice is null)
			return;

		var (selectedSections, conflictMode) = restoreChoice.Value;

		// Resolve any missing library folders if Libraries, PlayHistory, or Playlists are selected.
		var libraryRemaps = new Dictionary<int, string>();
		var skippedLibraries = new HashSet<int>();

		bool needsLibraryPaths = selectedSections.HasFlag(BackupSections.Libraries)
			|| selectedSections.HasFlag(BackupSections.PlayHistory)
			|| selectedSections.HasFlag(BackupSections.Playlists);

		if (needsLibraryPaths && payload.Libraries.Count > 0)
		{
			bool resolved = await ResolveMissingLibrariesLoopAsync(appWindowId, payload, libraryRemaps, skippedLibraries);
			if (!resolved)
				return;
		}

		// Guard track-related restore if no library exists or no full scan has been done yet.
		bool includesTrackData = selectedSections.HasFlag(BackupSections.PlayHistory)
			|| selectedSections.HasFlag(BackupSections.Playlists);

		if (includesTrackData)
		{
			var readiness = await CheckEffectiveTrackReadinessAsync(payload, selectedSections, libraryRemaps, skippedLibraries);
			if (readiness != TrackRestoreReadiness.Ready)
			{
				bool continueSettingsOnly = await ShowTrackRestoreBlockedDialogAsync(readiness);
				if (!continueSettingsOnly)
					return;

				selectedSections &= ~(BackupSections.PlayHistory | BackupSections.Playlists);
				if (selectedSections == BackupSections.None)
				{
					GlobalNotification.Info("Restore cancelled. Add a library and run a Full Scan before restoring tracks.");
					return;
				}
			}
		}

		RestoreDataButton.IsEnabled = false;
		RestoreReport report;
		try
		{
			report = await BackupRestoreService.ApplyRestoreAsync(
				payload,
				selectedSections,
				conflictMode,
				libraryRemaps,
				skippedLibraries);

			await BackupRestoreService.ApplyRestoredRuntimeStateAsync(selectedSections);
			await RefreshSettingsPageAfterRestoreAsync(selectedSections);
		}
		catch (Exception ex)
		{
			GlobalNotification.Error($"Restore failed: {ex.Message}");
			return;
		}
		finally
		{
			RestoreDataButton.IsEnabled = true;
		}

		if (report.TotalMissingTracks > 0)
		{
			await ShowMissingTracksDialogAsync(report);
		}

		if (report.RecommendsRestart)
		{
			await ShowRestartRecommendedDialogAsync();
		}
		else
		{
			GlobalNotification.Success("Backup restored successfully.");
		}
	}

	private async Task<(BackupSections Sections, string? PinOrPassword)?> ShowBackupOptionsDialogAsync()
	{
		var appCb = new CheckBox { Content = "App Settings (Appearance, Audio, Overlay, Scan, Behavior)", IsChecked = true };
		var pageCb = new CheckBox { Content = "Page & Navigation Settings (View styles, sort orders, limits, visibility)", IsChecked = true };
		var libCb = new CheckBox { Content = "Library Folders", IsChecked = true };
		var fmtCb = new CheckBox { Content = "Audio File Extensions", IsChecked = true };
		var rulesCb = new CheckBox { Content = "Artist Split Rules", IsChecked = true };
		var historyCb = new CheckBox { Content = "Song Play History (Play Count & Last Played)", IsChecked = true };
		var playlistsCb = new CheckBox { Content = "Custom Playlists", IsChecked = true };

		var protectToggle = new ToggleSwitch { Header = "Protect with PIN / Password (optional)", IsOn = false };
		var pinBox = new PasswordBox { Header = "PIN or Password", PlaceholderText = "Minimum 4 characters or digits", Visibility = Visibility.Collapsed };
		var confirmBox = new PasswordBox { Header = "Confirm PIN or Password", PlaceholderText = "Re-enter PIN or password", Visibility = Visibility.Collapsed };
		var errorText = new TextBlock
		{
			Foreground = new SolidColorBrush(Colors.IndianRed),
			TextWrapping = TextWrapping.WrapWholeWords,
			Visibility = Visibility.Collapsed
		};

		protectToggle.Toggled += (_, _) =>
		{
			var vis = protectToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
			pinBox.Visibility = vis;
			confirmBox.Visibility = vis;
			errorText.Visibility = Visibility.Collapsed;
		};

		var content = new ScrollViewer
		{
			MaxHeight = 460,
			Content = new StackPanel
			{
				Spacing = 6,
				Children =
				{
					new TextBlock { Text = "Select what to include in this backup:", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] },
					appCb, pageCb, libCb, fmtCb, rulesCb, historyCb, playlistsCb,
					new Border { Height = 1, Margin = new Thickness(0, 6, 0, 6), Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] },
					protectToggle, pinBox, confirmBox, errorText
				}
			}
		};

		var dialog = new ContentDialog
		{
			Title = "Backup Settings & Data",
			PrimaryButtonText = "Continue",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary,
			RequestedTheme = App.Current.ThemeService.ActualTheme,
			XamlRoot = this.Content.XamlRoot,
			Content = content
		};

		BackupSections chosenSections = BackupSections.None;
		string? chosenPin = null;

		dialog.PrimaryButtonClick += (_, args) =>
		{
			chosenSections = BackupSections.None;
			if (appCb.IsChecked == true) chosenSections |= BackupSections.AppSettings;
			if (pageCb.IsChecked == true) chosenSections |= BackupSections.PageSettings;
			if (libCb.IsChecked == true) chosenSections |= BackupSections.Libraries;
			if (fmtCb.IsChecked == true) chosenSections |= BackupSections.MusicFormats;
			if (rulesCb.IsChecked == true) chosenSections |= BackupSections.ArtistSplitRules;
			if (historyCb.IsChecked == true) chosenSections |= BackupSections.PlayHistory;
			if (playlistsCb.IsChecked == true) chosenSections |= BackupSections.Playlists;

			if (chosenSections == BackupSections.None)
			{
				errorText.Text = "Select at least one category to back up.";
				errorText.Visibility = Visibility.Visible;
				args.Cancel = true;
				return;
			}

			if (protectToggle.IsOn)
			{
				if (pinBox.Password.Length < 4)
				{
					errorText.Text = "PIN or password must be at least 4 characters.";
					errorText.Visibility = Visibility.Visible;
					args.Cancel = true;
					return;
				}
				if (pinBox.Password != confirmBox.Password)
				{
					errorText.Text = "PIN / password entries do not match.";
					errorText.Visibility = Visibility.Visible;
					args.Cancel = true;
					return;
				}
				chosenPin = pinBox.Password;
			}
			else
			{
				chosenPin = null;
			}
		};

		MainWindow._instance?.WindowResizePermission(false);
		var result = await dialog.ShowAsync();
		MainWindow._instance?.WindowResizePermission(true);

		return result == ContentDialogResult.Primary ? (chosenSections, chosenPin) : null;
	}

	private async Task<BackupPayload?> PromptUnlockAndReadBackupAsync(string filePath, BackupFileHeader header)
	{
		var infoText = new TextBlock
		{
			Text = $"This backup (created {header.CreatedUtc.ToLocalTime():g}, Tunetastic v{header.AppVersion}) is protected. Enter its PIN or password to unlock:",
			TextWrapping = TextWrapping.WrapWholeWords
		};
		var pinBox = new PasswordBox { PlaceholderText = "Enter PIN or password" };
		var errorText = new TextBlock
		{
			Foreground = new SolidColorBrush(Colors.IndianRed),
			TextWrapping = TextWrapping.WrapWholeWords,
			Visibility = Visibility.Collapsed
		};

		while (true)
		{
			var dialog = new ContentDialog
			{
				Title = "Unlock Backup",
				PrimaryButtonText = "Unlock",
				CloseButtonText = "Cancel",
				DefaultButton = ContentDialogButton.Primary,
				RequestedTheme = App.Current.ThemeService.ActualTheme,
				XamlRoot = this.Content.XamlRoot,
				Content = new StackPanel
				{
					Spacing = 10,
					Children = { infoText, pinBox, errorText }
				}
			};

			MainWindow._instance?.WindowResizePermission(false);
			var result = await dialog.ShowAsync();
			MainWindow._instance?.WindowResizePermission(true);

			if (result != ContentDialogResult.Primary)
				return null;

			if (string.IsNullOrEmpty(pinBox.Password))
			{
				errorText.Text = "Please enter the backup PIN or password.";
				errorText.Visibility = Visibility.Visible;
				continue;
			}

			try
			{
				var (_, payload) = await BackupRestoreService.ReadBackupAsync(filePath, pinBox.Password);
				return payload;
			}
			catch (BackupDecryptionException)
			{
				pinBox.Password = string.Empty;
				errorText.Text = "Incorrect PIN/password or corrupted backup file. Please try again.";
				errorText.Visibility = Visibility.Visible;
			}
			catch (Exception ex)
			{
				GlobalNotification.Error($"Could not read backup: {ex.Message}");
				return null;
			}
		}
	}

	private async Task<(BackupSections Sections, RestoreConflictMode ConflictMode)?> ShowRestoreOptionsDialogAsync(
		BackupFileHeader header,
		BackupPayload payload)
	{
		var panel = new StackPanel { Spacing = 6 };
		panel.Children.Add(new TextBlock
		{
			Text = $"Backup from {header.CreatedUtc.ToLocalTime():g} (Tunetastic v{header.AppVersion})",
			Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
		});

		CheckBox MakeSectionBox(string label, BackupSections flag, int count) => new()
		{
			Content = $"{label} ({count})",
			IsChecked = header.Sections.HasFlag(flag),
			IsEnabled = header.Sections.HasFlag(flag),
			Tag = flag
		};

		var boxes = new List<CheckBox>
		{
			MakeSectionBox("App Settings", BackupSections.AppSettings, payload.AppSettings.Count),
			MakeSectionBox("Page & Navigation Settings", BackupSections.PageSettings, payload.PageSettings.Count),
			MakeSectionBox("Library Folders", BackupSections.Libraries, payload.Libraries.Count),
			MakeSectionBox("Audio File Extensions", BackupSections.MusicFormats, payload.MusicFormats.Count),
			MakeSectionBox("Artist Split Rules", BackupSections.ArtistSplitRules, payload.ArtistSplitRules.Count),
			MakeSectionBox("Song Play History", BackupSections.PlayHistory, payload.PlayHistory.Count),
			MakeSectionBox("Custom Playlists", BackupSections.Playlists, payload.Playlists.Count)
		};

		foreach (var cb in boxes)
			panel.Children.Add(cb);

		panel.Children.Add(new Border
		{
			Height = 1,
			Margin = new Thickness(0, 6, 0, 6),
			Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
		});

		var replaceRadio = new RadioButton
		{
			Content = "Replace existing data (exact restore of selected sections)",
			GroupName = "RestoreMode",
			IsChecked = true
		};
		var mergeRadio = new RadioButton
		{
			Content = "Merge with existing data (keep existing items & higher play counts)",
			GroupName = "RestoreMode"
		};

		panel.Children.Add(new TextBlock
		{
			Text = "Restore Mode:",
			Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
		});
		panel.Children.Add(replaceRadio);
		panel.Children.Add(mergeRadio);

		var errorText = new TextBlock
		{
			Foreground = new SolidColorBrush(Colors.IndianRed),
			Visibility = Visibility.Collapsed
		};
		panel.Children.Add(errorText);

		var dialog = new ContentDialog
		{
			Title = "Restore Options",
			PrimaryButtonText = "Restore",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary,
			RequestedTheme = App.Current.ThemeService.ActualTheme,
			XamlRoot = this.Content.XamlRoot,
			Content = new ScrollViewer { MaxHeight = 480, Content = panel }
		};

		BackupSections chosenSections = BackupSections.None;
		dialog.PrimaryButtonClick += (_, args) =>
		{
			chosenSections = BackupSections.None;
			foreach (var cb in boxes)
			{
				if (cb.IsEnabled && cb.IsChecked == true && cb.Tag is BackupSections flag)
					chosenSections |= flag;
			}

			if (chosenSections == BackupSections.None)
			{
				errorText.Text = "Select at least one category to restore.";
				errorText.Visibility = Visibility.Visible;
				args.Cancel = true;
			}
		};

		MainWindow._instance?.WindowResizePermission(false);
		var result = await dialog.ShowAsync();
		MainWindow._instance?.WindowResizePermission(true);

		if (result != ContentDialogResult.Primary)
			return null;

		var mode = mergeRadio.IsChecked == true ? RestoreConflictMode.Merge : RestoreConflictMode.Replace;
		return (chosenSections, mode);
	}

	private async Task<bool> ResolveMissingLibrariesLoopAsync(
		Microsoft.UI.WindowId appWindowId,
		BackupPayload payload,
		Dictionary<int, string> libraryRemaps,
		HashSet<int> skippedLibraries)
	{
		while (true)
		{
			var missing = BackupRestoreService.GetMissingLibraries(payload, libraryRemaps, skippedLibraries);
			if (missing.Count == 0)
				return true;

			var target = missing[0];
			string currentCandidate = libraryRemaps.TryGetValue(target.LibraryIndex, out var prev)
				? prev
				: target.OriginalPath;

			var dialog = new ContentDialog
			{
				Title = "Library Folder Not Found",
				PrimaryButtonText = "Locate Folder…",
				SecondaryButtonText = "Skip Library",
				CloseButtonText = "Cancel Restore",
				DefaultButton = ContentDialogButton.Primary,
				RequestedTheme = App.Current.ThemeService.ActualTheme,
				XamlRoot = this.Content.XamlRoot,
				Content = new TextBlock
				{
					Text = $"The library \"{target.Name}\" could not be found at:\n{currentCandidate}\n\nPlease locate this folder on your device, or skip it.",
					TextWrapping = TextWrapping.WrapWholeWords
				}
			};

			MainWindow._instance?.WindowResizePermission(false);
			var result = await dialog.ShowAsync();
			MainWindow._instance?.WindowResizePermission(true);

			if (result == ContentDialogResult.None)
				return false;

			if (result == ContentDialogResult.Secondary)
			{
				skippedLibraries.Add(target.LibraryIndex);
				continue;
			}

			var picker = new FolderPicker(appWindowId)
			{
				CommitButtonText = "Select Folder",
				SuggestedStartLocation = PickerLocationId.MusicLibrary
			};

			var folder = await picker.PickSingleFolderAsync();
			if (folder is not null && !string.IsNullOrWhiteSpace(folder.Path) && Directory.Exists(folder.Path))
			{
				libraryRemaps[target.LibraryIndex] = folder.Path;
			}
			// If cancelled or still non-existent, the while loop re-prompts for the unresolved library.
		}
	}

	private static async Task<TrackRestoreReadiness> CheckEffectiveTrackReadinessAsync(
		BackupPayload payload,
		BackupSections selectedSections,
		IReadOnlyDictionary<int, string> libraryRemaps,
		IReadOnlySet<int> skippedLibraries)
	{
		var existingLibs = await DatabaseHelper.Instance.GetAllLibraries();
		bool hasRestoredValidLib = selectedSections.HasFlag(BackupSections.Libraries)
			&& payload.Libraries.Where((_, idx) => !skippedLibraries.Contains(idx)).Any();

		if (existingLibs.Count == 0 && !hasRestoredValidLib)
			return TrackRestoreReadiness.NoLibraries;

		int songsCount = await DatabaseHelper.Instance.GetSongsCount();
		if (songsCount <= 0)
			return TrackRestoreReadiness.NoFullScanDone;

		return TrackRestoreReadiness.Ready;
	}

	private async Task<bool> ShowTrackRestoreBlockedDialogAsync(TrackRestoreReadiness readiness)
	{
		string message = readiness == TrackRestoreReadiness.NoLibraries
			? "Track and song data (Play History and Playlists) cannot be restored because no music library has been added yet.\n\nPlease add a library folder, run a Full Scan, and restore again — or restore settings only now."
			: "Track and song data (Play History and Playlists) cannot be restored because no Full Scan has been completed yet.\n\nPlease run a Full Scan in Settings first, and then restore again — or restore settings only now.";

		var dialog = new ContentDialog
		{
			Title = "Cannot Restore Track Data",
			PrimaryButtonText = "Restore Settings Only",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary,
			RequestedTheme = App.Current.ThemeService.ActualTheme,
			XamlRoot = this.Content.XamlRoot,
			Content = new TextBlock
			{
				Text = message,
				TextWrapping = TextWrapping.WrapWholeWords
			}
		};

		MainWindow._instance?.WindowResizePermission(false);
		var result = await dialog.ShowAsync();
		MainWindow._instance?.WindowResizePermission(true);

		return result == ContentDialogResult.Primary;
	}

	private async Task ShowMissingTracksDialogAsync(RestoreReport report)
	{
		var sb = new StringBuilder();
		if (report.MissingPlayHistoryPaths.Count > 0)
		{
			sb.AppendLine($"Play History ({report.MissingPlayHistoryPaths.Count} missing):");
			foreach (var p in report.MissingPlayHistoryPaths)
				sb.AppendLine($"  • {p}");
		}

		if (report.MissingPlaylistSongs.Count > 0)
		{
			if (sb.Length > 0) sb.AppendLine();
			sb.AppendLine($"Playlists ({report.MissingPlaylistSongs.Count} missing):");
			foreach (var (pl, path) in report.MissingPlaylistSongs)
				sb.AppendLine($"  • [{pl}] {path}");
		}

		var dialog = new ContentDialog
		{
			Title = $"Restore Completed ({report.TotalMissingTracks} Missing Track{(report.TotalMissingTracks == 1 ? "" : "s")})",
			PrimaryButtonText = "OK",
			DefaultButton = ContentDialogButton.Primary,
			RequestedTheme = App.Current.ThemeService.ActualTheme,
			XamlRoot = this.Content.XamlRoot,
			Content = new StackPanel
			{
				Spacing = 8,
				Children =
				{
					new TextBlock
					{
						Text = "The following tracks could not be found or resolved in your scanned library and were skipped:",
						TextWrapping = TextWrapping.WrapWholeWords
					},
					new Microsoft.UI.Xaml.Controls.TextBox
					{
						Text = sb.ToString().TrimEnd(),
						IsReadOnly = true,
						AcceptsReturn = true,
						TextWrapping = TextWrapping.NoWrap,
						MaxHeight = 280
					}
				}
			}
		};

		MainWindow._instance?.WindowResizePermission(false);
		await dialog.ShowAsync();
		MainWindow._instance?.WindowResizePermission(true);
	}

	private async Task ShowRestartRecommendedDialogAsync()
	{
		var dialog = new ContentDialog
		{
			Title = "Backup Restored",
			PrimaryButtonText = "Restart Now",
			CloseButtonText = "Later",
			DefaultButton = ContentDialogButton.Primary,
			RequestedTheme = App.Current.ThemeService.ActualTheme,
			XamlRoot = this.Content.XamlRoot,
			Content = new TextBlock
			{
				Text = "Backup restored successfully.\n\nRestart Tunetastic now to apply all navigation, page layout, and library changes?",
				TextWrapping = TextWrapping.WrapWholeWords
			}
		};

		MainWindow._instance?.WindowResizePermission(false);
		var result = await dialog.ShowAsync();
		MainWindow._instance?.WindowResizePermission(true);

		if (result == ContentDialogResult.Primary)
			Microsoft.Windows.AppLifecycle.AppInstance.Restart("");
	}

	private async Task RefreshSettingsPageAfterRestoreAsync(BackupSections restoredSections)
	{
		if (restoredSections.HasFlag(BackupSections.Libraries))
		{
			Libraries.Clear();
			Libraries.AddRange(await DatabaseHelper.Instance.GetAllLibraries());
		}

		if (restoredSections.HasFlag(BackupSections.MusicFormats))
		{
			UpdateExtentionListOnUI();
		}
	}

	private static string FormatBackupSize(long bytes) => bytes switch
	{
		>= 1L << 20 => $"{bytes / (1024d * 1024d):0.##} MB",
		>= 1L << 10 => $"{bytes / 1024d:0.##} KB",
		_ => $"{bytes} B"
	};
}

