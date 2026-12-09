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
			menuService.SetCustomMenuName(SubmenuTitle);

			string lightAppIcon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon_Light.ico");
			string darkAppIcon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon_Dark.ico");
			if (!File.Exists(lightAppIcon))
				lightAppIcon = ProcessInfoHelper.GetFileVersionInfo().FileName ?? string.Empty;
			if (!File.Exists(darkAppIcon))
				darkAppIcon = lightAppIcon;

			var localSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
			localSettings.Values["Custom_Menu_Light_Icon"] = lightAppIcon;
			localSettings.Values["Custom_Menu_Dark_Icon"] = darkAppIcon;

			foreach (var jsonFile in Directory.GetFiles(menuFolder.Path, "*.json"))
				File.Delete(jsonFile);

			string iconsDir = Path.Combine(menuFolder.Path, "icons");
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

			await menuService.BuildToCacheAsync();
		}
		catch
		{
			// Non-fatal: context menu registration should never block app startup.
		}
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
				queueItem.Enabled = enabled;
				await menuService.SaveAsync(queueItem);
				await menuService.BuildToCacheAsync();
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
