using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VideoShelf;

/// <summary>
/// 画像タブのビューアー（ウィンドウ全体に重ねて表示）。一覧の並びのまま ← → で前後へ移動し、
/// ホイールで拡大、ドラッグで移動、ダブルクリックで全体表示 ⇔ 等倍。スライドショーもできる。
/// </summary>
public partial class ImageViewer : UserControl
{
    List<VideoItem> _items = new();
    int _index;
    int _generation;
    BitmapSource? _bitmap;
    // 今の画像の本来の大きさ（向きを直した後）。_bitmap は画面の大きさに縮めたものかもしれない
    int _fullW, _fullH;
    bool _bitmapIsFull, _upgrading;
    int _rotation;            // 表示だけの回転（0/90/180/270）
    double _scale = 1;
    bool _fit = true;         // ウィンドウに合わせて表示中
    Point? _dragFrom;
    Point _dragShift;
    readonly HashSet<string> _counted = new();
    SlideshowWindow? _slideshow;

    // 前後の画像を先読みしておく（最大数枚）。メモリを使いすぎないよう、覚えておくのは画面の大きさに縮めたもの。
    // 拡大して画面の画素より細かく見るときだけ、今の画像を元の大きさで読み直す（それは覚えない）
    readonly Dictionary<string, BitmapSource> _cache = new();
    readonly Dictionary<string, (int W, int H)> _fullSize = new();
    readonly LinkedList<string> _cacheOrder = new();
    const int CacheSize = 3;                       // 今の画像と前後
    const long CacheBudget = 300L * 1024 * 1024;   // 覚えておく画像の合計の上限（バイト）

    sealed record Decoded(BitmapSource Bitmap, int FullW, int FullH);

    /// <summary>
    /// 今の表示の場所に収めて見るのに十分な大きさ（長い辺のピクセル数）。
    /// ウィンドウを広げたり拡大したりしてこれより細かく見るときは、EnsureFullResolution が元の大きさで読み直す。
    /// </summary>
    int DisplaySide
    {
        get
        {
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            double side = Math.Max(ActualWidth, ActualHeight);
            if (side <= 0) side = Math.Max(SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
            return (int)Math.Clamp(side * dpi, 1280, 8192);
        }
    }

    static long BytesOf(BitmapSource b) => (long)b.PixelWidth * b.PixelHeight * Math.Max(1, b.Format.BitsPerPixel / 8);

    /// <summary>表示した画像（開いている間は1枚1回だけ。表示回数を数える）。</summary>
    public Action<VideoItem>? Shown { get; set; }
    public Action<VideoItem>? ToggleFavorite { get; set; }
    public Action<VideoItem>? ToggleDeleteCandidate { get; set; }
    public Action<VideoItem>? OpenExternal { get; set; }
    public Action<VideoItem>? ShowInExplorer { get; set; }
    public Action<VideoItem>? ResizeImage { get; set; }
    /// <summary>閉じたとき（最後に見ていた画像）。</summary>
    public Action<VideoItem?>? Closed { get; set; }
    public Func<double> SlideSeconds { get; set; } = () => 4;
    public Func<double> SlideFadeSeconds { get; set; } = () => 2;

    public bool IsOpen => Visibility == Visibility.Visible;
    public VideoItem? Current => _index >= 0 && _index < _items.Count ? _items[_index] : null;

    public ImageViewer()
    {
        InitializeComponent();
        Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 開く。compare なら最初から2枚を並べて比べる（似ている写真のグループから開いたとき）。
    /// keepOne があれば「これを残して、ほかを削除候補にする」（K）が使える。
    /// </summary>
    public void Open(IReadOnlyList<VideoItem> items, VideoItem start, bool compare = false, Action<VideoItem>? keepOne = null)
    {
        _items = items.ToList();
        if (!_items.Contains(start)) _items.Insert(0, start);
        _counted.Clear();
        _keepOne = keepOne;
        KeepButton.Visibility = keepOne != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateSlideTip();
        Visibility = Visibility.Visible;
        Focus();
        int index = _items.IndexOf(start);
        if (compare && _items.Count >= 2) StartCompare(index);
        else { SetCompare(false); Show(index); }
    }

    Action<VideoItem>? _keepOne;

    // ---------- 並べて比較 ----------

    bool _compare;
    int _otherIndex;          // 比較のとき、選んでいない側の画像
    bool _activeRight = true; // 比較のとき、右側を選んでいる（← → ・Delete などが効く側）
    int _compareGen;

    public bool IsComparing => _compare;

    void SetCompare(bool on)
    {
        _compare = on;
        CompareStage.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        Stage.Visibility = on ? Visibility.Hidden : Visibility.Visible;
        ZoomTools.Visibility = SlideButton.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        PrevButton.Visibility = NextButton.Visibility = on ? Visibility.Hidden : Visibility.Visible;
        CompareIcon.Foreground = on ? new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)) : Brushes.White;
        CompareButton.ToolTip = on ? Loc.T("並べて比べるのをやめる（C）") : Loc.T("2枚を並べて比べる（C）");
        if (!on) { LeftImg.Source = null; RightImg.Source = null; }
    }

    /// <summary>index の画像を左、となり（最後なら1つ前）を右にして比べる。右を選んだ状態にする。</summary>
    void StartCompare(int index)
    {
        if (_items.Count < 2) return;
        StopSlideshow();
        _generation++;
        // となりは別の撮影から選ぶ（同じ名前の RAW と JPEG どうしは並べない）
        var shot = SimilarService.ShotKey(_items[index]);
        int neighbor = Enumerable.Range(index + 1, _items.Count - index - 1).Concat(Enumerable.Range(0, index).Reverse())
                                 .Select(i => (int?)i).FirstOrDefault(i => SimilarService.ShotKey(_items[i!.Value]) != shot)
                       ?? (index + 1 < _items.Count ? index + 1 : index - 1);
        _otherIndex = Math.Min(index, neighbor);
        _index = Math.Max(index, neighbor);
        _activeRight = true;
        SetCompare(true);
        ShowCompare();
    }

    void StopCompare()
    {
        if (!_compare) return;
        int index = _index;
        SetCompare(false);
        Show(index);
    }

    void ToggleCompare()
    {
        if (_compare) StopCompare(); else StartCompare(_index);
    }

    int LeftIndex => _activeRight ? _otherIndex : _index;
    int RightIndex => _activeRight ? _index : _otherIndex;

    /// <summary>選んでいる側の画像を、もう一方と重ならないように前後へ入れ替える。</summary>
    void MoveActive(int step)
    {
        // もう一方と同じ画像・同じ撮影（同じ名前の RAW と JPEG）は飛ばす
        var other = SimilarService.ShotKey(_items[_otherIndex]);
        int i = _index + step;
        while (i >= 0 && i < _items.Count && (i == _otherIndex || SimilarService.ShotKey(_items[i]) == other)) i += Math.Sign(step);
        if (i < 0 || i >= _items.Count) return;
        _index = i;
        ShowCompare();
    }

    void MoveActiveTo(int index)
    {
        if (index == _otherIndex) index += index == 0 ? 1 : -1;
        if (index < 0 || index >= _items.Count || index == _index) return;
        _index = index;
        ShowCompare();
    }

    /// <summary>選ぶ側（左・右）を切り替える。</summary>
    void SelectSide(bool right)
    {
        if (_activeRight == right) return;
        _activeRight = right;
        (_index, _otherIndex) = (_otherIndex, _index);
        ShowCompare();
    }

    void ShowCompare()
    {
        int gen = ++_compareGen;
        var left = _items[LeftIndex];
        var right = _items[RightIndex];
        TitleText.Text = Loc.F("並べて比較　{0:N0} と {1:N0}（全 {2:N0} 枚）", LeftIndex + 1, RightIndex + 1, _items.Count);
        InfoText.Text = Loc.T("クリックか Tab で左右を選ぶ  ·  ← → で選んだ側を入れ替え  ·  Delete で削除候補")
                        + (_keepOne != null ? Loc.T("  ·  K でこれを残してほかを削除候補") : "") + Loc.T("  ·  C で1枚表示");
        var on = new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF));
        LeftPane.BorderBrush = _activeRight ? Brushes.Transparent : on;
        RightPane.BorderBrush = _activeRight ? on : Brushes.Transparent;
        RefreshFlags();
        if (InfoVisible) LoadInfo(_items[_index]);
        LoadPane(LeftImg, LeftLoading, left, gen);
        LoadPane(RightImg, RightLoading, right, gen);
        foreach (var item in new[] { left, right })
            if (_counted.Add(item.Key)) Shown?.Invoke(item);
    }

    void UpdatePaneLabels()
    {
        if (!_compare) return;
        SetPaneText(LeftName, LeftInfo, LeftBadge, LeftImg, _items[LeftIndex]);
        SetPaneText(RightName, RightInfo, RightBadge, RightImg, _items[RightIndex]);
    }

    void SetPaneText(TextBlock name, TextBlock info, TextBlock badge, Image img, VideoItem item)
    {
        name.Text = item.Name;
        var parts = new List<string>();
        if (_fullSize.TryGetValue(item.Key, out var size)) parts.Add($"{size.W} × {size.H}");
        else if (item.DimensionsText.Length > 0) parts.Add(item.DimensionsText);
        parts.Add(item.PhotoDate.ToString("yyyy/MM/dd HH:mm:ss"));
        parts.Add(item.SizeText);
        parts.Add(item.Folder);
        info.Text = string.Join("  ·  ", parts);
        var flags = new List<string>();
        if (item.IsFavorite) flags.Add(Loc.T("★ お気に入り"));
        if (item.IsDeleteCandidate) flags.Add(Loc.T("🗑 削除候補"));
        badge.Text = string.Join("　", flags);
        badge.Foreground = item.IsDeleteCandidate ? new SolidColorBrush(Color.FromRgb(0xFF, 0x6A, 0x5A))
                         : new SolidColorBrush(Color.FromRgb(0xFF, 0xC8, 0x3D));
        // 削除候補は少し暗くして見分けやすく
        img.Opacity = item.IsDeleteCandidate ? 0.45 : 1.0;
    }

    async void LoadPane(Image target, ProgressBar loading, VideoItem item, int gen)
    {
        if (_cache.TryGetValue(item.Key, out var bmp))
        {
            target.Source = bmp;
            loading.Visibility = Visibility.Collapsed;
            UpdatePaneLabels();
            return;
        }
        target.Source = null;
        loading.Visibility = Visibility.Visible;
        int side = DisplaySide;
        Decoded? d;
        try { d = await Task.Run(() => DecodeSized(item, side)); }
        catch { d = null; }
        if (gen != _compareGen || !_compare) return;
        loading.Visibility = Visibility.Collapsed;
        if (d != null) { Remember(item.Key, d); target.Source = d.Bitmap; }
        UpdatePaneLabels();
    }

    void Pane_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        bool right = sender == RightPane;
        if (e.ClickCount == 2)
        {
            // ダブルクリック：その画像を1枚で表示
            SelectSide(right);
            StopCompare();
        }
        else SelectSide(right);
        Focus();
        e.Handled = true;
    }

    void Compare_Click(object sender, RoutedEventArgs e) => ToggleCompare();

    void Keep_Click(object sender, RoutedEventArgs e) { if (Current is { } item) _keepOne?.Invoke(item); }

    public void Close()
    {
        if (!IsOpen) return;
        StopSlideshow();
        var last = Current;
        _generation++;
        Visibility = Visibility.Collapsed;
        Img.Source = null;
        _bitmap = null;
        if (_compare) SetCompare(false);
        _cache.Clear();
        _fullSize.Clear();
        _cacheOrder.Clear();
        Closed?.Invoke(last);
    }

    /// <summary>お気に入り・削除候補が外から変わったとき、ボタンを合わせる。</summary>
    public void RefreshFlags()
    {
        var item = Current;
        bool fav = item?.IsFavorite == true;
        FavIcon.Text = fav ? "" : "";
        FavIcon.Foreground = fav ? new SolidColorBrush(Color.FromRgb(0xFF, 0xC8, 0x3D)) : Brushes.White;
        FavButton.ToolTip = fav ? Loc.T("お気に入りから外す（F）") : Loc.T("お気に入りに追加（F）");
        bool del = item?.IsDeleteCandidate == true;
        DelIcon.Foreground = del ? new SolidColorBrush(Color.FromRgb(0xFF, 0x5A, 0x4A)) : Brushes.White;
        DelButton.ToolTip = del ? Loc.T("削除候補から外す（Delete）") : Loc.T("削除候補にする（Delete。ファイルは削除しません）");
        UpdatePaneLabels();
    }

    // ---------- 表示 ----------

    async void Show(int index)
    {
        if (_items.Count == 0) return;
        if (_compare) { MoveActiveTo(Math.Clamp(index, 0, _items.Count - 1)); return; }
        _index = Math.Clamp(index, 0, _items.Count - 1);
        var item = _items[_index];
        int gen = ++_generation;
        _rotation = 0;
        PrevButton.IsEnabled = _index > 0;
        NextButton.IsEnabled = _index < _items.Count - 1;
        TitleText.Text = item.Name;
        UpdateInfo(item, null);
        RefreshFlags();
        if (InfoVisible) LoadInfo(item);
        ErrorPanel.Visibility = Visibility.Collapsed;

        if (_counted.Add(item.Key)) Shown?.Invoke(item);

        if (!_cache.TryGetValue(item.Key, out var bmp))
        {
            // 前の画像を残したまま少し待ち、時間がかかるときだけ読み込み中を出す
            var slow = Task.Delay(150);
            int side = DisplaySide;
            var load = Task.Run(() => DecodeSized(item, side));
            if (await Task.WhenAny(load, slow) == slow && gen == _generation)
            {
                Img.Source = null;
                LoadingPanel.Visibility = Visibility.Visible;
            }
            try { var d = await load; if (gen == _generation) Remember(item.Key, d); bmp = d.Bitmap; }
            catch (Exception ex)
            {
                if (gen != _generation) return;
                LoadingPanel.Visibility = Visibility.Collapsed;
                Img.Source = null;
                _bitmap = null;
                ErrorText.Text = ex is FileNotFoundException
                    ? Loc.T("ファイルが見つかりません（ドライブや NAS が接続されているか確認してください）。")
                    : Loc.T("この画像は表示できませんでした。\n「既定のアプリで開く」をお試しください。");
                ErrorPanel.Visibility = Visibility.Visible;
                return;
            }
            if (gen != _generation) return;
        }

        LoadingPanel.Visibility = Visibility.Collapsed;
        SetBitmap(bmp, item);
        UpdateInfo(item, bmp);
        Prefetch(gen);
    }

    void UpdateInfo(VideoItem item, BitmapSource? bmp)
    {
        var parts = new List<string> { $"{_index + 1:N0} / {_items.Count:N0}" };
        if (bmp != null && _fullSize.TryGetValue(item.Key, out var size)) parts.Add($"{size.W} × {size.H}");
        else if (bmp != null) parts.Add($"{bmp.PixelWidth} × {bmp.PixelHeight}");
        else if (item.DimensionsText.Length > 0) parts.Add(item.DimensionsText);
        parts.Add((item.Taken ?? item.Modified).ToString("yyyy/MM/dd HH:mm"));
        parts.Add(item.SizeText);
        if (item.PairPartner != null) parts.Add(Loc.F("RAW+JPEG（＋{0}）", Path.GetFileName(item.PairPartner)));
        parts.Add(item.Folder);
        InfoText.Text = string.Join("  ·  ", parts);
    }

    void SetBitmap(BitmapSource bmp, VideoItem item)
    {
        _bitmap = bmp;
        (_fullW, _fullH) = _fullSize.TryGetValue(item.Key, out var size) ? size : (bmp.PixelWidth, bmp.PixelHeight);
        _bitmapIsFull = bmp.PixelWidth >= _fullW && bmp.PixelHeight >= _fullH;
        _upgrading = false;
        ApplySource();
        _fit = true;
        Layout();
    }

    /// <summary>
    /// 拡大して、縮めた画像の画素より細かく見るようになったら、今の画像を元の大きさで読み直して差し替える
    /// （表示の大きさは本来の大きさで決めているので、差し替えても位置・拡大率は変わらない）。
    /// </summary>
    async void EnsureFullResolution()
    {
        if (_bitmap == null || _bitmapIsFull || _upgrading || _compare || Current is not { } item) return;
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        bool swap = _rotation % 180 != 0;
        double shownPx = (swap ? Img.Height : Img.Width) * _scale * dpi;
        if (shownPx <= _bitmap.PixelWidth * 1.02) return;
        _upgrading = true;
        int gen = _generation;
        Decoded? d;
        try { d = await Task.Run(() => DecodeSized(item, 8192)); }
        catch { d = null; }
        if (gen != _generation || d == null) return; // 別の画像に移った（_upgrading は SetBitmap で戻る）
        _bitmap = d.Bitmap;
        _bitmapIsFull = true;
        _upgrading = false;
        ApplySource();
    }

    void ApplySource()
    {
        if (_bitmap == null) return;
        BitmapSource src = _bitmap;
        if (_rotation != 0)
        {
            var t = new TransformedBitmap(_bitmap, new RotateTransform(_rotation));
            t.Freeze();
            src = t;
        }
        Img.Source = src;
        // 1画素 = 画面の1画素（DPI に関係なく「100%」が等倍になるように）。大きさは本来の画素数で決める
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        bool swap = _rotation % 180 != 0;
        int w = _fullW > 0 ? (swap ? _fullH : _fullW) : src.PixelWidth;
        int h = _fullH > 0 ? (swap ? _fullW : _fullH) : src.PixelHeight;
        Img.Stretch = Stretch.Fill;
        Img.Width = w / dpi;
        Img.Height = h / dpi;
    }

    /// <summary>情報パネルの、ぼかして画像となじませる左端の幅。この部分には画像が重なってよい。</summary>
    const double InfoFade = 96;

    /// <summary>
    /// 画像を収める幅。情報パネルを出しているときはパネルの分だけ狭い。
    /// 画像の端はぼかしの部分の、まだ薄いところ（前半）までかかり、パネルに溶け込むように見せる。
    /// </summary>
    double ViewWidth => Math.Max(1, Stage.ActualWidth - (_infoVisible ? InfoPanel.Width - InfoFade / 2 : 0));

    double FitScale()
    {
        if (Img.Width is not > 0 || Img.Height is not > 0 || Stage.ActualWidth <= 0) return 1;
        return Math.Min(1, Math.Min(ViewWidth / Img.Width, Stage.ActualHeight / Img.Height));
    }

    /// <summary>情報パネルの背景に映す範囲（パネルの後ろにある画像）を合わせる。</summary>
    void UpdateInfoBackdrop()
    {
        TopBar.Margin = _infoVisible ? new Thickness(0, 0, -InfoFade, 0) : new Thickness(0);
        if (!_infoVisible || Stage.ActualWidth <= 0) return;
        const double pad = 40; // ぼかしで端が暗くならないよう、パネルより少し広く取る
        InfoBlurBrush.Viewbox = new Rect(Stage.ActualWidth - InfoPanel.Width - pad, -pad,
                                         InfoPanel.Width + pad * 2, Stage.ActualHeight + pad * 2);
    }

    /// <summary>今の拡大率で配置し直す（全体表示なら中央に）。</summary>
    void Layout()
    {
        if (_fit) _scale = FitScale();
        Scale.ScaleX = Scale.ScaleY = _scale;
        if (_fit)
        {
            Shift.X = (ViewWidth - Img.Width * _scale) / 2;
            Shift.Y = (Stage.ActualHeight - Img.Height * _scale) / 2;
        }
        ClampShift();
        ZoomLabel.Text = $"{Math.Round(_scale * 100):0}%";
        Stage.Cursor = CanPan ? Cursors.SizeAll : Cursors.Arrow;
        EnsureFullResolution();
    }

    bool CanPan => Img.Width * _scale > ViewWidth + 1 || Img.Height * _scale > Stage.ActualHeight + 1;

    /// <summary>画像が画面より小さい向きは中央、大きい向きは端が内側に入り込まないようにする。</summary>
    void ClampShift()
    {
        if (Img.Width is not > 0) return;
        double w = Img.Width * _scale, h = Img.Height * _scale;
        double W = ViewWidth, H = Stage.ActualHeight;
        Shift.X = w <= W ? (W - w) / 2 : Math.Clamp(Shift.X, W - w, 0);
        Shift.Y = h <= H ? (H - h) / 2 : Math.Clamp(Shift.Y, H - h, 0);
    }

    void ZoomAt(double newScale, Point at)
    {
        if (_bitmap == null) return;
        newScale = Math.Clamp(newScale, Math.Min(FitScale(), 0.05), 16);
        double k = newScale / _scale;
        Shift.X = at.X - (at.X - Shift.X) * k;
        Shift.Y = at.Y - (at.Y - Shift.Y) * k;
        _scale = newScale;
        _fit = Math.Abs(_scale - FitScale()) < 0.001;
        Layout();
    }

    Point StageCenter => new(ViewWidth / 2, Stage.ActualHeight / 2);

    void ToggleZoom(Point at)
    {
        if (_fit && Math.Abs(FitScale() - 1) > 0.001) ZoomAt(1, at);
        else { _fit = true; Layout(); }
    }

    // ---------- 読み込み ----------

    /// <param name="maxSide">長い辺の最大ピクセル数（これより大きい画像は読み込むときに縮める）。</param>
    static BitmapSource Decode(VideoItem item, int maxSide = 8192) => DecodeSized(item, maxSide).Bitmap;

    /// <summary>読み込んで、本来の大きさ（向きを直した後）も返す。</summary>
    static Decoded DecodeSized(VideoItem item, int maxSide)
    {
        var path = item.Locations.FirstOrDefault(File.Exists) ?? throw new FileNotFoundException();
        try
        {
            var bytes = File.ReadAllBytes(path); // NAS からは1回で読む
            // まず大きさと向きだけ読む（画素はまだ展開しない）
            var probe = BitmapDecoder.Create(new MemoryStream(bytes),
                BitmapCreateOptions.DelayCreation | BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
            var first = probe.Frames[0];
            int orientation = ReadOrientation(first);
            int w = first.PixelWidth, h = first.PixelHeight;

            // 極端に大きい画像はメモリを食いすぎないよう、読み込むときに縮める
            int MaxSide = maxSide;
            BitmapSource src;
            if (Math.Max(w, h) > MaxSide)
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
                bi.StreamSource = new MemoryStream(bytes);
                if (w >= h) bi.DecodePixelWidth = MaxSide; else bi.DecodePixelHeight = MaxSide;
                bi.EndInit();
                src = bi;
            }
            else
            {
                src = BitmapDecoder.Create(new MemoryStream(bytes), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            }
            src = ApplyOrientation(src, orientation);
            if (src.CanFreeze) src.Freeze();
            bool swapped = orientation >= 5;
            return new Decoded(src, swapped ? h : w, swapped ? w : h);
        }
        catch (Exception) when (!File.Exists(path)) { throw new FileNotFoundException(); }
        catch
        {
            // WPF で読めない形式（HEIC・RAW など）は Windows のサムネイル機能で大きめに出す
            var shell = RunSta(() => ShellThumbnail.Get(path, Math.Min(2560, maxSide)));
            // Windows が読めない RAW は、中に入っている JPEG のプレビュー
            if (shell == null && MediaKinds.IsRaw(path)) shell = RawExif.PreviewImage(path, maxSide);
            return shell is { } s ? new Decoded(s, s.PixelWidth, s.PixelHeight) : throw new NotSupportedException();
        }
    }

    static T? RunSta<T>(Func<T?> func) where T : class
    {
        T? result = null;
        var t = new Thread(() => { try { result = func(); } catch { } }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        return result;
    }

    /// <summary>EXIF の向き（1～8）。無ければ 1。</summary>
    static int ReadOrientation(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is not BitmapMetadata md) return 1;
            foreach (var q in new[] { "System.Photo.Orientation", "/app1/ifd/{ushort=274}", "/ifd/{ushort=274}" })
            {
                try
                {
                    if (md.ContainsQuery(q) || q.StartsWith("System."))
                        if (md.GetQuery(q) is { } v) return Convert.ToInt32(v);
                }
                catch { }
            }
        }
        catch { }
        return 1;
    }

    static BitmapSource ApplyOrientation(BitmapSource src, int o)
    {
        Transform? t = o switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => new TransformGroup { Children = { new ScaleTransform(-1, 1), new RotateTransform(270) } },
            6 => new RotateTransform(90),
            7 => new TransformGroup { Children = { new ScaleTransform(-1, 1), new RotateTransform(90) } },
            8 => new RotateTransform(270),
            _ => null,
        };
        return t == null ? src : new TransformedBitmap(src, t);
    }

    void Remember(string key, Decoded d)
    {
        _fullSize[key] = (d.FullW, d.FullH);
        if (_cache.ContainsKey(key)) return;
        _cache[key] = d.Bitmap;
        _cacheOrder.AddLast(key);
        // 多すぎたら、今の画像から一番遠いもの（前後に戻ったときに使わないもの）から手放す
        long Total() => _cache.Values.Sum(BytesOf);
        int Distance(string k)
        {
            int i = _items.FindIndex(x => x.Key == k);
            return i < 0 ? int.MaxValue : Math.Abs(i - _index);
        }
        while (_cache.Count > CacheSize || _cache.Count > 1 && Total() > CacheBudget)
        {
            var current = Current?.Key;
            var victim = _cache.Keys.Where(k => k != current).OrderByDescending(Distance).FirstOrDefault();
            if (victim == null) break;
            _cache.Remove(victim);
            _cacheOrder.Remove(victim);
        }
    }

    /// <summary>次（と前）の画像を裏で読んでおく。</summary>
    async void Prefetch(int gen)
    {
        foreach (var i in new[] { _index + 1, _index - 1 })
        {
            if (i < 0 || i >= _items.Count) continue;
            var item = _items[i];
            if (_cache.ContainsKey(item.Key)) continue;
            try
            {
                int side = DisplaySide;
                var d = await Task.Run(() => DecodeSized(item, side));
                if (gen != _generation) return;
                Remember(item.Key, d);
            }
            catch { }
        }
    }

    // ---------- 情報パネル（撮影情報・EXIF） ----------

    bool _infoVisible;
    int _infoGen;
    ExifReader.Info? _info;
    readonly Dictionary<string, ExifReader.Info> _infoCache = new();

    /// <summary>情報パネルを出しているか（開き直しても覚えておく）。</summary>
    public bool InfoVisible
    {
        get => _infoVisible;
        set
        {
            if (_infoVisible == value) return;
            _infoVisible = value;
            InfoPanel.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            UpdateInfoBackdrop();
            if (_bitmap != null) Layout(); // 画像を収める幅が変わる
            InfoIcon.Foreground = value ? new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)) : Brushes.White;
            InfoButton.ToolTip = value ? Loc.T("撮影情報を閉じる（I）") : Loc.T("撮影情報（EXIF）を表示（I）");
            if (value && IsOpen && Current is { } item) LoadInfo(item);
        }
    }

    /// <summary>ユーザーが情報パネルを開閉したとき（設定に保存する用）。</summary>
    public Action<bool>? InfoVisibleChanged { get; set; }

    void ToggleInfo()
    {
        InfoVisible = !InfoVisible;
        InfoVisibleChanged?.Invoke(InfoVisible);
    }

    void Info_Click(object sender, RoutedEventArgs e) => ToggleInfo();

    static readonly SemaphoreSlim InfoGate = new(2, 2);

    async void LoadInfo(VideoItem item)
    {
        int gen = ++_infoGen;
        if (_infoCache.TryGetValue(item.Key, out var cached)) { RenderInfo(item, cached); return; }
        RenderInfo(item, null);
        ExifReader.Info info;
        // 読み込みは同時に2つまで。順番待ちの間に別の画像へ移ったら読まない
        // （NAS の画像を次々送っても、読み込みのスレッドが溜まり続けないように）
        await InfoGate.WaitAsync();
        try
        {
            if (gen != _infoGen) return;
            info = await Task.Run(() =>
            {
                var path = item.Locations.FirstOrDefault(File.Exists);
                return path == null ? new ExifReader.Info() : RunSta(() => ExifReader.Read(path)) ?? new ExifReader.Info();
            });
        }
        finally { InfoGate.Release(); }
        if (_infoCache.Count > 200) _infoCache.Clear();
        _infoCache[item.Key] = info;
        if (gen != _infoGen || Current != item || !InfoVisible) return;
        RenderInfo(item, info);
    }

    void RenderInfo(VideoItem item, ExifReader.Info? info)
    {
        _info = info;
        InfoRows.Children.Clear();

        var file = new List<(string, string)> { (Loc.T("名前"), item.Name), (Loc.T("サイズ"), item.SizeText), (Loc.T("更新日時"), item.Modified.ToString("yyyy/MM/dd HH:mm")) };
        if (item.PairPartner != null) file.Add(("RAW+JPEG", Path.GetFileName(item.PairPartner)));
        file.Add((Loc.T("場所"), item.Folder));
        AddSection(Loc.T("ファイル"), file);

        if (info == null)
        {
            AddNote(Loc.T("読み込み中…"));
        }
        else
        {
            if (!info.HasCameraInfo) AddNote(Loc.T("撮影情報（EXIF）はありません。"));
            foreach (var g in info.Rows.GroupBy(r => r.Section))
                AddSection(g.Key, g.Select(r => (r.Label, r.Value)));
        }
        MapButton.Visibility = info?.HasLocation == true ? Visibility.Visible : Visibility.Collapsed;
        CopyInfoButton.IsEnabled = info != null;
    }

    void AddSection(string title, IEnumerable<(string Label, string Value)> rows)
    {
        InfoRows.Children.Add(new TextBlock
        {
            Text = title, FontSize = 12, FontWeight = FontWeights.Medium, Margin = new Thickness(0, 14, 0, 6),
            Foreground = new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)),
        });
        foreach (var (label, value) in rows)
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(0xA0, 0xFF, 0xFF, 0xFF)), TextWrapping = TextWrapping.Wrap });
            var v = new TextBlock { Text = value, FontSize = 12, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, ToolTip = value };
            Grid.SetColumn(v, 1);
            grid.Children.Add(v);
            AutomationProperties.SetName(grid, $"{label}: {value}");
            InfoRows.Children.Add(grid);
        }
    }

    void AddNote(string text) => InfoRows.Children.Add(new TextBlock
    {
        Text = text, FontSize = 12, Margin = new Thickness(0, 14, 0, 0), TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(Color.FromArgb(0xA0, 0xFF, 0xFF, 0xFF)),
    });

    void Map_Click(object sender, RoutedEventArgs e)
    {
        if (_info is not { HasLocation: true } info) return;
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var url = $"https://www.google.com/maps/search/?api=1&query={info.Latitude!.Value.ToString("0.000000", ci)},{info.Longitude!.Value.ToString("0.000000", ci)}";
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    void CopyInfo_Click(object sender, RoutedEventArgs e)
    {
        if (Current is not { } item || _info == null) return;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(item.Name);
        foreach (var g in _info.Rows.GroupBy(r => r.Section))
        {
            sb.AppendLine().AppendLine($"[{g.Key}]");
            foreach (var r in g) sb.AppendLine($"{r.Label}: {r.Value}");
        }
        try { Clipboard.SetText(sb.ToString()); } catch { }
    }

    // ---------- 操作 ----------
    public void Next() { if (_compare) MoveActive(1); else if (_index < _items.Count - 1) Show(_index + 1); }
    public void Previous() { if (_compare) MoveActive(-1); else if (_index > 0) Show(_index - 1); }

    /// <summary>
    /// 全画面のスライドショー（今の画像から。フェードで切り替え、最後まで行ったら最初から）。
    /// クリック・Esc で終わり、ビューアーに戻る（最後に出ていた画像を表示）。
    /// </summary>
    void StartSlideshow()
    {
        if (_slideshow != null || _compare || _items.Count == 0 || Window.GetWindow(this) is not { } owner) return;
        var show = new SlideshowWindow(_items, Math.Max(0, _index), SlideSeconds(), SlideFadeSeconds(), (item, max) => Decode(item, max),
            item => { if (_counted.Add(item.Key)) Shown?.Invoke(item); });
        _slideshow = show;
        show.Closed += (_, _) =>
        {
            _slideshow = null;
            if (!IsOpen) return;
            if (show.CurrentIndex != _index) Show(show.CurrentIndex);
            Focus();
            Keyboard.Focus(this);
        };
        show.ShowOver(owner);
    }

    void StopSlideshow() => _slideshow?.Close();

    void ToggleSlideshow()
    {
        if (_slideshow != null) StopSlideshow(); else StartSlideshow();
    }

    /// <summary>スライドショーの間隔をボタンの説明に出す。</summary>
    void UpdateSlideTip()
        => SlideButton.ToolTip = Loc.F("スライドショー（全画面。Space。1枚 {0:0.#} 秒表示", Math.Clamp(SlideSeconds(), 1, 60))
           + (SlideFadeSeconds() > 0 ? Loc.F("＋フェード {0:0.#} 秒", SlideFadeSeconds()) : "") + Loc.T("。クリックか Esc で終わる）");

    /// <summary>キー操作。処理したら true。</summary>
    public bool HandleKey(KeyEventArgs e)
    {
        if (!IsOpen) return false;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_compare)
        {
            // 比較中：拡大・回転・スライドショーは使わない
            switch (key)
            {
                case Key.Tab: SelectSide(!_activeRight); e.Handled = true; return true;
                case Key.Add or Key.OemPlus or Key.Subtract or Key.OemMinus or Key.D0 or Key.NumPad0
                    or Key.D1 or Key.NumPad1 or Key.R or Key.Space:
                    e.Handled = true; return true;
            }
        }
        switch (key)
        {
            case Key.C: ToggleCompare(); break;
            case Key.K: if (Current is { } k) _keepOne?.Invoke(k); break;
            case Key.Escape: Close(); break;
            case Key.Right or Key.PageDown or Key.Down: StopSlideshowOnUser(); Next(); break;
            case Key.Left or Key.PageUp or Key.Up: StopSlideshowOnUser(); Previous(); break;
            case Key.Home: Show(0); break;
            case Key.End: Show(_items.Count - 1); break;
            case Key.Space: ToggleSlideshow(); break;
            case Key.Add or Key.OemPlus: ZoomAt(_scale * 1.25, StageCenter); break;
            case Key.Subtract or Key.OemMinus: ZoomAt(_scale / 1.25, StageCenter); break;
            case Key.D0 or Key.NumPad0: _fit = true; Layout(); break;
            case Key.D1 or Key.NumPad1: ZoomAt(1, StageCenter); break;
            case Key.R: Rotate(); break;
            case Key.I: ToggleInfo(); break;
            case Key.F: if (Current is { } f) { ToggleFavorite?.Invoke(f); RefreshFlags(); } break;
            case Key.Delete: if (Current is { } d) { ToggleDeleteCandidate?.Invoke(d); RefreshFlags(); } break;
            case Key.Enter: if (Current is { } x) OpenExternal?.Invoke(x); break;
            case Key.Tab or Key.F5 or Key.F2: break; // 一覧向けのキーは使わせない
            default:
                // Ctrl+W などのウィンドウ操作は通すが、文字入力などは飲み込む
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return false;
                break;
        }
        e.Handled = true;
        return true;
    }

    /// <summary>（スライドショーは全画面の別画面で動くので、ビューアーでの操作では何もしない）</summary>
    void StopSlideshowOnUser() { }

    void Rotate()
    {
        if (_bitmap == null) return;
        _rotation = (_rotation + 90) % 360;
        ApplySource();
        _fit = true;
        Layout();
    }

    void Prev_Click(object sender, RoutedEventArgs e) { StopSlideshowOnUser(); Previous(); }
    void Next_Click(object sender, RoutedEventArgs e) { StopSlideshowOnUser(); Next(); }
    void Close_Click(object sender, RoutedEventArgs e) => Close();
    void Slide_Click(object sender, RoutedEventArgs e) => ToggleSlideshow();
    void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomAt(_scale * 1.25, StageCenter);
    void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomAt(_scale / 1.25, StageCenter);
    void ZoomToggle_Click(object sender, RoutedEventArgs e) => ToggleZoom(StageCenter);
    void Rotate_Click(object sender, RoutedEventArgs e) => Rotate();

    void Fav_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } item) { ToggleFavorite?.Invoke(item); RefreshFlags(); }
    }

    void Del_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } item) { ToggleDeleteCandidate?.Invoke(item); RefreshFlags(); }
    }

    void OpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } item) OpenExternal?.Invoke(item);
    }

    void Resize_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } item) { StopSlideshow(); ResizeImage?.Invoke(item); }
    }

    void Explorer_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } item) ShowInExplorer?.Invoke(item);
    }

    void Stage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateInfoBackdrop();
        if (_bitmap != null) Layout();
    }

    void Stage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        // ホイールでカーソル位置を中心に拡大・縮小
        ZoomAt(_scale * (e.Delta > 0 ? 1.2 : 1 / 1.2), e.GetPosition(Stage));
        e.Handled = true;
    }

    void Stage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleZoom(e.GetPosition(Stage));
            e.Handled = true;
            return;
        }
        if (!CanPan) return;
        _dragFrom = e.GetPosition(Stage);
        _dragShift = new Point(Shift.X, Shift.Y);
        Stage.CaptureMouse();
        e.Handled = true;
    }

    void Stage_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragFrom is not { } from) return;
        var p = e.GetPosition(Stage);
        Shift.X = _dragShift.X + (p.X - from.X);
        Shift.Y = _dragShift.Y + (p.Y - from.Y);
        ClampShift();
    }

    void Stage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragFrom == null) return;
        _dragFrom = null;
        Stage.ReleaseMouseCapture();
    }
}
