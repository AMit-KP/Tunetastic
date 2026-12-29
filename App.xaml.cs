using System.Collections.Concurrent;
using System.IO.Pipes;
using Tunetastic.Common.Services.SettingsBackup;
using WinUIEx;

namespace Tunetastic;

public partial class App : Application
{
	/// <summary>
	/// Gets the current application instance.
	/// </summary>
	public new static App Current => (App)Application.Current;

	/// <summary>
	/// Gets or sets the main window of the application.
	/// </summary>
	public static Window MainWindow = null!;

	/// <summary>
	/// Gets the window handle (HWND) of the main window.
	/// </summary>
	public static IntPtr Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(MainWindow);

	/// <summary>
	/// Gets the service provider for dependency injection.
	/// </summary>
	public IServiceProvider Services { get; }

	/// <summary>
	/// Gets the JSON navigation service for page navigation.
	/// </summary>
	public IJsonNavigationService NavService => GetService<IJsonNavigationService>();

	/// <summary>
	/// Gets the theme service for UI theming.
	/// </summary>
	public IThemeService ThemeService => GetService<IThemeService>();

	/// <summary>
	/// Gets the rainbow frame service for visual effects.
	/// </summary>
	public IRainbowFrame RainbowFrame => GetService<IRainbowFrame>();

	/// <summary>
	/// Gets or sets the system tray icon for the application.
	/// </summary>
	public static SystemTrayIcon? TrayIcon { get; set; }

	/// <summary>
	/// Gets or sets a pending external activation (from File Explorer context menu) on cold start.
	/// </summary>
	private static readonly ConcurrentQueue<(string Action, string[] Paths)> _pendingExternalActivations = new();
	private static int _instanceListenerStarted;

	public static void EnqueueExternalActivation(string action, string[] paths)
		=> _pendingExternalActivations.Enqueue((action, paths));

	public static bool TryDequeueExternalActivation(out (string Action, string[] Paths) activation)
		=> _pendingExternalActivations.TryDequeue(out activation);

	/// <summary>
	/// Gets or sets selected paths when launched solely to show the cursor playlist picker.
	/// </summary>
	public static string[]? PendingPlaylistPickerPaths { get; set; }

	/// <summary>
	/// Gets the audio service for media playback control.
	/// </summary>
	public AudioService AudioService { get; private set; } = null!;

	/// <summary>
	/// Retrieves a service of type <typeparamref name="T"/> from the application's service container.
	/// </summary>
	/// <typeparam name="T">The type of service to retrieve.</typeparam>
	/// <returns>An instance of the requested service type.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when the requested service type <typeparamref name="T"/> is not registered in the service container.
	/// </exception>
	public static T GetService<T>() where T : class
	{
		if ((App.Current as App)!.Services.GetService(typeof(T)) is not T service)
		{
			throw new ArgumentException($"{typeof(T)} needs to be registered in ConfigureServices within App.xaml.cs.");
		}

		return service;
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="App"/> class.
	/// Sets up dependency injection services and initializes profiling.
	/// </summary>
	public App()
	{
		Services = ConfigureServices();
		this.InitializeComponent();

		// Enables Multicore JIT with the specified profile
		System.Runtime.ProfileOptimization.SetProfileRoot(Constants.RootDirectoryPath);
		System.Runtime.ProfileOptimization.StartProfile("Startup.Profile");
	}

	/// <summary>
	/// Configures the dependency injection services for the application.
	/// </summary>
	/// <returns>The configured service provider.</returns>
	private static IServiceProvider ConfigureServices()
	{
		var services = new ServiceCollection();
		services.AddSingleton<IThemeService, ThemeService>();
		services.AddSingleton<IJsonNavigationService, JsonNavigationService>();

		services.AddSingleton<ContextMenuService>();
		services.AddTransient<SettingViewModel>();
		services.AddSingleton<MusicControlViewModel>();
		services.AddSingleton<IRainbowFrame, RainbowFrame>();

		return services.BuildServiceProvider();
	}

	/// <summary>
	/// Handles the application's launch process by setting up the main window, initializing services, applying user-defined theme and backdrop settings,
	/// starting necessary background tasks, and navigating to the initial page.
	/// </summary>
	/// <param name="args">Contains event data related to the application's launch event.</param>
	protected override async void OnLaunched(LaunchActivatedEventArgs args)
	{
		if (PendingPlaylistPickerPaths is { Length: > 0 } pickPaths)
		{
			PendingPlaylistPickerPaths = null;
			await PlaylistPickerPopup.ShowAsync(pickPaths);
			return;
		}

		AudioService = new AudioService();

		var mainWindow = new MainWindow();
		MainWindow = mainWindow;
		GlobalNotification.Initialize(MainWindow.DispatcherQueue);
		MainWindow.Title = MainWindow.AppWindow.Title = ProcessInfoHelper.ProductName;
		MainWindow.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png"));

		var rootFrame = mainWindow.RootFrame;

		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;

		ThemeService.Initialize(MainWindow);
		await ThemeService.SetElementThemeAsync(Enum.Parse<ElementTheme>(localSettings.Values[nameof(LocalSave.Theme)]?.ToString() ?? "Default"));
		var backdrop = localSettings.Values[nameof(LocalSave.Backdrop)]?.ToString() ?? "Acrylic";
		await ThemeService.SetBackdropTypeAsync(Enum.Parse<BackdropType>(backdrop));

		rootFrame.Navigate(typeof(Views.SplashScreen));

		MainWindow.Activate();

		if (backdrop == "Mica" && bool.Parse(localSettings.Values[nameof(LocalSave.BackdropTintColorStatus)]?.ToString() ?? "false"))
		{
			var color = Windows.UI.Color.FromArgb(a: byte.Parse(localSettings.Values[nameof(LocalSave.BackdropTintColorA)]?.ToString() ?? "0"),
												  r: byte.Parse(localSettings.Values[nameof(LocalSave.BackdropTintColorR)]?.ToString() ?? "0"),
												  g: byte.Parse(localSettings.Values[nameof(LocalSave.BackdropTintColorG)]?.ToString() ?? "0"),
												  b: byte.Parse(localSettings.Values[nameof(LocalSave.BackdropTintColorB)]?.ToString() ?? "0"));

			App.Current.ThemeService.GetMicaSystemBackdrop()?.TintColor = color;
		}

		bool scanAtStartup = bool.Parse(localSettings.Values[nameof(LocalSave.ScanAtStartup)]?.ToString() ?? "false");
		bool autoSync = bool.Parse(localSettings.Values[nameof(LocalSave.AutoScanEnabled)]?.ToString() ?? "false");
		await DatabaseHelper.Instance.InitializeDatabase();
		AutoBackupService.Initialize();

		// One-time full scan after updating to a targeted version (see PostUpdateScanService).
		bool postUpdateScanRan = await PostUpdateScanService.RunIfEligible();

		if (!postUpdateScanRan)
		{
			if (scanAtStartup)
				await new LibraryScanner().UpdateMetaData();
			else
				await Task.Delay(500);
		}

		if (autoSync)
			await AutoScanService.ResumeIfEnabled();

		rootFrame.Navigate(typeof(MainPage));

		if (DatabaseHelper.Instance.NeedsLyricsFlagsBackfill)
		{
			_ = Task.Run(async () =>
			{
				try
				{
					int changed = await DatabaseHelper.Instance.BackfillLyricsFlagsAsync();
					if (changed > 0)
						MainPage._instance?.RefreshVisibleLibraryPage();
				}
				catch (Exception)
				{
					// Non-fatal; will retry on next startup if embedded rows remain uncomputed
				}
			});
		}

		RainbowFrame.Initialize(App.MainWindow);

		InitializeApp();

		if (bool.Parse(localSettings.Values[nameof(LocalSave.RainbowFrameStatus)]?.ToString() ?? "false") && !bool.Parse(localSettings.Values[nameof(LocalSave.RainbowOnlyDuringPlayback)]?.ToString() ?? "false"))
		{
			RainbowFrame.StartRainbowFrame();
			RainbowFrame.UpdateEffectSpeed(51 - int.Parse(localSettings.Values[nameof(LocalSave.RainbowFrameSpeed)]?.ToString() ?? "31"));
		}
	}

	/// <summary>
	/// Initiates a listener for external instances of the application communicating through
	/// a named pipe. Started before lengthy initialization so incoming activations are buffered
	/// until <see cref="Views.MainPage"/> is ready.
	/// </summary>
	internal static void StartInstanceListener()
	{
		if (Interlocked.CompareExchange(ref _instanceListenerStarted, 1, 0) != 0)
			return;

		_ = Task.Run(async () =>
		{
			int consecutiveFailures = 0;

			while (true)
			{
				try
				{
					using var server = new NamedPipeServerStream("Tunetastic.InstancePing", PipeDirection.In);
					await server.WaitForConnectionAsync().ConfigureAwait(false);
					consecutiveFailures = 0;

					using var reader = new StreamReader(server);
					var message = await reader.ReadLineAsync().ConfigureAwait(false);

					if (!string.IsNullOrWhiteSpace(message))
					{
						if (string.Equals(message, PlaylistPickerPopup.RefreshPlaylistsAction, StringComparison.Ordinal) ||
							message.StartsWith($"{PlaylistPickerPopup.RefreshPlaylistsAction}|", StringComparison.Ordinal))
						{
							string payload = message.Length > PlaylistPickerPopup.RefreshPlaylistsAction.Length
								? message[(PlaylistPickerPopup.RefreshPlaylistsAction.Length + 1)..]
								: string.Empty;

							MainWindow?.DispatcherQueue.TryEnqueue(() =>
							{
								Views.MainPage._instance?.AddPlayLists();
								if (PlaylistPickerPopup.TryDecodeRefreshPlaylistsPayload(payload, out var refresh) &&
									refresh is { AddedCount: > 0 })
								{
									Views.MainPage._instance?.RefreshVisiblePageAfterPlaylistImport(refresh.PlaylistName, refresh.HasExternal);

									if (refresh.HasExternal)
									{
										Views.MainPage.ShowExternalPlaylistAddedWarning(
											$"Added {refresh.AddedCount} external track(s) to \"{refresh.PlaylistName}\" and library views. They live outside your configured libraries and will be removed on the next full scan unless their folder is added.",
											refresh.ExternalFolders ?? []);
									}
								}
							});
							continue;
						}

						var parts = message.Split('|', StringSplitOptions.RemoveEmptyEntries);
						string action = parts.Length > 0 ? parts[0] : "PING";
						string[] paths = parts.Length > 1 ? parts.Skip(1).ToArray() : [];

						var window = MainWindow;
						if (window is null)
						{
							if (action != "PING" && action != "OPEN")
								EnqueueExternalActivation(action, paths);
							continue;
						}

						window.DispatcherQueue.TryEnqueue(() =>
						{
							window.Restore();
							if (action != "PING" && action != "OPEN")
							{
								EnqueueExternalActivation(action, paths);
								_ = Views.MainPage._instance?.DrainExternalActivationsAsync();
							}
						});
					}
				}
				catch
				{
					consecutiveFailures = Math.Min(consecutiveFailures + 1, 4);
					int delayMs = Math.Min(250 * (1 << (consecutiveFailures - 1)), 2000);
					await Task.Delay(delayMs).ConfigureAwait(false);
				}
			}
		});
	}

	/// <summary>
	/// Configures and initializes application-specific settings and services,
	/// such as context menu customization, enabling additional functionalities
	/// for better user experience.
	/// </summary>
	private async void InitializeApp()
	{
		await ContextMenuManager.InitializeAsync();
		_ = Task.Run(CoverArtHelper.CleanOrphanedThumbnailFolders);
	}
}