using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace VideoShelf;

/// <summary>
/// 同じ大きさのタイルを折り返して並べる、仮想化対応のパネル。
/// 画面に見えている行（＋前後1行）のタイルだけを生成するので、数万件でも軽い。
/// VirtualizingPanel.VirtualizationMode="Recycling" なら、見えなくなったタイルを捨てずに次に見えるファイルに使い回す
/// （タイルを一から作るのは重く、ファイルが多い一覧でスクロールバーを動かすと画面が遅れてついてくるため）。
/// 余った横幅は列の間に均等に配分する。
/// </summary>
public sealed class VirtualizingTilePanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(
        nameof(ItemWidth), typeof(double), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(200.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight), typeof(double), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(200.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    /// <summary>true なら余った横幅を列の間に配らず、タイルを拡大して隙間なく敷き詰める（縦横比は保つ）。</summary>
    public static readonly DependencyProperty StretchTilesProperty = DependencyProperty.Register(
        nameof(StretchTiles), typeof(bool), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public bool StretchTiles
    {
        get => (bool)GetValue(StretchTilesProperty);
        set => SetValue(StretchTilesProperty, value);
    }

    /// <summary>
    /// 一番上の行の上に空ける高さ（スクロールする中身の一部）。ガラス（屈折あり）で一覧をリボンの下まで流すとき、
    /// 一番上にいるときはリボンに隠れない位置から並べ、スクロールするとリボンの下を通るようにする。標準は 0。
    /// </summary>
    public static readonly DependencyProperty TopInsetProperty = DependencyProperty.Register(
        nameof(TopInset), typeof(double), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double TopInset
    {
        get => (double)GetValue(TopInsetProperty);
        set => SetValue(TopInsetProperty, value);
    }

    int _columns = 1;
    double _tileW = 200, _tileH = 200;   // 実際に並べるタイルの大きさ
    Size _extent;
    Size _viewport;
    Point _offset;

    int ItemCount => ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;

    /// <summary>使い回し待ちのタイル（並びに入れたまま隠しておく。外して入れ直すと重いため）。</summary>
    readonly HashSet<UIElement> _pool = [];

    ItemsControl? Owner => ItemsControl.GetItemsOwner(this);

    bool Recycling => Owner is { } owner && GetVirtualizationMode(owner) == VirtualizationMode.Recycling
                      && ItemContainerGenerator is IRecyclingItemContainerGenerator;

    /// <summary>タイルが表しているファイルの番号（使い回し待ち・外れたものは -1）。</summary>
    int IndexOf(UIElement child) =>
        _pool.Contains(child) ? -1 : Owner?.ItemContainerGenerator.IndexFromContainer(child) ?? -1;

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? ItemWidth : availableSize.Width;
        double height = double.IsInfinity(availableSize.Height) ? ItemHeight * 4 : availableSize.Height;

        int count = ItemCount;
        _columns = Math.Max(1, (int)(width / ItemWidth));
        if (StretchTiles)
        {
            _tileW = Math.Floor(width / _columns);
            _tileH = Math.Floor(ItemHeight * _tileW / ItemWidth);
        }
        else
        {
            _tileW = ItemWidth;
            _tileH = ItemHeight;
        }
        int rows = (count + _columns - 1) / _columns;
        double top = TopInset;
        UpdateScrollInfo(new Size(width, height), new Size(width, top + rows * _tileH));

        // 見えている範囲。少しずつスクロールしているときは前後1行も用意しておく（出てくるときに一瞬空かないように）。
        // 画面1枚分以上一気に動いたとき（スクロールバーを大きく動かしたとき）は、見えている分だけ作る
        bool jumped = Math.Abs(_offset.Y - _lastMeasuredOffset) >= _viewport.Height;
        _lastMeasuredOffset = _offset.Y;
        int extra = jumped ? 0 : 1;
        int firstRow = Math.Max(0, (int)Math.Floor((_offset.Y - top) / _tileH) - extra);
        int lastRow = (int)Math.Floor((_offset.Y - top + _viewport.Height) / _tileH) + extra;
        int first = Math.Min(count, firstRow * _columns);
        int last = Math.Min(count - 1, (lastRow + 1) * _columns - 1);

        // UIElementCollection を触っておかないと ItemContainerGenerator が null のことがある
        _ = InternalChildren;
        var generator = ItemContainerGenerator;

        // 先に、見えなくなったタイルを使い回しに回す（このあと作るタイルに使える）
        CleanUpItems(first, last);

        if (count > 0 && first <= last)
        {
            var startPos = generator.GeneratorPositionFromIndex(first);
            using (generator.StartAt(startPos, GeneratorDirection.Forward, allowStartAtRealizedItem: true))
            {
                for (int i = first; i <= last; i++)
                {
                    var child = (UIElement)generator.GenerateNext(out bool isNew);
                    if (_pool.Remove(child))
                    {
                        // 使い回し：隠していたものを出して、このファイル用に整える
                        child.Visibility = Visibility.Visible;
                        generator.PrepareItemContainer(child);
                    }
                    else if (isNew || VisualTreeHelper.GetParent(child) != this)
                    {
                        if (VisualTreeHelper.GetParent(child) != this) AddInternalChild(child);
                        generator.PrepareItemContainer(child);
                    }
                    child.Measure(new Size(_tileW, _tileH));
                }
            }
        }
        return new Size(width, height);
    }

    double _lastMeasuredOffset = double.NaN;

    protected override Size ArrangeOverride(Size finalSize)
    {
        double cellWidth = finalSize.Width / _columns;            // 余白を列間に配分
        double inset = Math.Max(0, (cellWidth - _tileW) / 2);
        double top = TopInset;

        foreach (UIElement child in InternalChildren)
        {
            int index = IndexOf(child);
            if (index < 0) { child.Arrange(new Rect(0, 0, 0, 0)); continue; } // 使い回し待ち（隠してある）
            int row = index / _columns;
            int col = index % _columns;
            child.Arrange(new Rect(
                col * cellWidth + inset,
                top + row * _tileH - _offset.Y,
                _tileW, _tileH));
        }
        return finalSize;
    }

    void CleanUpItems(int first, int last)
    {
        var generator = ItemContainerGenerator;
        bool recycle = Recycling;
        for (int i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var child = InternalChildren[i];
            if (_pool.Contains(child)) continue;
            int index = Owner?.ItemContainerGenerator.IndexFromContainer(child) ?? -1;
            if (index >= first && index <= last) continue;
            if (index < 0)
            {
                // ファイルの一覧が変わって、どのファイルのものでもなくなったタイル
                RemoveInternalChildRange(i, 1);
                continue;
            }
            // 読み込み前に画面から外れたサムネイルは読まない（通り過ぎただけのタイルの分）
            ((child as FrameworkElement)?.DataContext as VideoItem)?.CancelThumbnailRequest();
            var pos = generator.GeneratorPositionFromIndex(index);
            if (recycle)
            {
                ((IRecyclingItemContainerGenerator)generator).Recycle(pos, 1);
                child.Visibility = Visibility.Collapsed;
                _pool.Add(child);
            }
            else
            {
                generator.Remove(pos, 1);
                RemoveInternalChildRange(i, 1);
            }
        }
    }

    protected override void OnClearChildren()
    {
        base.OnClearChildren();
        _pool.Clear();
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
            case NotifyCollectionChangedAction.Move:
                // 並びの中の位置とファイルの番号は対応していない（使い回し待ちを並びに残している）ので、
                // どのファイルのものでもなくなったタイルを探して外す
                for (int i = InternalChildren.Count - 1; i >= 0; i--)
                {
                    var child = InternalChildren[i];
                    if (!_pool.Contains(child) && Owner?.ItemContainerGenerator.IndexFromContainer(child) < 0) RemoveInternalChildRange(i, 1);
                }
                break;
            case NotifyCollectionChangedAction.Reset:
                // 使い回し待ちは手放す（一覧が作り直されたので、溜めておくと増える一方になる）
                for (int i = InternalChildren.Count - 1; i >= 0; i--)
                    if (_pool.Contains(InternalChildren[i])) RemoveInternalChildRange(i, 1);
                _pool.Clear();
                // 並び替え・絞り込み後は先頭へ
                _offset.Y = 0;
                ScrollOwner?.InvalidateScrollInfo();
                break;
        }
        base.OnItemsChanged(sender, args);
    }

    /// <summary>
    /// 四角（パネル内容の座標。Y はスクロール位置込み）に重なるタイルの番号を小さい順に返す。
    /// まだ生成していないタイルも、並び方から計算して含める（ドラッグでの範囲選択用）。
    /// </summary>
    public List<int> IndicesInRect(Rect rect)
    {
        var result = new List<int>();
        int count = ItemCount;
        if (count == 0 || rect.IsEmpty) return result;
        double cellWidth = Math.Max(1, _viewport.Width / _columns);
        double inset = Math.Max(0, (cellWidth - _tileW) / 2);
        const double margin = 4; // タイルの外側の余白（そこだけに触れても選ばない）
        rect.Offset(0, -TopInset); // 一番上の空き（ガラスの屈折あり）の分

        int firstRow = Math.Max(0, (int)(rect.Top / _tileH));
        int lastRow = (int)(rect.Bottom / _tileH);
        for (int row = firstRow; row <= lastRow; row++)
        {
            double top = row * _tileH + margin, bottom = (row + 1) * _tileH - margin;
            if (bottom < rect.Top || top > rect.Bottom) continue;
            for (int col = 0; col < _columns; col++)
            {
                int index = row * _columns + col;
                if (index >= count) return result;
                double left = col * cellWidth + inset + margin, right = left + _tileW - margin * 2;
                if (right < rect.Left || left > rect.Right) continue;
                result.Add(index);
            }
        }
        return result;
    }

    /// <summary>キーボード操作や ScrollIntoView で、まだ生成されていない項目を表示する。</summary>
    protected override void BringIndexIntoView(int index)
    {
        if (index < 0 || index >= ItemCount) return;
        ScrollRowIntoView(index / Math.Max(1, _columns));
        UpdateLayout();
    }

    void ScrollRowIntoView(int row)
    {
        // 上の空きの高さ分はリボンに隠れているので、そこより下に見えるようにする
        double top = TopInset + row * _tileH;
        if (top < _offset.Y + TopInset) SetVerticalOffset(top - TopInset);
        else if (top + _tileH > _offset.Y + _viewport.Height) SetVerticalOffset(top + _tileH - _viewport.Height);
    }

    void UpdateScrollInfo(Size viewport, Size extent)
    {
        if (viewport == _viewport && extent == _extent) return;
        _viewport = viewport;
        _extent = extent;
        _offset.Y = Math.Max(0, Math.Min(_offset.Y, _extent.Height - _viewport.Height));
        ScrollOwner?.InvalidateScrollInfo();
    }

    // ================= IScrollInfo =================

    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => 0;
    public double VerticalOffset => _offset.Y;
    public ScrollViewer? ScrollOwner { get; set; }

    double LineStep => Math.Max(32, _tileH / 4);
    double WheelStep => Math.Max(48, _tileH * 0.6);

    public void LineUp() => SetVerticalOffset(_offset.Y - LineStep);
    public void LineDown() => SetVerticalOffset(_offset.Y + LineStep);
    public void PageUp() => SetVerticalOffset(_offset.Y - _viewport.Height);
    public void PageDown() => SetVerticalOffset(_offset.Y + _viewport.Height);
    public void MouseWheelUp() => SetVerticalOffset(_offset.Y - WheelStep);
    public void MouseWheelDown() => SetVerticalOffset(_offset.Y + WheelStep);
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void SetHorizontalOffset(double offset) { }

    public void SetVerticalOffset(double offset)
    {
        offset = Math.Max(0, Math.Min(offset, _extent.Height - _viewport.Height));
        if (Math.Abs(offset - _offset.Y) < 0.1) return;
        _offset.Y = offset;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        // visual が属する直下の子（タイル）を探す
        DependencyObject? d = visual;
        while (d != null && VisualTreeHelper.GetParent(d) != this) d = VisualTreeHelper.GetParent(d);
        if (d is UIElement child)
        {
            int index = IndexOf(child);
            if (index >= 0) ScrollRowIntoView(index / Math.Max(1, _columns));
        }
        return rectangle;
    }
}
