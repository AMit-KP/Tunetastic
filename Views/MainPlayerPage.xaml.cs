using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Tunetastic.Views.LibraryViews;
using Windows.Media;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Tunetastic.Views;

/// <summary>
/// Represents the main player page within the application.
/// This page is primarily responsible for displaying music playback and interacting with the music player.
/// </summary>
/// <remarks>
/// The <c>MainPlayerPage</c> class is registered as one of the navigation pages in the <c>NavigationPageMappings</c>.
/// It initializes the music player's song list and handles events related to song changes.
/// This page leverages a DispatcherQueue for managing UI updates.
/// </remarks>
public sealed partial class MainPlayerPage : Page
{
	private readonly MusicPlayer _musicPlayer = MusicPlayer.Instance;
	private readonly DispatcherQueue _dispatcherQueue;

	private string? _lastBackgroundImagePath;
	private double _lastBackgroundBlurAmount = -1;
	private WriteableBitmap? _cachedBackgroundBitmap;
	private int _backgroundLoadVersion = 0;
	private int _navigationGeneration = 0;
	private Storyboard? _bgTransitionStoryboard;
	private int _bgTransitionVersion = 0;
	private string? _lastCoverArtPath;
	private bool _coverTransitionActive = false;
	private int _coverTransitionVersion = 0;
	private bool _isPrimaryCoverTileActive = true;
	private string? _lastDisplayedTitle;
	private string? _lastDisplayedArtist;
	private string? _lastDisplayedAlbum;
	private bool _hasDisplayedTrackInfo = false;
	private int _trackInfoTransitionVersion = 0;

	private double pageHeight = 0;
	private double pageWidth = 0;

	private double coverArtAspectRatio = 1.0;
	private double coverArtImagePixelWidth = 500;
	private double coverArtImagePixelHeight = 500;

	private bool _isTilted = false;

	private double lyricsTargetWidth;
	private double lyricsTargetHeight;

	private bool lyricsVisible = false;
	private string? lyricsText = null;

	// Synced lyrics fields
	private List<LrcLine> _lines = new();
	private List<Button> _lyricButtons = new();
	private int _activeIndex = -1;
	private DispatcherTimer? _lrcTimer;
	private long _lastKnownTicks = 0;
	private bool _centeringPaddingSet = false;
	private enum LrcFileReadStatus { Absent, Empty, ReadFailed, Valid }

	private string? _externalLrcPath;
	private bool _hasEmbeddedLyrics;
	private bool _isCurrentSongExternal;
	private string? _availableLrcPath; // non-null when any non-empty .lrc exists next to the song (synced or unsynced)
	private LrcFileReadStatus _availableLrcStatus = LrcFileReadStatus.Absent;
	private const double SyncControlsGap = 30;


	/// <summary>
	/// True if the currently displayed lyrics came from an external .lrc file.
	/// Useful for hiding/showing menu buttons.
	/// </summary>
	public bool HasExternalLrcFile => !string.IsNullOrEmpty(_externalLrcPath);

	private static string? TryReadLrcFile(string? lrcPath) => TryReadLrcFile(lrcPath, out _);

	private static string? TryReadLrcFile(string? lrcPath, out LrcFileReadStatus status)
	{
		if (string.IsNullOrEmpty(lrcPath) || !File.Exists(lrcPath))
		{
			status = LrcFileReadStatus.Absent;
			return null;
		}

		try
		{
			var content = File.ReadAllText(lrcPath);
			if (string.IsNullOrWhiteSpace(content))
			{
				status = LrcFileReadStatus.Empty;
				return null;
			}

			status = LrcFileReadStatus.Valid;
			return content;
		}
		catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
		{
			status = LrcFileReadStatus.Absent;
			return null;
		}
		catch
		{
			status = LrcFileReadStatus.ReadFailed;
			return null;
		}
	}

	public MainPlayerPage()
	{
		this.InitializeComponent();
		this.NavigationCacheMode = NavigationCacheMode.Required;

		// Drive cover art Lift & drop exclusively via Composition so XAML never contends for Opacity/Transform.
		ElementCompositionPreview.SetIsTranslationEnabled(CoverArtTile, true);
		ElementCompositionPreview.SetIsTranslationEnabled(CoverArtTileNext, true);
		CoverArtTile.Opacity = 1;
		CoverArtTileNext.Opacity = 1;
		ElementCompositionPreview.GetElementVisual(CoverArtTile).Opacity = 1f;
		ElementCompositionPreview.GetElementVisual(CoverArtTileNext).Opacity = 0f;

		ElementCompositionPreview.SetIsTranslationEnabled(MusicDetailsPill, true);

		_dispatcherQueue = DispatcherQueue.GetForCurrentThread();
		_musicPlayer.CurrentSongChanged -= OnCurrentSongChanged;
		_musicPlayer.CurrentSongChanged += OnCurrentSongChanged;
	}

	/// <summary>
	/// Handles the event triggered when the current song in the music player changes.
	/// This method updates the UI to reflect changes related to the new song.
	/// </summary>
	/// <param name="sender">The source of the event. This parameter is optional and can be null.</param>
	/// <param name="e">The string containing information about the new song, such as its identifier or name.</param>
	private void OnCurrentSongChanged(object? sender, string e)
	{
		_dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, async () =>
		{
			await Task.Delay(200);
			await UpdateUI(false);
		});
	}

	/// <summary>
	/// Updates the UI elements of the main player page to reflect the current song and player state.
	/// This method modifies <see cref="SystemMediaTransportControls"/> and various UI components such as the background image, cover art, and the title based on the current song.
	/// </summary>
	/// <param name="notify">A boolean value indicating whether a notification should be displayed after updating the UI. Default is true.</param>
	/// <returns>A <see cref="Task"/> that represents the asynchronous operation of updating the UI.</returns>
	private async Task<Task> UpdateUI(bool notify = true)
	{
		try
		{
			HideLyricsAndResetCoverArt();
		}
		catch (Exception)
		{ }

		CleanupSyncedLyrics();

		try
		{
			if (await DatabaseHelper.Instance.GetSongsCount() != 0 || await DatabaseHelper.Instance.IsExternalSongAsync(_musicPlayer.CurrentSong))
			{
				var songPath = _musicPlayer.CurrentSong;
				if (!string.IsNullOrEmpty(songPath))
				{
					var track = await DatabaseHelper.Instance.GetSongByPath(songPath);
					if (track != null && File.Exists(track?.Path))
					{
						Title.FontSize = Album.FontSize * 1.5;
						Artist.FontSize = Album.FontSize * 1.1;
						TransitionTrackInfoTo(track?.Title, track?.Artists, track?.Album, setTooltips: true);

						var thumbnailFilePath = Path.Combine(Constants.ThumbnailsFolder, ThumbnailFolder.MainPlayer.ToString(), Path.GetFileName(track?.Cover ?? ""));
						if (!string.IsNullOrEmpty(track?.Cover) && !File.Exists(thumbnailFilePath))
						{
							if (CoverArtHelper.IsDefaultCover(track.Cover))
							{
								thumbnailFilePath = CoverArtHelper.GetOrCreateDefaultCover(ThumbnailFolder.MainPlayer);
							}
							else
							{
								try
								{
									using var audioModel = TagLib.File.Create(track.Path);
									thumbnailFilePath = CoverArtHelper.CreateThumbnailImage(ThumbnailFolder.MainPlayer, audioModel.Tag.Pictures, Path.GetFileName(track.Cover));
								}
								catch
								{
									thumbnailFilePath = CoverArtHelper.GetOrCreateDefaultCover(ThumbnailFolder.MainPlayer);
								}
							}
						}

						if (File.Exists(thumbnailFilePath))
						{
							var blurTask = UpdateBackgroundBlurAsync(thumbnailFilePath, GetMainPlayerBlurAmount());

							StorageFile file = await StorageFile.GetFileFromPathAsync(thumbnailFilePath);
							using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read);
							BitmapImage bitmapImage = new BitmapImage();
							await bitmapImage.SetSourceAsync(stream);

							coverArtImagePixelWidth = bitmapImage.PixelWidth;
							coverArtImagePixelHeight = bitmapImage.PixelHeight;
							coverArtAspectRatio = coverArtImagePixelWidth > 0 && coverArtImagePixelHeight > 0 ? (double)coverArtImagePixelWidth / coverArtImagePixelHeight : 1.0;

							if (!string.Equals(_lastCoverArtPath, thumbnailFilePath, StringComparison.OrdinalIgnoreCase))
							{
								_lastCoverArtPath = thumbnailFilePath;
								TransitionCoverArtTo(bitmapImage);
							}
							await blurTask;
						}

						var trackTitle = track?.Title ?? string.Empty;
						var trackArtist = track?.Artists ?? string.Empty;
						var trackAlbum = track?.Album ?? string.Empty;
						var combinedTooltip = trackTitle + "\n" + trackArtist;

						if (combinedTooltip.Length > 128)
							App.TrayIcon?.Tooltip = trackTitle;
						else
							App.TrayIcon?.Tooltip = combinedTooltip;

						if (MusicPlayer.Instance.SMTC != null)
						{
							var updater = MusicPlayer.Instance.SMTC.DisplayUpdater;
							updater.Type = MediaPlaybackType.Music;
							if (!string.IsNullOrEmpty(track?.Cover))
								updater.Thumbnail = RandomAccessStreamReference.CreateFromFile(await StorageFile.GetFileFromPathAsync(track?.Cover));
							updater.MusicProperties.Title = trackTitle;
							updater.MusicProperties.Artist = trackArtist;
							updater.MusicProperties.AlbumTitle = trackAlbum;
							updater.MusicProperties.AlbumArtist = trackArtist;
							updater.MusicProperties.AlbumTrackCount = 1;
							updater.Update();
						}

						if (!_coverTransitionActive)
							UpdateCoverArtSize();
						MusicInfoButton.Visibility = Visibility.Visible;
						AddToPlaylistButton.Visibility = Visibility.Visible;
						_ = PopulateAddToPlaylistMenu();
						bool isExternal = await DatabaseHelper.Instance.IsExternalSongAsync(songPath);
						_isCurrentSongExternal = isExternal;
						_hasEmbeddedLyrics = !string.IsNullOrWhiteSpace(track?.Lyrics);

						var lrcPath = Path.ChangeExtension(songPath, ".lrc");
						var availableLrcContent = TryReadLrcFile(lrcPath, out _availableLrcStatus);
						_availableLrcPath = availableLrcContent != null ? lrcPath : null;

						ShowLyricsButton.Visibility = _hasEmbeddedLyrics ? Visibility.Visible : Visibility.Collapsed;
						lyricsText = track?.Lyrics;

						if (!LrcParser.IsSyncedLyrics(lyricsText))
						{
							var externalContent = LrcParser.TryLoadExternalLrc(songPath);
							if (externalContent != null)
							{
								_externalLrcPath = lrcPath;
								lyricsText = externalContent;
								ShowLyricsButton.Visibility = Visibility.Visible;
								LyricMenuOptions(embeddedLyrics: false, canEditLyrics: !isExternal);
								GlobalNotification.Info("Discovered external .lrc file:\n" + _externalLrcPath);
							}
							else if (!_hasEmbeddedLyrics && availableLrcContent != null)
							{
								_externalLrcPath = lrcPath;
								lyricsText = availableLrcContent;
								ShowLyricsButton.Visibility = Visibility.Visible;
								LyricMenuOptions(embeddedLyrics: false, canEditLyrics: !isExternal);
							}
							else
							{
								_externalLrcPath = null;
								LyricMenuOptions(embeddedLyrics: true, canEditLyrics: !isExternal);
							}
						}
						else
						{
							_externalLrcPath = null;
							LyricMenuOptions(embeddedLyrics: true, canEditLyrics: !isExternal);
						}

						return Task.CompletedTask;
					}
					else
					{
						if (notify)
							GlobalNotification.Error("Could not find track/song:\n" + songPath);
					}
				}
			}
			else
			{
				if (notify)
					GlobalNotification.Error("No tracks/songs found in library.");
			}
		}
		catch (Exception)
		{
			if (notify)
				GlobalNotification.Error("Could not load track/song.");
		}

		if (MusicPlayer.Instance.SMTC != null)
			MusicPlayer.Instance.SMTC.DisplayUpdater.ClearAll();
		var appIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png");
		_ = UpdateBackgroundBlurAsync(appIconPath, GetMainPlayerBlurAmount());
		coverArtAspectRatio = 1.0;
		coverArtImagePixelWidth = 500;
		coverArtImagePixelHeight = 500;
		if (!string.Equals(_lastCoverArtPath, appIconPath, StringComparison.OrdinalIgnoreCase))
		{
			_lastCoverArtPath = appIconPath;
			TransitionCoverArtTo(new BitmapImage(new Uri("ms-appx:///Assets/AppIcon.png")));
		}
		else
		{
			UpdateCoverArtSize();
		}
		TransitionTrackInfoTo("Please select a song", string.Empty, string.Empty, setTooltips: false);
		MusicInfoButton.Visibility = Visibility.Collapsed;
		AddToPlaylistButton.Visibility = Visibility.Collapsed;
		ShowLyricsButton.Visibility = Visibility.Collapsed;
		LyricsPanel.Children.Clear();
		lyricsText = null;
		_externalLrcPath = null;
		_hasEmbeddedLyrics = false;
		_isCurrentSongExternal = false;
		_availableLrcPath = null;
		_availableLrcStatus = LrcFileReadStatus.Absent;
		App.TrayIcon?.Tooltip = "Tunetastic";
		return Task.CompletedTask;
	}

	/// <summary>
	/// Updates the dimensions of the cover art on the main player page.
	/// This method adjusts the width, height, and corner radius of the cover art based on the current page height and the aspect ratio of the cover art.
	/// </summary>
	private void ApplyTileDimensions(Border tile, double width, double height, CornerRadius cornerRadius)
	{
		tile.Width = width;
		tile.Height = height;
		tile.CornerRadius = cornerRadius;
		ElementCompositionPreview.GetElementVisual(tile).CenterPoint =
			new System.Numerics.Vector3((float)(width / 2), (float)(height / 2), 0f);
	}

	private (double Width, double Height, CornerRadius CornerRadius) GetTargetCoverArtDimensions()
	{
		double availableHeight = pageHeight == 0 ? 500 : pageHeight;
		double targetHeight = availableHeight * 0.55;
		double targetWidth = coverArtAspectRatio * targetHeight;
		return (targetWidth, targetHeight, new CornerRadius(targetHeight / 8));
	}

	private void UpdateCoverArtSize()
	{
		var (targetWidth, targetHeight, cornerRadius) = GetTargetCoverArtDimensions();

		CoverArt.Width = targetWidth;
		CoverArt.Height = targetHeight;
		CoverArt.CornerRadius = cornerRadius;

		if (_coverTransitionActive)
		{
			var incoming = GetCoverTile(!_isPrimaryCoverTileActive);
			ApplyTileDimensions(incoming.Tile, targetWidth, targetHeight, cornerRadius);
			var outgoing = GetCoverTile(_isPrimaryCoverTileActive);
			if (!double.IsNaN(outgoing.Tile.Width))
				CoverArt.Width = Math.Max(outgoing.Tile.Width, targetWidth);
		}
		else
		{
			var active = GetCoverTile(_isPrimaryCoverTileActive);
			ApplyTileDimensions(active.Tile, targetWidth, targetHeight, cornerRadius);
		}
	}

	private void UpdateLyricsGrid()
	{
		if (pageWidth == 0 || pageHeight == 0) return;
		if (!lyricsVisible) return;

		CalculateLyricsLayout(out double left, out double top, out double width, out double height);
		lyricsTargetWidth = width;
		lyricsTargetHeight = height;
		LyricsDisplay.Width = lyricsTargetWidth;
		LyricsDisplay.Height = lyricsTargetHeight;
		Canvas.SetLeft(LyricsDisplay, left);
		Canvas.SetTop(LyricsDisplay, top);
		PositionSyncControls(left, top, width);

		var visual = ElementCompositionPreview.GetElementVisual(LyricsDisplay);
		visual.Clip = compositor.CreateInsetClip(0, 0, 0, 0);
	}


	private static double GetMainPlayerBlurAmount()
	{
		var raw = Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.MainPlayerBGBlurValue)]?.ToString();
		double sliderValue = double.TryParse(raw, out var parsed) ? parsed : 5;
		sliderValue = Math.Clamp(sliderValue, 1, 10);
		return 85 + (sliderValue * 15);
	}

	private static (int Width, int Height, byte[] Pixels)? CreateBlurredBackgroundPixels(string filePath, double blurAmount)
	{
		if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
			return null;

		const int maxDimension = 96;
		using var image = SixLabors.ImageSharp.Image.Load<Bgra32>(filePath);
		image.Mutate(x =>
		{
			x.Resize(new ResizeOptions
			{
				Size = new SixLabors.ImageSharp.Size(maxDimension, maxDimension),
				Mode = ResizeMode.Max
			});
			float sigma = (float)Math.Clamp(blurAmount * maxDimension / 1000.0, 2.0, 24.0);
			x.GaussianBlur(sigma);
		});

		var pixels = new byte[image.Width * image.Height * 4];
		image.CopyPixelDataTo(pixels);

		// WriteableBitmap expects premultiplied BGRA pixels.
		for (int i = 0; i < pixels.Length; i += 4)
		{
			byte a = pixels[i + 3];
			if (a < 255)
			{
				pixels[i] = (byte)((pixels[i] * a + 127) / 255);
				pixels[i + 1] = (byte)((pixels[i + 1] * a + 127) / 255);
				pixels[i + 2] = (byte)((pixels[i + 2] * a + 127) / 255);
			}
		}

		return (image.Width, image.Height, pixels);
	}

	private async Task UpdateBackgroundBlurAsync(string filePath, double blurAmount)
	{
		if (_cachedBackgroundBitmap != null &&
			string.Equals(_lastBackgroundImagePath, filePath, StringComparison.OrdinalIgnoreCase) &&
			Math.Abs(_lastBackgroundBlurAmount - blurAmount) <= double.Epsilon)
		{
			if (!ReferenceEquals(BackgroundImage.Source, _cachedBackgroundBitmap))
				BackgroundImage.Source = _cachedBackgroundBitmap;
			return;
		}

		var loadVersion = ++_backgroundLoadVersion;
		try
		{
			var result = await Task.Run(() => CreateBlurredBackgroundPixels(filePath, blurAmount));
			if (loadVersion != _backgroundLoadVersion || result is not var (width, height, pixels))
				return;

			var bitmap = new WriteableBitmap(width, height);
			using (var stream = bitmap.PixelBuffer.AsStream())
			{
				stream.Write(pixels, 0, pixels.Length);
			}
			bitmap.Invalidate();

			_cachedBackgroundBitmap = bitmap;
			_lastBackgroundImagePath = filePath;
			_lastBackgroundBlurAmount = blurAmount;
			TransitionBackgroundTo(bitmap);
		}
		catch
		{
			// Leave the existing background intact if loading or blurring fails.
		}
	}

	private void TransitionBackgroundTo(WriteableBitmap newBitmap)
	{
		var transitionVersion = ++_bgTransitionVersion;

		if (_bgTransitionStoryboard != null)
		{
			if (BackgroundImageNext.Source != null && BackgroundImageNext.Opacity >= 0.35)
				BackgroundImage.Source = BackgroundImageNext.Source;

			_bgTransitionStoryboard.Stop();
			_bgTransitionStoryboard = null;
			BackgroundImageNext.Source = null;
			BackgroundImageNext.Opacity = 0;
		}

		if (BackgroundImage.Source == null)
		{
			BackgroundImage.Source = newBitmap;
			return;
		}

		BackgroundImageNext.Source = newBitmap;
		BackgroundImageNext.Opacity = 0;

		var storyboard = new Storyboard();
		var opacityAnimation = new DoubleAnimation
		{
			From = 0,
			To = 1,
			Duration = new Duration(TimeSpan.FromMilliseconds(400)),
			EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
		};
		Storyboard.SetTarget(opacityAnimation, BackgroundImageNext);
		Storyboard.SetTargetProperty(opacityAnimation, "Opacity");
		storyboard.Children.Add(opacityAnimation);

		storyboard.Completed += (_, _) =>
		{
			if (transitionVersion != _bgTransitionVersion)
				return;

			BackgroundImage.Source = newBitmap;
			BackgroundImageNext.Source = null;
			BackgroundImageNext.Opacity = 0;
			_bgTransitionStoryboard = null;
		};

		_bgTransitionStoryboard = storyboard;
		storyboard.Begin();
	}

	private (Border Tile, ImageBrush Brush) GetCoverTile(bool primary)
		=> primary
			? (CoverArtTile, CoverArtImageBrush)
			: (CoverArtTileNext, CoverArtImageBrushNext);

	private static void StopCoverVisualAnimations(Microsoft.UI.Composition.Visual visual)
	{
		visual.StopAnimation("Opacity");
		visual.StopAnimation("Scale");
		visual.StopAnimation("Translation.Y");
	}

	private void StopCoverArtTransitionAndSettle()
	{
		if (!_coverTransitionActive)
			return;

		var outgoing = GetCoverTile(_isPrimaryCoverTileActive);
		var incoming = GetCoverTile(!_isPrimaryCoverTileActive);
		var outgoingVisual = ElementCompositionPreview.GetElementVisual(outgoing.Tile);
		var incomingVisual = ElementCompositionPreview.GetElementVisual(incoming.Tile);

		// A started transition always targets incoming; promote it cleanly when interrupted.
		bool promoteIncoming = incoming.Brush.ImageSource != null;
		var winner = promoteIncoming ? incoming : outgoing;
		var loser = promoteIncoming ? outgoing : incoming;
		var winnerVisual = promoteIncoming ? incomingVisual : outgoingVisual;
		var loserVisual = promoteIncoming ? outgoingVisual : incomingVisual;

		winnerVisual.Opacity = 1f;
		winnerVisual.Scale = System.Numerics.Vector3.One;
		winnerVisual.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);

		loserVisual.Opacity = 0f;
		loserVisual.Scale = System.Numerics.Vector3.One;
		loserVisual.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);

		StopCoverVisualAnimations(winnerVisual);
		StopCoverVisualAnimations(loserVisual);
		loser.Brush.ImageSource = null;

		_coverTransitionActive = false;
		if (promoteIncoming)
			_isPrimaryCoverTileActive = !_isPrimaryCoverTileActive;
	}

	private void TransitionCoverArtTo(BitmapImage newBitmap)
	{
		var transitionVersion = ++_coverTransitionVersion;
		StopCoverArtTransitionAndSettle();

		var outgoing = GetCoverTile(_isPrimaryCoverTileActive);
		var incoming = GetCoverTile(!_isPrimaryCoverTileActive);
		var outgoingVisual = ElementCompositionPreview.GetElementVisual(outgoing.Tile);
		var incomingVisual = ElementCompositionPreview.GetElementVisual(incoming.Tile);

		var (targetWidth, targetHeight, cornerRadius) = GetTargetCoverArtDimensions();

		if (outgoing.Brush.ImageSource == null)
		{
			CoverArt.Width = targetWidth;
			CoverArt.Height = targetHeight;
			CoverArt.CornerRadius = cornerRadius;
			ApplyTileDimensions(outgoing.Tile, targetWidth, targetHeight, cornerRadius);
			outgoing.Brush.ImageSource = newBitmap;
			outgoingVisual.Opacity = 1f;
			outgoingVisual.Scale = System.Numerics.Vector3.One;
			outgoingVisual.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);
			return;
		}

		// Ensure CoverArt is wide/tall enough for both tiles without shrinking during transitions,
		// so neither tile is re-arranged or forced to re-rasterize its ImageBrush.
		double outgoingWidth = !double.IsNaN(outgoing.Tile.Width) && outgoing.Tile.Width > 0 ? outgoing.Tile.Width : targetWidth;
		double outgoingHeight = !double.IsNaN(outgoing.Tile.Height) && outgoing.Tile.Height > 0 ? outgoing.Tile.Height : targetHeight;
		double requiredWidth = Math.Max(outgoingWidth, targetWidth);
		double requiredHeight = Math.Max(outgoingHeight, targetHeight);
		if (double.IsNaN(CoverArt.Width) || CoverArt.Width < requiredWidth)
			CoverArt.Width = requiredWidth;
		if (double.IsNaN(CoverArt.Height) || CoverArt.Height < requiredHeight)
			CoverArt.Height = requiredHeight;

		ApplyTileDimensions(incoming.Tile, targetWidth, targetHeight, cornerRadius);

		var duration = TimeSpan.FromMilliseconds(400);
		var ease = compositor.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.16f, 1f), new System.Numerics.Vector2(0.3f, 1f));

		incoming.Brush.ImageSource = newBitmap;

		// Set base values to the final end states BEFORE starting animations so
		// StopAnimation on completion can never revert outgoing back to Opacity=1
		// or incoming back to Opacity=0 for a frame.
		outgoingVisual.Opacity = 0f;
		outgoingVisual.Scale = System.Numerics.Vector3.One;
		outgoingVisual.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);

		incomingVisual.Opacity = 1f;
		incomingVisual.Scale = System.Numerics.Vector3.One;
		incomingVisual.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);

		var outOpacity = compositor.CreateScalarKeyFrameAnimation();
		outOpacity.InsertKeyFrame(0f, 1f);
		outOpacity.InsertKeyFrame(1f, 0f, ease);
		outOpacity.Duration = duration;

		var outScale = compositor.CreateVector3KeyFrameAnimation();
		outScale.InsertKeyFrame(0f, System.Numerics.Vector3.One);
		outScale.InsertKeyFrame(1f, new System.Numerics.Vector3(0.96f, 0.96f, 1f), ease);
		outScale.Duration = duration;

		var inOpacity = compositor.CreateScalarKeyFrameAnimation();
		inOpacity.InsertKeyFrame(0f, 0f);
		inOpacity.InsertKeyFrame(1f, 1f, ease);
		inOpacity.Duration = duration;

		var inScale = compositor.CreateVector3KeyFrameAnimation();
		inScale.InsertKeyFrame(0f, new System.Numerics.Vector3(0.97f, 0.97f, 1f));
		inScale.InsertKeyFrame(1f, System.Numerics.Vector3.One, ease);
		inScale.Duration = duration;

		var inTranslateY = compositor.CreateScalarKeyFrameAnimation();
		inTranslateY.InsertKeyFrame(0f, 18f);
		inTranslateY.InsertKeyFrame(1f, 0f, ease);
		inTranslateY.Duration = duration;

		_coverTransitionActive = true;
		var batch = compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
		outgoingVisual.StartAnimation("Opacity", outOpacity);
		outgoingVisual.StartAnimation("Scale", outScale);
		incomingVisual.StartAnimation("Opacity", inOpacity);
		incomingVisual.StartAnimation("Scale", inScale);
		incomingVisual.StartAnimation("Translation.Y", inTranslateY);
		batch.End();

		batch.Completed += (_, _) =>
		{
			if (transitionVersion != _coverTransitionVersion)
				return;

			// Leave incoming visual and outer CoverArt bounds completely untouched on completion
			// so WinUI triggers zero layout/brush invalidation pass on the visible tile.
			outgoing.Brush.ImageSource = null;
			_coverTransitionActive = false;
			_isPrimaryCoverTileActive = !_isPrimaryCoverTileActive;
		};
	}

	private static void StopTrackInfoVisualAnimations(Microsoft.UI.Composition.Visual visual)
	{
		visual.StopAnimation("Opacity");
		visual.StopAnimation("Translation.Y");
	}

	private void ResetTrackInfoVisuals()
	{
		var pillVisual = ElementCompositionPreview.GetElementVisual(MusicDetailsPill);
		StopTrackInfoVisualAnimations(pillVisual);
		pillVisual.Opacity = 1f;
		pillVisual.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);
	}

	private void ApplyTrackInfoText(string? title, string? artist, string? album, bool setTooltips)
	{
		Title.Text = title ?? string.Empty;
		ToolTipService.SetToolTip(Title, setTooltips ? title : null);
		Artist.Text = artist ?? string.Empty;
		ToolTipService.SetToolTip(Artist, setTooltips ? artist : null);
		Album.Text = album ?? string.Empty;
		ToolTipService.SetToolTip(Album, setTooltips ? album : null);
		_lastDisplayedTitle = title;
		_lastDisplayedArtist = artist;
		_lastDisplayedAlbum = album;
		_hasDisplayedTrackInfo = true;
	}

	private void TransitionTrackInfoTo(string? title, string? artist, string? album, bool setTooltips)
	{
		if (!_hasDisplayedTrackInfo)
		{
			ApplyTrackInfoText(title, artist, album, setTooltips);
			return;
		}

		if (string.Equals(_lastDisplayedTitle, title, StringComparison.Ordinal) &&
			string.Equals(_lastDisplayedArtist, artist, StringComparison.Ordinal) &&
			string.Equals(_lastDisplayedAlbum, album, StringComparison.Ordinal))
		{
			return;
		}

		var version = ++_trackInfoTransitionVersion;
		ResetTrackInfoVisuals();

		var easeOut = compositor.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.16f, 1f), new System.Numerics.Vector2(0.3f, 1f));
		var easeIn = compositor.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.4f, 0f), new System.Numerics.Vector2(1f, 1f));

		var pillVisual = ElementCompositionPreview.GetElementVisual(MusicDetailsPill);
		var outDur = TimeSpan.FromMilliseconds(120);
		var inDur = TimeSpan.FromMilliseconds(280);

		pillVisual.Opacity = 0f;
		pillVisual.Properties.InsertVector3("Translation", new System.Numerics.Vector3(0f, 8f, 0f));

		var outOp = compositor.CreateScalarKeyFrameAnimation();
		outOp.InsertKeyFrame(0f, 1f);
		outOp.InsertKeyFrame(1f, 0f, easeIn);
		outOp.Duration = outDur;

		var outY = compositor.CreateScalarKeyFrameAnimation();
		outY.InsertKeyFrame(0f, 0f);
		outY.InsertKeyFrame(1f, 8f, easeIn);
		outY.Duration = outDur;

		var outBatch = compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
		pillVisual.StartAnimation("Opacity", outOp);
		pillVisual.StartAnimation("Translation.Y", outY);
		outBatch.End();

		void OnOutBatchCompleted(object? _, Microsoft.UI.Composition.CompositionBatchCompletedEventArgs __)
		{
			outBatch.Completed -= OnOutBatchCompleted;
			try
			{
				if (version != _trackInfoTransitionVersion)
					return;

				ApplyTrackInfoText(title, artist, album, setTooltips);

				pillVisual.Opacity = 1f;
				pillVisual.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);

				var inOp = compositor.CreateScalarKeyFrameAnimation();
				inOp.InsertKeyFrame(0f, 0f);
				inOp.InsertKeyFrame(1f, 1f, easeOut);
				inOp.Duration = inDur;

				var inY = compositor.CreateScalarKeyFrameAnimation();
				inY.InsertKeyFrame(0f, 12f);
				inY.InsertKeyFrame(1f, 0f, easeOut);
				inY.Duration = inDur;

				pillVisual.StartAnimation("Opacity", inOp);
				pillVisual.StartAnimation("Translation.Y", inY);
			}
			finally
			{
				outBatch.Dispose();
			}
		}

		outBatch.Completed += OnOutBatchCompleted;
	}

	/// <summary>
	/// Executes tasks when navigation to the MainPlayerPage occurs.
	/// This method ensures the page's UI components and data are initialized or updated appropriately based on the navigation event context.
	/// </summary>
	/// <param name="e">The navigation event arguments containing details such as navigation mode and parameter data.</param>
	protected override async void OnNavigatedTo(NavigationEventArgs e)
	{
		base.OnNavigatedTo(e);
		var navigationGeneration = ++_navigationGeneration;
		var blurAmount = GetMainPlayerBlurAmount();

		if (!string.IsNullOrEmpty(_lastBackgroundImagePath) &&
			Math.Abs(blurAmount - _lastBackgroundBlurAmount) > double.Epsilon)
		{
			_ = UpdateBackgroundBlurAsync(_lastBackgroundImagePath, blurAmount);
		}

		await UpdateUI();
		if (navigationGeneration != _navigationGeneration)
			return;
	}

	/// <summary>
	/// Executes tasks when navigation away from the MainPlayerPage occurs.
	/// Keeps the tiny pre-blurred background bitmap cached so returning displays it on the first frame.
	/// </summary>
	/// <param name="e">Provides data for the navigation event, including mode and parameters associated with the navigation request.</param>
	protected override void OnNavigatedFrom(NavigationEventArgs e)
	{
		base.OnNavigatedFrom(e);
		_navigationGeneration++;
	}

	/// <summary>
	/// Handles the event that occurs when the size of the page is changed.
	/// This method updates layout-related properties and refreshes the UI accordingly.
	/// </summary>
	/// <param name="sender">The source of the event. Typically, this is the page whose size has changed.</param>
	/// <param name="e">The event data containing information about the new size of the page.</param>
	private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
	{
		pageWidth = e.NewSize.Width;
		pageHeight = e.NewSize.Height;
		UpdateCoverArtSize();
		UpdateLyricsGrid();

		if (_lyricButtons.Count > 0 && _centeringPaddingSet)
			SetCenteringPadding();
	}

	/// <summary>
	/// Handles the tap event on the music details section.
	/// Based on the current playlist or grouping, this method navigates the application to the appropriate detail or playlist page.
	/// </summary>
	/// <param name="sender">The source of the event, typically the UI element.</param>
	/// <param name="e">The event data containing details about the tap interaction.</param>
	private async void MusicDetails_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
	{
		try
		{
			var currentSong = _musicPlayer.CurrentSong;
			if (await DatabaseHelper.Instance.IsExternalSongAsync(currentSong))
			{
				await PromptAddExternalFolderToLibraryAsync(currentSong);
				return;
			}

			switch (Windows.Storage.ApplicationData.Current.LocalSettings.Values[nameof(LocalSave.CurrentPlayinglist)]?.ToString())
			{
				case "MostPlayed":
					App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.PlaylistViews.MostPlayed");
					break;

				case "RecentlyPlayed":
					App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.PlaylistViews.RecentlyPlayed");
					break;

				case "RecentlyAdded":
					App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.PlaylistViews.RecentlyAdded");
					break;

				case var playlist when playlist?.StartsWith("CustomPlaylist__") == true:
					App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.PlaylistViews." + Regex.Replace(playlist.Substring("CustomPlaylist__".Length), @"\s+", "_") + "CustomPlaylist");
					break;

				case var artist when artist?.StartsWith("ArtistGroup>") == true:
					App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.LibraryViews.ArtistsViewPage");
					App.Current.NavService.NavigateTo(typeof(ArtistDetailPage), artist?.Substring("ArtistGroup>".Length) == "Unknown" ? "Unknown Artist" : artist?.Substring("ArtistGroup>".Length), false);
					break;

				case var album when album?.StartsWith("AlbumGroup>") == true:
					App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.LibraryViews.AlbumsViewPage");
					App.Current.NavService.NavigateTo(typeof(AlbumDetailPage), album?.Substring("AlbumGroup>".Length) == "Unknown" ? "Unknown Album" : album?.Substring("AlbumGroup>".Length), false);
					break;

				case var genre when genre?.StartsWith("GenreGroup>") == true:
					App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.LibraryViews.GenresViewPage");
					App.Current.NavService.NavigateTo(typeof(GenreDetailPage), genre?.Substring("GenreGroup>".Length) == "Unknown" ? "Unknown Genre" : genre?.Substring("GenreGroup>".Length), false);
					break;

				case var year when year?.StartsWith("YearGroup>") == true:
					App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.LibraryViews.YearsViewPage");
					App.Current.NavService.NavigateTo(typeof(YearDetailPage), year?.Substring("YearGroup>".Length) == "Unknown" ? "Unknown Year" : year?.Substring("YearGroup>".Length), false);
					break;

				case "AllSongsViewPage":
				default:
					App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.LibraryViews.AllSongsViewPage");
					break;
			}
		}
		catch (Exception)
		{
			App.Current.NavService.EnsureNavigationSelection("Tunetastic.Views.LibraryViews.AllSongsViewPage");
		}
	}

	private async Task PromptAddExternalFolderToLibraryAsync(string songPath)
	{
		var folderPath = Path.GetDirectoryName(songPath);
		if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
			return;

		var dialog = new ContentDialog
		{
			Title = "Add folder to library?",
			Content = $"This song is outside your Tunetastic library.\n\nDo you want to add this folder to your library?\n{folderPath}",
			PrimaryButtonText = "Add Folder",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary,
			XamlRoot = this.XamlRoot
		};

		if (await dialog.ShowAsync() != ContentDialogResult.Primary)
			return;

		var existing = await DatabaseHelper.Instance.GetAllLibraries();
		string normalized = Path.GetFullPath(folderPath);
		bool alreadyAdded = existing.Any(l => string.Equals(Path.GetFullPath(l.Path), normalized, StringComparison.OrdinalIgnoreCase));
		if (!alreadyAdded)
		{
			string folderName = DatabaseHelper.GetFolderDisplayName(normalized);
			await DatabaseHelper.Instance.AddOrUpdateLibrary(new LibraryModel { Name = folderName, Path = normalized, Scanned = false });
			MainPage.ShowNewLibraryScanNotification($"Folder \"{folderName}\" added to library. Run a Full Scan to include its tracks.");
		}
		else
		{
			GlobalNotification.Info("This folder is already in your Tunetastic library.", subTitle: "Library");
		}
	}

	/// <summary>
	/// Handles the click event for the music information button.
	/// Retrieves the currently playing song's information and displays it within the main page.
	/// </summary>
	/// <param name="sender">The source of the event, typically the button being clicked.</param>
	/// <param name="e">The event data associated with the button click.</param>
	private async void MusicInfoButton_Click(object sender, RoutedEventArgs e)
	{
		MainPage._instance?.ShowSongInfo(await DatabaseHelper.Instance.GetSongByPath(_musicPlayer.CurrentSong));
	}

	/// <summary>
	/// Handles the opening event of the Add to Playlist flyout to refresh the list of playlists.
	/// </summary>
	private async void AddToPlaylistFlyout_Opening(object? sender, object e)
	{
		await PopulateAddToPlaylistMenu();
	}

	/// <summary>
	/// Populates the Add to Playlist flyout with the create option and all existing playlists.
	/// </summary>
	private async Task PopulateAddToPlaylistMenu()
	{
		if (AddToPlaylistFlyout == null) return;

		var playLists = await DatabaseHelper.Instance.GetAllPlaylistNames();

		AddToPlaylistFlyout.Items.Clear();

		var createNewMenu = new MenuFlyoutItem
		{
			Text = "Create/Add New playlist",
			Icon = new FontIcon { Glyph = "\uF8AA" }
		};
		ToolTipService.SetToolTip(createNewMenu, "Create/Add a new playlist and add this song/track to it.");
		createNewMenu.Click += NewPlaylist_Click;
		AddToPlaylistFlyout.Items.Add(createNewMenu);

		if (playLists.Count > 0)
		{
			AddToPlaylistFlyout.Items.Add(new MenuFlyoutSeparator());
		}

		foreach (var playList in playLists)
		{
			var menuItem = new MenuFlyoutItem
			{
				Text = playList,
				Icon = new FontIcon { Glyph = "\uE728" }
			};
			ToolTipService.SetToolTip(menuItem, $"Add this song/track to {playList} playlist");
			menuItem.Click += AddToPlaylist_Click;
			AddToPlaylistFlyout.Items.Add(menuItem);
		}
	}

	/// <summary>
	/// Opens the Add Playlist dialog overlay to create a new playlist and add the currently playing song to it.
	/// </summary>
	private async void NewPlaylist_Click(object sender, RoutedEventArgs e)
	{
		var result = await MainPage._instance!.ShowAddPlaylistDialog(songsToAddAfterCreate: true);

		if (result.Result != AddPlaylistResult.Cancelled && !string.IsNullOrWhiteSpace(result.Name))
		{
			await AddSongToPlayList(result.Name);
			await PopulateAddToPlaylistMenu();
		}
	}

	/// <summary>
	/// Adds the currently playing song to the chosen playlist.
	/// </summary>
	private async void AddToPlaylist_Click(object sender, RoutedEventArgs e)
	{
		var playlist = (sender as MenuFlyoutItem)?.Text;
		await AddSongToPlayList(playlist);
	}

	/// <summary>
	/// Helper to add the currently playing song to a specified playlist and notify the user.
	/// </summary>
	private async Task AddSongToPlayList(string? playlist)
	{
		if (string.IsNullOrEmpty(playlist)) return;

		var songPath = _musicPlayer.CurrentSong;
		if (string.IsNullOrEmpty(songPath)) return;

		var track = await DatabaseHelper.Instance.GetSongByPath(songPath);
		if (track != null)
		{
			bool isExternal = await DatabaseHelper.Instance.IsExternalSongAsync(track.Path);
			if (isExternal)
				await DatabaseHelper.Instance.PromoteExternalSongToDatabaseAsync(track);

			await DatabaseHelper.Instance.AddSongToPlaylist(playlist, track.Path);
			if (isExternal)
			{
				_isCurrentSongExternal = false;
				LyricMenuOptions(embeddedLyrics: string.IsNullOrEmpty(_externalLrcPath), canEditLyrics: true);
				var folderPath = Path.GetDirectoryName(track.Path);
				MainPage.ShowExternalPlaylistAddedWarning(
					$"\"{track.Title}\" was added to \"{playlist}\" and library views, but lives outside your configured libraries and will be removed on the next full scan unless its folder is added.",
					folderPath is not null ? [folderPath] : []);
			}
			else
			{
				GlobalNotification.Success($"{track.Title} added to {playlist} playlist.", subTitle: "Playlist", duration: TimeSpan.FromSeconds(3), key: "playlist-add");
			}
		}
	}

	private void TiltCoverArtAndShowLyrics()
	{
		if (_isTilted) return;
		_isTilted = true;

		if (!_coverTransitionActive)
		{
			var (finalWidth, finalHeight, finalRadius) = GetTargetCoverArtDimensions();
			CoverArt.Width = finalWidth;
			CoverArt.Height = finalHeight;
			CoverArt.CornerRadius = finalRadius;
		}

		CalculateLyricsLayout(out double left, out double top, out double width, out double height);
		lyricsTargetWidth = width;
		lyricsTargetHeight = height;
		LyricsDisplay.Width = lyricsTargetWidth;
		LyricsDisplay.Height = lyricsTargetHeight;
		Canvas.SetLeft(LyricsDisplay, left);
		Canvas.SetTop(LyricsDisplay, top);
		PositionSyncControls(left, top, width);

		lyricsVisible = true;
		LyricsDisplay.Visibility = Visibility.Visible;
		LyricsDisplay.Opacity = 1;

		TiltInStoryboard.Begin();
		AnimateLyricsReveal(true);

		DisplayLyrics();

		ShowLyricsButton.Visibility = Visibility.Collapsed;
		CloseLyricsButton.Visibility = Visibility.Visible;
		LyricsMenuButton.Visibility = Visibility.Visible;
	}

	private void HideLyricsAndResetCoverArt()
	{
		if (!_isTilted) return;
		_isTilted = false;
		lyricsVisible = false;

		TiltOutStoryboard.Begin();
		AnimateLyricsReveal(show: false);

		CloseLyricsButton.Visibility = Visibility.Collapsed;
		LyricsMenuButton.Visibility = Visibility.Collapsed;
		ShowLyricsButton.Visibility = Visibility.Visible;
		SyncControls.Visibility = Visibility.Collapsed;
	}

	private Microsoft.UI.Composition.Compositor compositor => ElementCompositionPreview.GetElementVisual(this).Compositor;

	private void AnimateLyricsReveal(bool show)
	{
		LyricsDisplay.Opacity = 1;
		if (show) LyricsDisplay.Visibility = Visibility.Visible;

		var visual = ElementCompositionPreview.GetElementVisual(LyricsDisplay);

		var clip = compositor.CreateInsetClip(
			leftInset: show ? (float)lyricsTargetWidth : 0f,
			topInset: 0,
			rightInset: 0,
			bottomInset: 0);
		visual.Clip = clip;

		var ease = compositor.CreateCubicBezierEasingFunction(
			new System.Numerics.Vector2(0.0f, 0.0f),
			new System.Numerics.Vector2(0.3f, 1.0f));

		var anim = compositor.CreateScalarKeyFrameAnimation();
		anim.InsertKeyFrame(0f, show ? (float)lyricsTargetWidth : 0f);
		anim.InsertKeyFrame(1f, show ? 0f : (float)lyricsTargetWidth, ease);
		anim.Duration = TimeSpan.FromMilliseconds(650);

		clip.StartAnimation("LeftInset", anim);

		if (!show)
		{
			var batch = compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
			batch.Completed += (s, _) =>
			{
				LyricsDisplay.Visibility = Visibility.Collapsed;
				visual.Clip = null;
				batch.Dispose();
			};
			clip.StartAnimation("LeftInset", anim);
			batch.End();
		}
	}

	private void CalculateLyricsLayout(out double left, out double top,
									out double width, out double height)
	{
		double coverW = CoverArt.Width;
		double coverH = CoverArt.Height;

		double coverTop = (pageHeight - coverH) / 2.0 - 32.5;

		double coverCenterX = pageWidth / 2.0;
		double angle = 38 * Math.PI / 180.0;
		double rotatedWidth = coverW * Math.Cos(angle) + coverH * Math.Sin(angle);
		double scale = coverW / rotatedWidth;
		double scaledHalfWidth = (coverW / 2.0) * scale;
		double postTiltRightEdge = coverCenterX + scaledHalfWidth - 110;
		double gapWidth = pageWidth - postTiltRightEdge;

		width = gapWidth * 0.8;
		height = coverH;
		left = postTiltRightEdge + (gapWidth - width) / 2.0;
		top = coverTop;
	}

	private void ShowLyricsButton_Click(object sender, RoutedEventArgs e) => TiltCoverArtAndShowLyrics();

	private void CloseLyricsButton_Click(object sender, RoutedEventArgs e) => HideLyricsAndResetCoverArt();

	public void DisplayLyrics()
	{
		CleanupSyncedLyrics();

		if (!string.IsNullOrEmpty(lyricsText))
		{
			if (LrcParser.IsSyncedLyrics(lyricsText))
			{
				DisplaySyncedLyrics();
				SyncLyricsButton.IsEnabled = true;
			}
			else
			{
				DisplayUnsyncedLyrics();
				SyncLyricsButton.IsEnabled = false;
			}
		}
	}

	private void DisplayUnsyncedLyrics()
	{
		LyricsPanel.Children.Clear();
		foreach (var line in lyricsText!.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
		{
			var text = new TextBlock
			{
				Text = line,
				Style = (Style)Resources["LyricTextStyle"]
			};

			var capsule = new Border
			{
				Style = (Style)Resources["LyricCapsuleStyle"],
				Child = text
			};

			LyricsPanel.Children.Add(capsule);
		}
	}

	private void DisplaySyncedLyrics()
	{
		_lines = LrcParser.Parse(lyricsText!);
		_lyricButtons.Clear();
		LyricsPanel.Children.Clear();

		for (int i = 0; i < _lines.Count; i++)
		{
			int index = i;
			var line = _lines[i];
			bool isEmpty = string.IsNullOrEmpty(line.Text);

			FrameworkElement content;
			if (isEmpty)
			{
				var spacerText = new TextBlock
				{
					Text = " ",
					Style = (Style)Resources["SyncedLyricTextStyle"]
				};
				var spacerCapsule = new Border
				{
					Style = (Style)Resources["LyricCapsuleStyle"],
					Child = spacerText,
					Opacity = 0
				};
				content = spacerCapsule;
			}
			else
			{
				var textBlock = new TextBlock
				{
					Text = line.Text,
					Style = (Style)Resources["SyncedLyricTextStyle"]
				};

				content = new Border
				{
					Style = (Style)Resources["LyricCapsuleStyle"],
					Child = textBlock
				};
			}

			var button = new Button
			{
				Style = (Style)Resources["LyricButtonStyle"],
				Content = content,
				Opacity = isEmpty ? 0 : 0.30,
				Tag = index,
				RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
				IsHitTestVisible = !isEmpty
			};

			var scaleTransform = new ScaleTransform { ScaleX = 1.0, ScaleY = 1.0 };
			button.RenderTransform = scaleTransform;

			if (!isEmpty)
			{
				button.Click += LyricButton_Click;
				button.PointerEntered += LyricButton_PointerEntered;
				button.PointerExited += LyricButton_PointerExited;
			}

			_lyricButtons.Add(button);
			LyricsPanel.Children.Add(button);
		}

		_lrcTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
		_lrcTimer.Tick += LrcTimer_Tick;
		_lrcTimer.Start();

		_centeringPaddingSet = false;
		SetCenteringPadding();
	}

	/// <summary>
	/// Sets top/bottom padding on LyricsPanel equal to half the ScrollView viewport height,
	/// so every lyric line (including first and last) can be centered in the viewport.
	/// </summary>
	private async void SetCenteringPadding()
	{
		await Task.Delay(100); // let layout settle
		double viewportHeight = LyricsScrollView.ViewportHeight;
		double halfViewport = viewportHeight / 2;

		LyricsPanel.Padding = new Thickness(24, halfViewport, 24, halfViewport);
		_centeringPaddingSet = true;
	}

	private void LrcTimer_Tick(object? sender, object e)
	{
		if (!_musicPlayer.IsPlaying) return;

		long currentTicks = _musicPlayer.CurTimeTicks;
		TimeSpan currentTime = TimeSpan.FromTicks(currentTicks);

		int activeIdx = -1;
		for (int i = _lines.Count - 1; i >= 0; i--)
		{
			if (_lines[i].Time <= currentTime)
			{
				activeIdx = i;
				break;
			}
		}

		_lastKnownTicks = currentTicks;

		if (activeIdx != _activeIndex)
		{
			int oldIndex = _activeIndex;
			_activeIndex = activeIdx;

			if (oldIndex >= 0 && oldIndex < _lyricButtons.Count)
			{
				AnimateLyricButton(_lyricButtons[oldIndex], targetOpacity: 0.30, targetScale: 1.0);
			}

			if (_activeIndex >= 0 && _activeIndex < _lyricButtons.Count)
			{
				AnimateLyricButton(_lyricButtons[_activeIndex], targetOpacity: 1.0, targetScale: 1.05);
			}

			ScrollToActiveLine();
		}
	}

	private void AnimateLyricButton(Button button, double targetOpacity, double targetScale)
	{
		var storyboard = new Storyboard();

		var opacityAnim = new DoubleAnimation
		{
			To = targetOpacity,
			Duration = TimeSpan.FromMilliseconds(300)
		};
		var opacityEase = new CubicEase { EasingMode = EasingMode.EaseOut };
		opacityAnim.EasingFunction = opacityEase;
		Storyboard.SetTarget(opacityAnim, button);
		Storyboard.SetTargetProperty(opacityAnim, "Opacity");
		storyboard.Children.Add(opacityAnim);

		var scaleXAnim = new DoubleAnimation
		{
			To = targetScale,
			Duration = TimeSpan.FromMilliseconds(300)
		};
		var scaleXEase = new CubicEase { EasingMode = EasingMode.EaseOut };
		scaleXAnim.EasingFunction = scaleXEase;
		Storyboard.SetTarget(scaleXAnim, button.RenderTransform);
		Storyboard.SetTargetProperty(scaleXAnim, "ScaleX");
		storyboard.Children.Add(scaleXAnim);

		var scaleYAnim = new DoubleAnimation
		{
			To = targetScale,
			Duration = TimeSpan.FromMilliseconds(300)
		};
		var scaleYEase = new CubicEase { EasingMode = EasingMode.EaseOut };
		scaleYAnim.EasingFunction = scaleYEase;
		Storyboard.SetTarget(scaleYAnim, button.RenderTransform);
		Storyboard.SetTargetProperty(scaleYAnim, "ScaleY");
		storyboard.Children.Add(scaleYAnim);

		storyboard.Begin();
	}

	private async void ScrollToActiveLine()
	{
		if (_activeIndex < 0 || _activeIndex >= _lyricButtons.Count) return;

		await Task.Delay(50);

		if (_activeIndex < 0 || _activeIndex >= _lyricButtons.Count) return;

		if (!_centeringPaddingSet)
		{
			double vh = LyricsScrollView.ViewportHeight;
			LyricsPanel.Padding = new Thickness(24, vh / 2, 24, vh / 2);
			_centeringPaddingSet = true;
			await Task.Delay(50);
		}

		if (_activeIndex < 0 || _activeIndex >= _lyricButtons.Count) return;

		var activeButton = _lyricButtons[_activeIndex];
		var scrollView = LyricsScrollView;

		var transform = activeButton.TransformToVisual(scrollView);
		var position = transform.TransformPoint(new Windows.Foundation.Point(0, 0));

		double viewportHeight = scrollView.ViewportHeight;
		double buttonHeight = activeButton.ActualHeight;
		double targetOffset = scrollView.VerticalOffset + position.Y - (viewportHeight / 2) + (buttonHeight / 2);

		double maxOffset = scrollView.ScrollableHeight;
		targetOffset = Math.Max(0, Math.Min(targetOffset, maxOffset));

		var options = new ScrollingScrollOptions(
			ScrollingAnimationMode.Enabled,
			ScrollingSnapPointsMode.Ignore
		);
		scrollView.ScrollTo(0, targetOffset, options);
	}


	private void LyricButton_Click(object sender, RoutedEventArgs e)
	{
		if (sender is Button button && button.Tag is int index && index >= 0 && index < _lines.Count)
		{
			var time = _lines[index].Time;

			_musicPlayer.CurTimeTicks = time.Ticks;

			var vm = App.GetService<MusicControlViewModel>();
			vm.ProgressBarValue = time.TotalSeconds;
			vm.ProgressBar?.SyncPosition(time.TotalSeconds);
		}
	}

	private void LyricButton_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
	{
		if (sender is Button button && button.Tag is int index && index != _activeIndex)
		{
			AnimateLyricButton(button, targetOpacity: 0.55, targetScale: 1.0);
		}
	}

	private void LyricButton_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
	{
		if (sender is Button button && button.Tag is int index && index != _activeIndex)
		{
			AnimateLyricButton(button, targetOpacity: 0.30, targetScale: 1.0);
		}
	}

	private void CleanupSyncedLyrics()
	{
		_lrcTimer?.Stop();
		_lrcTimer = null;

		_lines.Clear();
		_lyricButtons.Clear();
		LyricsPanel.Children.Clear();
		_activeIndex = -1;
		_lastKnownTicks = 0;
		_centeringPaddingSet = false;
		LyricsPanel.Padding = new Thickness(24, 12, 24, 12); // reset to default
	}

	private void CopyAppBarButton_Click(object sender, RoutedEventArgs e)
	{
		if (!string.IsNullOrEmpty(lyricsText))
		{
			System.Windows.Clipboard.SetText(lyricsText);
			GlobalNotification.Success("Lyrics copied to clipboard.", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(2.5), key: "lyrics-action");
		}
	}
	private async void EditAppBarButton_Click(object sender, RoutedEventArgs e)
	{
		var songPath = _musicPlayer.CurrentSong;
		if (!string.IsNullOrEmpty(songPath))
		{
			if (await DatabaseHelper.Instance.IsExternalSongAsync(songPath))
			{
				GlobalNotification.Info("Tag and lyrics editing is disabled for external tracks. Add this track to a library or playlist to edit it.", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(5), key: "lyrics-action");
				return;
			}

			var track = await DatabaseHelper.Instance.GetSongByPath(songPath);

			if (File.Exists(track?.Path))
			{
				LyricsTextBox.Text = track.Lyrics;

				MainWindow._instance.WindowResizePermission(false);

				var result = await LyricsEditBlock.ShowAsync();

				MainWindow._instance.WindowResizePermission(true);

				if (result == ContentDialogResult.Primary)
				{
					var editedLyrics = LyricsTextBox.Text;
					await DatabaseHelper.Instance.RunWithPendingTagWriteLockAsync(songPath, async () =>
					{
						await DatabaseHelper.Instance.UpdateSongLyrics(songPath, editedLyrics);
						using var audioModel = TagLib.File.Create(songPath);
						audioModel.Tag.Lyrics = editedLyrics;
						try
						{
							LibraryWatcherService.MarkSelfInitiated(songPath);
							try
							{
								audioModel.Save();
							}
							catch
							{
								LibraryWatcherService.ClearSelfInitiated(songPath);
								throw;
							}
							var fileInfo = new FileInfo(songPath);
							if (fileInfo.Exists)
								await DatabaseHelper.Instance.UpdateSongFileInfo(songPath, DatabaseHelper.FormatFileSize(fileInfo.Length), fileInfo.LastWriteTime);
							await DatabaseHelper.Instance.ClearPendingTagWriteFields(songPath, clearLyrics: true);
							GlobalNotification.Success("Lyrics updated.", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(3.5), key: "lyrics-action");
						}
						catch (IOException)
						{
							if (await DatabaseHelper.Instance.UpdateSongLyricsAndQueuePendingAsync(songPath, editedLyrics))
								GlobalNotification.Warning("File is in use. Tag changes will be applied on track change or app exit.", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(8), key: "lyrics-action");
							else
								GlobalNotification.Error("Could not queue lyrics changes because this track is no longer in your library or active queue. Reopen or re-add the track and try again.", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(15), key: "lyrics-action");
						}
						catch (Exception ex)
						{
							GlobalNotification.Error($"Could not save lyrics: {ex.Message}", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(15), key: "lyrics-action");
						}
					});
					await UpdateUI();
				}
			}
		}
	}
	private void SearchAppBarButton_Click(object sender, RoutedEventArgs e)
	{
		//TODO
	}
	private async void ClearAppBarButton_Click(object sender, RoutedEventArgs e)
	{
		await SaveNewLyricsToDBAndFile(null, "Lyrics", "Lyrics cleared. Tag changes will be applied on track change or app exit.");
		await UpdateUI();
	}

	private void OpenAppBarButton_Click(object sender, RoutedEventArgs e)
	{
		if (!string.IsNullOrEmpty(_externalLrcPath) && File.Exists(_externalLrcPath))
			System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_externalLrcPath) { UseShellExecute = true });
		else
			GlobalNotification.Error("Could not find external .lrc file.", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(12), key: "lyrics-action");
	}

	private void LyricsMenuFlyout_Opening(object? sender, object e)
	{
		var songPath = _musicPlayer.CurrentSong;
		if (!string.IsNullOrEmpty(songPath))
		{
			var lrcPath = Path.ChangeExtension(songPath, ".lrc");
			_availableLrcPath = TryReadLrcFile(lrcPath, out _availableLrcStatus) != null ? lrcPath : null;
		}
		else
		{
			_availableLrcPath = null;
			_availableLrcStatus = LrcFileReadStatus.Absent;
		}

		UpdateImportExportMenuState();
	}

	private async void ImportLyricsButton_Click(object sender, RoutedEventArgs e)
	{
		LyricsMenuFlyout.Hide();
		var songPath = _musicPlayer.CurrentSong;
		if (string.IsNullOrEmpty(songPath))
			return;

		if (await DatabaseHelper.Instance.IsExternalSongAsync(songPath))
		{
			GlobalNotification.Info("Tag and lyrics editing is disabled for external tracks. Add this track to a library or playlist to edit it.", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(5), key: "lyrics-action");
			return;
		}

		var track = await DatabaseHelper.Instance.GetSongByPath(songPath);
		if (track == null || !File.Exists(track.Path))
			return;

		var lrcPath = Path.ChangeExtension(songPath, ".lrc");
		var lrcContent = TryReadLrcFile(lrcPath, out var lrcStatus);
		if (lrcContent == null)
		{
			if (string.Equals(_musicPlayer.CurrentSong, songPath, StringComparison.OrdinalIgnoreCase))
			{
				_availableLrcPath = null;
				_availableLrcStatus = lrcStatus;
				UpdateImportExportMenuState();
			}
			string message = lrcStatus switch
			{
				LrcFileReadStatus.Empty => "The .lrc file is empty and cannot be imported.",
				LrcFileReadStatus.ReadFailed => "Could not read the .lrc file. It may be locked or inaccessible.",
				_ => "Could not find an .lrc file for this track."
			};
			GlobalNotification.Error(message, subTitle: "Lyrics", duration: TimeSpan.FromSeconds(8), key: "lyrics-action");
			return;
		}

		if (!string.IsNullOrWhiteSpace(track.Lyrics))
		{
			bool confirmed = await ConfirmOverwriteLyricsAsync(
				sourceLyrics: lrcContent,
				destLyrics: track.Lyrics,
				overwriteTitle: "Overwrite embedded lyrics?",
				overwriteMessage: $"This track already has embedded lyrics.\n\nDo you want to overwrite them with the contents of:\n{lrcPath}",
				overwriteButtonText: "Overwrite",
				downgradeMessage: "The .lrc file contains unsynced lyrics, while the music file currently has synced (timestamped) lyrics.\n\nOverwriting will lose the timestamp syncing. Are you sure you want to continue?",
				downgradeButtonText: "Overwrite Anyway");

			if (!confirmed)
				return;
		}

		await WriteImportedLyricsAsync(songPath, lrcContent);
	}

	private async Task WriteImportedLyricsAsync(string songPath, string lrcContent)
	{
		bool fileSaved = false;
		bool persisted = false;
		await DatabaseHelper.Instance.RunWithPendingTagWriteLockAsync(songPath, async () =>
		{
			try
			{
				using var audioModel = TagLib.File.Create(songPath);
				audioModel.Tag.Lyrics = lrcContent;
				LibraryWatcherService.MarkSelfInitiated(songPath);
				try
				{
					audioModel.Save();
				}
				catch
				{
					LibraryWatcherService.ClearSelfInitiated(songPath);
					throw;
				}
				fileSaved = true;
			}
			catch (IOException)
			{
				try
				{
					if (await DatabaseHelper.Instance.UpdateSongLyricsAndQueuePendingAsync(songPath, lrcContent))
					{
						persisted = true;
						GlobalNotification.Warning("File is in use. Imported lyrics will be applied on track change or app exit.", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(8), key: "lyrics-action");
					}
					else
						GlobalNotification.Error("Could not queue lyrics changes because this track is no longer in your library or active queue. Reopen or re-add the track and try again.", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(15), key: "lyrics-action");
				}
				catch (Exception ex)
				{
					GlobalNotification.Error($"File is in use and imported lyrics could not be queued: {ex.Message}", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(15), key: "lyrics-action");
				}
			}
			catch (Exception ex)
			{
				GlobalNotification.Error($"Could not import lyrics: {ex.Message}", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(15), key: "lyrics-action");
			}

			if (!fileSaved)
				return;

			try
			{
				await DatabaseHelper.Instance.UpdateSongLyrics(songPath, lrcContent);
				var fileInfo = new FileInfo(songPath);
				if (fileInfo.Exists)
					await DatabaseHelper.Instance.UpdateSongFileInfo(songPath, DatabaseHelper.FormatFileSize(fileInfo.Length), fileInfo.LastWriteTime);
				await DatabaseHelper.Instance.ClearPendingTagWriteFields(songPath, clearLyrics: true);
				persisted = true;
				GlobalNotification.Success("Lyrics imported into the music file.", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(3.5), key: "lyrics-action");
			}
			catch (Exception ex)
			{
				GlobalNotification.Warning($"Lyrics were imported into the music file, but the library database could not be updated: {ex.Message}. Run a rescan to sync it.", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(12), key: "lyrics-action");
			}
		});

		if (persisted && string.Equals(_musicPlayer.CurrentSong, songPath, StringComparison.OrdinalIgnoreCase))
		{
			if (lyricsVisible)
			{
				_hasEmbeddedLyrics = !string.IsNullOrWhiteSpace(lrcContent);
				_externalLrcPath = null;
				lyricsText = lrcContent;
				SyncControls.Visibility = Visibility.Collapsed;
				LyricMenuOptions(embeddedLyrics: true, canEditLyrics: !_isCurrentSongExternal);
				DisplayLyrics();
			}
			else
			{
				await UpdateUI();
			}
		}
	}

	private async void ExportLyricsButton_Click(object sender, RoutedEventArgs e)
	{
		LyricsMenuFlyout.Hide();
		var songPath = _musicPlayer.CurrentSong;
		if (string.IsNullOrEmpty(songPath))
			return;

		var track = await DatabaseHelper.Instance.GetSongByPath(songPath);
		if (string.IsNullOrWhiteSpace(track?.Lyrics))
		{
			if (string.Equals(_musicPlayer.CurrentSong, songPath, StringComparison.OrdinalIgnoreCase))
			{
				_hasEmbeddedLyrics = false;
				UpdateImportExportMenuState();
			}
			GlobalNotification.Error("No embedded lyrics found to export.", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(8), key: "lyrics-action");
			return;
		}

		var lrcPath = Path.ChangeExtension(songPath, ".lrc");
		if (File.Exists(lrcPath))
		{
			var existingLrcContent = TryReadLrcFile(lrcPath);
			bool confirmed = await ConfirmOverwriteLyricsAsync(
				sourceLyrics: track.Lyrics,
				destLyrics: existingLrcContent,
				overwriteTitle: "Replace existing .lrc file?",
				overwriteMessage: $"An .lrc file already exists:\n{lrcPath}\n\nDo you want to delete it and create a new one with the embedded lyrics?",
				overwriteButtonText: "Replace",
				downgradeMessage: "The embedded lyrics are unsynced, while the existing .lrc file contains synced (timestamped) lyrics.\n\nReplacing it will lose the timestamp syncing. Are you sure you want to continue?",
				downgradeButtonText: "Replace Anyway");

			if (!confirmed)
				return;
		}

		string? tempPath = null;
		try
		{
			var directory = Path.GetDirectoryName(lrcPath);
			if (string.IsNullOrEmpty(directory))
				throw new IOException("Could not determine destination folder for .lrc file.");

			tempPath = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
			await File.WriteAllTextAsync(tempPath, track.Lyrics, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			File.Move(tempPath, lrcPath, overwrite: true);
			tempPath = null;

			await DatabaseHelper.Instance.UpdateSongExternalLrcFlagAsync(songPath, LrcParser.IsSyncedLyrics(track.Lyrics));
			if (string.Equals(_musicPlayer.CurrentSong, songPath, StringComparison.OrdinalIgnoreCase))
			{
				_availableLrcPath = lrcPath;
				_availableLrcStatus = LrcFileReadStatus.Valid;
				if (!string.IsNullOrEmpty(_externalLrcPath))
				{
					_externalLrcPath = null;
					lyricsText = track.Lyrics;
					SyncControls.Visibility = Visibility.Collapsed;
					LyricMenuOptions(embeddedLyrics: true, canEditLyrics: !_isCurrentSongExternal);
					if (lyricsVisible)
						DisplayLyrics();
				}
				else
				{
					UpdateImportExportMenuState();
				}
			}
			GlobalNotification.Success($"Embedded lyrics exported to:\n{lrcPath}", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(4.5), key: "lyrics-action");
		}
		catch (Exception ex)
		{
			if (tempPath != null)
			{
				try
				{
					if (File.Exists(tempPath))
						File.Delete(tempPath);
				}
				catch
				{
					// Best-effort temp cleanup
				}
			}
			GlobalNotification.Error($"Could not export lyrics: {ex.Message}", subTitle: "Lyrics", duration: TimeSpan.FromSeconds(15), key: "lyrics-action");
		}
	}

	private async Task<bool> ConfirmLyricsActionAsync(string title, string message, string primaryButtonText)
	{
		MainWindow._instance.WindowResizePermission(false);
		try
		{
			var dialog = new ContentDialog
			{
				Title = title,
				Content = message,
				PrimaryButtonText = primaryButtonText,
				CloseButtonText = "Cancel",
				DefaultButton = ContentDialogButton.Close,
				XamlRoot = this.XamlRoot
			};

			return await dialog.ShowAsync() == ContentDialogResult.Primary;
		}
		finally
		{
			MainWindow._instance.WindowResizePermission(true);
		}
	}

	private async Task<bool> ConfirmOverwriteLyricsAsync(
		string? sourceLyrics,
		string? destLyrics,
		string overwriteTitle,
		string overwriteMessage,
		string overwriteButtonText,
		string downgradeMessage,
		string downgradeButtonText)
	{
		if (!await ConfirmLyricsActionAsync(overwriteTitle, overwriteMessage, overwriteButtonText))
			return false;

		if (!LrcParser.IsSyncedLyrics(sourceLyrics) && LrcParser.IsSyncedLyrics(destLyrics))
		{
			return await ConfirmLyricsActionAsync(
				"Replace synced lyrics with unsynced lyrics?",
				downgradeMessage,
				downgradeButtonText);
		}

		return true;
	}

	private void LyricMenuOptions(bool embeddedLyrics, bool canEditLyrics = true)
	{
		bool showEditOptions = embeddedLyrics && canEditLyrics;
		CopyLyricsButton.Visibility = embeddedLyrics ? Visibility.Visible : Visibility.Collapsed;
		Separator1.Visibility = showEditOptions ? Visibility.Visible : Visibility.Collapsed;
		EditLyricsButton.Visibility = showEditOptions ? Visibility.Visible : Visibility.Collapsed;
		Separator2.Visibility = showEditOptions ? Visibility.Visible : Visibility.Collapsed;
		SyncLyricsButton.Visibility = showEditOptions ? Visibility.Visible : Visibility.Collapsed;
		//TODO
		//Separator3.Visibility = embeddedLyrics ? Visibility.Visible : Visibility.Collapsed;
		//SearchLyricsButton.Visibility = embeddedLyrics ? Visibility.Visible : Visibility.Collapsed;
		Separator4.Visibility = showEditOptions ? Visibility.Visible : Visibility.Collapsed;
		ClearLyricsButton.Visibility = showEditOptions ? Visibility.Visible : Visibility.Collapsed;

		OpenLyricsButton.Visibility = embeddedLyrics ? Visibility.Collapsed : Visibility.Visible;
		UpdateImportExportMenuState();
	}

	private void UpdateImportExportMenuState()
	{
		bool canImport = !_isCurrentSongExternal && !string.IsNullOrEmpty(_availableLrcPath);
		ImportLyricsButton.IsEnabled = canImport;
		string importTooltip = _isCurrentSongExternal
			? "Import is disabled for tracks outside your library"
			: _availableLrcStatus switch
			{
				LrcFileReadStatus.Empty => "The .lrc file is empty and cannot be imported",
				LrcFileReadStatus.ReadFailed => "The .lrc file is locked or unreadable",
				LrcFileReadStatus.Valid => _hasEmbeddedLyrics
					? "Import lyrics from .lrc file (will overwrite embedded lyrics)"
					: "Import lyrics from .lrc file into this music file",
				_ => "No .lrc file found for this track"
			};
		ToolTipService.SetToolTip(ImportLyricsContainer, importTooltip);

		ExportLyricsButton.IsEnabled = _hasEmbeddedLyrics;
		var songPath = _musicPlayer.CurrentSong;
		bool lrcExists = !string.IsNullOrEmpty(songPath) && File.Exists(Path.ChangeExtension(songPath, ".lrc"));
		string exportTooltip = !_hasEmbeddedLyrics
			? "No embedded lyrics to export"
			: lrcExists
				? "Export embedded lyrics to .lrc file (will replace existing .lrc file)"
				: "Export embedded lyrics to an .lrc file in the same folder";
		ToolTipService.SetToolTip(ExportLyricsContainer, exportTooltip);
	}

	private void SyncLyricsButton_Click(object sender, RoutedEventArgs e)
	{
		if (LyricsDisplay.IsLoaded && LyricsDisplay.Visibility == Visibility.Visible)
		{
			SyncTime.Text = LrcParser.GetOffset(lyricsText!).ToString() + " ms";

			SyncControls.Visibility = Visibility.Visible;
			CalculateLyricsLayout(out double left, out double top, out double width, out _);
			PositionSyncControls(left, top, width);
		}
	}

	private void PositionSyncControls(double lyricsLeft, double lyricsTop, double lyricsWidth)
	{
		SyncCore.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));

		double coreWidth = SyncCore.DesiredSize.Width;
		double coreHeight = SyncCore.DesiredSize.Height;

		double syncLeft = lyricsLeft + (lyricsWidth - coreWidth) / 2.0;
		double syncTop = lyricsTop - coreHeight - SyncControlsGap;

		SyncControls.Margin = new Thickness(syncLeft, syncTop, 0, 0);
	}

	private void DecreaseButton_Click(object sender, RoutedEventArgs e)
	{
		ApplyOffsetLive(increase: false);
	}

	private void IncreaseButton_Click(object sender, RoutedEventArgs e)
	{
		ApplyOffsetLive(increase: true);
	}

	private void ApplyOffsetLive(bool increase)
	{
		var syncTime = int.Parse(SyncTime.Text.Substring(0, SyncTime.Text.Length - 3));

		if (increase)
			syncTime += 50;
		else
			syncTime -= 50;

		SyncTime.Text = syncTime.ToString() + " ms";

		LrcParser.ApplyOffset(_lines, increase ? 50 : -50);
	}

	private async void SaveAsOffsetButton_Click(object sender, RoutedEventArgs e)
	{
		var newlyricsText = LrcParser.SetOffsetMetadata(lyricsText, int.Parse(SyncTime.Text.Substring(0, SyncTime.Text.Length - 3)));
		await SaveNewLyricsToDBAndFile(newlyricsText, "Lyrics Sync", "Lyrics sync offset saved. Tag changes will be applied on track change or app exit.");
		SyncControls.Visibility = Visibility.Collapsed;
	}

	private async void SaveByTimestampsButton_Click(object sender, RoutedEventArgs e)
	{
		var newlyricsText = LrcParser.SaveOffsetByChangingTimestamp(lyricsText, int.Parse(SyncTime.Text.Substring(0, SyncTime.Text.Length - 3)));
		await SaveNewLyricsToDBAndFile(newlyricsText, "Lyrics Sync", "Lyrics timestamps updated. Tag changes will be applied on track change or app exit.");
		SyncControls.Visibility = Visibility.Collapsed;
	}

	private async Task SaveNewLyricsToDBAndFile(string? newlyricsText, string subTitle = "Lyrics", string pendingMessage = "File is in use. Tag changes will be applied on track change or app exit.")
	{
		var songPath = _musicPlayer.CurrentSong;
		if (string.IsNullOrEmpty(songPath)) return;

		if (await DatabaseHelper.Instance.IsExternalSongAsync(songPath))
		{
			GlobalNotification.Info("Tag and lyrics editing is disabled for external tracks. Add this track to a library or playlist to edit it.", subTitle: subTitle, duration: TimeSpan.FromSeconds(5), key: "lyrics-action");
			return;
		}

		lyricsText = newlyricsText;

		await DatabaseHelper.Instance.RunWithPendingTagWriteLockAsync(songPath, async () =>
		{
			if (await DatabaseHelper.Instance.UpdateSongLyricsAndQueuePendingAsync(songPath, newlyricsText))
				GlobalNotification.Warning(pendingMessage, subTitle: subTitle, duration: TimeSpan.FromSeconds(8), key: "lyrics-action");
			else
				GlobalNotification.Error("Could not queue lyrics changes because this track is no longer in your library or active queue. Reopen or re-add the track and try again.", subTitle: subTitle, duration: TimeSpan.FromSeconds(15), key: "lyrics-action");
		});
	}

	private void CancelSyncButton_Click(object sender, RoutedEventArgs e)
	{
		var newOffset = LrcParser.GetOffset(lyricsText!) - int.Parse(SyncTime.Text.Substring(0, SyncTime.Text.Length - 3));
		LrcParser.ApplyOffset(_lines, newOffset);
		SyncControls.Visibility = Visibility.Collapsed;
	}
}
