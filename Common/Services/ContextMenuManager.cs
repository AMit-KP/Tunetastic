using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace Tunetastic.Common.Services;

/// <summary>
/// Manages Tunetastic's Windows 11 File Explorer context menu entries via <see cref="ContextMenuService"/>.
/// </summary>
public static class ContextMenuManager
{
	private const string SubmenuTitle = "Tunetastic";
	private const string QueueMenuTitle = "Add to Queue";

	/// <summary>
	/// Registers the Tunetastic File Explorer submenu items on startup.
	/// </summary>
	public static async Task InitializeAsync()
	{
		try
		{
			var menuFolder = await ContextMenuService.CreateDefualtMenusFolderAsync();
			var menuService = new ContextMenuService(menuFolder);
			menuService.ClearCache();
			Windows.Storage.ApplicationData.Current.LocalSettings.DeleteContainer("menus");
			menuService.SetCustomMenuName(SubmenuTitle);
			UpdateParentIcon();

			// Keep custom_commands strictly for *.json files; remove any leftover icons subfolder inside it.
			string legacyIconsDir = Path.Combine(menuFolder.Path, "icons");
			if (Directory.Exists(legacyIconsDir))
				Directory.Delete(legacyIconsDir, recursive: true);

			foreach (var file in Directory.GetFiles(menuFolder.Path, "*.json*"))
				File.Delete(file);

			string iconsDir = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "ContextMenuIcons");
			Directory.CreateDirectory(iconsDir);

			var (openLight, openDark) = EnsureGlyphIcons(iconsDir, "open", "\uE8A7");
			var (playLight, playDark) = EnsureGlyphIcons(iconsDir, "play", "\uE768");
			var (queueLight, queueDark) = EnsureGlyphIcons(iconsDir, "queue", "\uE84F");
			var (playlistLight, playlistDark) = EnsureGlyphIcons(iconsDir, "playlist", "\uE728");
			var (libraryLight, libraryDark) = EnsureGlyphIcons(iconsDir, "library", "\uE8F4");

			var extensions = await LibraryScanner.GetEnabledExtensions();
			string acceptExts = string.Join("|", extensions.Select(e => e.StartsWith('.') ? e : "." + e));

			var items = new List<ContextMenuItem>
			{
				new()
				{
					Title = "Open",
					Param = "--open",
					AcceptFileFlag = (int)FileMatchFlagEnum.ExtList,
					AcceptExts = acceptExts,
					AcceptDirectoryFlag = (int)(DirectoryMatchFlagEnum.Directory | DirectoryMatchFlagEnum.Background | DirectoryMatchFlagEnum.Desktop),
					AcceptMultipleFilesFlag = (int)FilesMatchFlagEnum.None,
					Index = 0,
					Enabled = true,
					Icon = openLight,
					IconDark = openDark,
					Exe = "Tunetastic.exe"
				},
				new()
				{
					Title = "Play with Tunetastic",
					Param = @"--play ""{path}""",
					ParamForMultipleFiles = @"--play ""{path}""",
					PathDelimiter = "|",
					AcceptFileFlag = (int)FileMatchFlagEnum.ExtList,
					AcceptExts = acceptExts,
					AcceptDirectoryFlag = (int)DirectoryMatchFlagEnum.Directory,
					AcceptMultipleFilesFlag = (int)FilesMatchFlagEnum.Join,
					Index = 1,
					Enabled = true,
					Icon = playLight,
					IconDark = playDark,
					Exe = "Tunetastic.exe"
				},
				new()
				{
					Title = QueueMenuTitle,
					Param = @"--queue ""{path}""",
					ParamForMultipleFiles = @"--queue ""{path}""",
					PathDelimiter = "|",
					AcceptFileFlag = (int)FileMatchFlagEnum.ExtList,
					AcceptExts = acceptExts,
					AcceptDirectoryFlag = (int)DirectoryMatchFlagEnum.Directory,
					AcceptMultipleFilesFlag = (int)FilesMatchFlagEnum.Join,
					Index = 2,
					Enabled = true,
					Icon = queueLight,
					IconDark = queueDark,
					Exe = "Tunetastic.exe"
				},
				new()
				{
					Title = "Add to Playlist",
					Param = @"--playlist-pick ""{path}""",
					ParamForMultipleFiles = @"--playlist-pick ""{path}""",
					PathDelimiter = "|",
					AcceptFileFlag = (int)FileMatchFlagEnum.ExtList,
					AcceptExts = acceptExts,
					AcceptDirectoryFlag = (int)DirectoryMatchFlagEnum.Directory,
					AcceptMultipleFilesFlag = (int)FilesMatchFlagEnum.Join,
					Index = 3,
					Enabled = true,
					Icon = playlistLight,
					IconDark = playlistDark,
					Exe = "Tunetastic.exe"
				},
				new()
				{
					Title = "Add Folder to Library",
					Param = @"--add-library ""{path}""",
					AcceptFileFlag = (int)FileMatchFlagEnum.None,
					AcceptDirectoryFlag = (int)DirectoryMatchFlagEnum.Directory,
					AcceptMultipleFilesFlag = (int)FilesMatchFlagEnum.None,
					Index = 4,
					Enabled = true,
					Icon = libraryLight,
					IconDark = libraryDark,
					Exe = "Tunetastic.exe"
				}
			};

			foreach (var item in items)
			{
				await menuService.SaveAsync(item);
			}
		}
		catch
		{
			// Non-fatal: context menu registration should never block app startup.
		}
	}

	/// <summary>
	/// Updates the parent "Tunetastic" Explorer submenu icon from <see cref="LocalSave.SystemTrayIconStyle"/>.
	/// </summary>
	public static void UpdateParentIcon()
	{
		try
		{
			var (lightThemeIcon, darkThemeIcon) = GetContextMenuIcons();
			var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
			localSettings.Values["Custom_Menu_Light_Icon"] = lightThemeIcon;
			localSettings.Values["Custom_Menu_Dark_Icon"] = darkThemeIcon;
		}
		catch
		{
			// Non-fatal.
		}
	}

	private static (string LightThemeIcon, string DarkThemeIcon) GetContextMenuIcons()
	{
		var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
		var style = localSettings.Values[nameof(LocalSave.SystemTrayIconStyle)]?.ToString() ?? "MonochromeAuto";

		var fullColorIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon_Full.ico");
		var defaultIconPath = File.Exists(fullColorIconPath)
			? fullColorIconPath
			: Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
		var lightIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon_Light.ico");
		var darkIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon_Dark.ico");

		return style switch
		{
			"Dark" => (File.Exists(darkIconPath) ? darkIconPath : defaultIconPath, File.Exists(darkIconPath) ? darkIconPath : defaultIconPath),
			"Light" => (File.Exists(lightIconPath) ? lightIconPath : defaultIconPath, File.Exists(lightIconPath) ? lightIconPath : defaultIconPath),
			"MonochromeAuto" => (File.Exists(darkIconPath) ? darkIconPath : defaultIconPath, File.Exists(lightIconPath) ? lightIconPath : defaultIconPath),
			_ => (defaultIconPath, defaultIconPath)
		};
	}

	/// <summary>
	/// Shows or hides the "Add to Queue" File Explorer context menu item.
	/// </summary>
	public static async Task SetQueueMenuEnabledAsync(bool enabled)
	{
		try
		{
			var menuFolder = await ContextMenuService.CreateDefualtMenusFolderAsync();
			var menuService = new ContextMenuService(menuFolder);
			var menus = await menuService.QueryAllAsync();
			var queueItem = menus?.FirstOrDefault(m => string.Equals(m.Title, QueueMenuTitle, StringComparison.Ordinal));
			if (queueItem is not null && queueItem.Enabled != enabled)
			{
				await menuService.EnableAsync(queueItem, enabled);
			}
		}
		catch
		{
			// Ignore on shutdown.
		}
	}

	private static (string LightPath, string DarkPath) EnsureGlyphIcons(string iconsDir, string name, string glyph)
	{
		string lightPath = Path.Combine(iconsDir, $"{name}_light.ico");
		string darkPath = Path.Combine(iconsDir, $"{name}_dark.ico");

		if (!File.Exists(lightPath))
			SaveGlyphAsIco(glyph, Color.FromArgb(255, 26, 26, 26), lightPath);

		if (!File.Exists(darkPath))
			SaveGlyphAsIco(glyph, Color.FromArgb(255, 245, 245, 245), darkPath);

		return (lightPath, darkPath);
	}

	private static void SaveGlyphAsIco(string glyph, Color color, string outputPath)
	{
		const int size = 32;
		using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
		using (var g = Graphics.FromImage(bmp))
		{
			g.Clear(Color.Transparent);
			g.SmoothingMode = SmoothingMode.AntiAlias;
			g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

			using var font = new Font("Segoe Fluent Icons", 20f, FontStyle.Regular, GraphicsUnit.Pixel);
			using var brush = new SolidBrush(color);
			using var format = new StringFormat
			{
				Alignment = StringAlignment.Center,
				LineAlignment = StringAlignment.Center
			};
			g.DrawString(glyph, font, brush, new RectangleF(0, 0, size, size), format);
		}

		using var pngStream = new MemoryStream();
		bmp.Save(pngStream, ImageFormat.Png);
		byte[] pngBytes = pngStream.ToArray();

		using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
		using var bw = new BinaryWriter(fs);
		bw.Write((short)0);      // Reserved
		bw.Write((short)1);      // Type: ICO
		bw.Write((short)1);      // Image count
		bw.Write((byte)size);    // Width
		bw.Write((byte)size);    // Height
		bw.Write((byte)0);       // Color palette
		bw.Write((byte)0);       // Reserved
		bw.Write((short)1);      // Color planes
		bw.Write((short)32);     // Bits per pixel
		bw.Write(pngBytes.Length);
		bw.Write(22);            // Offset to image data (6 + 16)
		bw.Write(pngBytes);
	}
}
