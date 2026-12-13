using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace VideoShelf;

/// <summary>
/// ガラス（屈折あり）の板を描く画面効果。中身は Shaders/LiquidGlass.hlsl（ps_2_0。ソフトウェア描画でも動く）。
/// </summary>
public sealed class LiquidGlassEffect : ShaderEffect
{
    static readonly PixelShader Shader = CreateShader();

    static PixelShader CreateShader()
    {
        var ps = new PixelShader { UriSource = new Uri("pack://application:,,,/TanaNook;component/Shaders/LiquidGlass.ps", UriKind.Absolute) };
        ps.Freeze();
        return ps;
    }

    public static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty("Input", typeof(LiquidGlassEffect), 0);
    /// <summary>x,y: 大きさ（DIP）、z: 角丸の半径、w: 板の外側の余白。</summary>
    public static readonly DependencyProperty SizeRadiusProperty = DependencyProperty.Register(nameof(SizeRadius), typeof(Point4D),
        typeof(LiquidGlassEffect), new UIPropertyMetadata(new Point4D(100, 40, 16, 16), PixelShaderConstantCallback(0)));
    /// <summary>x: 曲げる量（DIP）、y: 曲げる帯の幅（DIP）、z: 縁の光の強さ、w: 影の濃さ。</summary>
    public static readonly DependencyProperty LensProperty = DependencyProperty.Register(nameof(Lens), typeof(Point4D),
        typeof(LiquidGlassEffect), new UIPropertyMetadata(new Point4D(8, 10, 0.2, 0.1), PixelShaderConstantCallback(1)));
    /// <summary>rgb: 板の色（0〜1）、w: 混ぜる量。</summary>
    public static readonly DependencyProperty TintProperty = DependencyProperty.Register(nameof(Tint), typeof(Point4D),
        typeof(LiquidGlassEffect), new UIPropertyMetadata(new Point4D(1, 1, 1, 0.2), PixelShaderConstantCallback(2)));

    public LiquidGlassEffect()
    {
        PixelShader = Shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(SizeRadiusProperty);
        UpdateShaderValue(LensProperty);
        UpdateShaderValue(TintProperty);
    }

    public Brush Input { get => (Brush)GetValue(InputProperty); set => SetValue(InputProperty, value); }
    public Point4D SizeRadius { get => (Point4D)GetValue(SizeRadiusProperty); set => SetValue(SizeRadiusProperty, value); }
    public Point4D Lens { get => (Point4D)GetValue(LensProperty); set => SetValue(LensProperty, value); }
    public Point4D Tint { get => (Point4D)GetValue(TintProperty); set => SetValue(TintProperty, value); }
}

/// <summary>
/// 浮いたガラスの板（リボンなど）の後ろに敷く「屈折するガラス」。
/// 板を囲む Border の中（一番下）に置くと、板より Inset だけ広い範囲の後ろの画面
/// （背景の光 AmbientSource と一覧 ContentSource）を写し、少しぼかしてから LiquidGlassEffect で曲げる。
/// 位置と大きさは板に合わせて自分で決める（XAML では Grid の全部の列にまたがらせて置くだけ）。
/// </summary>
public sealed class LiquidGlassBackdrop : Grid
{
    /// <summary>板の外側に余分に写す幅（縁の外の景色を内側に引き込むため。曲げる量より大きくする）。</summary>
    public const double Inset = 18;

    public static readonly DependencyProperty AmbientSourceProperty = DependencyProperty.Register(nameof(AmbientSource), typeof(Visual),
        typeof(LiquidGlassBackdrop), new PropertyMetadata(null, (d, _) => ((LiquidGlassBackdrop)d).AttachSources()));
    public static readonly DependencyProperty ContentSourceProperty = DependencyProperty.Register(nameof(ContentSource), typeof(Visual),
        typeof(LiquidGlassBackdrop), new PropertyMetadata(null, (d, _) => ((LiquidGlassBackdrop)d).AttachSources()));
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(nameof(Radius), typeof(double),
        typeof(LiquidGlassBackdrop), new PropertyMetadata(16.0));

    public Visual? AmbientSource { get => (Visual?)GetValue(AmbientSourceProperty); set => SetValue(AmbientSourceProperty, value); }
    public Visual? ContentSource { get => (Visual?)GetValue(ContentSourceProperty); set => SetValue(ContentSourceProperty, value); }
    public double Radius { get => (double)GetValue(RadiusProperty); set => SetValue(RadiusProperty, value); }

    /// <summary>板を下へ延ばす長さ（DIP）。すぐ下の帯（パンくず）と1枚の板にするときに使う。</summary>
    public static readonly DependencyProperty ExtendBottomProperty = DependencyProperty.Register(nameof(ExtendBottom), typeof(double),
        typeof(LiquidGlassBackdrop), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double ExtendBottom { get => (double)GetValue(ExtendBottomProperty); set => SetValue(ExtendBottomProperty, value); }

    /// <summary>ライト／ダークで変える値（GlassPalette.Apply が入れる）。</summary>
    public static Point4D LensParams { get; private set; } = new(8, 10, 0.22, 0.07);
    public static Point4D TintParams { get; private set; } = new(1, 1, 1, 0.22);
    static event Action? PaletteChanged;

    public static void SetPalette(bool dark)
    {
        // 曲げる量＋ぼかしの幅は Inset より小さく（板の外の何もない所を写さない）
        LensParams = dark ? new Point4D(8, 10, 0.10, 0.22) : new Point4D(8, 10, 0.22, 0.07);
        TintParams = dark ? new Point4D(0.09, 0.10, 0.13, 0.62) : new Point4D(1, 1, 1, 0.55);
        PaletteChanged?.Invoke();
    }

    readonly VisualBrush _ambientBrush = NewBrush();
    readonly VisualBrush _contentBrush = NewBrush();
    readonly LiquidGlassEffect _lens = new();
    Rect _lastAmbient = Rect.Empty, _lastContent = Rect.Empty;
    Size _lastSize;
    Thickness _lastMargin;

    static VisualBrush NewBrush() => new()
    {
        ViewboxUnits = BrushMappingMode.Absolute,
        Stretch = Stretch.Fill,
        AlignmentX = AlignmentX.Left,
        AlignmentY = AlignmentY.Top,
    };

    public LiquidGlassBackdrop()
    {
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = false;
        // 後ろの画面を写して少しぼかす（すりガラスの粒子感）。曲げるのはこの外側の効果
        var blurHost = new Grid { Effect = new BlurEffect { Radius = 9, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance } };
        blurHost.Children.Add(new Rectangle { Fill = _ambientBrush });
        blurHost.Children.Add(new Rectangle { Fill = _contentBrush });
        Children.Add(blurHost);
        Effect = _lens;
        ApplyPalette();
        Loaded += (_, _) => { PaletteChanged += ApplyPalette; LayoutUpdated += OnLayoutUpdated; ApplyPalette(); AttachSources(); };
        Unloaded += (_, _) => { PaletteChanged -= ApplyPalette; LayoutUpdated -= OnLayoutUpdated; AttachSources(); };
        IsVisibleChanged += (_, _) => AttachSources();
    }

    /// <summary>
    /// 見えている間だけ後ろの画面を写す。隠れても写す先をつないだままだと、
    /// 一覧が変わるたびに写し直す処理が残って重くなる（ほかのデザインに戻しても）。
    /// </summary>
    void AttachSources()
    {
        bool on = IsVisible && IsLoaded;
        var ambient = on ? AmbientSource : null;
        var content = on ? ContentSource : null;
        if (_ambientBrush.Visual != ambient) _ambientBrush.Visual = ambient;
        if (_contentBrush.Visual != content) _contentBrush.Visual = content;
        if (!on) { _lastAmbient = _lastContent = Rect.Empty; }
    }

    void ApplyPalette()
    {
        _lens.Lens = LensParams;
        _lens.Tint = TintParams;
    }

    void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (!IsVisible) return;
        // 置き場所の Border（板）の余白・縁の分と Inset だけ外へ広げる
        if (Parent is FrameworkElement host && FindBorder(host) is Border bar)
        {
            var pad = bar.Padding; var bt = bar.BorderThickness;
            var m = new Thickness(-(pad.Left + bt.Left + Inset), -(pad.Top + bt.Top + Inset),
                                  -(pad.Right + bt.Right + Inset), -(pad.Bottom + bt.Bottom + Inset + ExtendBottom));
            if (m != _lastMargin) { _lastMargin = m; Margin = m; return; } // 次のレイアウトで続き
            double r = bar.CornerRadius.TopLeft;
            if (Math.Abs(r - Radius) > 0.01) Radius = r;
        }
        var size = RenderSize;
        if (size.Width < 1 || size.Height < 1) return;
        if (size != _lastSize)
        {
            _lastSize = size;
            _lens.SizeRadius = new Point4D(size.Width, size.Height, Radius, Inset);
        }
        UpdateViewbox(_ambientBrush, AmbientSource, ref _lastAmbient);
        UpdateViewbox(_contentBrush, ContentSource, ref _lastContent);
    }

    void UpdateViewbox(VisualBrush brush, Visual? source, ref Rect last)
    {
        if (source == null) return;
        try
        {
            var rect = TransformToVisual(source).TransformBounds(new Rect(RenderSize));
            if (rect == last) return;
            last = rect;
            brush.Viewbox = rect;
        }
        catch (InvalidOperationException) { } // まだ同じ画面につながっていない
    }

    static Border? FindBorder(DependencyObject d)
    {
        for (int i = 0; d != null && i < 4; i++, d = VisualTreeHelper.GetParent(d))
            if (d is Border b) return b;
        return null;
    }
}
