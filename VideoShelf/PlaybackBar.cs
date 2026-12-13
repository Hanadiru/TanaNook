using System.Windows;
using System.Windows.Media;

namespace VideoShelf;

/// <summary>
/// サムネイルの下端に出す、動画の再生位置のバー（左端 0% → 右端 100%）。
/// 途中まで見た動画は見たところまで色を付け、最後まで見た動画は全体を落ち着いた色で埋める。どちらでもなければ何も描かない。
/// サムネイルと同じ大きさに重ね、角丸に合わせて切り抜く（クリックなどは下のサムネイルへ通す）。
/// </summary>
public sealed class PlaybackBar : FrameworkElement
{
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(PlaybackBar), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty WatchedProperty = DependencyProperty.Register(
        nameof(Watched), typeof(bool), typeof(PlaybackBar), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty InProgressProperty = DependencyProperty.Register(
        nameof(InProgress), typeof(bool), typeof(PlaybackBar), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(double), typeof(PlaybackBar), new FrameworkPropertyMetadata(6.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BarHeightProperty = DependencyProperty.Register(
        nameof(BarHeight), typeof(double), typeof(PlaybackBar), new FrameworkPropertyMetadata(4.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>0～1。</summary>
    public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    public bool Watched { get => (bool)GetValue(WatchedProperty); set => SetValue(WatchedProperty, value); }
    public bool InProgress { get => (bool)GetValue(InProgressProperty); set => SetValue(InProgressProperty, value); }
    public double CornerRadius { get => (double)GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }
    public double BarHeight { get => (double)GetValue(BarHeightProperty); set => SetValue(BarHeightProperty, value); }

    static readonly Brush Track = Frozen(Color.FromArgb(0x99, 0x20, 0x20, 0x20));
    static readonly Brush Fill = Frozen(Color.FromRgb(0xE8, 0x3A, 0x3A));          // 途中：はっきりした赤
    static readonly Brush WatchedFill = Frozen(Color.FromArgb(0xB0, 0xC8, 0xC8, 0xC8)); // 見終わった：控えめな灰色

    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    public PlaybackBar()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        bool progress = InProgress && Progress > 0;
        if (!progress && !Watched) return;
        double bar = Math.Min(BarHeight, h);
        double r = CornerRadius;
        // サムネイルの角丸に合わせて切り抜く（下の角でバーがはみ出さない）
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h), r, r));
        var rect = new Rect(0, h - bar, w, bar);
        dc.DrawRectangle(Track, null, rect);
        if (progress)
            dc.DrawRectangle(Fill, null, new Rect(0, h - bar, Math.Max(2, w * Math.Clamp(Progress, 0, 1)), bar));
        else
            dc.DrawRectangle(WatchedFill, null, rect);
        dc.Pop();
    }
}
