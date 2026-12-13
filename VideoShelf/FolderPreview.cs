using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace VideoShelf;

/// <summary>
/// フォルダのタイルに、中の動画のサムネイルを並べる部品。見せ方（Kind）を切り替えられる。
///  Grid4   : 4分割
///  MainSub : 代表1枚（大）＋サブ3枚
///  Film    : 代表1枚（大）＋下にフィルム帯4枚
///  Stack   : 代表1枚を前に、後ろに2枚を重ねる
///  Scrub   : 代表1枚を全面に。マウスを左右に動かすと中の動画をめくる
/// </summary>
public sealed class FolderPreview : Grid
{
    public static readonly DependencyProperty NodeProperty = DependencyProperty.Register(
        nameof(Node), typeof(FolderNode), typeof(FolderPreview),
        new PropertyMetadata(null, (d, _) => ((FolderPreview)d).Rebuild()));

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(string), typeof(FolderPreview),
        new PropertyMetadata("Scrub", (d, _) => ((FolderPreview)d).Rebuild()));

    /// <summary>「重ねたカード」の手前のカードの大きさ（タイルに対する割合）。</summary>
    public static readonly DependencyProperty StackScaleProperty = DependencyProperty.Register(
        nameof(StackScale), typeof(double), typeof(FolderPreview),
        new PropertyMetadata(0.8, (d, _) => { if (((FolderPreview)d).Kind == "Stack") ((FolderPreview)d).Rebuild(); }));

    public double StackScale
    {
        get => (double)GetValue(StackScaleProperty);
        set => SetValue(StackScaleProperty, value);
    }

    public FolderNode? Node
    {
        get => (FolderNode?)GetValue(NodeProperty);
        set => SetValue(NodeProperty, value);
    }

    public string Kind
    {
        get => (string)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    /// <summary>各見せ方で使うサムネイルの数（めくる表示は多め）。</summary>
    public static int PreviewCount(string kind) => kind switch
    {
        "Scrub" => 12,
        "Film" => 5,
        "Stack" => 3,
        _ => 4,
    };

    static readonly Brush Placeholder = Freeze(new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2D)));
    static readonly Brush Dim = Freeze(new SolidColorBrush(Color.FromArgb(0x55, 0, 0, 0)));
    static readonly Brush Dim2 = Freeze(new SolidColorBrush(Color.FromArgb(0x8C, 0, 0, 0)));
    static readonly Brush Edge = Freeze(new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)));
    static readonly Brush SegmentOn = Freeze(new SolidColorBrush(Colors.White));
    static readonly Brush SegmentOff = Freeze(new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF)));

    static Brush Freeze(Brush b) { b.Freeze(); return b; }

    // めくる表示の状態
    ImageBrush? _scrubBrush;
    UniformGrid? _segments;
    int _scrubIndex;

    public FolderPreview()
    {
        Background = Brushes.Transparent; // マウスの動きを受け取るため
    }

    IReadOnlyList<VideoItem> Items
    {
        get
        {
            var all = Node?.Previews ?? [];
            int n = Math.Min(all.Count, PreviewCount(Kind));
            return n == all.Count ? all : all.Take(n).ToList();
        }
    }

    void Rebuild()
    {
        Children.Clear();
        RowDefinitions.Clear();
        ColumnDefinitions.Clear();
        _scrubBrush = null;
        _segments = null;
        _scrubIndex = 0;

        var items = Items;
        if (items.Count == 0)
        {
            Children.Add(Thumb(null, new CornerRadius(6)));
            return;
        }

        switch (Kind)
        {
            case "Grid4": BuildGrid4(items); break;
            case "MainSub": BuildMainSub(items); break;
            case "Film": BuildFilm(items); break;
            case "Stack": BuildStack(items); break;
            default: BuildScrub(items); break;
        }
    }

    /// <summary>サムネイル1枚（読み込み前は暗い四角）。</summary>
    static Border Thumb(VideoItem? item, CornerRadius radius, Thickness margin = default)
    {
        var image = new Border { CornerRadius = radius };
        if (item != null)
        {
            var brush = new ImageBrush { Stretch = Stretch.UniformToFill };
            BindingOperations.SetBinding(brush, ImageBrush.ImageSourceProperty, new Binding(nameof(VideoItem.Thumbnail)) { Source = item });
            image.Background = brush;
        }
        return new Border { CornerRadius = radius, Margin = margin, Background = Placeholder, Child = image };
    }

    void Place(UIElement e, int row, int col, int rowSpan = 1, int colSpan = 1)
    {
        SetRow(e, row);
        SetColumn(e, col);
        SetRowSpan(e, rowSpan);
        SetColumnSpan(e, colSpan);
        Children.Add(e);
    }

    void BuildGrid4(IReadOnlyList<VideoItem> items)
    {
        var grid = new UniformGrid { Columns = items.Count >= 2 ? 2 : 1, Rows = items.Count >= 3 ? 2 : 1 };
        foreach (var v in items) grid.Children.Add(Thumb(v, new CornerRadius(4), new Thickness(1)));
        Children.Add(grid);
    }

    void BuildMainSub(IReadOnlyList<VideoItem> items)
    {
        if (items.Count == 1) { Children.Add(Thumb(items[0], new CornerRadius(6))); return; }
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 3; i++) RowDefinitions.Add(new RowDefinition());
        Place(Thumb(items[0], new CornerRadius(6, 2, 2, 6), new Thickness(0, 0, 1, 0)), 0, 0, rowSpan: 3);
        for (int i = 0; i < 3; i++)
        {
            var radius = new CornerRadius(2, i == 0 ? 6 : 2, i == 2 ? 6 : 2, 2);
            var margin = new Thickness(1, i == 0 ? 0 : 1, 0, i == 2 ? 0 : 1);
            Place(Thumb(i + 1 < items.Count ? items[i + 1] : null, radius, margin), i, 1);
        }
    }

    void BuildFilm(IReadOnlyList<VideoItem> items)
    {
        if (items.Count == 1) { Children.Add(Thumb(items[0], new CornerRadius(6))); return; }
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Place(Thumb(items[0], new CornerRadius(6, 6, 2, 2), new Thickness(0, 0, 0, 1)), 0, 0);
        var strip = new UniformGrid { Columns = 4, Rows = 1 };
        for (int i = 0; i < 4; i++)
        {
            var radius = new CornerRadius(2, 2, i == 3 ? 6 : 2, i == 0 ? 6 : 2);
            var margin = new Thickness(i == 0 ? 0 : 1, 1, i == 3 ? 0 : 1, 0);
            strip.Children.Add(Thumb(i + 1 < items.Count ? items[i + 1] : null, radius, margin));
        }
        Place(strip, 1, 0);
    }

    void BuildStack(IReadOnlyList<VideoItem> items)
    {
        // 手前の1枚を左下に70%の大きさで置き、後ろのカードを右上奥へずらして重ねる（奥ほど暗く）
        double scale = Math.Clamp(StackScale, 0.5, 0.95);
        for (int i = Math.Min(items.Count, 3) - 1; i >= 0; i--)
            Children.Add(new StackCard(items[i], i, scale));
    }

    /// <summary>重ねたカード1枚。大きさは親の StackScale（既定 80%）、i 枚目ほど右上へずらす。</summary>
    sealed class StackCard : Grid
    {
        readonly int _depth;
        readonly double _scale;

        public StackCard(VideoItem item, int depth, double scale)
        {
            _depth = depth;
            _scale = scale;
            HorizontalAlignment = HorizontalAlignment.Left;
            VerticalAlignment = VerticalAlignment.Bottom;
            Children.Add(Thumb(item, new CornerRadius(6)));
            if (depth > 0)
                Children.Add(new Border { CornerRadius = new CornerRadius(6), Background = depth == 1 ? Dim : Dim2 });
            // カードの境目が分かるよう細い縁取り
            Children.Add(new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), BorderBrush = Edge });
        }


        protected override void OnVisualParentChanged(DependencyObject oldParent)
        {
            base.OnVisualParentChanged(oldParent);
            if (VisualParent is FrameworkElement p)
                p.SizeChanged += (_, e) => Place(e.NewSize);
        }

        void Place(Size parent)
        {
            Width = parent.Width * _scale;
            Height = parent.Height * _scale;
            // 残りの30%を2段に分けて右上へ
            double dx = parent.Width * (1 - _scale) / 2 * _depth;
            double dy = parent.Height * (1 - _scale) / 2 * _depth;
            Margin = new Thickness(dx, 0, 0, dy);
        }
    }

    void BuildScrub(IReadOnlyList<VideoItem> items)
    {
        var image = Thumb(items[0], new CornerRadius(6));
        _scrubBrush = (ImageBrush)((Border)image.Child).Background;
        Children.Add(image);
        if (items.Count < 2) return;

        // 上端に何枚目かを示すバー（マウスを乗せたときだけ）
        _segments = new UniformGrid
        {
            Rows = 1, Columns = items.Count, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8, 4, 8, 0), Height = 3, Visibility = Visibility.Collapsed, IsHitTestVisible = false,
        };
        for (int i = 0; i < items.Count; i++)
            _segments.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(1.5), Margin = new Thickness(1.5, 0, 1.5, 0),
                Background = i == 0 ? SegmentOn : SegmentOff,
            });
        Children.Add(_segments);
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        if (_segments == null) return;
        _segments.Visibility = Visibility.Visible;
        // めくったときすぐ出るように、中の動画のサムネイルを読みに行っておく
        foreach (var v in Items) _ = v.Thumbnail;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_segments == null || ActualWidth <= 0) return;
        var items = Items;
        int i = Math.Clamp((int)(e.GetPosition(this).X / ActualWidth * items.Count), 0, items.Count - 1);
        ShowScrub(i);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_segments == null) return;
        _segments.Visibility = Visibility.Collapsed;
        ShowScrub(0);
    }

    void ShowScrub(int index)
    {
        if (_scrubBrush == null || index == _scrubIndex) return;
        var items = Items;
        if (index >= items.Count) return;
        _scrubIndex = index;
        BindingOperations.SetBinding(_scrubBrush, ImageBrush.ImageSourceProperty,
            new Binding(nameof(VideoItem.Thumbnail)) { Source = items[index] });
        if (_segments != null)
            for (int i = 0; i < _segments.Children.Count; i++)
                ((Border)_segments.Children[i]).Background = i == index ? SegmentOn : SegmentOff;
    }
}
