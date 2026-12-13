using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VideoShelf;

/// <summary>
/// 画面のデザイン（標準／ガラス）。XAML のスタイルから
/// {Binding IsGlass, Source={x:Static local:DesignState.Current}} で見て、ガラスのときだけ見た目を変える。
/// 標準のときは今までの見た目のまま（何も足さない）。
/// </summary>
public sealed class DesignState : INotifyPropertyChanged
{
    public static DesignState Current { get; } = new();
    public const string Standard = "Standard";
    public const string Glass = "Glass";
    /// <summary>ガラス（屈折あり）：Glass の見た目に加え、一覧がリボンの下を流れ、板の後ろが曲がって見える。</summary>
    public const string GlassLens = "GlassLens";

    bool _isLens;
    /// <summary>屈折ありか（このときは IsGlass も true）。</summary>
    public bool IsLens
    {
        get => _isLens;
        set { if (_isLens == value) return; _isLens = value; PropertyChanged?.Invoke(this, new(nameof(IsLens))); }
    }

    bool _isLensStacked;
    /// <summary>屈折ありで、リボンとパンくずが2段とも出ているか（このときは2段で1枚の板に見せる）。</summary>
    public bool IsLensStacked
    {
        get => _isLensStacked;
        set { if (_isLensStacked == value) return; _isLensStacked = value; PropertyChanged?.Invoke(this, new(nameof(IsLensStacked))); }
    }

    bool _isGlass;
    public bool IsGlass
    {
        get => _isGlass;
        set { if (_isGlass == value) return; _isGlass = value; PropertyChanged?.Invoke(this, new(nameof(IsGlass))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// ガラスのデザインで使う色と背景を作る（ライト／ダークとアクセント色に合わせる）。
/// 背景のにじんだ光は、小さな画像に一度だけ描いて引き伸ばす
/// （スクロールのたびにぼかしやグラデーションを描き直さず、ソフトウェア描画でも軽いように）。
/// </summary>
public static class GlassPalette
{
    /// <summary>ウィンドウのリソースに、ガラス用のブラシ（GlassFill など）と背景（GlassAmbientBrush）を入れる。</summary>
    public static void Apply(ResourceDictionary res, bool dark, Color accent)
    {
        res["GlassFill"] = Frozen(new SolidColorBrush(dark ? Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x9E, 0xFF, 0xFF, 0xFF)));
        res["GlassFillStrong"] = Frozen(new SolidColorBrush(dark ? Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF)));
        res["GlassTileFill"] = Frozen(new SolidColorBrush(dark ? Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x6E, 0xFF, 0xFF, 0xFF)));
        // 縁：上は光が当たって明るく、下はわずかに沈む（ガラスの厚みに見せる）
        var rim = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(dark ? (byte)0x5C : (byte)0xF2, 0xFF, 0xFF, 0xFF), 0));
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(dark ? (byte)0x1A : (byte)0x66, 0xFF, 0xFF, 0xFF), 0.45));
        rim.GradientStops.Add(new GradientStop(dark ? Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1F, 0x00, 0x00, 0x00), 1));
        res["GlassRim"] = Frozen(rim);
        res["GlassAmbientBrush"] = Frozen(new ImageBrush(Ambient(dark, accent)) { Stretch = Stretch.Fill });
        LiquidGlassBackdrop.SetPalette(dark);
    }

    /// <summary>背景：落ち着いた地の色に、アクセント色とその反対寄りの色の光を大きくにじませる。</summary>
    static BitmapSource Ambient(bool dark, Color accent)
    {
        const int W = 320, H = 200;
        var baseColor = dark ? Color.FromRgb(0x16, 0x17, 0x1C) : Color.FromRgb(0xEE, 0xF0, 0xF5);
        var a1 = Mix(accent, dark ? Colors.Black : Colors.White, dark ? 0.15 : 0.35);
        var a2 = Mix(RotateHue(accent, 150), dark ? Colors.Black : Colors.White, dark ? 0.25 : 0.45);
        var a3 = Mix(RotateHue(accent, -40), dark ? Colors.Black : Colors.White, dark ? 0.2 : 0.4);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(baseColor), null, new Rect(0, 0, W, H));
            Blob(dc, a1, dark ? 0.55 : 0.60, new Point(W * 0.10, H * 0.05), W * 0.75, H * 0.95);
            Blob(dc, a2, dark ? 0.35 : 0.45, new Point(W * 0.95, H * 0.25), W * 0.60, H * 0.85);
            Blob(dc, a3, dark ? 0.40 : 0.45, new Point(W * 0.55, H * 1.05), W * 0.80, H * 0.75);
        }
        var bmp = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        bmp.Freeze();
        return bmp;
    }

    static void Blob(DrawingContext dc, Color c, double strength, Point center, double rx, double ry)
    {
        var g = new RadialGradientBrush { Center = new Point(0.5, 0.5), GradientOrigin = new Point(0.5, 0.5), RadiusX = 0.5, RadiusY = 0.5 };
        // 端に向かって同じ色のまま透明にする（途中が灰色っぽく濁らないように）
        g.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(255 * strength), c.R, c.G, c.B), 0));
        g.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(255 * strength * 0.45), c.R, c.G, c.B), 0.45));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1));
        dc.DrawRectangle(g, null, new Rect(center.X - rx, center.Y - ry, rx * 2, ry * 2));
    }

    static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    static Color RotateHue(Color c, double degrees)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        double h = d == 0 ? 0 : max == r ? 60 * (((g - b) / d) % 6) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        double s = max == 0 ? 0 : d / max, v = max;
        if (s < 0.25) { s = 0.45; v = Math.Max(v, 0.75); } // 灰色っぽいアクセントでも色が出るように
        h = ((h + degrees) % 360 + 360) % 360;
        double cc = v * s, x = cc * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - cc;
        (double R, double G, double B) = h switch
        {
            < 60 => (cc, x, 0.0), < 120 => (x, cc, 0.0), < 180 => (0.0, cc, x),
            < 240 => (0.0, x, cc), < 300 => (x, 0.0, cc), _ => (cc, 0.0, x),
        };
        return Color.FromRgb((byte)((R + m) * 255), (byte)((G + m) * 255), (byte)((B + m) * 255));
    }

    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }
}
