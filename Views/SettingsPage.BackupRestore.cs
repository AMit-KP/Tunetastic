using System.Text;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Tunetastic.Common.Services.SettingsBackup;
using Windows.System;

namespace Tunetastic.Views;

public sealed partial class SettingsPage
{
	private const string BackupExtension = ".tunetasticbackup";

	private void LoadDataManagementSettings()
	{
		AutoBackupToggle.Toggled -= AutoBackupToggle_Toggled;
		bool enabled = AutoBackupService.IsAutoBackupEnabled();
		AutoBackupToggle.IsOn = enabled;
		AutoBackupConfigButton.IsEnabled = enabled;
		AutoBackupToggle.Toggled += AutoBackupToggle_Toggled;
	}

	private void AutoBackupToggle_Toggled(object sender, RoutedEventArgs e)
	{
		bool enabled = AutoBackupToggle.IsOn;
		AutoBackupConfigButton.IsEnabled = enabled;
		AutoBackupService.SetAutoBackupEnabled(enabled);
		GlobalNotification.Info(
			enabled ? "Auto-backup enabled." : "Auto-backup disabled.",
			subTitle: "Auto-Backup",
			duration: TimeSpan.FromSeconds(3),
			key: "auto-backup-toggle");
	}

	private async void AutoBackupConfigButton_Click(object sender, RoutedEventArgs e)
	{
		if (sender is not Button btn || btn.XamlRoot is null)
			return;

		btn.IsEnabled = false;
		try
		{
			await ShowAutoBackupConfigDialogAsync(btn.XamlRoot.ContentIslandEnvironment.AppWindowId);
		}
		finally
		{
			btn.IsEnabled = AutoBackupToggle.IsOn;
		}
	}

	private async Task ShowAutoBackupConfigDialogAsync(Microsoft.UI.WindowId appWindowId)
	{
		string initialFolder = AutoBackupService.GetBackupFolder();
		var (locationRow, locationBox) = CreateBackupLocationRow(appWindowId, initialFolder);

		BackupSections currentSections = AutoBackupService.GetConfiguredSections();
		var appCb = new CheckBox { Content = "App Settings (Appearance, Audio, Overlay, Scan, Behavior)", IsChecked = currentSections.HasFlag(BackupSections.AppSettings), Tag = BackupSections.AppSettings };
		var pageCb = new CheckBox { Content = "Page & Navigation Settings (View styles, sort orders, limits, visibility)", IsChecked = currentSections.HasFlag(BackupSections.PageSettings), Tag = BackupSections.PageSettings };
		var libCb = new CheckBox { Content = "Library Folders", IsChecked = currentSections.HasFlag(BackupSections.Libraries), Tag = BackupSections.Libraries };
		var fmtCb = new CheckBox { Content = "Audio File Extensions", IsChecked = currentSections.HasFlag(BackupSections.MusicFormats), Tag = BackupSections.MusicFormats };
		var rulesCb = new CheckBox { Content = "Artist Split Rules", IsChecked = currentSections.HasFlag(BackupSections.ArtistSplitRules), Tag = BackupSections.ArtistSplitRules };
		var historyCb = new CheckBox { Content = "Song Play History (Play Count & Last Played)", IsChecked = currentSections.HasFlag(BackupSections.PlayHistory), Tag = BackupSections.PlayHistory };
		var playlistsCb = new CheckBox { Content = "Custom Playlists", IsChecked = currentSections.HasFlag(BackupSections.Playlists), Tag = BackupSections.Playlists };
		var boxes = new[] { appCb, pageCb, libCb, fmtCb, rulesCb, historyCb, playlistsCb };

		var frequencyCombo = new ComboBox
		{
			Header = "Frequency",
			HorizontalAlignment = HorizontalAlignment.Stretch,
			Items =
			{
				new ComboBoxItem { Content = "Every 15 minutes", Tag = AutoBackupFrequency.Every15Minutes },
				new ComboBoxItem { Content = "Every 30 minutes", Tag = AutoBackupFrequency.Every30Minutes },
				new ComboBoxItem { Content = "Every 1 hour", Tag = AutoBackupFrequency.Every1Hour },
				new ComboBoxItem { Content = "Every 2 hours", Tag = AutoBackupFrequency.Every2Hours },
				new ComboBoxItem { Content = "Before closing", Tag = AutoBackupFrequency.BeforeClosing }
			}
		};
		var currentFreq = AutoBackupService.GetFrequency();
		frequencyCombo.SelectedItem = frequencyCombo.Items
			.Cast<ComboBoxItem>()
			.FirstOrDefault(item => item.Tag is AutoBackupFrequency f && f == currentFreq)
			?? frequencyCombo.Items[^1];

		int initialMax = AutoBackupService.GetMaxBackups();
		var maxBox = new Microsoft.UI.Xaml.Controls.TextBox
		{
			Header = "Maximum number of auto-backups",
			PlaceholderText = "Enter 0 or keep empty = ∞",
			Text = initialMax <= 0 ? "∞" : initialMax.ToString(),
			MaxLength = 4,
			HorizontalAlignment = HorizontalAlignment.Stretch
		};

		maxBox.GotFocus += (_, _) =>
		{
			if (maxBox.Text == "∞")
				maxBox.Text = string.Empty;
		};

		maxBox.TextChanging += (_, _) =>
		{
			if (maxBox.Text == "∞")
				return;

			string digits = new string((maxBox.Text ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
			if (!string.Equals(maxBox.Text, digits, StringComparison.Ordinal))
			{
				maxBox.Text = digits;
				maxBox.SelectionStart = digits.Length;
			}
		};

		maxBox.LostFocus += (_, _) =>
		{
			string text = (maxBox.Text ?? string.Empty).Trim();
			if (string.IsNullOrEmpty(text) || (int.TryParse(text, out int val) && val <= 0))
				maxBox.Text = "∞";
		};

		bool hasExistingPin = AutoBackupService.HasStoredPin();
		bool pinOriginallyEnabled = AutoBackupService.IsPinProtectionEnabled();
		bool requestPinChange = false;

		var protectToggle = new ToggleSwitch
		{
			Header = "Protect auto-backups with 4-digit PIN (optional)",
			IsOn = pinOriginallyEnabled
		};
		var changePinCheck = new CheckBox
		{
			Content = hasExistingPin ? "Change existing 4-digit PIN after saving" : "A 4-digit PIN prompt will open after clicking Save",
			IsChecked = !hasExistingPin,
			IsEnabled = hasExistingPin,
			Visibility = protectToggle.IsOn ? Visibility.Visible : Visibility.Collapsed
		};

		protectToggle.Toggled += (_, _) =>
		{
			changePinCheck.Visibility = protectToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
			if (protectToggle.IsOn && !hasExistingPin)
				changePinCheck.IsChecked = true;
		};

		var errorText = new TextBlock
		{
			Foreground = new SolidColorBrush(Colors.IndianRed),
			TextWrapping = TextWrapping.WrapWholeWords,
			Visibility = Visibility.Collapsed
		};

		var panel = new StackPanel
		{
			Spacing = 8,
			Children =
			{
				new TextBlock { Text = "Backup Location:", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] },
				locationRow,
				frequencyCombo,
				maxBox,
				new Border { Height = 1, Margin = new Thickness(0, 4, 0, 4), Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] },
				new TextBlock { Text = "Select what to include in auto-backups:", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] },
				appCb, pageCb, libCb, fmtCb, rulesCb, historyCb, playlistsCb,
				new Border { Height = 1, Margin = new Thickness(0, 4, 0, 4), Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] },
				protectToggle,
				changePinCheck,
				errorText
			}
		};

		var dialog = new ContentDialog
		{
			Title = "Configure Auto-Backup",
			PrimaryButtonText = "Save",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary,
			RequestedTheme = App.Current.ThemeService.ActualTheme,
			XamlRoot = this.Content.XamlRoot,
			Content = CustomScrollbar.Wrap(new ScrollViewer { MaxHeight = 500, Content = panel })
		};

		void UpdateSaveState(object? _, RoutedEventArgs __)
		{
			bool anyChecked = boxes.Any(cb => cb.IsChecked == true);
			dialog.IsPrimaryButtonEnabled = anyChecked;
			if (anyChecked)
				errorText.Visibility = Visibility.Collapsed;
		}

		foreach (var cb in boxes)
		{
			cb.Checked += UpdateSaveState;
			cb.Unchecked += UpdateSaveState;
		}

		BackupSections chosenSections = BackupSections.None;
		AutoBackupFrequency chosenFreq = AutoBackupFrequency.BeforeClosing;
		int chosenMax = 3;
		string chosenFolder = initialFolder;

		dialog.PrimaryButtonClick += (_, args) =>
		{
			chosenSections = BackupSections.None;
			foreach (var cb in boxes)
			{
				if (cb.IsChecked == true && cb.Tag is BackupSections flag)
					chosenSections |= flag;
			}

			if (chosenSections == BackupSections.None)
			{
				errorText.Text = "Select at least one category to back up.";
				errorText.Visibility = Visibility.Visible;
				args.Cancel = true;
				return;
			}

			chosenFolder = AutoBackupService.NormalizeBackupFolderPath(locationBox.Text);
			chosenFreq = (frequencyCombo.SelectedItem as ComboBoxItem)?.Tag is AutoBackupFrequency f
				? f
				: AutoBackupFrequency.BeforeClosing;

			string maxRaw = (maxBox.Text ?? string.Empty).Trim();
			chosenMax = string.IsNullOrEmpty(maxRaw) || maxRaw == "∞"
				? 0
				: (int.TryParse(maxRaw, out int parsedMax) ? Math.Max(0, parsedMax) : 3);

			requestPinChange = protectToggle.IsOn && (!hasExistingPin || changePinCheck.IsChecked == true);
		};

		MainWindow._instance?.WindowResizePermission(false);
		var result = await dialog.ShowAsync();
		MainWindow._instance?.WindowResizePermission(true);

		if (result != ContentDialogResult.Primary)
			return;

		if (protectToggle.IsOn)
		{
			if (requestPinChange)
			{
				string? newPin = await ShowCreatePinDialogAsync();
				if (!string.IsNullOrEmpty(newPin))
				{
					try
					{
						await AutoBackupService.SetStoredPinAsync(newPin);
					}
					catch (Exception ex)
					{
						GlobalNotification.Error($"Could not save auto-backup PIN: {ex.Message}");
						return;
					}
				}
				else if (!hasExistingPin)
				{
					AutoBackupService.SetPinProtectionEnabled(false);
					GlobalNotification.Warning("PIN setup cancelled. Auto-backup PIN protection remains off.");
				}
			}
			else
			{
				AutoBackupService.SetPinProtectionEnabled(true);
			}
		}
		else
		{
			try
			{
				await AutoBackupService.SetStoredPinAsync(null);
			}
			catch
			{
				AutoBackupService.SetPinProtectionEnabled(false);
			}
		}

		AutoBackupService.SetBackupFolder(chosenFolder);
		AutoBackupService.SetConfiguredSections(chosenSections);
		AutoBackupService.SetMaxBackups(chosenMax);
		AutoBackupService.SetFrequency(chosenFreq);
		GlobalNotification.Success("Auto-backup settings saved.");
	}

	private static (Grid Row, Microsoft.UI.Xaml.Controls.TextBox LocationBox) CreateBackupLocationRow(
		Microsoft.UI.WindowId appWindowId,
		string initialFolder)
	{
		var locationBox = new Microsoft.UI.Xaml.Controls.TextBox
		{
			Text = initialFolder,
			IsReadOnly = true,
			HorizontalAlignment = HorizontalAlignment.Stretch
		};

		var browseButton = new Button
		{
			Content = "Browse…",
			VerticalAlignment = VerticalAlignment.Stretch
		};

		browseButton.Click += async (_, _) =>
		{
			browseButton.IsEnabled = false;
			try
			{
				var picker = new FolderPicker(appWindowId)
				{
					CommitButtonText = "Select Folder"
				};

				string current = AutoBackupService.NormalizeBackupFolderPath(locationBox.Text);
				string? parent = Path.GetDirectoryName(current);
				if (Directory.Exists(current))
					picker.SuggestedStartFolder = current;
				else if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
					picker.SuggestedStartFolder = parent;
				else
					picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;

				var folder = await picker.PickSingleFolderAsync();
				if (folder is not null && !string.IsNullOrWhiteSpace(folder.Path))
					locationBox.Text = AutoBackupService.NormalizeBackupFolderPath(folder.Path);
			}
			catch (Exception ex)
			{
				GlobalNotification.Error($"Could not open folder picker: {ex.Message}");
			}
			finally
			{
				browseButton.IsEnabled = true;
			}
		};

		var grid = new Grid { ColumnSpacing = 8 };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(locationBox, 0);
		Grid.SetColumn(browseButton, 1);
		grid.Children.Add(locationBox);
		grid.Children.Add(browseButton);

		return (grid, locationBox);
	}

	private async void BackupDataButton_Click(object sender, RoutedEventArgs e)
	{
		if (sender is not Button btn || btn.XamlRoot is null)
			return;

		var appWindowId = btn.XamlRoot.ContentIslandEnvironment.AppWindowId;
		btn.IsEnabled = false;
		try
		{
			var options = await ShowBackupOptionsDialogAsync(appWindowId);
			if (options is null)
				return;

			var (sections, protectWithPin, folderPath) = options.Value;
			string? pin = null;
			if (protectWithPin)
			{
				pin = await ShowCreatePinDialogAsync();
				if (string.IsNullOrEmpty(pin))
					return;
			}

			string normalizedFolder = AutoBackupService.NormalizeBackupFolderPath(folderPath);
			AutoBackupService.SetBackupFolder(normalizedFolder);
			Directory.CreateDirectory(normalizedFolder);

			string fileName = $"Tunetastic_Backup_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}{BackupExtension}";
			string outputPath = Path.Combine(normalizedFolder, fileName);

			var backupHandle = await GlobalNotification.ShowProgressAsync(
				"Creating backup...",
				subTitle: "Backup",
				key: "backup-restore",
				isIndeterminate: true);

			try
			{
				var summary = await AutoBackupService.RunWithBackupLockAsync(
					() => BackupRestoreService.CreateBackupAsync(outputPath, sections, pin));
				GlobalNotification.CompleteProgress(
					backupHandle,
					GrowlCardSeverity.Success,
					$"Backup saved ({FormatBackupSize(summary.FileSizeBytes)})\nLocation: {outputPath}",
					subTitle: "Backup",
					duration: TimeSpan.FromSeconds(8),
					key: "backup-restore",
					actions: [new NotificationAction("Open Folder", () => TrackFileHelper.OpenFolderSelectingFile(outputPath))]);
			}
			catch (Exception ex)
			{
				GlobalNotification.CompleteProgress(
					backupHandle,
					GrowlCardSeverity.Error,
					$"Backup failed: {ex.Message}",
					subTitle: "Backup",
					duration: TimeSpan.FromSeconds(15),
					key: "backup-restore");
			}
		}
		catch (Exception ex)
		{
			GlobalNotification.Error($"Backup failed: {ex.Message}");
		}
		finally
		{
			btn.IsEnabled = true;
		}
	}

	private async void RestoreDataButton_Click(object sender, RoutedEventArgs e)
	{
		if (sender is not Button btn || btn.XamlRoot is null)
			return;

		var appWindowId = btn.XamlRoot.ContentIslandEnvironment.AppWindowId;
		btn.IsEnabled = false;
		try
		{
			var openPicker = new FileOpenPicker(appWindowId)
			{
				Title = "Select Tunetastic Backup",
				CommitButtonText = "Open Backup"
			};
			string configuredFolder = AutoBackupService.GetBackupFolder();
			if (Directory.Exists(configuredFolder))
				openPicker.SuggestedStartFolder = configuredFolder;
			else
				openPicker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;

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

			// Guard track-related restore if no library exists or no full scan has been done yet.
			bool includesTrackData = selectedSections.HasFlag(BackupSections.PlayHistory)
				|| selectedSections.HasFlag(BackupSections.Playlists);

			if (includesTrackData && !selectedSections.HasFlag(BackupSections.Libraries))
			{
				var readiness = await CheckEffectiveTrackReadinessAsync(payload, selectedSections, skippedLibraries: new HashSet<int>());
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
					includesTrackData = false;
				}
			}

			// Resolve any missing library folders if Libraries, PlayHistory, or Playlists are selected.
			var libraryRemaps = new Dictionary<int, string>();
			var skippedLibraries = new HashSet<int>();

			bool needsLibraryPaths = selectedSections.HasFlag(BackupSections.Libraries)
				|| (includesTrackData);

			if (needsLibraryPaths && payload.Libraries.Count > 0)
			{
				bool resolved = await ResolveMissingLibrariesLoopAsync(appWindowId, payload, libraryRemaps, skippedLibraries);
				if (!resolved)
					return;
			}

			// Re-check readiness after Libraries resolution when Libraries WAS selected.
			if (includesTrackData && selectedSections.HasFlag(BackupSections.Libraries))
			{
				var readiness = await CheckEffectiveTrackReadinessAsync(payload, selectedSections, skippedLibraries);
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

			var restoreHandle = await GlobalNotification.ShowProgressAsync(
				"Restoring backup...",
				subTitle: "Restore",
				key: "backup-restore",
				isIndeterminate: true);

			RestoreReport report;
			try
			{
				report = await AutoBackupService.RunWithBackupLockAsync(() =>
					BackupRestoreService.ApplyRestoreAsync(
						payload,
						selectedSections,
						conflictMode,
						libraryRemaps,
						skippedLibraries));

				await BackupRestoreService.ApplyRestoredRuntimeStateAsync(selectedSections);
				await RefreshSettingsPageAfterRestoreAsync(selectedSections);
			}
			catch (Exception ex)
			{
				GlobalNotification.CompleteProgress(
					restoreHandle,
					GrowlCardSeverity.Error,
					$"Restore failed: {ex.Message}",
					subTitle: "Restore",
					duration: TimeSpan.FromSeconds(15),
					key: "backup-restore");
				return;
			}

			if (report.RecommendsRestart)
			{
				GlobalNotification.CompleteProgress(
					restoreHandle,
					GrowlCardSeverity.Attention,
					"Backup restored. Restart recommended to apply all changes.",
					subTitle: "Restore",
					duration: TimeSpan.FromSeconds(10),
					key: "backup-restore");
			}
			else
			{
				GlobalNotification.CompleteProgress(
					restoreHandle,
					GrowlCardSeverity.Success,
					"Backup restored successfully.",
					subTitle: "Restore",
					duration: TimeSpan.FromSeconds(5),
					key: "backup-restore");
			}

			if (report.TotalMissingTracks > 0)
			{
				await ShowMissingTracksDialogAsync(report);
			}

			if (report.RecommendsRestart)
			{
				await ShowRestartRecommendedDialogAsync();
			}
		}
		catch (Exception ex)
		{
			GlobalNotification.Error($"Restore failed: {ex.Message}");
		}
		finally
		{
			btn.IsEnabled = true;
		}
	}

	private async Task<(BackupSections Sections, bool ProtectWithPin, string FolderPath)?> ShowBackupOptionsDialogAsync(Microsoft.UI.WindowId appWindowId)
	{
		string initialFolder = AutoBackupService.GetBackupFolder();
		var (locationRow, locationBox) = CreateBackupLocationRow(appWindowId, initialFolder);

		var appCb = new CheckBox { Content = "App Settings (Appearance, Audio, Overlay, Scan, Behavior)", IsChecked = true, Tag = BackupSections.AppSettings };
		var pageCb = new CheckBox { Content = "Page & Navigation Settings (View styles, sort orders, limits, visibility)", IsChecked = true, Tag = BackupSections.PageSettings };
		var libCb = new CheckBox { Content = "Library Folders", IsChecked = true, Tag = BackupSections.Libraries };
		var fmtCb = new CheckBox { Content = "Audio File Extensions", IsChecked = true, Tag = BackupSections.MusicFormats };
		var rulesCb = new CheckBox { Content = "Artist Split Rules", IsChecked = true, Tag = BackupSections.ArtistSplitRules };
		var historyCb = new CheckBox { Content = "Song Play History (Play Count & Last Played)", IsChecked = true, Tag = BackupSections.PlayHistory };
		var playlistsCb = new CheckBox { Content = "Custom Playlists", IsChecked = true, Tag = BackupSections.Playlists };

		var boxes = new[] { appCb, pageCb, libCb, fmtCb, rulesCb, historyCb, playlistsCb };
		var protectToggle = new ToggleSwitch { Header = "Protect with 4-digit PIN (optional)", IsOn = false };
		var errorText = new TextBlock
		{
			Foreground = new SolidColorBrush(Colors.IndianRed),
			TextWrapping = TextWrapping.WrapWholeWords,
			Visibility = Visibility.Collapsed
		};

		var content = new ScrollViewer
		{
			MaxHeight = 480,
			Content = new StackPanel
			{
				Spacing = 6,
				Children =
				{
					new TextBlock { Text = "Backup Location:", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] },
					locationRow,
					new Border { Height = 1, Margin = new Thickness(0, 6, 0, 6), Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] },
					new TextBlock { Text = "Select what to include in this backup:", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] },
					appCb, pageCb, libCb, fmtCb, rulesCb, historyCb, playlistsCb,
					new Border { Height = 1, Margin = new Thickness(0, 6, 0, 6), Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] },
					protectToggle,
					errorText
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
			Content = CustomScrollbar.Wrap(content)
		};

		void UpdateContinueState(object? _, RoutedEventArgs __)
		{
			bool anyChecked = boxes.Any(cb => cb.IsChecked == true);
			dialog.IsPrimaryButtonEnabled = anyChecked;
			if (anyChecked)
				errorText.Visibility = Visibility.Collapsed;
		}

		foreach (var cb in boxes)
		{
			cb.Checked += UpdateContinueState;
			cb.Unchecked += UpdateContinueState;
		}

		BackupSections chosenSections = BackupSections.None;

		string chosenFolder = initialFolder;

		dialog.PrimaryButtonClick += (_, args) =>
		{
			chosenSections = BackupSections.None;
			foreach (var cb in boxes)
			{
				if (cb.IsChecked == true && cb.Tag is BackupSections flag)
					chosenSections |= flag;
			}

			if (chosenSections == BackupSections.None)
			{
				errorText.Text = "Select at least one category to back up.";
				errorText.Visibility = Visibility.Visible;
				args.Cancel = true;
				return;
			}

			chosenFolder = AutoBackupService.NormalizeBackupFolderPath(locationBox.Text);
		};

		MainWindow._instance?.WindowResizePermission(false);
		var result = await dialog.ShowAsync();
		MainWindow._instance?.WindowResizePermission(true);

		return result == ContentDialogResult.Primary ? (chosenSections, protectToggle.IsOn, chosenFolder) : null;
	}

	private async Task<string?> ShowCreatePinDialogAsync()
	{
		var pinBox = CreateNumericPinBox("Enter 4-digit PIN");
		var confirmBox = CreateNumericPinBox("Confirm 4-digit PIN");
		var errorText = new TextBlock
		{
			Foreground = new SolidColorBrush(Colors.IndianRed),
			TextWrapping = TextWrapping.WrapWholeWords,
			Visibility = Visibility.Collapsed
		};

		int lastPinLength = 0;
		pinBox.PasswordChanged += (_, _) =>
		{
			pinBox.ShowError = false;
			pinBox.ShowSuccess = false;
			errorText.Visibility = Visibility.Collapsed;

			int currentLength = (pinBox.Password ?? string.Empty).Length;
			if (lastPinLength < 4 && currentLength == 4)
			{
				ScheduleFocusFirstPinDigit(confirmBox);
			}
			lastPinLength = currentLength;
		};
		confirmBox.PasswordChanged += (_, _) =>
		{
			confirmBox.ShowError = false;
			confirmBox.ShowSuccess = false;
			errorText.Visibility = Visibility.Collapsed;
		};

		var dialog = new ContentDialog
		{
			Title = "Set Backup PIN",
			PrimaryButtonText = "Continue",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary,
			RequestedTheme = App.Current.ThemeService.ActualTheme,
			XamlRoot = this.Content.XamlRoot,
			Content = new StackPanel
			{
				Spacing = 10,
				Children =
				{
					new TextBlock
					{
						Text = "Enter a 4-digit numeric PIN to encrypt this backup. You will need this same PIN to restore it on any device.",
						TextWrapping = TextWrapping.WrapWholeWords
					},
					pinBox,
					confirmBox,
					errorText
				}
			}
		};

		string? validatedPin = null;

		dialog.Opened += (_, _) => ScheduleFocusFirstPinDigit(pinBox);

		dialog.PrimaryButtonClick += async (_, args) =>
		{
			string pin = (pinBox.Password ?? string.Empty).Trim();
			string confirm = (confirmBox.Password ?? string.Empty).Trim();

			if (string.IsNullOrWhiteSpace(pin))
			{
				pinBox.ShowError = true;
				errorText.Text = "Please enter a 4-digit PIN.";
				errorText.Visibility = Visibility.Visible;
				ScheduleFocusFirstPinDigit(pinBox);
				args.Cancel = true;
				return;
			}

			if (pin.Length != 4 || !pin.All(char.IsAsciiDigit))
			{
				pinBox.ShowError = true;
				errorText.Text = "PIN must be exactly 4 numeric digits.";
				errorText.Visibility = Visibility.Visible;
				ScheduleFocusFirstPinDigit(pinBox);
				args.Cancel = true;
				return;
			}

			if (string.IsNullOrWhiteSpace(confirm))
			{
				confirmBox.ShowError = true;
				errorText.Text = "Please confirm your 4-digit PIN.";
				errorText.Visibility = Visibility.Visible;
				ScheduleFocusFirstPinDigit(confirmBox);
				args.Cancel = true;
				return;
			}

			if (confirm.Length != 4 || !confirm.All(char.IsAsciiDigit))
			{
				confirmBox.ShowError = true;
				errorText.Text = "Confirmation PIN must be exactly 4 numeric digits.";
				errorText.Visibility = Visibility.Visible;
				ScheduleFocusFirstPinDigit(confirmBox);
				args.Cancel = true;
				return;
			}

			if (!string.Equals(pin, confirm, StringComparison.Ordinal))
			{
				confirmBox.Password = string.Empty;
				confirmBox.ShowError = true;
				errorText.Text = "PIN entries do not match.";
				errorText.Visibility = Visibility.Visible;
				ScheduleFocusFirstPinDigit(confirmBox);
				args.Cancel = true;
				return;
			}

			validatedPin = pin;
			var deferral = args.GetDeferral();
			try
			{
				pinBox.ShowSuccess = true;
				confirmBox.ShowSuccess = true;
				await Task.Delay(50);
			}
			finally
			{
				deferral.Complete();
			}
		};

		MainWindow._instance?.WindowResizePermission(false);
		var result = await dialog.ShowAsync();
		MainWindow._instance?.WindowResizePermission(true);

		return result == ContentDialogResult.Primary ? validatedPin : null;
	}

	private async Task<BackupPayload?> PromptUnlockAndReadBackupAsync(string filePath, BackupFileHeader header)
	{
		var infoText = new TextBlock
		{
			Text = $"This backup (created {header.CreatedUtc.ToLocalTime():g}, Tunetastic v{header.AppVersion}) is PIN-protected. Enter the 4-digit PIN to unlock:",
			TextWrapping = TextWrapping.WrapWholeWords
		};
		var pinBox = CreateNumericPinBox("4-digit PIN");
		var errorText = new TextBlock
		{
			Foreground = new SolidColorBrush(Colors.IndianRed),
			TextWrapping = TextWrapping.WrapWholeWords,
			Visibility = Visibility.Collapsed
		};

		pinBox.PasswordChanged += (_, _) =>
		{
			pinBox.ShowError = false;
			pinBox.ShowSuccess = false;
			errorText.Visibility = Visibility.Collapsed;
		};

		BackupPayload? unlockedPayload = null;
		string? fatalError = null;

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

		dialog.Opened += (_, _) => ScheduleFocusFirstPinDigit(pinBox);

		dialog.PrimaryButtonClick += async (_, args) =>
		{
			string pin = (pinBox.Password ?? string.Empty).Trim();

			if (string.IsNullOrWhiteSpace(pin))
			{
				pinBox.ShowError = true;
				errorText.Text = "Please enter the 4-digit PIN.";
				errorText.Visibility = Visibility.Visible;
				ScheduleFocusFirstPinDigit(pinBox);
				args.Cancel = true;
				return;
			}

			if (pin.Length != 4 || !pin.All(char.IsAsciiDigit))
			{
				pinBox.ShowError = true;
				errorText.Text = "PIN must be exactly 4 numeric digits.";
				errorText.Visibility = Visibility.Visible;
				ScheduleFocusFirstPinDigit(pinBox);
				args.Cancel = true;
				return;
			}

			var deferral = args.GetDeferral();
			try
			{
				var (_, payload) = await BackupRestoreService.ReadBackupAsync(filePath, pin);
				unlockedPayload = payload;
				pinBox.ShowSuccess = true;
				await Task.Delay(50);
			}
			catch (BackupDecryptionException)
			{
				pinBox.Password = string.Empty;
				pinBox.ShowError = true;
				errorText.Text = "Incorrect PIN or corrupted backup file. Please try again.";
				errorText.Visibility = Visibility.Visible;
				ScheduleFocusFirstPinDigit(pinBox);
				args.Cancel = true;
			}
			catch (Exception ex)
			{
				fatalError = ex.Message;
			}
			finally
			{
				deferral.Complete();
			}
		};

		MainWindow._instance?.WindowResizePermission(false);
		var result = await dialog.ShowAsync();
		MainWindow._instance?.WindowResizePermission(true);

		if (!string.IsNullOrEmpty(fatalError))
		{
			GlobalNotification.Error($"Could not read backup: {fatalError}");
			return null;
		}

		return result == ContentDialogResult.Primary ? unlockedPayload : null;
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
			Content = "Merge with existing data (keep existing items & combine play counts)",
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
			Content = CustomScrollbar.Wrap(new ScrollViewer { MaxHeight = 480, Content = panel })
		};

		void UpdateRestoreState(object? _, RoutedEventArgs __)
		{
			bool anyChecked = boxes.Any(cb => cb.IsEnabled && cb.IsChecked == true);
			dialog.IsPrimaryButtonEnabled = anyChecked;
			if (anyChecked)
				errorText.Visibility = Visibility.Collapsed;
		}

		foreach (var cb in boxes)
		{
			cb.Checked += UpdateRestoreState;
			cb.Unchecked += UpdateRestoreState;
		}
		UpdateRestoreState(null, null!);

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
		if (restoredSections.HasFlag(BackupSections.AppSettings))
		{
			LoadDataManagementSettings();
			LoadNotificationMonitorSetting();
		}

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

	private static PinBox CreateNumericPinBox(string header)
	{
		var box = new PinBox
		{
			Header = header,
			PasswordLength = 4,
			PasswordRevealMode = PasswordRevealMode.Peek
		};

		box.PreviewKeyDown += (_, e) =>
		{
			bool isDigit = (e.Key >= VirtualKey.Number0 && e.Key <= VirtualKey.Number9)
				|| (e.Key >= VirtualKey.NumberPad0 && e.Key <= VirtualKey.NumberPad9);
			bool isNav = e.Key is VirtualKey.Back or VirtualKey.Delete or VirtualKey.Tab
				or VirtualKey.Left or VirtualKey.Right or VirtualKey.Enter or VirtualKey.Escape;

			if (!isDigit && !isNav)
				e.Handled = true;
		};

		box.PasswordChanged += (_, _) =>
		{
			string current = box.Password ?? string.Empty;
			string digits = new string(current.Where(char.IsAsciiDigit).ToArray());
			if (digits.Length > 4)
				digits = digits[..4];

			if (!string.Equals(current, digits, StringComparison.Ordinal))
				box.Password = digits;
		};

		return box;
	}

	private void ScheduleFocusFirstPinDigit(PinBox pinBox, int delayMs = 20)
	{
		DispatcherQueue.TryEnqueue(async () =>
		{
			await Task.Delay(delayMs);
			FocusFirstPinDigit(pinBox);
		});
	}

	private static void FocusFirstPinDigit(PinBox pinBox)
	{
		var firstDigitBox = FindFirstDescendant<PasswordBox>(pinBox);
		if (firstDigitBox is not null)
			firstDigitBox.Focus(FocusState.Programmatic);
		else
			pinBox.Focus(FocusState.Programmatic);
	}

	private static T? FindFirstDescendant<T>(DependencyObject root) where T : DependencyObject
	{
		int count = VisualTreeHelper.GetChildrenCount(root);
		for (int i = 0; i < count; i++)
		{
			var child = VisualTreeHelper.GetChild(root, i);
			if (child is T match)
				return match;

			var nested = FindFirstDescendant<T>(child);
			if (nested is not null)
				return nested;
		}
		return null;
	}

	private static string FormatBackupSize(long bytes) => bytes switch
	{
		>= 1L << 20 => $"{bytes / (1024d * 1024d):0.##} MB",
		>= 1L << 10 => $"{bytes / 1024d:0.##} KB",
		_ => $"{bytes} B"
	};
}

