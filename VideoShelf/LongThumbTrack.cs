using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace VideoShelf;

/// <summary>
/// スクロールバーの溝（縦）。ファイルが多くても、つまみを <see cref="MinThumbLength"/> より短くしない。
/// WPF の Track は Windows の設定で決まる最小（8 ほど）でつまみの位置を計算するので、つまみに MinHeight を付けるだけでは
/// 端まで行かなくなる。並べ方と「動かした距離 → 値」の計算を、同じ最小の長さで行う。
/// </summary>
public sealed class LongThumbTrack : Track
{
    public static readonly DependencyProperty MinThumbLengthProperty = DependencyProperty.Register(
        nameof(MinThumbLength), typeof(double), typeof(LongThumbTrack),
        new FrameworkPropertyMetadata(40.0, FrameworkPropertyMetadataOptions.AffectsArrange));

    /// <summary>つまみの最小の長さ。</summary>
    public double MinThumbLength
    {
        get => (double)GetValue(MinThumbLengthProperty);
        set => SetValue(MinThumbLengthProperty, value);
    }

    /// <summary>つまみ 1 ピクセルあたりの値（つまみが動ける範囲が無ければ NaN）。</summary>
    double _density = double.NaN;
    double _thumbCenter;

    bool UsesOwnLayout => Orientation == Orientation.Vertical && !double.IsNaN(ViewportSize);

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (!UsesOwnLayout) return base.ArrangeOverride(arrangeSize);

        double range = Math.Max(0, Maximum - Minimum);
        double offset = Math.Clamp(Value - Minimum, 0, range);
        double trackLength = arrangeSize.Height;
        double viewport = Math.Max(0, ViewportSize);
        double extent = range + viewport;
        double thumbLength = extent > 0 ? trackLength * viewport / extent : trackLength;
        thumbLength = Math.Clamp(Math.Max(thumbLength, MinThumbLength), 0, trackLength);
        double remaining = trackLength - thumbLength;
        double before = range > 0 ? remaining * offset / range : 0; // 値が小さい側のボタンの長さ
        double after = remaining - before;

        // 上から並べる。IsDirectionReversed（縦のスクロールバーの普通の向き）なら、上が値の小さい側
        var top = IsDirectionReversed ? DecreaseRepeatButton : IncreaseRepeatButton;
        var bottom = IsDirectionReversed ? IncreaseRepeatButton : DecreaseRepeatButton;
        double topLength = IsDirectionReversed ? before : after;
        double width = arrangeSize.Width;
        top?.Arrange(new Rect(0, 0, width, topLength));
        Thumb?.Arrange(new Rect(0, topLength, width, thumbLength));
        bottom?.Arrange(new Rect(0, topLength + thumbLength, width, Math.Max(0, trackLength - topLength - thumbLength)));

        _density = remaining > 0 ? range / remaining : double.NaN;
        _thumbCenter = topLength + thumbLength / 2;
        return arrangeSize;
    }

    public override double ValueFromDistance(double horizontal, double vertical)
    {
        if (!UsesOwnLayout) return base.ValueFromDistance(horizontal, vertical);
        if (double.IsNaN(_density)) return 0;
        return (IsDirectionReversed ? 1 : -1) * vertical * _density;
    }

    public override double ValueFromPoint(Point pt)
    {
        if (!UsesOwnLayout) return base.ValueFromPoint(pt);
        return Math.Clamp(Value + ValueFromDistance(0, pt.Y - _thumbCenter), Minimum, Maximum);
    }
}
