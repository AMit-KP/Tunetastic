using System.Diagnostics;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace Tunetastic.Common.Controls;

/// <summary>
/// Transparent, zero-per-frame-allocation seasonal snow overlay built on Win2D <see cref="CanvasControl"/>
/// with a single packed sprite atlas and <see cref="CanvasSpriteBatch"/> for smooth 60–240 FPS rendering.
/// Renders 300 snowflakes across 6 pre-baked 64×64 procedural sprites (sharp + blurred) with
/// 3D Z-axis depth motion, wind gusts, crystal tumbling, near-camera bokeh dissolve,
/// and automatic Light-theme slate-blue tinting.
/// </summary>
public sealed class SnowFlakeOverlay : UserControl, IDisposable
{
	private const int SpriteCount = 6;
	private const int SpriteSize = 64;
	private const int CellPadding = 2;
	private const int CellSize = SpriteSize + CellPadding * 2; // 68px cells prevent bilinear bleed
	private const int AtlasWidth = SpriteCount * CellSize;     // 408px
	private const int AtlasHeight = 2 * CellSize;              // 136px (~216 KB fixed)
	private const float SpriteHalf = SpriteSize * 0.5f;
	private const float SpriteDpi = 96f;
	private static readonly Vector2 SpriteOrigin = new(SpriteHalf, SpriteHalf);

	private static readonly Rect[] SharpSourceRects = CreateSourceRects(row: 0);
	private static readonly Rect[] BlurredSourceRects = CreateSourceRects(row: 1);

	private const int DefaultFlakeCount = 300;
	private const float ZNear = 0.22f;
	private const float ZFar = 2.6f;
	private const float Fov = 1.0f;

	// Approved 3D Depth Mix preset defaults
	private const float DepthStrength = 1.0f;
	private const float WindStrength = 1.0f;
	private const float SizeMult = 1.0f;
	private const float SpeedMult = 1.0f;

	// Ignore only duplicate callbacks arriving within 0.5 ms of the previous frame
	private static readonly long MinFrameIntervalTicks = Math.Max(1L, Stopwatch.Frequency / 2000);

	// Sprite indices: 0=Dot, 1=Bokeh, 2=Fern, 3=Stellar, 4=Diamond, 5=Lacy
	private const int DotIndex = 0;
	private const int BokehIndex = 1;
	private static readonly float[] SpriteWeights = [0.9f, 2.2f, 1.5f, 1.2f, 1.0f, 1.1f];
	private static readonly float TotalSpriteWeight = 7.9f;
	private static readonly bool[] SpriteCanTumble = [false, false, true, true, true, true];

	private static readonly Color DarkThemeFlakeColor = Colors.White;
	private static readonly Color LightThemeFlakeColor = Color.FromArgb(255, 0x6D, 0x89, 0xAD);

	private static readonly SnowFlakeDepthComparer DepthComparer = new();

	private struct SnowFlake
	{
		public float X;
		public float Y;
		public float Z;
		public float Vx;
		public float Vy;
		public float Vz;
		public float BaseSize;
		public float Alpha;
		public float Rotation;
		public float RotSpeed;
		public float TiltPhase;
		public float TiltSpeed;
		public float SwayPhase;
		public float SwaySpeed;
		public float SwayAmp;
		public int SpriteIndex;
	}

	private sealed class SnowFlakeDepthComparer : IComparer<SnowFlake>
	{
		// Painter's order: draw farthest (largest Z) first.
		public int Compare(SnowFlake a, SnowFlake b) => b.Z.CompareTo(a.Z);
	}

	private readonly Random _random = new();

	private CanvasControl? _canvas;
	private CanvasRenderTarget? _spriteAtlas;
	private SnowFlake[] _flakes = [];

	private int _targetFlakeCount = DefaultFlakeCount;
	private bool _initialized;
	private bool _paused;
	private bool _disposed;
	private bool _isRenderingHooked;
	private bool _useLightTint;
	private bool _spritesDirty;

	private long _lastFrameTicks;
	private float _windTime;
	private float _gustVelocity;

	public int FlakeCount
	{
		get => _targetFlakeCount;
		set => _targetFlakeCount = Math.Max(0, value);
	}

	public bool IsPaused
	{
		get => _paused;
		set
		{
			if (_paused == value || _disposed)
				return;

			_paused = value;
			SyncRenderingLoop();
		}
	}

	public SnowFlakeOverlay()
	{
		IsHitTestVisible = false;
		HorizontalAlignment = HorizontalAlignment.Stretch;
		VerticalAlignment = VerticalAlignment.Stretch;
		HorizontalContentAlignment = HorizontalAlignment.Stretch;
		VerticalContentAlignment = VerticalAlignment.Stretch;

		_useLightTint = ActualTheme == ElementTheme.Light;

		_canvas = new CanvasControl
		{
			IsHitTestVisible = false,
			ClearColor = Colors.Transparent,
			UseSharedDevice = true,
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Stretch
		};

		_canvas.CreateResources += OnCanvasCreateResources;
		_canvas.Draw += OnCanvasDraw;

		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
		ActualThemeChanged += OnActualThemeChanged;

		Content = _canvas;
	}

	private static Rect[] CreateSourceRects(int row)
	{
		var rects = new Rect[SpriteCount];
		int y = row * CellSize + CellPadding;
		for (int i = 0; i < SpriteCount; i++)
		{
			rects[i] = new Rect(i * CellSize + CellPadding, y, SpriteSize, SpriteSize);
		}
		return rects;
	}

	private void OnLoaded(object sender, RoutedEventArgs e)
	{
		UpdateThemeFlag();
		SyncRenderingLoop();
	}

	private void OnUnloaded(object sender, RoutedEventArgs e)
	{
		// Unhook rendering rather than permanently destroying so transient tree moves stay safe.
		DetachRenderingLoop();
	}

	private void OnActualThemeChanged(FrameworkElement sender, object args)
	{
		UpdateThemeFlag();
	}

	private void UpdateThemeFlag()
	{
		bool isLight = ActualTheme == ElementTheme.Light;
		if (_useLightTint == isLight)
			return;

		_useLightTint = isLight;
		_spritesDirty = true;
	}

	private void SyncRenderingLoop()
	{
		bool shouldRun = !_disposed && !_paused && IsLoaded && _canvas is not null;
		if (shouldRun && !_isRenderingHooked)
		{
			_lastFrameTicks = 0;
			CompositionTarget.Rendering += OnRendering;
			_isRenderingHooked = true;
		}
		else if (!shouldRun && _isRenderingHooked)
		{
			DetachRenderingLoop();
		}
	}

	private void DetachRenderingLoop()
	{
		if (!_isRenderingHooked)
			return;

		CompositionTarget.Rendering -= OnRendering;
		_isRenderingHooked = false;
		_lastFrameTicks = 0;
	}

	private void OnCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
	{
		if (_disposed)
			return;

		BakeSpriteAtlas(sender, _useLightTint);
		_spritesDirty = false;
	}

	private void OnRendering(object? sender, object e)
	{
		if (_disposed || _canvas is null)
			return;

		long nowTicks = Stopwatch.GetTimestamp();
		if (_lastFrameTicks != 0 && nowTicks - _lastFrameTicks < MinFrameIntervalTicks)
			return;

		float dt = _lastFrameTicks == 0
			? 1f / 60f
			: Math.Clamp((float)((nowTicks - _lastFrameTicks) / (double)Stopwatch.Frequency), 0f, 0.05f);
		_lastFrameTicks = nowTicks;

		if (_spritesDirty)
		{
			BakeSpriteAtlas(_canvas, _useLightTint);
			_spritesDirty = false;
		}

		Size size = _canvas.Size;
		float width = (float)size.Width;
		float height = (float)size.Height;
		if (width <= 1f || height <= 1f)
			return;

		int desiredCount = _targetFlakeCount;
		if (!_initialized || _flakes.Length != desiredCount)
		{
			int oldLength = _flakes.Length;
			Array.Resize(ref _flakes, desiredCount);
			for (int i = _initialized ? oldLength : 0; i < desiredCount; i++)
			{
				ResetFlake(ref _flakes[i], width, height, initial: true);
			}
			_initialized = true;
		}

		_windTime += dt;
		float gustTarget = (MathF.Sin(_windTime * 0.43f) * 0.65f + MathF.Sin(_windTime * 1.17f) * 0.35f) * 95f * WindStrength;
		_gustVelocity += (gustTarget - _gustVelocity) * MathF.Min(1f, dt * 1.6f);

		float stepDt = dt * SpeedMult;
		float windAmpScale = 0.35f + WindStrength * 0.9f;

		for (int i = 0; i < _flakes.Length; i++)
		{
			ref SnowFlake f = ref _flakes[i];
			f.SwayPhase += f.SwaySpeed * dt;
			f.Rotation += f.RotSpeed * dt;
			f.TiltPhase += f.TiltSpeed * dt;

			float sway = MathF.Cos(f.SwayPhase) * f.SwayAmp * windAmpScale;
			f.X += (f.Vx + sway + _gustVelocity) * stepDt;
			f.Y += f.Vy * stepDt;
			f.Z += f.Vz * stepDt;

			float scale = Fov / f.Z;
			float sx = width * 0.5f + f.X * scale;
			float sy = height * 0.5f + f.Y * scale;
			float pad = f.BaseSize * SizeMult * scale + 28f;

			if (
				f.Z <= ZNear ||
				f.Z >= ZFar ||
				sy > height + pad ||
				sy < -height * 0.9f ||
				sx < -pad * 2.5f ||
				sx > width + pad * 2.5f)
			{
				ResetFlake(ref f, width, height, initial: false);
			}
		}

		// Sort far-to-near in place with a cached comparer (zero allocations).
		Array.Sort(_flakes, 0, _flakes.Length, DepthComparer);

		_canvas.Invalidate();
	}

	private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
	{
		if (_disposed || !_initialized || _flakes.Length == 0 || _spriteAtlas is null)
			return;

		Size size = sender.Size;
		float width = (float)size.Width;
		float height = (float)size.Height;
		if (width <= 1f || height <= 1f)
			return;

		float cx = width * 0.5f;
		float cy = height * 0.5f;
		CanvasDrawingSession ds = args.DrawingSession;

		// Single GPU-batched sprite draw pass for all flakes (zero transform switches / heap allocs).
		using CanvasSpriteBatch batch = ds.CreateSpriteBatch(
			CanvasSpriteSortMode.None,
			CanvasImageInterpolation.Linear,
			CanvasSpriteOptions.ClampToSourceRect);

		for (int i = 0; i < _flakes.Length; i++)
		{
			ref SnowFlake f = ref _flakes[i];
			float scale = Fov / f.Z;
			float sx = cx + f.X * scale;
			float sy = cy + f.Y * scale;
			float drawSize = f.BaseSize * SizeMult * scale;

			if (sx < -drawSize || sx > width + drawSize || sy < -drawSize || sy > height + drawSize)
				continue;

			float farFade = Math.Clamp((ZFar - f.Z) / 0.55f, 0f, 1f);
			float nearFade = Math.Clamp((f.Z - ZNear) / 0.34f, 0f, 1f);
			float depthBoost = Math.Clamp((ZFar - f.Z) / (ZFar - ZNear), 0.28f, 1f);
			float alpha = Math.Clamp(f.Alpha * farFade * nearFade * (0.45f + depthBoost * 0.55f), 0f, 1f);
			if (alpha <= 0.015f)
				continue;

			bool useBlur = f.SpriteIndex == BokehIndex
				? f.Z < 0.78f
				: (f.Z < 0.58f || f.Z > 2.05f);

			Rect sourceRect = useBlur ? BlurredSourceRects[f.SpriteIndex] : SharpSourceRects[f.SpriteIndex];

			float baseScale = drawSize / SpriteSize;
			float scaleX;
			float rotation;
			if (SpriteCanTumble[f.SpriteIndex])
			{
				scaleX = baseScale * (0.45f + 0.55f * MathF.Abs(MathF.Cos(f.TiltPhase)));
				rotation = f.Rotation;
			}
			else
			{
				scaleX = baseScale;
				rotation = 0f;
			}

			// Premultiplied alpha tint matches DrawImage opacity 1:1.
			var tint = new Vector4(alpha, alpha, alpha, alpha);
			batch.DrawFromSpriteSheet(
				_spriteAtlas,
				new Vector2(sx, sy),
				sourceRect,
				tint,
				SpriteOrigin,
				rotation,
				new Vector2(scaleX, baseScale),
				CanvasSpriteFlip.None);
		}
	}

	private int PickSpriteIndex()
	{
		float r = NextFloat() * TotalSpriteWeight;
		for (int i = 0; i < SpriteCount; i++)
		{
			r -= SpriteWeights[i];
			if (r <= 0f)
				return i;
		}
		return BokehIndex;
	}

	private void ResetFlake(ref SnowFlake flake, float width, float height, bool initial)
	{
		int spriteIndex = PickSpriteIndex();
		float baseSize = spriteIndex switch
		{
			DotIndex => 3.5f + NextFloat() * 3.0f,
			BokehIndex => 5.5f + NextFloat() * 8.5f,
			_ => 6.0f + NextFloat() * 9.5f
		};

		flake.SpriteIndex = spriteIndex;
		flake.BaseSize = baseSize;
		flake.X = (NextFloat() - 0.5f) * width * 1.9f;
		flake.Y = initial
			? (NextFloat() - 0.5f) * height * 1.7f
			: -height * (0.55f + NextFloat() * 0.65f);
		flake.Z = ZNear + 0.15f + NextFloat() * (ZFar - ZNear - 0.25f);
		flake.Vx = (NextFloat() - 0.5f) * 18f;
		flake.Vy = 24f + NextFloat() * 38f;
		flake.Alpha = 0.45f + NextFloat() * 0.5f;
		flake.Rotation = NextFloat() * MathF.Tau;
		flake.RotSpeed = (NextFloat() - 0.5f) * 1.35f;
		flake.TiltPhase = NextFloat() * MathF.Tau;
		flake.TiltSpeed = 0.7f + NextFloat() * 1.3f;
		flake.SwayPhase = NextFloat() * MathF.Tau;
		flake.SwaySpeed = 0.8f + NextFloat() * 1.4f;
		flake.SwayAmp = 12f + NextFloat() * 28f;

		if (!initial && NextFloat() < 0.35f)
		{
			flake.Y = (NextFloat() - 0.5f) * height * 1.4f;
			flake.Z = NextFloat() < 0.5f ? ZFar - 0.15f : ZNear + 0.18f;
		}

		// Both (In + Out): ~45% toward camera, ~35% receding, ~20% near-parallel drift
		float mag = (0.08f + NextFloat() * 0.26f) * DepthStrength;
		float roll = NextFloat();
		if (roll < 0.45f)
			flake.Vz = -mag;
		else if (roll < 0.80f)
			flake.Vz = mag * 0.85f;
		else
			flake.Vz = (NextFloat() - 0.5f) * mag * 0.25f;

		if (!initial && flake.Z < ZNear + 0.25f)
			flake.Vz = MathF.Max(MathF.Abs(flake.Vz), 0.18f);
	}

	private float NextFloat() => (float)_random.NextDouble();

	private void BakeSpriteAtlas(ICanvasResourceCreator creator, bool useLightTint)
	{
		_spriteAtlas?.Dispose();
		_spriteAtlas = null;

		Color baseColor = useLightTint ? LightThemeFlakeColor : DarkThemeFlakeColor;
		var atlas = new CanvasRenderTarget(creator, AtlasWidth, AtlasHeight, SpriteDpi);

		using (CanvasDrawingSession atlasDs = atlas.CreateDrawingSession())
		{
			atlasDs.Clear(Colors.Transparent);

			for (int i = 0; i < SpriteCount; i++)
			{
				// Render each sprite into a temporary 64×64 target so GaussianBlurEffect never bleeds across cells.
				using var tempSharp = new CanvasRenderTarget(creator, SpriteSize, SpriteSize, SpriteDpi);
				using (CanvasDrawingSession tempDs = tempSharp.CreateDrawingSession())
				{
					tempDs.Clear(Colors.Transparent);
					tempDs.Transform = Matrix3x2.CreateTranslation(SpriteHalf, SpriteHalf);
					DrawSpriteShape(creator, tempDs, i, SpriteHalf, baseColor);
					tempDs.Transform = Matrix3x2.Identity;
				}

				float cellX = i * CellSize + CellPadding;

				// Row 0: sharp sprite
				atlasDs.DrawImage(tempSharp, cellX, CellPadding);

				// Row 1: blurred sprite
				using var blur = new GaussianBlurEffect
				{
					Source = tempSharp,
					BlurAmount = i == BokehIndex ? 2.0f : 2.4f,
					BorderMode = EffectBorderMode.Soft
				};
				atlasDs.DrawImage(blur, cellX, CellSize + CellPadding);
			}
		}

		_spriteAtlas = atlas;
	}

	private static void DrawSpriteShape(ICanvasResourceCreator creator, CanvasDrawingSession ds, int index, float r, Color color)
	{
		using var roundStyle = new CanvasStrokeStyle
		{
			StartCap = CanvasCapStyle.Round,
			EndCap = CanvasCapStyle.Round,
			LineJoin = CanvasLineJoin.Round
		};

		switch (index)
		{
			case 0: // Crisp Dot
				ds.FillCircle(Vector2.Zero, r * 0.42f, color);
				break;

			case 1: // Soft Bokeh
			{
				var stops = new[]
				{
					new CanvasGradientStop { Position = 0.0f,  Color = WithAlpha(color, 1.0f) },
					new CanvasGradientStop { Position = 0.28f, Color = WithAlpha(color, 0.72f) },
					new CanvasGradientStop { Position = 0.62f, Color = WithAlpha(color, 0.22f) },
					new CanvasGradientStop { Position = 1.0f,  Color = WithAlpha(color, 0.0f) }
				};
				using var brush = new CanvasRadialGradientBrush(creator, stops)
				{
					Center = Vector2.Zero,
					RadiusX = r * 0.92f,
					RadiusY = r * 0.92f
				};
				ds.FillCircle(Vector2.Zero, r * 0.92f, brush);
				break;
			}

			case 2: // Fern Dendrite
			{
				float len = r * 0.86f;
				DrawSixFold(ds, 0f, _ =>
				{
					ds.DrawLine(0f, 0f, 0f, -len, color, 2.4f, roundStyle);

					DrawFernBranch(ds, -len * 0.36f, len * 0.24f, color, roundStyle);
					DrawFernBranch(ds, -len * 0.58f, len * 0.28f, color, roundStyle);
					DrawFernBranch(ds, -len * 0.78f, len * 0.17f, color, roundStyle);
				});
				ds.Transform = Matrix3x2.CreateTranslation(SpriteHalf, SpriteHalf);
				ds.FillCircle(Vector2.Zero, 3.0f, color);
				break;
			}

			case 3: // Stellar Plate
			{
				float len = r * 0.84f;
				float hexR = r * 0.34f;
				using (CanvasGeometry hex = CreatePolygonGeometry(creator, 6, hexR, -MathF.PI / 6f))
				{
					ds.FillGeometry(hex, WithAlpha(color, 0.36f));
					ds.DrawGeometry(hex, color, 2.0f, roundStyle);
				}

				using (CanvasGeometry tip = CreateDiamondTipGeometry(creator, len))
				{
					DrawSixFold(ds, 0f, _ =>
					{
						ds.DrawLine(0f, -hexR * 0.75f, 0f, -len, color, 2.3f, roundStyle);
						ds.FillGeometry(tip, color);
						ds.DrawLine(-7f, -len * 0.56f, 0f, -len * 0.68f, color, 1.6f, roundStyle);
						ds.DrawLine(0f, -len * 0.68f, 7f, -len * 0.56f, color, 1.6f, roundStyle);
					});
				}
				break;
			}

			case 4: // Star Needle
			{
				float len = r * 0.88f;
				DrawSixFold(ds, 0f, _ =>
				{
					ds.DrawLine(0f, 0f, 0f, -len, color, 2.2f, roundStyle);
					ds.DrawLine(0f, -len * 0.48f, -5.5f, -len * 0.62f, color, 1.5f, roundStyle);
					ds.DrawLine(0f, -len * 0.48f, 5.5f, -len * 0.62f, color, 1.5f, roundStyle);
				});
				DrawSixFold(ds, MathF.PI / 6f, _ =>
				{
					ds.DrawLine(0f, -r * 0.14f, 0f, -r * 0.42f, color, 1.6f, roundStyle);
				});
				ds.Transform = Matrix3x2.CreateTranslation(SpriteHalf, SpriteHalf);
				ds.FillCircle(Vector2.Zero, 3.6f, color);
				break;
			}

			case 5: // Lacy Hex
			{
				float outer = r * 0.82f;
				Color webColor = WithAlpha(color, 0.85f);
				using (CanvasGeometry innerWeb = CreatePolygonGeometry(creator, 6, outer * 0.32f, -MathF.PI / 2f))
				using (CanvasGeometry midWeb = CreatePolygonGeometry(creator, 6, outer * 0.58f, -MathF.PI / 2f))
				{
					ds.DrawGeometry(innerWeb, webColor, 1.6f, roundStyle);
					ds.DrawGeometry(midWeb, webColor, 1.6f, roundStyle);
				}
				DrawSixFold(ds, 0f, _ =>
				{
					ds.DrawLine(0f, 0f, 0f, -outer, color, 2.0f, roundStyle);
					ds.DrawCircle(0f, -outer * 0.82f, 3.0f, color, 1.5f, roundStyle);
				});
				break;
			}
		}
	}

	private static void DrawFernBranch(CanvasDrawingSession ds, float y, float d, Color color, CanvasStrokeStyle style)
	{
		ds.DrawLine(0f, y, -d * 0.78f, y - d * 0.56f, color, 1.7f, style);
		ds.DrawLine(0f, y, d * 0.78f, y - d * 0.56f, color, 1.7f, style);
	}

	private static void DrawSixFold(CanvasDrawingSession ds, float baseAngle, Action<int> drawArm)
	{
		for (int i = 0; i < 6; i++)
		{
			ds.Transform = Matrix3x2.CreateRotation(baseAngle + i * (MathF.PI / 3f))
				* Matrix3x2.CreateTranslation(SpriteHalf, SpriteHalf);
			drawArm(i);
		}
		ds.Transform = Matrix3x2.CreateTranslation(SpriteHalf, SpriteHalf);
	}

	private static CanvasGeometry CreatePolygonGeometry(ICanvasResourceCreator creator, int sides, float radius, float startAngle)
	{
		using var pb = new CanvasPathBuilder(creator);
		for (int i = 0; i < sides; i++)
		{
			float a = startAngle + i * (MathF.Tau / sides);
			float px = MathF.Cos(a) * radius;
			float py = MathF.Sin(a) * radius;
			if (i == 0)
				pb.BeginFigure(px, py);
			else
				pb.AddLine(px, py);
		}
		pb.EndFigure(CanvasFigureLoop.Closed);
		return CanvasGeometry.CreatePath(pb);
	}

	private static CanvasGeometry CreateDiamondTipGeometry(ICanvasResourceCreator creator, float len)
	{
		using var pb = new CanvasPathBuilder(creator);
		pb.BeginFigure(0f, -len);
		pb.AddLine(-4.5f, -len + 7.5f);
		pb.AddLine(0f, -len + 13f);
		pb.AddLine(4.5f, -len + 7.5f);
		pb.EndFigure(CanvasFigureLoop.Closed);
		return CanvasGeometry.CreatePath(pb);
	}

	private static Color WithAlpha(Color color, float factor) =>
		Color.FromArgb((byte)Math.Clamp(color.A * factor, 0f, 255f), color.R, color.G, color.B);

	public void Dispose()
	{
		if (_disposed)
			return;

		_disposed = true;
		DetachRenderingLoop();

		Loaded -= OnLoaded;
		Unloaded -= OnUnloaded;
		ActualThemeChanged -= OnActualThemeChanged;

		_spriteAtlas?.Dispose();
		_spriteAtlas = null;

		if (_canvas is not null)
		{
			_canvas.CreateResources -= OnCanvasCreateResources;
			_canvas.Draw -= OnCanvasDraw;
			_canvas.RemoveFromVisualTree();
			_canvas = null;
		}

		Content = null;
		_flakes = [];
	}
}
