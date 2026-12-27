using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Win32;
using Windows.Graphics;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace Tunetastic.Common.Cli;

/// <summary>
/// Displays a native WinUI 3 <see cref="MenuFlyout"/> at the mouse cursor to add Explorer-selected
/// audio files or folders to an existing playlist without launching <c>MainWindow</c>.
/// </summary>
public static class PlaylistPickerPopup
{
	private const int GwlExStyle = -20;
	private const int WsExToolWindow = 0x00000080;
	private const int WsExLayered = 0x00080000;
	private const uint LwaAlpha = 0x00000002;

	[StructLayout(LayoutKind.Sequential)]
	private struct NativePoint
	{
		public int X;
		public int Y;
	}

	[DllImport("user32.dll")]
	private static extern bool GetCursorPos(out NativePoint lpPoint);

	[DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
	private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

	[DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
	private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

	[DllImport("user32.dll")]
	private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

	[DllImport("user32.dll")]
	private static extern uint GetDpiForWindow(IntPtr hWnd);

	[DllImport("user32.dll")]
	private static extern bool SetForegroundWindow(IntPtr hWnd);

	public static (int X, int Y)? InitialCursorPos { get; set; }

	/// <summary>
	/// Captures the current cursor coordinates immediately at process startup.
	/// </summary>
	public static void CaptureCursorPos()
	{
		if (GetCursorPos(out var pt))
			InitialCursorPos = (pt.X, pt.Y);
	}

	/// <summary>
	/// Shows a native WinUI 3 <see cref="MenuFlyout"/> at the cursor, imports selected tracks into
	/// the chosen playlist via <see cref="CliPlaylistAdd"/>, notifies a running instance if open, and exits.
	/// </summary>
	public static async Task ShowAsync(string[] paths)
	{
		if (paths.Length == 0)
		{
			Environment.Exit(0);
			return;
		}

		// Capture UI DispatcherQueue before any await, because SQLite awaits resume on a ThreadPool thread.
		var uiQueue = DispatcherQueue.GetForCurrentThread();
		if (uiQueue is null)
		{
			Environment.Exit(0);
			return;
		}

		// Keep the dispatcher alive after hostWindow closes so CliPlaylistAdd.AddAsync and pipe notification finish.
		Application.Current.DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;

		List<string> playlists;
		try
		{
			playlists = await Task.Run(async () =>
			{
				await DatabaseHelper.Instance.InitializeDatabase();
				return await DatabaseHelper.Instance.GetAllPlaylistNames();
			});
		}
		catch
		{
			Environment.Exit(0);
			return;
		}

		string? selectedPlaylist = await ShowPopupOnUiThreadAsync(uiQueue, playlists);

		if (!string.IsNullOrWhiteSpace(selectedPlaylist))
		{
			try
			{
				await Task.Run(async () =>
				{
					var report = await CliPlaylistAdd.AddAsync(
						selectedPlaylist,
						paths,
						new CliPlaylistAddOptions { AddExternal = true, CreateIfMissing = true });

					var externalTracks = report.Tracks.Where(t =>
						t.Status == TrackStatus.Added &&
						t.Warnings.Any(w => w.Contains("outside your configured libraries", StringComparison.OrdinalIgnoreCase)))
						.ToList();

					var externalFolders = externalTracks
						.Select(t => Path.GetDirectoryName(t.Path))
						.Where(d => !string.IsNullOrWhiteSpace(d))
						.Distinct(StringComparer.OrdinalIgnoreCase)
						.ToArray();

					NotifyRunningInstanceRefreshPlaylists(selectedPlaylist, report.AddedCount, externalTracks.Count > 0, externalFolders!);
				});
			}
			catch
			{
				// Non-fatal in headless shell invocation.
			}
		}

		Environment.Exit(0);
	}

	private static Task<string?> ShowPopupOnUiThreadAsync(DispatcherQueue uiQueue, List<string> playlists)
	{
		var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

		uiQueue.TryEnqueue(() =>
		{
			try
			{
				int cursorX;
				int cursorY;
				if (InitialCursorPos is { } initial)
				{
					cursorX = initial.X;
					cursorY = initial.Y;
				}
				else
				{
					GetCursorPos(out var liveCursor);
					cursorX = liveCursor.X;
					cursorY = liveCursor.Y;
				}

				bool isLight = IsWindowsLightTheme();

				var rootGrid = new Grid
				{
					HorizontalAlignment = HorizontalAlignment.Stretch,
					VerticalAlignment = VerticalAlignment.Stretch,
					RequestedTheme = isLight ? ElementTheme.Light : ElementTheme.Dark
				};

				var hostWindow = new Window
				{
					Content = rootGrid
				};

				var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(hostWindow);
				var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
				var appWindow = AppWindow.GetFromWindowId(windowId);

				appWindow.IsShownInSwitchers = false;
				if (appWindow.Presenter is OverlappedPresenter presenter)
				{
					presenter.SetBorderAndTitleBar(false, false);
					presenter.IsResizable = false;
					presenter.IsMaximizable = false;
					presenter.IsMinimizable = false;
					presenter.IsAlwaysOnTop = true;
				}

				var exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
				SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle | WsExToolWindow | WsExLayered));
				SetLayeredWindowAttributes(hwnd, 0, 1, LwaAlpha);

				var displayArea = DisplayArea.GetFromPoint(new PointInt32(cursorX, cursorY), DisplayAreaFallback.Nearest);
				var work = displayArea.WorkArea;
				appWindow.MoveAndResize(new RectInt32(work.X, work.Y, work.Width, work.Height));

				string? selectedPlaylist = null;
				bool completed = false;

				void ClosePopup()
				{
					if (completed)
						return;
					completed = true;
					try { hostWindow.Close(); } catch { }
					tcs.TrySetResult(selectedPlaylist);
				}

				var flyout = new MenuFlyout
				{
					Placement = FlyoutPlacementMode.Bottom,
					ShouldConstrainToRootBounds = true
				};

				flyout.Items.Add(new MenuFlyoutItem
				{
					Text = "Add to Playlist",
					IsEnabled = false
				});
				flyout.Items.Add(new MenuFlyoutSeparator());

				if (playlists.Count == 0)
				{
					flyout.Items.Add(new MenuFlyoutItem
					{
						Text = "No playlists found",
						IsEnabled = false
					});
				}
				else
				{
					foreach (var playlist in playlists)
					{
						var item = new MenuFlyoutItem { Text = playlist };
						item.Click += (_, _) =>
						{
							selectedPlaylist = playlist;
							ClosePopup();
						};
						flyout.Items.Add(item);
					}
				}

				flyout.Closed += (_, _) => ClosePopup();

				rootGrid.Loaded += async (_, _) =>
				{
					await Task.Delay(30);
					uiQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
					{
						double scale = Math.Max(1.0, GetDpiForWindow(hwnd) / 96.0);
						double centerX = (work.Width / 2.0) / scale;
						double estimatedMenuHalfHeight = Math.Min(playlists.Count + 2, 10) * 18.0;
						double centerY = Math.Max(40.0, ((work.Height / 2.0) / scale) - estimatedMenuHalfHeight);

						SetForegroundWindow(hwnd);
						flyout.ShowAt(rootGrid, new FlyoutShowOptions
						{
							Position = new Windows.Foundation.Point(centerX, centerY),
							Placement = FlyoutPlacementMode.Bottom
						});
					});
				};

				hostWindow.Activate();
				SetForegroundWindow(hwnd);
			}
			catch
			{
				tcs.TrySetResult(null);
			}
		});

		return tcs.Task;
	}

	internal const string RefreshPlaylistsAction = "REFRESH_PLAYLISTS";

	internal sealed record RefreshPlaylistsMessage(
		string PlaylistName,
		int AddedCount,
		bool HasExternal,
		string[] ExternalFolders);

	internal static string EncodeRefreshPlaylistsMessage(
		string playlistName,
		int addedCount,
		bool hasExternal,
		string[] externalFolders)
	{
		var payload = new RefreshPlaylistsMessage(playlistName, addedCount, hasExternal, externalFolders);
		return $"{RefreshPlaylistsAction}|{JsonSerializer.Serialize(payload)}";
	}

	internal static bool TryDecodeRefreshPlaylistsPayload(string payload, out RefreshPlaylistsMessage? result)
	{
		try
		{
			result = JsonSerializer.Deserialize<RefreshPlaylistsMessage>(payload);
			return result is not null;
		}
		catch
		{
			result = null;
			return false;
		}
	}

	private static void NotifyRunningInstanceRefreshPlaylists(string playlistName, int addedCount, bool hasExternal, string[] externalFolders)
	{
		// Skip retrying when no running main instance owns the mutex so headless exit stays instant.
		try
		{
			if (!Mutex.TryOpenExisting("Tunetastic.Mutex", out var existingMutex))
				return;

			existingMutex.Dispose();
		}
		catch
		{
			// Fall through to bounded connection attempts if mutex inspection is unavailable.
		}

		string message = EncodeRefreshPlaylistsMessage(playlistName, addedCount, hasExternal, externalFolders);

		for (int attempt = 0; attempt < 12; attempt++)
		{
			try
			{
				using var client = new NamedPipeClientStream(".", "Tunetastic.InstancePing", PipeDirection.Out);
				client.Connect(200);
				using var writer = new StreamWriter(client) { AutoFlush = true };
				writer.WriteLine(message);
				return;
			}
			catch
			{
				if (attempt < 11)
					Thread.Sleep(50);
			}
		}
	}

	private static bool IsWindowsLightTheme()
	{
		try
		{
			using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
			return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
		}
		catch
		{
			return false;
		}
	}
}
