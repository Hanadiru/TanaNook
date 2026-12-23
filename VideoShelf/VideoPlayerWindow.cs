using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace VideoShelf;

/// <summary>
/// アプリ内の動画プレーヤー。閉じた位置を記録して、次は続きから再生する。
/// Windows で再生できる形式は Windows の再生機能、できない形式（FLV・WebM など）は ffmpeg で読んで再生する。
/// </summary>
public sealed class VideoPlayerWindow : Window
{
    readonly Func<AppSettings> _settings;
    readonly Grid _videoHost = new() { Background = Brushes.Black, ClipToBounds = true };
    readonly Border _controls;
    readonly Border _topBar;
    readonly TextBlock _title = new() { Foreground = Brushes.White, FontSize = 15, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly Slider _seek = new() { Minimum = 0, Maximum = 1, IsMoveToPointEnabled = true, Focusable = false, Margin = new Thickness(0, 0, 0, 2) };
    readonly TextBlock _time = new() { Foreground = Brushes.White, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    readonly TextBlock _playIcon = Glyph("", 18);
    readonly TextBlock _muteIcon = Glyph("", 16);
    readonly TextBlock _fullIcon = Glyph("", 16);
    readonly Slider _volume = new() { Minimum = 0, Maximum = 1, Width = 100, Focusable = false, VerticalAlignment = VerticalAlignment.Center, IsMoveToPointEnabled = true };
    readonly Border _toast;
    readonly Button _fromStartButton;
    readonly Button _prevButton, _nextButton;
    readonly TextBlock _toastText = new() { Foreground = Brushes.White, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    readonly ProgressBar _loading = new() { IsIndeterminate = true, Width = 160, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
    readonly StackPanel _errorPanel = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    readonly Button _ffmpegButton;
    readonly TextBlock _errorText = new() { Foreground = Brushes.White, FontSize = 14, TextWrapping = TextWrapping.Wrap, MaxWidth = 520, TextAlignment = TextAlignment.Center };
    readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(200) };
    readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    readonly DispatcherTimer _clickTimer = new() { Interval = TimeSpan.FromMilliseconds(260) };
    readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(7) };
    // シークバーをドラッグしている間のプレビュー
    readonly Border _preview;
    readonly Border _previewFrame;
    readonly Image _previewImage = new() { Stretch = Stretch.Uniform };
    readonly TextBlock _previewTime = new() { Foreground = Brushes.White, FontSize = 13, FontWeight = FontWeights.Medium, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 1) };
    readonly Grid _root = new() { Background = Brushes.Black };
    SeekPreview? _seekPreview;
    double _previewAspect = 16.0 / 9;
    const double PreviewWidth = 224, PreviewMaxHeight = 180;

    IVideoBackend? _backend;
    VideoItem? _item;
    string? _path;
    bool _triedFfmpeg, _ended, _seekDragging, _updatingSeek, _fullscreen, _controlsShown = true;
    DateTime _lastRecord;
    WindowState _restoreState;
    Point _lastMouse;

    /// <summary>再生位置を記録する（項目・位置（秒）・長さ（秒）・最後まで再生したか）。</summary>
    public Action<VideoItem, double, double, bool>? Record { get; set; }
    /// <summary>このプレーヤーで開けないとき、既定のアプリで開く。</summary>
    public Action<VideoItem>? OpenExternal { get; set; }
    /// <summary>ffmpeg の設定を開く（ffmpeg が無くて再生できないとき）。</summary>
    public Action? OpenFfmpegSettings { get; set; }
    /// <summary>
    /// 続けて再生するとき：+1 で次、-1 で前の動画へ移る（移れたら true）。最後まで再生したときも +1 で呼ぶ。
    /// 1本だけ再生するときは null。
    /// </summary>
    public Func<int, bool>? Step { get; set; }
    /// <summary>続けて再生するときの「何本目か」（例: "2/3"）。1本だけなら null。</summary>
    public string? QueueText { get; set; }
    public VideoItem? Item => _item;
    public bool IsPlaying => _backend?.IsPlaying == true;
    public TimeSpan Position => _backend?.Position ?? TimeSpan.Zero;
    /// <summary>今使っている再生の仕組み（"Windows" / "ffmpeg"）。</summary>
    public string BackendName => _backend is FfmpegBackend ? "ffmpeg" : _backend != null ? "Windows" : "";

    public VideoPlayerWindow(Func<AppSettings> settings)
    {
        _settings = settings;
        Title = Loc.T("TanaNook - プレーヤー");
        Background = Brushes.Black;
        var s = settings();
        // 設定ファイルに極端な値があっても、画面より大きいウィンドウにしない
        Width = s.PlayerWidth >= 480 ? Math.Min(s.PlayerWidth, Math.Max(480, SystemParameters.VirtualScreenWidth)) : 1100;
        Height = s.PlayerHeight >= 320 ? Math.Min(s.PlayerHeight, Math.Max(320, SystemParameters.VirtualScreenHeight)) : 680;
        MinWidth = 480;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        // ---- 上：タイトル ----
        _topBar = new Border
        {
            VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(18, 12, 18, 28), IsHitTestVisible = false,
            Background = Gradient(top: true), Child = _title,
        };

        // ---- 下：操作 ----
        var buttons = new DockPanel { LastChildFill = false };
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(Button(_playIcon, Loc.T("再生 / 一時停止（Space）"), (_, _) => TogglePlay()));
        left.Children.Add(Button(Glyph("", 16), Loc.T("10 秒戻る（←）"), (_, _) => SeekBy(-10)));
        left.Children.Add(Button(Glyph("", 16), Loc.T("30 秒進む（→ は 10 秒）"), (_, _) => SeekBy(30)));
        _prevButton = Button(Glyph("\uE892", 15), Loc.T("前の動画（Page Up）"), (_, _) => StepBy(-1));
        _nextButton = Button(Glyph("\uE893", 15), Loc.T("次の動画（Page Down）"), (_, _) => StepBy(1));
        left.Children.Add(_prevButton);
        left.Children.Add(_nextButton);
        left.Children.Add(_time);
        DockPanel.SetDock(left, Dock.Left);
        buttons.Children.Add(left);
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(Button(_muteIcon, Loc.T("消音（M）"), (_, _) => ToggleMute()));
        right.Children.Add(_volume);
        right.Children.Add(Button(Glyph("", 15), Loc.T("既定のアプリで開く（再生位置は記録されません）"), (_, _) => { if (_item != null) { var it = _item; Close(); OpenExternal?.Invoke(it); } }));
        right.Children.Add(Button(_fullIcon, Loc.T("全画面（F・ダブルクリック）"), (_, _) => ToggleFullscreen()));
        DockPanel.SetDock(right, Dock.Right);
        buttons.Children.Add(right);
        var panel = new StackPanel();
        panel.Children.Add(_seek);
        panel.Children.Add(buttons);
        _controls = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(14, 30, 14, 10),
            Background = Gradient(top: false), Child = panel,
        };

        // ---- 続きから再生のお知らせ ----
        var fromStart = _fromStartButton = new Button
        {
            Content = Loc.T("最初から再生"), Margin = new Thickness(14, 0, 0, 0), Padding = new Thickness(12, 4, 12, 5), Focusable = false,
        };
        fromStart.Click += (_, _) => { HideToast(); _ended = false; _backend?.Seek(TimeSpan.Zero); _backend?.Play(); UpdateUi(); };
        var toastRow = new StackPanel { Orientation = Orientation.Horizontal };
        toastRow.Children.Add(Glyph("", 15));
        ((TextBlock)toastRow.Children[0]).Margin = new Thickness(0, 1, 8, 0);
        toastRow.Children.Add(_toastText);
        toastRow.Children.Add(fromStart);
        _toast = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(18, 0, 0, 96), Padding = new Thickness(14, 8, 10, 8), CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(0xD9, 0x20, 0x20, 0x20)), Child = toastRow, Visibility = Visibility.Collapsed,
        };

        // ---- 開けなかったとき ----
        _errorPanel.Children.Add(Glyph("", 40));
        ((TextBlock)_errorPanel.Children[0]).Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
        _errorText.Margin = new Thickness(0, 12, 0, 14);
        _errorPanel.Children.Add(_errorText);
        var ext = new Button { Content = Loc.T("既定のアプリで開く"), HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(14, 6, 14, 7) };
        ext.Click += (_, _) => { if (_item != null) { var it = _item; Close(); OpenExternal?.Invoke(it); } };
        _ffmpegButton = new Button { Content = Loc.T("ffmpeg の設定..."), HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(14, 6, 14, 7), Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        _ffmpegButton.Click += (_, _) => { var open = OpenFfmpegSettings; Close(); open?.Invoke(); };
        _errorPanel.Children.Add(ext);
        _errorPanel.Children.Add(_ffmpegButton);

        _previewFrame = new Border { Width = PreviewWidth, Height = PreviewWidth / _previewAspect, Background = Brushes.Black, CornerRadius = new CornerRadius(4), ClipToBounds = true, Child = _previewImage };
        var previewPanel = new StackPanel { MinWidth = 64 };
        previewPanel.Children.Add(_previewFrame);
        previewPanel.Children.Add(_previewTime);
        _preview = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(3),
            CornerRadius = new CornerRadius(7), Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1C, 0x1C, 0x1C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            Child = previewPanel, Visibility = Visibility.Collapsed, IsHitTestVisible = false,
        };

        var root = _root;
        root.Children.Add(_videoHost);
        root.Children.Add(_loading);
        root.Children.Add(_errorPanel);
        root.Children.Add(_topBar);
        root.Children.Add(_controls);
        root.Children.Add(_toast);
        root.Children.Add(_preview);
        Content = root;

        _volume.Value = Math.Clamp(s.VideoVolume, 0, 1);
        _volume.ValueChanged += (_, _) =>
        {
            if (_backend != null) { _backend.Volume = _volume.Value; if (_volume.Value > 0 && _backend.Muted) { _backend.Muted = false; _settings().VideoMuted = false; } }
            _settings().VideoVolume = _volume.Value;
            UpdateUi();
        };
        // 動かし始めてからプレビューを出す（クリックだけなら出さない）
        _seek.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _seekDragging = true));
        // バーの途中を押したときも、そのままドラッグできるように（押した所へ移ったつまみをつかむ）
        _seek.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (_seek.Template?.FindName("PART_Track", _seek) is not Track { Thumb: { } thumb } || thumb.IsMouseOver) return;
            var device = e.MouseDevice;
            int stamp = e.Timestamp;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (Mouse.LeftButton != MouseButtonState.Pressed || _seekDragging) return;
                thumb.RaiseEvent(new MouseButtonEventArgs(device, stamp, MouseButton.Left) { RoutedEvent = MouseLeftButtonDownEvent, Source = thumb });
            });
        };
        _seek.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
        {
            _seekDragging = false;
            HideSeekPreview();
            SeekTo(TimeSpan.FromSeconds(_seek.Value));
            if (_seek.IsMouseOver) ShowHoverPreview(Mouse.GetPosition(_seek).X); // 離した後もバーの上なら、カーソルの位置を出す
        }));
        // バーの上でカーソルを動かすと、その位置の画像と時刻を出す（押さなくても）
        _seek.MouseMove += (_, e) => { if (!_seekDragging) ShowHoverPreview(e.GetPosition(_seek).X); };
        _seek.MouseLeave += (_, _) => { if (!_seekDragging) HideSeekPreview(); };
        _seek.ValueChanged += (_, _) =>
        {
            if (_updatingSeek) return;
            if (_seekDragging) { ShowTime(TimeSpan.FromSeconds(_seek.Value)); ShowSeekPreview(_seek.Value); return; }
            SeekTo(TimeSpan.FromSeconds(_seek.Value)); // バーをクリックした
        };

        _videoHost.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) { _clickTimer.Stop(); ToggleFullscreen(); return; }
            _clickTimer.Stop();
            _clickTimer.Start(); // ダブルクリックでなければ再生 / 一時停止
        };
        _clickTimer.Tick += (_, _) => { _clickTimer.Stop(); TogglePlay(); };
        MouseWheel += (_, e) => { _volume.Value = Math.Clamp(_volume.Value + (e.Delta > 0 ? 0.05 : -0.05), 0, 1); ShowControls(); };
        MouseMove += (_, e) =>
        {
            var p = e.GetPosition(this);
            if ((p - _lastMouse).Length < 2) return; // 動いていない（WPF は時々同じ位置で知らせてくる）
            _lastMouse = p;
            ShowControls();
        };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (IsPlaying && !_controls.IsMouseOver && !_seekDragging) HideControls();
        };
        _toastTimer.Tick += (_, _) => HideToast();
        _tick.Tick += (_, _) => OnTick();
        PreviewKeyDown += OnKey;
        PreviewKeyUp += OnKeyUp;
        _keySeekTimer.Tick += (_, _) => KeySeekTick();
        // 押したまま別のウィンドウに移ると「離した」が届かないので、ここで止める
        Deactivated += (_, _) => FinishKeySeek();
        Closing += (_, _) => OnClosing();
    }

    static TextBlock Glyph(string glyph, double size) => new()
    {
        Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = size,
        Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
    };

    static Button Button(TextBlock icon, string tip, RoutedEventHandler click)
    {
        var b = new Button
        {
            Content = icon, ToolTip = tip, Width = 42, Height = 36, Padding = new Thickness(0), Focusable = false,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = Brushes.White,
        };
        b.Click += click;
        return b;
    }

    static Brush Gradient(bool top)
    {
        var g = new LinearGradientBrush { StartPoint = new Point(0, top ? 0 : 1), EndPoint = new Point(0, top ? 1 : 0) };
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0xCC, 0, 0, 0), 0));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 1));
        g.Freeze();
        return g;
    }

    // ================= 開く =================

    /// <summary>動画を開く（開いている動画があれば、その位置を記録してから）。resume 秒から再生する。</summary>
    public async void Load(VideoItem item, string path, double resume)
    {
        if (!_ended) RecordNow(ended: false); // 最後まで再生して次へ移るときは、もう記録してある
        _backend?.Dispose();
        _backend = null;
        ResetSeekPreview();
        _videoHost.Children.Clear();
        _item = item;
        _path = path;
        _ended = false;
        _triedFfmpeg = false;
        _title.Text = QueueText != null ? $"{item.Name}  ({QueueText})" : item.Name;
        Title = item.Name + (QueueText != null ? $" ({QueueText})" : "") + " - TanaNook";
        _prevButton.Visibility = _nextButton.Visibility = Step != null ? Visibility.Visible : Visibility.Collapsed;
        _errorPanel.Visibility = Visibility.Collapsed;
        _loading.Visibility = Visibility.Visible;
        HideToast();
        _lastRecord = DateTime.UtcNow;

        // Windows で再生できない形式（または Windows で開くと落ちることがある形式）は ffmpeg で
        bool needsFfmpeg = await Task.Run(() => PreviewClips.NeedsClip(path));
        if (_item != item) return; // 開いている間に別の動画にした
        var start = TimeSpan.FromSeconds(Math.Max(0, resume));
        if (needsFfmpeg)
        {
            if (ThumbnailService.Instance.FfmpegPath is not { } ffmpeg)
            {
                ShowError(Loc.T("この形式を再生するには ffmpeg が必要です。ffmpeg を入れて「ffmpeg の設定...」で場所を確認するか、既定のアプリで開いてください。"), needsFfmpeg: true);
                return;
            }
            UseBackend(new FfmpegBackend(ffmpeg), start);
            _triedFfmpeg = true;
        }
        else UseBackend(new MediaElementBackend(), start);

        if (resume > 0)
        {
            _toastText.Text = Loc.F("前回の続き（{0}）から再生しています", VideoItem.FormatTime(start));
            _fromStartButton.Visibility = Visibility.Visible;
            _toast.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
        }
        ShowControls();
        _tick.Start();
    }

    void UseBackend(IVideoBackend backend, TimeSpan start)
    {
        _backend?.Dispose();
        _backend = backend;
        backend.Volume = _volume.Value;
        backend.Muted = _settings().VideoMuted;
        backend.Opened += () =>
        {
            if (backend != _backend) return;
            _loading.Visibility = Visibility.Collapsed;
            if (backend is FfmpegBackend { NoAudioDevice: true })
                ShowToastText(Loc.T("音声の出力先（スピーカー・ヘッドホン）が見つからないため、音なしで再生しています"));
            UpdateUi();
        };
        backend.Ended += () =>
        {
            if (backend != _backend) return;
            _ended = true;
            RecordNow(ended: true);
            ShowControls();
            UpdateUi();
            // 続けて再生しているなら次の動画へ（再生の仕組みの知らせの中で閉じないように、少し後で）
            if (Step != null) Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (backend == _backend && _ended && IsLoaded) Step?.Invoke(1);
            });
        };
        backend.Failed += reason =>
        {
            if (backend != _backend) return;
            // Windows で開けなかった → ffmpeg があればそちらで読み直す（位置はそのまま）
            if (!_triedFfmpeg && ThumbnailService.Instance.FfmpegPath is { } ffmpeg && _path != null)
            {
                _triedFfmpeg = true;
                var at = backend.Position > TimeSpan.Zero ? backend.Position : start;
                _videoHost.Children.Clear();
                UseBackend(new FfmpegBackend(ffmpeg), at);
                return;
            }
            ShowError(Loc.T("再生できませんでした") + (reason.Length > 0 ? Loc.F("（{0}）", reason) : "") + Loc.T("。"));
        };
        _videoHost.Children.Add(backend.View);
        backend.Open(_path!, start, play: true);
    }

    void ShowError(string text, bool needsFfmpeg = false)
    {
        _ffmpegButton.Visibility = needsFfmpeg && OpenFfmpegSettings != null ? Visibility.Visible : Visibility.Collapsed;
        _loading.Visibility = Visibility.Collapsed;
        _errorText.Text = text;
        _errorPanel.Visibility = Visibility.Visible;
        _backend?.Dispose();
        _backend = null;
        _videoHost.Children.Clear();
        ShowControls();
        UpdateUi();
    }

    void ShowToastText(string text)
    {
        _toastText.Text = text;
        _fromStartButton.Visibility = Visibility.Collapsed;
        _toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    void HideToast()
    {
        _toastTimer.Stop();
        _toast.Visibility = Visibility.Collapsed;
    }

    // ================= 操作 =================

    /// <summary>続けて再生しているとき、次（+1）・前（-1）の動画へ。</summary>
    void StepBy(int delta)
    {
        if (Step == null) return;
        if (!Step(delta)) ShowToastText(delta > 0 ? Loc.T("これが最後の動画です") : Loc.T("これが最初の動画です"));
        ShowControls();
    }

    public void TogglePlay()
    {
        if (_backend == null) return;
        if (_backend.IsPlaying) _backend.Pause();
        else
        {
            if (_ended) { _ended = false; _backend.Seek(TimeSpan.Zero); }
            _backend.Play();
        }
        ShowControls();
        UpdateUi();
    }

    void SeekBy(double seconds) => SeekTo(Position + TimeSpan.FromSeconds(seconds));

    public void SeekTo(TimeSpan at)
    {
        if (_backend == null) return;
        _ended = false;
        if (at < TimeSpan.Zero) at = TimeSpan.Zero;
        if (_backend.Duration > TimeSpan.Zero && at > _backend.Duration) at = _backend.Duration;
        _backend.Seek(at);
        HideToast();
        ShowControls();
        UpdateUi();
    }

    void ToggleMute()
    {
        if (_backend == null) return;
        _backend.Muted = !_backend.Muted;
        _settings().VideoMuted = _backend.Muted;
        UpdateUi();
    }

    void ToggleFullscreen()
    {
        _fullscreen = !_fullscreen;
        if (_fullscreen)
        {
            _restoreState = WindowState;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal; // 最大化からでもタスクバーまで覆う
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _restoreState;
        }
        _fullIcon.Text = _fullscreen ? "" : "";
        ShowControls();
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        switch (key)
        {
            case Key.Space or Key.K or Key.MediaPlayPause: TogglePlay(); break;
            case Key.Left or Key.J: KeySeek(key, -10, e.IsRepeat); break;
            case Key.Right or Key.L: KeySeek(key, 10, e.IsRepeat); break;
            case Key.Up: _volume.Value = Math.Min(1, _volume.Value + 0.05); ShowControls(); break;
            case Key.Down: _volume.Value = Math.Max(0, _volume.Value - 0.05); ShowControls(); break;
            case Key.M: ToggleMute(); break;
            case Key.F or Key.Enter: ToggleFullscreen(); break;
            case Key.Home: SeekTo(TimeSpan.Zero); break;
            case Key.PageDown or Key.MediaNextTrack when Step != null: StepBy(1); break;
            case Key.PageUp or Key.MediaPreviousTrack when Step != null: StepBy(-1); break;
            case Key.Escape: if (_fullscreen) ToggleFullscreen(); else Close(); break;
            case >= Key.D0 and <= Key.D9 when _backend is { Duration.Ticks: > 0 } b:
                SeekTo(TimeSpan.FromTicks(b.Duration.Ticks / 10 * (key - Key.D0)));
                break;
            default: return;
        }
        e.Handled = true;
    }

    // ================= キーを押したままのシーク =================
    // 押したままにすると Windows が 1 秒に 30 回ほど「押された」を送ってくる。毎回シークすると、処理が追いつかずに
    // 「押された」やシークが溜まり、離しても進み続ける。押している間は行き先の時刻だけ進めて表示し、
    // 実際のシークは間をあけて行い、離したらその場の行き先へ 1 回だけシークして止める。

    /// <summary>押したままのとき、実際にシークする間隔。</summary>
    internal const int KeySeekIntervalMs = 250;

    readonly DispatcherTimer _keySeekTimer = new() { Interval = TimeSpan.FromMilliseconds(KeySeekIntervalMs) };
    /// <summary>キーでのシークの行き先（押している間だけ）。</summary>
    TimeSpan? _keySeekTarget;
    /// <summary>最後に実際にシークした位置。</summary>
    TimeSpan? _keySeekApplied;
    DateTime _keySeekLast;

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

    /// <summary>そのキーが今、実際に押されているか（テストで差し替える）。</summary>
    internal Func<Key, bool> KeyIsDown = key => (GetAsyncKeyState(KeyInterop.VirtualKeyFromKey(key)) & 0x8000) != 0;

    void KeySeek(Key key, double seconds, bool repeat)
    {
        if (_backend == null) return;
        // 溜まっていた古い「押された」（もう離している）は捨てる
        if (repeat && !KeyIsDown(key)) return;
        var dur = _backend.Duration;
        var target = (_keySeekTarget ?? Position) + TimeSpan.FromSeconds(seconds);
        if (target < TimeSpan.Zero) target = TimeSpan.Zero;
        if (dur > TimeSpan.Zero && target > dur) target = dur;
        _keySeekTarget = target;
        _ended = false;
        HideToast();
        ShowControls();
        UpdateUi(); // バーと時刻は行き先を出す
        if (!repeat || (DateTime.UtcNow - _keySeekLast).TotalMilliseconds >= KeySeekIntervalMs) ApplyKeySeek();
        else if (!_keySeekTimer.IsEnabled) _keySeekTimer.Start();
    }

    /// <summary>行き先へ実際にシークする（同じ位置なら何もしない）。</summary>
    void ApplyKeySeek()
    {
        _keySeekTimer.Stop();
        if (_keySeekTarget is not { } target || _backend == null) return;
        _keySeekLast = DateTime.UtcNow;
        if (_keySeekApplied == target) return;
        _keySeekApplied = target;
        SeekTo(target);
    }

    void KeySeekTick()
    {
        // 離したのに「離した」が届いていないときも、ここで止める
        if (!KeyIsDown(Key.Left) && !KeyIsDown(Key.Right) && !KeyIsDown(Key.J) && !KeyIsDown(Key.L)) { FinishKeySeek(); return; }
        ApplyKeySeek();
    }

    /// <summary>離したとき：その場の行き先へシークして終わる（溜まっている分は捨てる）。</summary>
    void FinishKeySeek()
    {
        if (_keySeekTarget == null) return;
        ApplyKeySeek();
        _keySeekTarget = null;
        _keySeekApplied = null;
        UpdateUi();
    }

    void OnKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Left or Key.Right or Key.J or Key.L) FinishKeySeek();
    }

    // ================= 表示 =================

    void OnTick()
    {
        UpdateUi();
        // 落ちたときのために、再生中は 15 秒ごとに位置を記録しておく
        if (IsPlaying && (DateTime.UtcNow - _lastRecord).TotalSeconds >= 15) RecordNow(ended: false);
    }

    void UpdateUi()
    {
        var b = _backend;
        _playIcon.Text = b?.IsPlaying == true ? "" : "";
        bool muted = b?.Muted == true || _volume.Value == 0;
        _muteIcon.Text = muted ? "" : _volume.Value < 0.34 ? "" : _volume.Value < 0.67 ? "" : "";
        if (b == null) { _time.Text = ""; return; }
        var dur = b.Duration;
        if (!_seekDragging)
        {
            // キーを押したままの間は行き先を出す
            var pos = _keySeekTarget ?? b.Position;
            _updatingSeek = true;
            _seek.Maximum = Math.Max(1, dur.TotalSeconds);
            _seek.Value = Math.Min(pos.TotalSeconds, _seek.Maximum);
            _updatingSeek = false;
            ShowTime(pos);
        }
        if (!b.IsPlaying) ShowControls(autoHide: false);
    }

    void ShowTime(TimeSpan pos)
    {
        var dur = _backend?.Duration ?? TimeSpan.Zero;
        _time.Text = dur > TimeSpan.Zero ? $"{VideoItem.FormatTime(pos)} / {VideoItem.FormatTime(dur)}" : VideoItem.FormatTime(pos);
    }

    void ShowControls(bool autoHide = true)
    {
        if (!_controlsShown)
        {
            _controlsShown = true;
            Fade(_controls, 1);
            Fade(_topBar, 1);
            Cursor = null;
        }
        _hideTimer.Stop();
        if (autoHide) _hideTimer.Start();
    }

    void HideControls()
    {
        if (!_controlsShown) return;
        _controlsShown = false;
        Fade(_controls, 0);
        Fade(_topBar, 0);
        if (!_seekDragging) HideSeekPreview();
        if (IsActive) Cursor = Cursors.None;
    }

    static void Fade(UIElement e, double to)
        => e.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(to > 0 ? 120 : 400)));

    // ================= シークバーのプレビュー =================

    /// <summary>つまみの幅の半分（バーの両端は、この分だけ内側が 0 と最後になる）。</summary>
    const double SeekThumbHalf = 8;

    /// <summary>プレビューを出している時刻（秒）。画像が届いたときの位置合わせに使う。</summary>
    double _previewAt;

    /// <summary>バーの左端から x の位置にあたる時刻（秒）。</summary>
    internal double SeekTimeAt(double x)
    {
        if (_backend is not { Duration.TotalSeconds: > 0 } b) return 0;
        double track = _seek.ActualWidth - SeekThumbHalf * 2;
        double ratio = track > 0 ? Math.Clamp((x - SeekThumbHalf) / track, 0, 1) : 0;
        return ratio * b.Duration.TotalSeconds;
    }

    /// <summary>カーソルを乗せている位置の画像と時刻を出す。</summary>
    void ShowHoverPreview(double x)
    {
        if (_backend is not { Duration.TotalSeconds: > 0 }) return;
        ShowSeekPreview(SeekTimeAt(x));
    }

    /// <summary>at 秒の位置（ドラッグ中のつまみ、またはカーソル）の上に、その位置の画像と時刻を出す。</summary>
    void ShowSeekPreview(double at)
    {
        var b = _backend;
        if (b == null || _path == null || b.Duration <= TimeSpan.Zero) return;
        at = Math.Clamp(at, 0, b.Duration.TotalSeconds);
        _previewAt = at;
        _previewTime.Text = VideoItem.FormatTime(TimeSpan.FromSeconds(at));
        if (_seekPreview == null)
        {
            var ffmpeg = ThumbnailService.Instance.FfmpegPath;
            _seekPreview = new SeekPreview(_path, b.Duration, ffmpeg, allowWindows: b is MediaElementBackend);
            _seekPreview.FrameReady += (_, frame) =>
            {
                if (_preview.Visibility != Visibility.Visible) return;
                SetPreviewFrame(frame);
            };
            _previewImage.Source = null;
        }
        // 画像を作れないときは時刻だけ
        _previewFrame.Visibility = _seekPreview.Available ? Visibility.Visible : Visibility.Collapsed;
        _preview.Visibility = Visibility.Visible;
        PlacePreview(at, b.Duration.TotalSeconds);
        _seekPreview.Request(at);
    }

    void SetPreviewFrame(BitmapSource frame)
    {
        if (frame.PixelWidth > 0 && frame.PixelHeight > 0)
        {
            _previewAspect = Math.Clamp((double)frame.PixelWidth / frame.PixelHeight, 0.3, 4);
            SizePreviewFrame();
        }
        _previewImage.Source = frame;
        if (_preview.Visibility == Visibility.Visible && _backend is { Duration.TotalSeconds: > 0 } b) PlacePreview(_previewAt, b.Duration.TotalSeconds);
    }

    void PlacePreview(double at, double duration)
    {
        _preview.UpdateLayout();
        double w = _preview.ActualWidth > 0 ? _preview.ActualWidth : _previewFrame.Width + 8;
        double h = _preview.ActualHeight > 0 ? _preview.ActualHeight : _previewFrame.Height + 30;
        var origin = _seek.TranslatePoint(new Point(0, 0), _root);
        // つまみの幅の分だけ両端が内側になる
        double x = origin.X + SeekThumbHalf + (_seek.ActualWidth - SeekThumbHalf * 2) * (duration > 0 ? at / duration : 0);
        double left = Math.Clamp(x - w / 2, 8, Math.Max(8, _root.ActualWidth - w - 8));
        double bottom = Math.Max(0, _root.ActualHeight - origin.Y + 8);
        if (bottom + h > _root.ActualHeight) bottom = Math.Max(0, _root.ActualHeight - h);
        _preview.Margin = new Thickness(left, 0, 0, bottom);
    }

    void HideSeekPreview() => _preview.Visibility = Visibility.Collapsed;

    void ResetSeekPreview()
    {
        HideSeekPreview();
        _seekPreview?.Dispose();
        _seekPreview = null;
        _previewImage.Source = null;
        _previewAspect = 16.0 / 9;
        SizePreviewFrame();
    }

    /// <summary>横長は幅 PreviewWidth、縦長は高さ PreviewMaxHeight に収める。</summary>
    void SizePreviewFrame()
    {
        double w = Math.Min(PreviewWidth, PreviewMaxHeight * _previewAspect);
        _previewFrame.Width = w;
        _previewFrame.Height = w / _previewAspect;
    }

    // ================= 記録・閉じる =================

    void RecordNow(bool ended)
    {
        if (_item == null || _backend == null) return;
        _lastRecord = DateTime.UtcNow;
        double len = _backend.Duration.TotalSeconds;
        double pos = ended ? len : _backend.Position.TotalSeconds;
        if (len <= 0 && pos <= 0) return; // まだ開けていない
        Record?.Invoke(_item, pos, len, ended);
    }

    void OnClosing()
    {
        if (!_ended) RecordNow(ended: false);
        _tick.Stop();
        _hideTimer.Stop();
        ResetSeekPreview();
        _backend?.Dispose();
        _backend = null;
        var s = _settings();
        if (!_fullscreen && WindowState == WindowState.Normal) { s.PlayerWidth = Width; s.PlayerHeight = Height; }
    }
}
