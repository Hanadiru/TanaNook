using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VideoShelf;

/// <summary>
/// 全画面のスライドショー。画像は黒い背景に画面いっぱい（縦横比はそのまま）で表示し、切り替えはクロスフェード。
/// 次の画像は表示している間に裏で読んでおく（切り替えの瞬間に待たない）。
/// クリック・Esc・Space・Enter で終わる（閉じたら呼び出し側が元のビューアーに戻す）。← → で前後（タイマーはやり直し）。
/// </summary>
public sealed class SlideshowWindow : Window
{
    readonly IReadOnlyList<VideoItem> _items;
    readonly Func<VideoItem, int, BitmapSource> _decode;
    readonly Action<VideoItem>? _shown;
    readonly TimeSpan _interval;
    readonly TimeSpan _fade;
    readonly Image _a = NewImage(), _b = NewImage();
    readonly TextBlock _hint;
    readonly DispatcherTimer _cursorTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    readonly CancellationTokenSource _closed = new();
    CancellationTokenSource _wait = new();
    Image _top;
    int _index;
    int _maxSide = 2560;
    Task<BitmapSource?>? _next;
    int _nextIndex = -1;
    int _step;

    /// <summary>最後に表示していた画像の位置（閉じたあと、ビューアーはこの画像に戻る）。</summary>
    public int CurrentIndex => _index;

    /// <param name="decode">画像を読む（長い辺の最大ピクセル数を指定。バックグラウンドで呼ぶ）。</param>
    /// <param name="shown">画像を表示したとき（表示回数を数える）。</param>
    /// <param name="seconds">1枚をくっきり表示しておく時間（フェードの時間は含まない）。</param>
    /// <param name="fadeSeconds">切り替えのフェードにかける時間（0 ならすぐ切り替え）。</param>
    public SlideshowWindow(IReadOnlyList<VideoItem> items, int start, double seconds, double fadeSeconds,
                           Func<VideoItem, int, BitmapSource> decode, Action<VideoItem>? shown)
    {
        _items = items;
        _index = Math.Clamp(start, 0, items.Count - 1);
        _decode = decode;
        _shown = shown;
        _interval = TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 60));
        _fade = TimeSpan.FromSeconds(Math.Clamp(fadeSeconds, 0, 10));

        Title = Loc.T("スライドショー");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Background = Brushes.Black;
        Cursor = Cursors.None;
        _top = _a;

        _hint = new TextBlock
        {
            Text = Loc.T("クリック・Esc で終了　　← → 前後"),
            Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
            FontSize = 14,
            Margin = new Thickness(0, 0, 0, 32),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 8, ShadowDepth = 0, Opacity = 0.9 },
        };
        var grid = new Grid { Background = Brushes.Black };
        grid.Children.Add(_a);
        grid.Children.Add(_b);
        grid.Children.Add(_hint);
        Content = grid;

        MouseLeftButtonUp += (_, _) => Close();
        MouseRightButtonUp += (_, _) => Close();
        MouseMove += (_, _) => ShowCursorBriefly();
        _cursorTimer.Tick += (_, _) => { _cursorTimer.Stop(); Cursor = Cursors.None; };
        KeyDown += OnKeyDown;
        Loaded += async (_, _) => await RunAsync();
        Closed += (_, _) => { _closed.Cancel(); _wait.Cancel(); _cursorTimer.Stop(); };
    }

    /// <summary>owner のウィンドウがあるモニターで全画面にする。</summary>
    public void ShowOver(Window owner)
    {
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.Manual;
        // いったんオーナーの位置に置いてから最大化する（同じモニターで全画面になる）
        Left = owner.Left + 40;
        Top = owner.Top + 40;
        Width = 400;
        Height = 300;
        SourceInitialized += (_, _) => WindowState = WindowState.Maximized;
        Show();
        Activate();
    }

    static Image NewImage()
    {
        var img = new Image { Stretch = Stretch.Uniform, Opacity = 0 };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        return img;
    }

    void ShowCursorBriefly()
    {
        Cursor = null;
        _cursorTimer.Stop();
        _cursorTimer.Start();
    }

    void OnKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape or Key.Space or Key.Enter: Close(); break;
            case Key.Right or Key.PageDown or Key.Down: Skip(+1); break;
            case Key.Left or Key.PageUp or Key.Up: Skip(-1); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>← →：すぐに切り替えて、次の切り替えまでの時間をやり直す。</summary>
    void Skip(int step)
    {
        _step = step;
        _wait.Cancel();
    }

    async Task RunAsync()
    {
        // 画面の大きさ（実際のピクセル数）に合わせて読む。大きすぎる写真をそのまま描くより、フェードが滑らかになる
        var dpi = VisualTreeHelper.GetDpi(this);
        _maxSide = (int)Math.Clamp(Math.Max(ActualWidth * dpi.DpiScaleX, ActualHeight * dpi.DpiScaleY), 800, 8192);

        var token = _closed.Token;
        int index = _index;
        bool first = true;
        int failures = 0;
        var fade = TimeSpan.Zero;
        while (!token.IsCancellationRequested && _items.Count > 0)
        {
            var bmp = await LoadAsync(index);
            if (token.IsCancellationRequested) return;
            if (bmp == null && ++failures >= _items.Count) { Close(); return; } // 1枚も読めない
            if (bmp != null)
            {
                failures = 0;
                _index = index;
                // 1枚あたり「フェード」＋「表示時間」：フェードが終わってから表示時間ぶん、くっきり見せる
                fade = first ? TimeSpan.FromSeconds(Math.Min(0.8, _fade.TotalSeconds)) : _fade;
                CrossFade(bmp, fade);
                _shown?.Invoke(_items[index]);
                if (first) HideHintLater();
                first = false;
                // 次の画像を先に読んでおく
                Preload((index + 1) % _items.Count);
            }

            _step = +1;
            _wait = new CancellationTokenSource();
            try { await Task.Delay(bmp != null ? fade + _interval : TimeSpan.Zero, _wait.Token); }
            catch (OperationCanceledException) { if (token.IsCancellationRequested) return; }
            index = ((bmp != null ? _index : index) + _step + _items.Count) % _items.Count;
        }
    }

    void Preload(int index)
    {
        if (_nextIndex == index && _next != null) return;
        var item = _items[index];
        int max = _maxSide;
        _nextIndex = index;
        _next = Task.Run(() =>
        {
            try { return (BitmapSource?)_decode(item, max); }
            catch { return null; }
        });
    }

    Task<BitmapSource?> LoadAsync(int index)
    {
        if (_nextIndex == index && _next != null) return _next;
        Preload(index);
        return _next!;
    }

    /// <summary>新しい画像を上に重ねてフェードイン、前の画像は同時にフェードアウト（縦横比が違っても前の画像が残らない）。</summary>
    void CrossFade(BitmapSource bmp, TimeSpan duration)
    {
        var incoming = _top == _a ? _b : _a;
        var outgoing = _top;
        incoming.BeginAnimation(OpacityProperty, null);
        incoming.Source = bmp;
        incoming.Opacity = 0;
        Panel.SetZIndex(incoming, 1);
        Panel.SetZIndex(outgoing, 0);
        if (duration <= TimeSpan.Zero)
        {
            // フェードなし：すぐ切り替える
            outgoing.BeginAnimation(OpacityProperty, null);
            incoming.Opacity = 1;
            outgoing.Opacity = 0;
            outgoing.Source = null;
            _top = incoming;
            return;
        }
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        incoming.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        if (outgoing.Source != null)
        {
            var fadeOut = new DoubleAnimation(outgoing.Opacity, 0, duration) { EasingFunction = ease };
            fadeOut.Completed += (_, _) => { if (_top != outgoing) outgoing.Source = null; };
            outgoing.BeginAnimation(OpacityProperty, fadeOut);
        }
        _top = incoming;
    }

    void HideHintLater()
    {
        var anim = new DoubleAnimation(1, 0, TimeSpan.FromSeconds(0.8)) { BeginTime = TimeSpan.FromSeconds(2.5) };
        _hint.BeginAnimation(OpacityProperty, anim);
    }
}
