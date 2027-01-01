using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Tunetastic.Common.Services.SettingsBackup;
using Tunetastic.Common.Services.TaskbarOverlay;
using Windows.Graphics;
using WinUIEx;

namespace Tunetastic.Views;

public sealed partial class MainWindow : WindowEx
{
	private SnowFlakeOverlay? _snowFlakeOverlay;
	private bool _isExiting;

	private OverlappedPresenter overlappedPresenter;
	public AppWindow CurrentAppWindow { get; }
	public static MainWindow _instance = null!;
	public ModernSystemMenu modernSystemMenu;

	/// <summary>
	/// Represents the primary window of the application and initializes its components and settings.
	/// </summary>
	/// <remarks>
	/// This class serves as the main interface for the application, configuring the application window's behavior (such as extending content to the title bar), and interacting with system tray settings.
	/// </remarks>
	public MainWindow()
	{
		InitializeComponent();
		_instance = this;
		CaptionToolTip.Window = this;
		UpdateSeasonalSnowFlakeEffect();

		CurrentAppWindow = this.AppWindow;
		CurrentAppWindow.Changed += MainWindow_AppWindowChanged;
		ExtendsContentIntoTitleBar = true;
		modernSystemMenu = new ModernSystemMenu(this, TitlebarMenuFlyout);
		overlappedPresenter = ((OverlappedPresenter)AppWindow.Presenter);

		Activated += MainWindow_Activated;

		//WARNING Don't remove this; causes thread issue for some unknown reason
		var _ = new System.Windows.Forms.ContextMenuStrip();

		AddTrayIcon();
		SetMinimizeBehaviour(bool.Parse(Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.MinimizeToTray)]?.ToString() ?? "true"));
		InitializeTaskbarOverlay();
		SleepTimerService.Instance.ExitRequested += OnSleepTimerExitRequested;
	}

	private void OnSleepTimerExitRequested(object? sender, EventArgs e)
	{
		DispatcherQueue.TryEnqueue(ExitApp);
	}

	private static void InitializeTaskbarOverlay()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;

		TaskbarOverlayManager.Initialize();
		TaskbarOverlayManager.SetSide((localSettings.Values[nameof(LocalSave.TaskBarOverlaySide)]?.ToString() ?? "RightTBOL") == "RightTBOL" ? OverlaySide.Right : OverlaySide.Left);
		TaskbarOverlayManager.SetVisible(bool.Parse(localSettings.Values[nameof(LocalSave.TaskBarOverlayStatus)]?.ToString() ?? "true"));
	}

	private static readonly Guid TrayIconGuid = new("c7e1dd1e-c1c2-47b9-953e-c05be08c6d7a");

	public void AddTrayIcon()
	{
		App.TrayIcon ??= new TrayIcon(TrayIconGuid, TrayIconService.GetInitialIconPath(), "Tunetastic");
		App.TrayIcon.ContextMenu += OnTrayIconContextMenu;
		App.TrayIcon.IsRegisteredChanged += OnTrayIconIsRegisteredChanged;
		App.TrayIcon.IsVisible = true;
		TrayIconService.Initialize();
	}

	public void RemoveTrayIcon()
	{
		TrayIconService.Shutdown();
		if (App.TrayIcon is not null)
		{
			App.TrayIcon.ContextMenu -= OnTrayIconContextMenu;
			App.TrayIcon.IsRegisteredChanged -= OnTrayIconIsRegisteredChanged;
			App.TrayIcon.IsVisible = false;
			App.TrayIcon.Dispose();
			App.TrayIcon = null;
		}
	}

	private void OnTrayIconIsRegisteredChanged(TrayIcon sender, EventArgs args)
	{
		if (sender.IsVisible && !sender.IsRegistered && !this.Visible)
		{
			DispatcherQueue.TryEnqueue(RestoreFromTrayOrTaskbar);
		}
	}

	private void OnTrayIconContextMenu(TrayIcon sender, TrayIconEventArgs args)
	{
		var systemTheme = TrayIconService.IsTaskbarThemeDark() ? ElementTheme.Dark : ElementTheme.Light;
		var presenterStyle = new Style(typeof(MenuFlyoutPresenter));
		if (Application.Current.Resources.TryGetValue("DefaultMenuFlyoutPresenterStyle", out var defaultStyle) && defaultStyle is Style baseStyle)
		{
			presenterStyle.BasedOn = baseStyle;
		}
		else if (Application.Current.Resources.TryGetValue(typeof(MenuFlyoutPresenter), out var typedStyle) && typedStyle is Style baseTypedStyle)
		{
			presenterStyle.BasedOn = baseTypedStyle;
		}
		presenterStyle.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, systemTheme));

		var flyout = new MenuFlyout
		{
			MenuFlyoutPresenterStyle = presenterStyle
		};
		flyout.Items.Add(new MenuFlyoutItem() { Text = "Tunetastic", IsEnabled = false });
		flyout.Items.Add(new MenuFlyoutSeparator());
		flyout.Items.Add(new MenuFlyoutItem() { Text = "Open" });
		flyout.Items.Add(new MenuFlyoutItem() { Text = "Exit" });

		((MenuFlyoutItem)flyout.Items[2]).Click += (s, e) => RestoreFromTrayOrTaskbar();
		((MenuFlyoutItem)flyout.Items[3]).Click += (s, e) => ExitApp();

		args.Flyout = flyout;
	}

	/// <summary>
	/// Configures the behavior of the application when it is minimized, determining whether the application minimizes to the system tray or behaves normally.
	/// </summary>
	/// <param name="minimizeToTray">A boolean value indicating whether the application should minimize to the system tray. If set to true, the application minimizes to the tray; otherwise, it minimizes normally.</param>
	private void SetMinimizeBehaviour(bool minimizeToTray)
	{
		Closed -= MainWindowClose;
		Closed -= MinimizeToTray;

		if (minimizeToTray)
			Closed += MinimizeToTray;
		else
			Closed += MainWindowClose;
	}

	/// <summary>
	/// Sets the minimize behavior for the application, determining whether it minimizes to the system tray or behaves normally, using a static context.
	/// </summary>
	/// <param name="minimizeToTray">A boolean value indicating whether the application should minimize to the system tray. If true, the application minimizes to the tray; otherwise, it minimizes normally.</param>
	public static void SetMinimizeBehaviourStatic(bool minimizeToTray)
	{
		_instance?.SetMinimizeBehaviour(minimizeToTray);
	}

	/// <summary>
	/// Handles the close event for the main application window.
	/// </summary>
	/// <param name="sender">The source of the close event, typically the main window instance.</param>
	/// <param name="args">Event data that provides information about the window close event.</param>
	private async void MainWindowClose(object sender, WindowEventArgs args)
	{
		args.Handled = true;
		ExitApp();
	}

	/// <summary>
	/// Minimizes the main application window to the system tray.
	/// </summary>
	/// <param name="sender">The source of the close event, typically the main window instance.</param>
	/// <param name="args">Event data that provides information about the window close event.</param>
	/// <remarks>
	/// When this method is invoked, the main application window is hidden from view and a notification is displayed
	/// to inform the user that the application has been minimized to the system tray. The application remains active
	/// and accessible through the system tray icon.
	/// </remarks>
	private void MinimizeToTray(object sender, WindowEventArgs args)
	{
		args.Handled = true;
		MinimizeToTray();
	}

	private void MenuMinimizeToTray_Click(object sender, RoutedEventArgs e)
	{
		MinimizeToTray();
	}

	private void MenuClose_Click(object sender, RoutedEventArgs e)
	{
		TitlebarMenuFlyout.Hide();
		DispatcherQueue.TryEnqueue(ExitApp);
	}

	private GrowlHandle? _trayMinimizedNotificationHandle;

	/// <summary>
	/// Hides the main application window to the system tray and displays a notification.
	/// </summary>
	public async void MinimizeToTray()
	{
		if (App.TrayIcon is { IsRegistered: false } trayIcon)
		{
			trayIcon.IsVisible = true;
			if (!trayIcon.IsRegistered)
			{
				overlappedPresenter?.Minimize();
				UpdateSnowFlakePauseState();
				_ = GlobalNotification.WarningAsync(
					"System tray icon is unavailable. Minimized to taskbar instead.",
					subTitle: "System Tray",
					duration: TimeSpan.FromSeconds(8),
					key: "tray-unavailable",
					invoked: RestoreFromTrayOrTaskbar,
					closeOnInvoke: true);
				return;
			}
		}

		this.Hide();
		UpdateSnowFlakePauseState();
		var handle = await GlobalNotification.InfoAsync(
			"Minimized to system tray.",
			subTitle: "System Tray",
			duration: TimeSpan.FromSeconds(10),
			key: "tray-minimized",
			actions:
			[
				new NotificationAction("Open", RestoreFromTrayOrTaskbar, IsAccent: true),
				new NotificationAction("Exit App", ExitApp)
			],
			invoked: RestoreFromTrayOrTaskbar,
			closeOnInvoke: true);

		if (this.Visible)
		{
			handle?.Close();
			_trayMinimizedNotificationHandle = null;
		}
		else
		{
			_trayMinimizedNotificationHandle = handle;
		}
	}

	/// <summary>
	/// Restores the main application window from the system tray and brings it to the foreground.
	/// </summary>
	/// <remarks>
	/// This method ensures that the application window is made visible and activated when it's restored from the system tray. It is typically invoked through the system tray context menu to allow the user to reopen the main window after minimizing it to the tray.
	/// </remarks>
	public void RestoreFromTrayOrTaskbar()
	{
		_trayMinimizedNotificationHandle?.Close();
		_trayMinimizedNotificationHandle = null;
		this.Show();
		UpdateSnowFlakePauseState();
		this.Activate();
		this.BringToFront();
	}

	/// <summary>
	/// Exits the Tunetastic application entirely, removing the system tray icon and closing the main window.
	/// </summary>
	/// <remarks>
	/// This method is invoked to terminate the application. It detaches the handler for the window close event, makes the system tray icon invisible, and closes the main application window. After calling this method, the application process will end.
	/// </remarks>
	public async void ExitApp()
	{
		_isExiting = true;
		this.Closed -= MainWindowClose;
		this.Closed -= MinimizeToTray;
		this.Activated -= MainWindow_Activated;
		try
		{
			CurrentAppWindow.Changed -= MainWindow_AppWindowChanged;
		}
		catch (COMException)
		{
			// Window handle may already be closed.
		}
		DisposeSnowFlakeOverlay();
		SleepTimerService.Instance.ExitRequested -= OnSleepTimerExitRequested;
		RemoveTrayIcon();
		await Task.Delay(100);

		await LibraryWatcherService.StopWatching();

		bool hadPendingTagWrites = await MusicPlayer.Instance.SaveOnExitActionsAsync();
		await AutoBackupService.RunOnExitIfEnabledAsync();

		if (hadPendingTagWrites)
			await Task.Delay(500);

		GlobalNotification.Shutdown();

		App.Current.AudioService.Dispose();
		TaskbarOverlayManager.Shutdown();
		await Task.WhenAny(ContextMenuManager.SetQueueMenuEnabledAsync(false), Task.Delay(500));
		this.Close();

		// NOTE: Hard-terminate to avoid a random shutdown crash
		Environment.Exit(0);
	}

	public void WindowResizePermission(bool permission)
	{
		overlappedPresenter?.IsMaximizable = permission;
		overlappedPresenter?.IsMinimizable = permission;
		overlappedPresenter?.IsResizable = permission;
	}

	private bool centered;

	/// <summary>
	/// Handles the event triggered when the main window is activated.
	/// </summary>
	/// <param name="sender">The source of the event, typically the main window instance.</param>
	/// <param name="args">Event data that provides information about the window activation state.</param>
	/// <remarks>
	/// Ensures that the main window is centered on the screen and its minimum size is set when the window is activated for the first time.
	/// </remarks>
	private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
	{
		if (_isExiting)
			return;

		if (this.centered is false)
		{
			SetWindowMinimumSizeAndToCenter(this);
			centered = true;
		}

		UpdateSeasonalSnowFlakeEffect();
		UpdateSnowFlakePauseState();
	}

	private static bool IsSnowSeason()
	{
		var today = DateTime.Today;
		return (today.Month == 12 && today.Day >= 25) || (today.Month == 1 && today.Day <= 15);
	}

	private void MainWindow_AppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
	{
		if (_isExiting)
			return;

		if (args.DidPresenterChange || args.DidVisibilityChange)
			UpdateSnowFlakePauseState();
	}

	private void UpdateSnowFlakePauseState()
	{
		if (_isExiting || _snowFlakeOverlay is null)
			return;

		try
		{
			bool isMinimized = overlappedPresenter?.State == OverlappedPresenterState.Minimized;
			_snowFlakeOverlay.IsPaused = isMinimized || !Visible;
		}
		catch (COMException)
		{
			// Window is already closing or closed.
			_snowFlakeOverlay.IsPaused = true;
		}
	}

	private void UpdateSeasonalSnowFlakeEffect()
	{
		if (IsSnowSeason())
		{
			if (_snowFlakeOverlay is not null)
				return;

			_snowFlakeOverlay = new SnowFlakeOverlay();

			int insertIndex = RootGrid.Children.IndexOf(CaptionToolTip);
			if (insertIndex >= 0)
				RootGrid.Children.Insert(insertIndex, _snowFlakeOverlay);
			else
				RootGrid.Children.Add(_snowFlakeOverlay);

			UpdateSnowFlakePauseState();
		}
		else
		{
			DisposeSnowFlakeOverlay();
		}
	}

	private void DisposeSnowFlakeOverlay()
	{
		if (_snowFlakeOverlay is null)
			return;

		RootGrid.Children.Remove(_snowFlakeOverlay);
		_snowFlakeOverlay.Dispose();
		_snowFlakeOverlay = null;
	}

	/// <summary>
	/// Retrieves the DPI (Dots Per Inch) value for a specific window handle.
	/// </summary>
	/// <param name="hwnd">The handle to the window for which the DPI is being retrieved.</param>
	/// <returns>The DPI value for the given window handle.</returns>
	[DllImport("User32.dll")]
	public static extern int GetDpiForWindow(IntPtr hwnd);


	/// <summary>
	/// Sets the minimum size of the specified window and centers it on the screen.
	/// </summary>
	/// <param name="window">The window instance to adjust and center.</param>
	/// <remarks>
	/// This method calculates the appropriate minimum size for the given window based on the display area
	/// and ensures that the window is positioned at the center of the screen. It takes into account
	/// factors such as the DPI scaling and the screen's working area dimensions to determine
	/// the optimal positioning and size constraints.
	/// </remarks>
	private void SetWindowMinimumSizeAndToCenter(Window window)
	{
		WindowId windowId = Win32Interop.GetWindowIdFromWindow(App.Hwnd);

		if (AppWindow.GetFromWindowId(windowId) is AppWindow appWindow &&
			DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Nearest) is DisplayArea displayArea)
		{
			int dpi = GetDpiForWindow(App.Hwnd);
			double zoomFactor = dpi / 96.0;

			double screenWidth = displayArea.WorkArea.Width;
			double screenHeight = displayArea.WorkArea.Height;

			var minWidth = GetMinimumWidth(zoomFactor, screenWidth);
			var minHeight = GetMinimumHeight(zoomFactor, screenHeight);

			overlappedPresenter.PreferredMinimumWidth = minWidth > (int)screenWidth ? (int)screenWidth : minWidth;
			overlappedPresenter.PreferredMinimumHeight = minHeight > (int)screenHeight ? (int)screenHeight : minHeight;

			PointInt32 CenteredPosition = appWindow.Position;
			CenteredPosition.X = (displayArea.WorkArea.Width - appWindow.Size.Width) / 2;
			CenteredPosition.Y = (displayArea.WorkArea.Height - appWindow.Size.Height) / 2;
			appWindow.Move(CenteredPosition);
		}
	}

	#region App Window Size Calculation

	/// <summary>
	/// Calculates the minimum window height based on the given zoom factor and screen height.
	/// </summary>
	/// <param name="zoomFactor">The scaling factor, typically determined by DPI settings or display settings.</param>
	/// <param name="screenHeight">The height of the screen's work area in pixels.</param>
	/// <returns>The calculated minimum window height in pixels.</returns>
	private static int GetMinimumHeight(double zoomFactor, double screenHeight)
	{
		double baseFactor;

		switch (screenHeight)
		{
			// Piecewise linear interpolation for base factor at 100% zoom:
			case <= 1440:
				// Between 768px and 1440px:
				// At 768    => factor = 0.9,
				// At 1440   => factor = 0.6.
				baseFactor = 0.9 - 0.3 * ((screenHeight - 768) / (1440 - 768));
				break;
			case <= 2400:
				// Between 1440px and 2400px:
				// At 1440   => factor = 0.6,
				// At 2400   => factor = 0.35 (rough average between 0.3 and 0.4).
				baseFactor = 0.6 - 0.25 * ((screenHeight - 1440) / (2400 - 1440));
				break;
			default:
				// For screens taller than 2400px, you can default to the factor at 2400px.
				baseFactor = 0.35;
				break;
		}

		// Apply the zoom factor.
		double effectiveFactor = baseFactor * zoomFactor;

		// Clamp the effective factor to a maximum of 0.9.
		effectiveFactor = Math.Min(effectiveFactor, 0.9);

		int minHeight = (int)(screenHeight * effectiveFactor);
		return minHeight;
	}

	/// <summary>
	/// Calculates the minimum width for the window based on the provided zoom factor and screen width.
	/// </summary>
	/// <param name="zoomFactor">The scaling factor applied to the screen resolution (DPI scaling).</param>
	/// <param name="screenWidth">The width of the screen in pixels.</param>
	/// <returns>The calculated minimum width for the window in pixels.</returns>
	private static int GetMinimumWidth(double zoomFactor, double screenWidth)
	{
		double effectiveFactor;
		if (screenWidth > 1366)
		{
			// Define your resolution range and base factors:
			double minScreenWidth = 1366.0;
			double maxScreenWidth = 3840.0;

			double baseFactorAtMin = 0.6; // Desired factor at 1366 px and 100% zoom
			double baseFactorAtMax = 0.3; // Desired factor at 3840 px and 100% zoom

			// Calculate an interpolation (clamped between 0 and 1)
			double t = (screenWidth - minScreenWidth) / (maxScreenWidth - minScreenWidth);
			t = Math.Clamp(t, 0.0, 1.0);

			// Linear interpolation formula:
			// baseFactor = baseFactorAtMin + (baseFactorAtMax - baseFactorAtMin) * t
			double baseFactor = baseFactorAtMin + (baseFactorAtMax - baseFactorAtMin) * t;

			// Now adjust for zoom.
			// This calculation keeps baseFactor unchanged at 100% zoom,
			// and scales it up when zoomFactor > 1.
			effectiveFactor = (zoomFactor > 1.0 ? baseFactor * zoomFactor : baseFactor);
		}
		else
			effectiveFactor = 0.9;

		int minWidth = (int)(screenWidth * effectiveFactor);
		return minWidth;
	}
	#endregion
}
