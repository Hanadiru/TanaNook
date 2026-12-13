using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace VideoShelf;

/// <summary>
/// サムネイル一覧用の ListBox。エクスプローラーと同じように、
/// 何もないところからドラッグすると四角で囲んだ動画をまとめて選択できる（Ctrl を押しながらなら追加）。
/// Ctrl / Shift クリックでの複数選択は ListBox の Extended モードのまま。
/// </summary>
public sealed class TileListBox : ListBox
{
    Rectangle? _band;          // 選択範囲の四角（オーバーレイに置く）
    Canvas? _overlay;
    VirtualizingTilePanel? _panel;
    Point _start;              // 開始点（パネルの内容座標＝スクロール位置込み）
    Point _lastMouse;          // 最後のマウス位置（パネル座標）
    bool _pressed, _dragging;
    List<object>? _baseSelection; // Ctrl を押して始めたときの元の選択
    int _lastFirst = -1, _lastLast = -1, _lastCount = -1;
    readonly DispatcherTimer _autoScroll;

    public TileListBox()
    {
        // 既定のスタイル（Fluent テーマの ListBox）をそのまま使う
        SetResourceReference(StyleProperty, typeof(ListBox));
        SelectionMode = SelectionMode.Extended;
        _autoScroll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _autoScroll.Tick += (_, _) => AutoScroll();
    }

    /// <summary>四角を描くキャンバス（一覧の上に重ねたもの）。</summary>
    public Canvas? Overlay
    {
        get => _overlay;
        set => _overlay = value;
    }

    /// <summary>選択をまとめて置き換える（1件ずつ選ぶより速い）。</summary>
    public void SelectItems(IEnumerable items) => SetSelectedItems(items);

    VirtualizingTilePanel? Panel => _panel ??= FindChild<VirtualizingTilePanel>(this);

    protected override void OnItemsPanelChanged(ItemsPanelTemplate oldItemsPanel, ItemsPanelTemplate newItemsPanel)
    {
        base.OnItemsPanelChanged(oldItemsPanel, newItemsPanel);
        _panel = null;
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        if (e.ClickCount > 1 || Panel is not { } panel) return;
        // 動画・フォルダの上やスクロールバーの上では通常の操作
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) != null) return;
        if (FindAncestor<ScrollBar>(e.OriginalSource as DependencyObject) != null) return;
        var p = e.GetPosition(panel);
        if (p.X < 0 || p.Y < 0 || p.X > panel.ActualWidth || p.Y > panel.ActualHeight) return;

        _pressed = true;
        _dragging = false;
        _lastMouse = p;
        _start = new Point(p.X, p.Y + panel.VerticalOffset);
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        _baseSelection = ctrl ? SelectedItems.Cast<object>().ToList() : null;
        if (!ctrl) UnselectAll(); // 何もないところをクリック → 選択解除（エクスプローラーと同じ）
        Focus();
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_pressed || Panel is not { } panel) return;
        _lastMouse = e.GetPosition(panel);
        if (!_dragging)
        {
            var now = new Point(_lastMouse.X, _lastMouse.Y + panel.VerticalOffset);
            if (Math.Abs(now.X - _start.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(now.Y - _start.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            _dragging = true;
            _lastFirst = _lastLast = _lastCount = -1;
            ShowBand();
            _autoScroll.Start();
        }
        UpdateBand();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_pressed)
        {
            EndBand();
            e.Handled = true;
        }
        base.OnMouseLeftButtonUp(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_pressed) EndBand();
    }

    void EndBand()
    {
        _pressed = false;
        _dragging = false;
        _autoScroll.Stop();
        if (_band != null) _band.Visibility = _fill!.Visibility = Visibility.Collapsed;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    void ShowBand()
    {
        if (_overlay == null) return;
        if (_band == null)
        {
            // 塗りは薄く（半透明の別の四角）、枠ははっきり
            _fill = new Rectangle { IsHitTestVisible = false, RadiusX = 2, RadiusY = 2, Opacity = 0.15 };
            _fill.SetResourceReference(Shape.FillProperty, "AccentFillColorDefaultBrush");
            _band = new Rectangle { IsHitTestVisible = false, RadiusX = 2, RadiusY = 2, StrokeThickness = 1 };
            _band.SetResourceReference(Shape.StrokeProperty, "AccentFillColorDefaultBrush");
            _overlay.Children.Add(_fill);
            _overlay.Children.Add(_band);
        }
        _band.Visibility = Visibility.Visible;
        _fill!.Visibility = Visibility.Visible;
    }

    Rectangle? _fill;

    void UpdateBand()
    {
        if (Panel is not { } panel) return;
        var cur = new Point(_lastMouse.X, _lastMouse.Y + panel.VerticalOffset);
        var content = new Rect(_start, cur);

        // 四角を描く（見えている範囲に切り詰める）
        if (_overlay != null && _band != null)
        {
            var view = new Rect(content.X, content.Y - panel.VerticalOffset, content.Width, content.Height);
            view.Intersect(new Rect(0, 0, panel.ActualWidth, panel.ActualHeight));
            if (view.IsEmpty)
            {
                _band.Visibility = _fill!.Visibility = Visibility.Collapsed;
            }
            else
            {
                var topLeft = panel.TranslatePoint(view.TopLeft, _overlay);
                foreach (var r in new[] { _band, _fill! })
                {
                    r.Visibility = Visibility.Visible;
                    Canvas.SetLeft(r, topLeft.X);
                    Canvas.SetTop(r, topLeft.Y);
                    r.Width = view.Width;
                    r.Height = view.Height;
                }
            }
        }

        // 囲んだ動画を選択
        var indices = panel.IndicesInRect(content);
        int first = indices.Count > 0 ? indices[0] : -1, last = indices.Count > 0 ? indices[^1] : -1;
        if (first == _lastFirst && last == _lastLast && indices.Count == _lastCount) return;
        _lastFirst = first; _lastLast = last; _lastCount = indices.Count;

        var selection = new List<object>();
        var set = new HashSet<object>();
        if (_baseSelection != null)
            foreach (var o in _baseSelection) if (set.Add(o)) selection.Add(o);
        foreach (int i in indices)
        {
            var item = Items[i];
            if (set.Add(item)) selection.Add(item);
        }
        SetSelectedItems(selection);
    }

    void AutoScroll()
    {
        if (!_dragging || Panel is not { } panel) return;
        double step = 0;
        if (_lastMouse.Y < 0) step = Math.Max(-60, _lastMouse.Y / 2 - 8);
        else if (_lastMouse.Y > panel.ActualHeight) step = Math.Min(60, (_lastMouse.Y - panel.ActualHeight) / 2 + 8);
        if (step == 0) return;
        panel.SetVerticalOffset(panel.VerticalOffset + step);
        UpdateBand();
    }

    static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) return t;
            if (FindChild<T>(c) is { } found) return found;
        }
        return null;
    }
}
