using System.IO.Pipes;
using Microsoft.Win32;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace Tunetastic.Common.Cli;

/// <summary>
/// Displays a lightweight, theme-aware cursor popup menu to add Explorer-selected audio files
/// or folders to an existing playlist headlessly without launching the main Tunetastic GUI.
/// </summary>
public static class PlaylistPickerPopup
{
	/// <summary>
	/// Shows the playlist picker at the current cursor position, adds the selected inputs via
	/// <see cref="CliPlaylistAdd"/>, notifies a running Tunetastic instance if present, and returns.
	/// </summary>
	public static void Run(string[] paths)
	{
		if (paths.Length == 0)
			return;

		List<string> playlists;
		try
		{
			DatabaseHelper.Instance.InitializeDatabase().GetAwaiter().GetResult();
			playlists = DatabaseHelper.Instance.GetAllPlaylistNames().GetAwaiter().GetResult();
		}
		catch
		{
			return;
		}

		WinForms.Application.EnableVisualStyles();
		WinForms.Application.SetCompatibleTextRenderingDefault(false);

		bool isLight = IsWindowsLightTheme();
		string? selectedPlaylist = null;

		using var ownerForm = new WinForms.Form
		{
			ShowInTaskbar = false,
			FormBorderStyle = WinForms.FormBorderStyle.None,
			StartPosition = WinForms.FormStartPosition.Manual,
			Size = new Drawing.Size(1, 1),
			Location = WinForms.Cursor.Position,
			Opacity = 0,
			TopMost = true
		};

		using var menu = new WinForms.ContextMenuStrip
		{
			ShowImageMargin = false,
			DropShadowEnabled = true,
			Font = CreateMenuFont(),
			Renderer = new ModernMenuRenderer(isLight)
		};

		var header = new WinForms.ToolStripMenuItem("Add to Playlist")
		{
			Enabled = false
		};
		menu.Items.Add(header);
		menu.Items.Add(new WinForms.ToolStripSeparator());

		if (playlists.Count == 0)
		{
			menu.Items.Add(new WinForms.ToolStripMenuItem("(No playlists found)") { Enabled = false });
		}
		else
		{
			foreach (var playlist in playlists)
			{
				var item = new WinForms.ToolStripMenuItem(playlist)
				{
					Padding = new WinForms.Padding(8, 5, 16, 5)
				};
				item.Click += (_, _) =>
				{
					selectedPlaylist = playlist;
					ownerForm.Close();
				};
				menu.Items.Add(item);
			}
		}

		menu.Closed += (_, _) =>
		{
			if (!ownerForm.IsDisposed && ownerForm.Visible)
				ownerForm.BeginInvoke(ownerForm.Close);
		};

		ownerForm.Shown += (_, _) =>
		{
			ownerForm.Activate();
			menu.Show(WinForms.Cursor.Position);
		};

		WinForms.Application.Run(ownerForm);

		if (string.IsNullOrWhiteSpace(selectedPlaylist))
			return;

		try
		{
			var report = CliPlaylistAdd.AddAsync(
				selectedPlaylist,
				paths,
				new CliPlaylistAddOptions { AddExternal = true, CreateIfMissing = true })
				.GetAwaiter()
				.GetResult();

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
		}
		catch
		{
			// Non-fatal in headless shell invocation.
		}
	}

	private static void NotifyRunningInstanceRefreshPlaylists(string playlistName, int addedCount, bool hasExternal, string[] externalFolders)
	{
		try
		{
			using var client = new NamedPipeClientStream(".", "Tunetastic.InstancePing", PipeDirection.Out);
			client.Connect(150);
			using var writer = new StreamWriter(client) { AutoFlush = true };
			string foldersPayload = string.Join(';', externalFolders);
			writer.WriteLine($"REFRESH_PLAYLISTS|{playlistName}|{addedCount}|{(hasExternal ? "EXTERNAL" : "LOCAL")}|{foldersPayload}");
		}
		catch
		{
			// Main app is not running; nothing to refresh.
		}
	}

	private static Drawing.Font CreateMenuFont()
	{
		try
		{
			return new Drawing.Font("Segoe UI Variable Text", 9.5f, Drawing.FontStyle.Regular);
		}
		catch
		{
			return new Drawing.Font("Segoe UI", 9.5f, Drawing.FontStyle.Regular);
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

	private sealed class ModernMenuRenderer(bool isLight) : WinForms.ToolStripProfessionalRenderer(new ModernColorTable(isLight))
	{
		private readonly Drawing.Color _textColor = isLight ? Drawing.Color.FromArgb(26, 26, 26) : Drawing.Color.FromArgb(243, 243, 243);
		private readonly Drawing.Color _disabledColor = isLight ? Drawing.Color.FromArgb(120, 120, 120) : Drawing.Color.FromArgb(150, 150, 150);

		protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
		{
			e.TextColor = e.Item.Enabled ? _textColor : _disabledColor;
			base.OnRenderItemText(e);
		}
	}

	private sealed class ModernColorTable(bool isLight) : WinForms.ProfessionalColorTable
	{
		private readonly Drawing.Color _bg = isLight ? Drawing.Color.FromArgb(249, 249, 249) : Drawing.Color.FromArgb(44, 44, 44);
		private readonly Drawing.Color _hover = isLight ? Drawing.Color.FromArgb(234, 234, 234) : Drawing.Color.FromArgb(62, 62, 62);
		private readonly Drawing.Color _border = isLight ? Drawing.Color.FromArgb(215, 215, 215) : Drawing.Color.FromArgb(68, 68, 68);

		public override Drawing.Color ToolStripDropDownBackground => _bg;
		public override Drawing.Color MenuBorder => _border;
		public override Drawing.Color MenuItemBorder => Drawing.Color.Transparent;
		public override Drawing.Color MenuItemSelected => _hover;
		public override Drawing.Color SeparatorDark => _border;
		public override Drawing.Color SeparatorLight => _border;
	}
}

