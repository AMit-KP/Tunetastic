using System.Globalization;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Windows.Foundation;
using Microsoft.Graphics.DirectX;
using Windows.UI;

namespace Tunetastic.Common.Controls;

/// <summary>
/// Ultra-smooth, zero-CPU-loop seasonal snow overlay combining Win2D procedural sprite baking
/// with native Windows Composition (<see cref="SpriteVisual"/> + <see cref="ExpressionAnimation"/>).
/// All 300 snowflakes animate directly on the DWM compositor thread at locked display refresh rate
/// (60/120/144/240 Hz) with 100% native transparency over XAML, Mica, and Acrylic backdrops,
/// zero per-frame managed allocations, and ~200 KB fixed texture memory.
/// </summary>
public sealed class SnowFlakeOverlay : UserControl, IDisposable
{
	private const int SpriteCount = 6;
	private const int SpriteSize = 64;
	private const float SpriteHalf = SpriteSize * 0.5f;
	private const float SpriteDpi = 96f;

	private const int DefaultFlakeCount = 300;
	private const float ZNear = 0.22f;
	private const float ZFar = 2.6f;
	private const float ClockDurationSeconds = 86400f; // 24h continuous GPU clock

	// Approved 3D Depth Mix preset defaults
	private const float DepthStrength = 1.0f;
	private const float WindStrength = 1.0f;
	private const float SizeMult = 1.0f;
	private const float SpeedMult = 1.0f;

	// Sprite indices: 0=Dot, 1=Bokeh, 2=Fern, 3=Stellar, 4=Diamond, 5=Lacy
	private const int DotIndex = 0;
	private const int BokehIndex = 1;
	private static readonly float[] SpriteWeights = [0.9f, 2.2f, 1.5f, 1.2f, 1.0f, 1.1f];
	private static readonly float TotalSpriteWeight = 7.9f;
	private static readonly bool[] SpriteCanTumble = [false, false, true, true, true, true];

	private static readonly Color DarkThemeFlakeColor = Colors.White;
	private static readonly Color LightThemeFlakeColor = Color.FromArgb(255, 0x6D, 0x89, 0xAD);

	private readonly Random _random = new();
	private readonly List<SpriteVisual> _flakeVisuals = new(DefaultFlakeCount);
	private readonly CompositionDrawingSurface?[] _sharpSurfaces = new CompositionDrawingSurface?[SpriteCount];
	private readonly CompositionDrawingSurface?[] _blurredSurfaces = new CompositionDrawingSurface?[SpriteCount];
	private readonly CompositionSurfaceBrush?[] _sharpBrushes = new CompositionSurfaceBrush?[SpriteCount];
	private readonly CompositionSurfaceBrush?[] _blurredBrushes = new CompositionSurfaceBrush?[SpriteCount];

	private Compositor? _compositor;
	private ContainerVisual? _rootVisual;
	private CompositionPropertySet? _props;
	private CanvasDevice? _canvasDevice;
	private CompositionGraphicsDevice? _graphicsDevice;

	private float _pausedTime;
	private float _width;
	private float _height;
	private bool _useLightTint;
	private bool _paused;
	private bool _disposed;
	private bool _compositionReady;

	public bool IsPaused
	{
		get => _paused;
		set
		{
			if (_paused == value || _disposed)
				return;

			_paused = value;
			ApplyPauseState();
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

		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
		SizeChanged += OnSizeChanged;
		ActualThemeChanged += OnActualThemeChanged;
	}

	private void OnLoaded(object sender, RoutedEventArgs e)
	{
		if (_disposed)
			return;

		_useLightTint = ActualTheme == ElementTheme.Light;
		EnsureCompositionInitialized();
		UpdateSizeProperties(ActualWidth, ActualHeight);
		ApplyPauseState();
	}

	private void OnUnloaded(object sender, RoutedEventArgs e)
	{
		if (!_disposed && _rootVisual is not null && _props is not null)
		{
			StopClock();
			_rootVisual.IsVisible = false;
		}
	}

	private void OnSizeChanged(object sender, SizeChangedEventArgs e)
	{
		if (_disposed)
			return;

		UpdateSizeProperties(e.NewSize.Width, e.NewSize.Height);
	}

	private void OnActualThemeChanged(FrameworkElement sender, object args)
	{
		if (_disposed)
			return;

		bool isLight = ActualTheme == ElementTheme.Light;
		if (_useLightTint == isLight)
			return;

		_useLightTint = isLight;
		if (_compositionReady)
			BakeAllSurfaces();
	}

	private void UpdateSizeProperties(double width, double height)
	{
		_width = Math.Max(1f, (float)width);
		_height = Math.Max(1f, (float)height);

		if (_props is null || _rootVisual is null)
			return;

		_rootVisual.Size = new Vector2(_width, _height);
		_props.InsertScalar("Width", _width);
		_props.InsertScalar("Height", _height);
		_props.InsertScalar("Cx", _width * 0.5f);
		_props.InsertScalar("Cy", _height * 0.5f);
		_props.InsertScalar("WrapW", _width * 1.9f);
		_props.InsertScalar("WrapH", _height * 1.7f);
	}

	private void EnsureCompositionInitialized()
	{
		if (_compositionReady || _disposed)
			return;

		_compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
		_canvasDevice = CanvasDevice.GetSharedDevice();
		_graphicsDevice = CanvasComposition.CreateCompositionGraphicsDevice(_compositor, _canvasDevice);

		_props = _compositor.CreatePropertySet();
		_props.InsertScalar("Time", 0f);
		_props.InsertScalar("Width", Math.Max(1f, (float)ActualWidth));
		_props.InsertScalar("Height", Math.Max(1f, (float)ActualHeight));
		_props.InsertScalar("Cx", Math.Max(0.5f, (float)ActualWidth * 0.5f));
		_props.InsertScalar("Cy", Math.Max(0.5f, (float)ActualHeight * 0.5f));
		_props.InsertScalar("WrapW", Math.Max(2f, (float)ActualWidth * 1.9f));
		_props.InsertScalar("WrapH", Math.Max(2f, (float)ActualHeight * 1.7f));

		_rootVisual = _compositor.CreateContainerVisual();
		_rootVisual.Size = new Vector2(Math.Max(1f, (float)ActualWidth), Math.Max(1f, (float)ActualHeight));
		_rootVisual.Clip = _compositor.CreateInsetClip(0f, 0f, 0f, 0f);

		// Create 12 reusable 64×64 surfaces (6 sharp + 6 blurred) and their brushes once.
		var surfaceSize = new Size(SpriteSize, SpriteSize);
		for (int i = 0; i < SpriteCount; i++)
		{
			var sharpSurface = _graphicsDevice.CreateDrawingSurface(
				surfaceSize, DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);
			var blurredSurface = _graphicsDevice.CreateDrawingSurface(
				surfaceSize, DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);

			_sharpSurfaces[i] = sharpSurface;
			_blurredSurfaces[i] = blurredSurface;

			_sharpBrushes[i] = _compositor.CreateSurfaceBrush(sharpSurface);
			_sharpBrushes[i]!.Stretch = CompositionStretch.Fill;

			_blurredBrushes[i] = _compositor.CreateSurfaceBrush(blurredSurface);
			_blurredBrushes[i]!.Stretch = CompositionStretch.Fill;
		}

		BakeAllSurfaces();
		CreateFlakeVisuals();

		ElementCompositionPreview.SetElementChildVisual(this, _rootVisual);
		_compositionReady = true;
	}

	private void CreateFlakeVisuals()
	{
		if (_compositor is null || _rootVisual is null || _props is null)
			return;

		var children = _rootVisual.Children;
		var sharedWindExpr =
			"((Sin(p.Time * 0.43) * 0.65 + Sin(p.Time * 1.17) * 0.35) * " +
			Fmt(52f * WindStrength) + ")";

		for (int i = 0; i < DefaultFlakeCount; i++)
		{
			int spriteIndex = PickSpriteIndex();
			float baseSize = spriteIndex switch
			{
				DotIndex => 3.5f + NextFloat() * 3.0f,
				BokehIndex => 5.5f + NextFloat() * 8.5f,
				_ => 6.0f + NextFloat() * 9.5f
			};

			bool canTumble = SpriteCanTumble[spriteIndex];
			float alphaBase = 0.45f + NextFloat() * 0.5f;

			// Z travel direction: ~45% toward camera, ~35% receding, ~20% near-parallel
			float roll = NextFloat();
			float zStart;
			float zEnd;
			if (roll < 0.45f)
			{
				zStart = ZFar;
				zEnd = ZNear;
			}
			else if (roll < 0.80f)
			{
				zStart = ZNear;
				zEnd = ZFar;
			}
			else
			{
				float fixedZ = ZNear + 0.25f + NextFloat() * (ZFar - ZNear - 0.55f);
				zStart = fixedZ;
				zEnd = fixedZ;
			}

			// Assign blurred sprite to close-range bokeh and very distant flakes for natural DOF.
			float avgZ = (zStart + zEnd) * 0.5f;
			bool preferBlur = spriteIndex == BokehIndex
				? (zStart == ZNear || avgZ < 1.15f)
				: (avgZ > 1.85f || (roll < 0.25f && spriteIndex != DotIndex));
			CompositionSurfaceBrush? brush = preferBlur ? _blurredBrushes[spriteIndex] : _sharpBrushes[spriteIndex];

			// Single normalized lifecycle parameter u in [0, 1) drives Z, Y, and smooth edge fades.
			float lifeSeconds = (5.5f + NextFloat() * 9.5f) / SpeedMult;
			float invLife = 1f / lifeSeconds;
			float phase = NextFloat();

			float xNorm = NextFloat(); // 0..1 fraction across WrapW
			float swayFreq = 0.8f + NextFloat() * 1.4f;
			float swayPhase = NextFloat() * MathF.Tau;
			float swayAmp = (12f + NextFloat() * 28f) * (0.35f + WindStrength * 0.9f);

			float scaleFactor = (baseSize * SizeMult) / SpriteSize;
			float rotSpeed = (NextFloat() - 0.5f) * 1.35f;
			float rotPhase = NextFloat() * MathF.Tau;
			float tiltSpeed = 0.7f + NextFloat() * 1.3f;
			float tiltPhase = NextFloat() * MathF.Tau;

			var visual = _compositor.CreateSpriteVisual();
			visual.Size = new Vector2(SpriteSize, SpriteSize);
			visual.AnchorPoint = new Vector2(0.5f, 0.5f);
			visual.CenterPoint = new Vector3(SpriteHalf, SpriteHalf, 0f);
			visual.Brush = brush;

			string uExpr = $"Mod(p.Time * {Fmt(invLife)} + {Fmt(phase)}, 1.0)";
			string zExpr = zStart == zEnd
				? Fmt(zStart)
				: $"Lerp({Fmt(zStart)}, {Fmt(zEnd)}, {uExpr})";
			string invZExpr = $"(1.0 / ({zExpr}))";

			// X wraps cleanly inside WrapW with continuous cosine sway + smooth global wind wave.
			float vxNorm = ((NextFloat() - 0.5f) * 0.028f) * SpeedMult;
			string xWrappedExpr =
				$"((Mod({Fmt(xNorm + 2000.0f)} + p.Time * {Fmt(vxNorm)}, 1.0) - 0.5) * p.WrapW)";
			string xWorldExpr =
				$"({xWrappedExpr} + Cos(p.Time * {Fmt(swayFreq)} + {Fmt(swayPhase)}) * {Fmt(swayAmp)} + {sharedWindExpr})";
			string yWorldExpr = $"(({uExpr} - 0.5) * p.WrapH)";

			var offsetXAnim = _compositor.CreateExpressionAnimation(
				$"p.Cx + ({xWorldExpr}) * {invZExpr}");
			offsetXAnim.SetReferenceParameter("p", _props);
			visual.StartAnimation("Offset.X", offsetXAnim);

			var offsetYAnim = _compositor.CreateExpressionAnimation(
				$"p.Cy + ({yWorldExpr}) * {invZExpr}");
			offsetYAnim.SetReferenceParameter("p", _props);
			visual.StartAnimation("Offset.Y", offsetYAnim);

			string baseScaleExpr = $"({Fmt(scaleFactor)} * {invZExpr})";
			if (canTumble)
			{
				var scaleXAnim = _compositor.CreateExpressionAnimation(
					$"{baseScaleExpr} * (0.45 + 0.55 * Abs(Cos(p.Time * {Fmt(tiltSpeed)} + {Fmt(tiltPhase)})))");
				scaleXAnim.SetReferenceParameter("p", _props);
				visual.StartAnimation("Scale.X", scaleXAnim);

				var scaleYAnim = _compositor.CreateExpressionAnimation(baseScaleExpr);
				scaleYAnim.SetReferenceParameter("p", _props);
				visual.StartAnimation("Scale.Y", scaleYAnim);

				var rotAnim = _compositor.CreateExpressionAnimation(
					$"p.Time * {Fmt(rotSpeed)} + {Fmt(rotPhase)}");
				rotAnim.SetReferenceParameter("p", _props);
				visual.StartAnimation("RotationAngle", rotAnim);
			}
			else
			{
				var scaleAnim = _compositor.CreateExpressionAnimation(baseScaleExpr);
				scaleAnim.SetReferenceParameter("p", _props);
				visual.StartAnimation("Scale.X", scaleAnim);
				visual.StartAnimation("Scale.Y", scaleAnim);
			}

			// Smooth fade-in/out across lifecycle u, far horizon, and near-camera lens dissolve.
			string opacityExpr =
				$"{Fmt(alphaBase)} * " +
				$"Clamp({uExpr} / 0.12, 0.0, 1.0) * " +
				$"Clamp((1.0 - {uExpr}) / 0.14, 0.0, 1.0) * " +
				$"Clamp(({Fmt(ZFar)} - ({zExpr})) / 0.55, 0.0, 1.0) * " +
				$"Clamp((({zExpr}) - {Fmt(ZNear)}) / 0.34, 0.0, 1.0)";
			var opacityAnim = _compositor.CreateExpressionAnimation(opacityExpr);
			opacityAnim.SetReferenceParameter("p", _props);
			visual.StartAnimation("Opacity", opacityAnim);

			_flakeVisuals.Add(visual);
			children.InsertAtTop(visual);
		}
	}

	private void ApplyPauseState()
	{
		if (!_compositionReady || _rootVisual is null || _props is null)
			return;

		if (_paused || !IsLoaded)
		{
			StopClock();
			_rootVisual.IsVisible = false;
		}
		else
		{
			_rootVisual.IsVisible = true;
			StartClock(_pausedTime);
		}
	}

	private void StartClock(float startValue)
	{
		if (_compositor is null || _props is null)
			return;

		var linear = _compositor.CreateLinearEasingFunction();
		var clockAnim = _compositor.CreateScalarKeyFrameAnimation();
		clockAnim.InsertKeyFrame(0f, startValue, linear);
		clockAnim.InsertKeyFrame(1f, startValue + ClockDurationSeconds, linear);
		clockAnim.Duration = TimeSpan.FromSeconds(ClockDurationSeconds);
		clockAnim.IterationBehavior = AnimationIterationBehavior.Forever;

		_props.StartAnimation("Time", clockAnim);
	}

	private void StopClock()
	{
		if (_props is null)
			return;

		if (_props.TryGetScalar("Time", out float currentTime) == CompositionGetValueStatus.Succeeded)
			_pausedTime = currentTime;

		_props.StopAnimation("Time");
	}

	private void BakeAllSurfaces()
	{
		if (_canvasDevice is null)
			return;

		Color baseColor = _useLightTint ? LightThemeFlakeColor : DarkThemeFlakeColor;

		for (int i = 0; i < SpriteCount; i++)
		{
			CompositionDrawingSurface? sharpSurface = _sharpSurfaces[i];
			CompositionDrawingSurface? blurredSurface = _blurredSurfaces[i];
			if (sharpSurface is null || blurredSurface is null)
				continue;

			using var tempSharp = new CanvasRenderTarget(_canvasDevice, SpriteSize, SpriteSize, SpriteDpi);
			using (CanvasDrawingSession tempDs = tempSharp.CreateDrawingSession())
			{
				tempDs.Clear(Colors.Transparent);
				tempDs.Transform = Matrix3x2.CreateTranslation(SpriteHalf, SpriteHalf);
				DrawSpriteShape(_canvasDevice, tempDs, i, SpriteHalf, baseColor);
				tempDs.Transform = Matrix3x2.Identity;
			}

			using (CanvasDrawingSession sharpDs = CanvasComposition.CreateDrawingSession(sharpSurface))
			{
				sharpDs.Clear(Colors.Transparent);
				sharpDs.DrawImage(tempSharp);
			}

			using var blur = new GaussianBlurEffect
			{
				Source = tempSharp,
				BlurAmount = i == BokehIndex ? 2.0f : 2.4f,
				BorderMode = EffectBorderMode.Soft
			};
			using (CanvasDrawingSession blurDs = CanvasComposition.CreateDrawingSession(blurredSurface))
			{
				blurDs.Clear(Colors.Transparent);
				blurDs.DrawImage(blur);
			}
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

	private float NextFloat() => (float)_random.NextDouble();

	private static string Fmt(float value) => value.ToString("0.####", CultureInfo.InvariantCulture);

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
		Loaded -= OnLoaded;
		Unloaded -= OnUnloaded;
		SizeChanged -= OnSizeChanged;
		ActualThemeChanged -= OnActualThemeChanged;

		StopClock();

		if (_rootVisual is not null)
		{
			_rootVisual.Children.RemoveAll();
			ElementCompositionPreview.SetElementChildVisual(this, null);
		}

		foreach (SpriteVisual visual in _flakeVisuals)
			visual.Dispose();
		_flakeVisuals.Clear();

		for (int i = 0; i < SpriteCount; i++)
		{
			_sharpBrushes[i]?.Dispose();
			_sharpBrushes[i] = null;
			_blurredBrushes[i]?.Dispose();
			_blurredBrushes[i] = null;
			_sharpSurfaces[i]?.Dispose();
			_sharpSurfaces[i] = null;
			_blurredSurfaces[i]?.Dispose();
			_blurredSurfaces[i] = null;
		}

		_rootVisual?.Dispose();
		_rootVisual = null;
		_props?.Dispose();
		_props = null;
		_graphicsDevice?.Dispose();
		_graphicsDevice = null;
		_canvasDevice = null; // Shared device — do not dispose.
		_compositor = null;
	}
}
