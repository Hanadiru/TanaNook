using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace VideoShelf;

/// <summary>
/// サムネイルにカーソルを乗せている間の「プレビュー」（設定で音あり。音楽を再生中は消音）。
/// テンプレートのサムネイル部分（Tag="Thumb" の Panel）の中にある Tag="PreviewSlot" の Border に
/// MediaElement を1つだけ入れて再生し、カーソルが離れたら閉じる。
/// Windows で開けない動画（FLV・目次のない ASF など）は、ffmpeg で作ったプレビュー用の短い動画（PreviewClips）を再生する。
/// 曲（音楽タブ）はジャケットに乗せている間「試聴」する：音だけを曲の途中から流し、ジャケットに「試聴中」と進み具合を出す。
/// </summary>
public sealed class HoverPreview
{
    const string HostTag = "Thumb";
    const string SlotTag = "PreviewSlot";
    /// <summary>この時間内に開けなければ「開けない」とみなす（何も起きないまま固まる形式があるため）。</summary>
    static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(6);

    readonly Func<AppSettings> _settings;
    readonly Action<string> _status;
    readonly Func<bool> _musicPlaying;
    readonly DispatcherTimer _delay = new() { Interval = TimeSpan.FromMilliseconds(450) };
    readonly DispatcherTimer _openWatch = new() { Interval = OpenTimeout };
    readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);   // 作っても再生できなかったもの
    readonly HashSet<string> _needsClip = new(StringComparer.OrdinalIgnoreCase); // Windows では開けなかったもの

    Panel? _pending;        // カーソルが乗っているサムネイル（再生待ち・再生中）
    Border? _slot;
    MediaElement? _media;
    TimeSpan _start;
    int _generation;        // 古い非同期処理を捨てるための番号
    CancellationTokenSource? _clipCts; // 作成の順番待ちをやめる

    public HoverPreview(Func<AppSettings> settings, Action<string> status, Func<bool> musicPlaying)
    {
        _settings = settings;
        _status = status;
        _musicPlaying = musicPlaying;
        _delay.Tick += (_, _) => { _delay.Stop(); _ = StartAsync(); };
        _openWatch.Tick += (_, _) => { _openWatch.Stop(); if (_media != null) Fail(_media); else if (_audio != null) AudioFail(""); };
        _audioTick.Tick += (_, _) => UpdateAudio();
        _resumeTimer.Tick += (_, _) => ResumeTick();
    }

    // ================= 音楽の再生中のプレビュー（音楽を一時停止 → 終わったら再開） =================

    /// <summary>音楽を一時停止する（止めたら true）。</summary>
    public Func<bool>? PauseMusic { get; set; }
    /// <summary>一時停止した音楽を再開する。</summary>
    public Action? ResumeMusic { get; set; }
    /// <summary>音楽プレーヤーの今の曲（その曲は試聴しない）。</summary>
    public Func<VideoItem?>? NowPlaying { get; set; }

    bool _musicPausedByUs;
    DateTime? _idleSince;
    readonly DispatcherTimer _resumeTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    /// <summary>音楽の再生中も、音を出すプレビュー・試聴をする設定か（そのときは音楽を一時停止する）。</summary>
    bool InterruptMusic => _settings().PreviewPausesMusic && PauseMusic != null;

    /// <summary>音楽を再生中なら一時停止する。止められなければ false（音を出さない）。</summary>
    bool MakeRoomForSound()
    {
        if (!_musicPlaying()) return true;
        if (!InterruptMusic || PauseMusic?.Invoke() != true) return false;
        _musicPausedByUs = true;
        _idleSince = null;
        _resumeTimer.Start();
        return true;
    }

    /// <summary>
    /// 音を出すプレビュー・試聴が終わったら、一時停止した音楽を再開する。
    /// 次のジャケットへすぐ移ったときに音楽が一瞬だけ鳴らないよう、少し待ってから。
    /// </summary>
    void ResumeTick()
    {
        if (!_musicPausedByUs) { _resumeTimer.Stop(); return; }
        bool sounding = _audio != null || (_media != null && !_media.IsMuted);
        if (sounding) { _idleSince = null; return; }
        _idleSince ??= DateTime.UtcNow;
        // カーソルが次のジャケット・動画に乗っていて、これから鳴らすところなら長めに待つ
        bool next = _pending?.DataContext is VideoItem v
                    && (v.IsMusic ? MusicEnabled && v != NowPlaying?.Invoke() : Enabled && SoundWanted);
        if (DateTime.UtcNow - _idleSince.Value < TimeSpan.FromMilliseconds(next ? 2500 : 600)) return;
        _resumeTimer.Stop();
        _musicPausedByUs = false;
        _idleSince = null;
        ResumeMusic?.Invoke();
    }

    /// <summary>音楽プレーヤーを消音にしているか（試聴も消音にする）。</summary>
    public Func<bool>? MusicMuted { get; set; }

    bool Enabled => _settings().HoverPreview;
    double Speed => Math.Clamp(_settings().HoverPreviewSpeed, 0.25, 8);
    double StartRatio => Math.Clamp(_settings().HoverPreviewStart, 0, 0.95);
    /// <summary>音を出す設定か（作る映像に音声を入れるか）。</summary>
    bool SoundWanted => _settings().HoverPreviewSound;
    /// <summary>今、音を出してよいか（音楽を再生中は出さない。一時停止する設定なら、開いたときに止めてから出す）。</summary>
    bool SoundOn => SoundWanted && !_musicPlaying();
    /// <summary>曲の試聴（音楽タブ）。</summary>
    bool MusicEnabled => _settings().MusicHoverPreview;
    double MusicStartRatio => Math.Clamp(_settings().MusicPreviewStart, 0, 0.9);

    /// <summary>マウスが動いたとき。乗っているサムネイルが変わったら止めて、少し待ってから再生する。</summary>
    public void OnMouseMove(object? originalSource)
    {
        var host = FindHost(originalSource as DependencyObject);
        if (host == _pending) return;
        Stop();
        if (host == null) return;
        _pending = host;
        host.DataContextChanged += Host_DataContextChanged; // 仮想化で別の動画に使い回されたら止める
        // 曲は音が出るので、通りすがりに鳴らないよう少し長めに待つ
        _delay.Interval = TimeSpan.FromMilliseconds(host.DataContext is VideoItem { IsMusic: true } ? 650 : 450);
        _delay.Start();
    }


    /// <summary>再生をやめる（カーソルが離れた・スクロールした・ウィンドウが裏に回った など）。</summary>
    public void Stop()
    {
        _delay.Stop();
        if (_pending != null) _pending.DataContextChanged -= Host_DataContextChanged;
        _pending = null;
        _clipCts?.Cancel();
        _clipCts = null;
        CloseMedia();
    }

    /// <summary>再生中の MediaElement だけ閉じる（同じサムネイルで作り直すときにも使う）。</summary>
    void CloseMedia()
    {
        // 音が止まったところから数えて、少ししてから音楽を再開する
        if (_audio != null || _media is { IsMuted: false }) _idleSince = null;
        _generation++;
        _openWatch.Stop();
        if (_media != null)
        {
            _media.MediaOpened -= Media_Opened;
            _media.MediaEnded -= Media_Ended;
            _media.MediaFailed -= Media_Failed;
            try { _media.Stop(); _media.Close(); } catch { }
            // 作ったプレビュー用の映像は、保存しない設定なら閉じたあと消す
            if (_media.Tag is Source { IsClip: true }) PreviewClips.Discard(_media.Source?.LocalPath);
            _media = null;
        }
        if (_audio != null)
        {
            _audio.MediaOpened -= Audio_Opened;
            _audio.MediaEnded -= Audio_Ended;
            _audio.MediaFailed -= Audio_Failed;
            FadeOutAndClose(_audio); // ぷつっと切れないよう、すっと小さくしてから閉じる
            _audio = null;
        }
        _audioTick.Stop();
        _audioBar = null;
        if (_slot != null) { _slot.Child = null; _slot = null; }
    }

    /// <summary>設定画面で速度・音を変えたとき、音楽を再生し始めた／止めたとき、再生中のものにもすぐ反映する。</summary>
    public void ApplySettings()
    {
        if (_audio != null)
        {
            // 曲を再生し始めたら試聴はやめる（プレーヤーの音と重ねない）
            if (!MusicEnabled || _musicPlaying()) { Stop(); return; }
            _audio.IsMuted = MusicMuted?.Invoke() == true;
            return;
        }
        if (_pending?.DataContext is VideoItem { IsMusic: true } && !MusicEnabled) { Stop(); return; }
        if (!Enabled) { if (_media != null || _pending?.DataContext is VideoItem { IsVideo: true }) Stop(); return; }
        if (_media == null) return;
        _media.SpeedRatio = Speed;
        _media.IsMuted = !SoundOn;
        _media.Volume = Math.Clamp(_settings().MusicVolume, 0, 1);
    }

    void Host_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) => Stop();

    Panel? FindHost(DependencyObject? d)
    {
        for (int depth = 0; d != null && depth < 30; depth++)
        {
            // 動画（プレビュー）と曲（試聴）だけ。画像は何もしない
            if (d is Panel { Tag: HostTag, DataContext: VideoItem v } p)
                return (v.IsVideo && Enabled) || (v.IsMusic && MusicEnabled) ? p : null;
            if (d is ListBoxItem or ListViewItem) return null; // サムネイル以外（名前の文字など）
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    sealed record Source(string Original, bool IsClip);

    async Task StartAsync()
    {
        var host = _pending;
        if (host?.DataContext is not VideoItem item) return;
        var slot = host.Children.OfType<Border>().FirstOrDefault(b => SlotTag.Equals(b.Tag));
        if (slot == null) return;
        if (item.IsMusic) { await StartMusicAsync(item, slot); return; }
        int gen = _generation;

        // 参照先から開ける場所を探す（NAS で固まらないよう裏で）
        var path = await Task.Run(() => item.Locations.FirstOrDefault(File.Exists));
        if (gen != _generation || path == null || _failed.Contains(path)) return;

        string play = path;
        bool clip = _needsClip.Contains(path);
        if (!clip)
        {
            // 拡張子と（ASF なら）ヘッダーの映像の種類で判断。NAS で固まらないよう裏で
            clip = await Task.Run(() => PreviewClips.NeedsClip(path));
            if (gen != _generation) return;
            if (clip) _needsClip.Add(path);
        }
        if (clip)
        {
            if (!PreviewClips.Available)
            {
                Report(path, Loc.T("（この形式のプレビューには ffmpeg が必要です。「⋯ → 設定（プロパティ）→ 全般」で設定できます）"));
                return;
            }
            double ratio = StartRatio;
            var file = PreviewClips.TryGetCached(item.Key, ratio, SoundWanted);
            if (file == null)
            {
                _status(Loc.F("「{0}」のプレビュー用の映像を作っています…", Path.GetFileName(path)));
                _clipCts?.Cancel();
                var cts = _clipCts = new CancellationTokenSource();
                try { file = await PreviewClips.GetAsync(path, item.Key, item.Duration, ratio, SoundWanted, cts.Token); }
                catch (OperationCanceledException) { return; }
                if (file == null) { Report(path, Loc.T("（ffmpeg でも読めませんでした）")); return; }
                bool keep = PreviewClips.LimitBytes > 0;
                _status(keep ? Loc.F("「{0}」のプレビュー用の映像を作りました（次からはすぐ再生します）", Path.GetFileName(path)) : "");
                if (gen != _generation) { PreviewClips.Discard(file); return; } // 作っている間にカーソルが離れた（保存する設定なら次回使う）
            }
            play = file;
        }

        var media = new MediaElement
        {
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Close,
            ScrubbingEnabled = false,
            IsMuted = !SoundOn, // 音楽を再生中・音なし設定のときは消音
            Volume = Math.Clamp(_settings().MusicVolume, 0, 1),
            // サムネイルと同じ収め方（Uid="Fill" の枠は隙間なく敷き詰める）
            Stretch = slot.Uid == "Fill" ? Stretch.UniformToFill : Stretch.Uniform,
            IsHitTestVisible = false,
            Opacity = 0, // 最初のフレームが出るまで隠す（サムネイルのまま）
        };
        // 角丸に切り抜く
        double radius = slot.CornerRadius.TopLeft;
        media.SizeChanged += (_, _) =>
            media.Clip = new RectangleGeometry(new Rect(0, 0, media.ActualWidth, media.ActualHeight), radius, radius);
        media.MediaOpened += Media_Opened;
        media.MediaEnded += Media_Ended;
        media.MediaFailed += Media_Failed;
        media.Tag = new Source(path, clip);
        _media = media;
        _slot = slot;
        slot.Child = media;
        media.Source = new Uri(play);
        media.SpeedRatio = Speed;
        media.Play();
        _openWatch.Stop();
        _openWatch.Start();
    }

    void Media_Opened(object sender, RoutedEventArgs e)
    {
        if (sender != _media || _media == null) return;
        _openWatch.Stop();
        // 開けても映像が出ない（映像のコーデックが Windows に無い）ときは、作ったプレビュー用の映像に切り替える
        if (!_media.HasVideo) { Fail(_media); return; }
        // 音を出す設定で音楽を再生中なら、一時停止して音を出す（設定がオフなら消音のまま）
        if (SoundWanted && MakeRoomForSound()) _media.IsMuted = !SoundOn;
        // 設定の位置から（既定は全体の 1 割あたり。冒頭のロゴや黒画面を飛ばす）。プレビュー用の映像はその位置から作ってある
        _start = TimeSpan.Zero;
        if (_media.Tag is Source { IsClip: false } && _media.NaturalDuration.HasTimeSpan)
            _start = TimeSpan.FromTicks((long)(_media.NaturalDuration.TimeSpan.Ticks * StartRatio));
        _media.Position = _start;
        _media.SpeedRatio = Speed;
        _media.Play();
        _media.Opacity = 1;
    }

    void Media_Ended(object sender, RoutedEventArgs e)
    {
        if (sender != _media || _media == null) return;
        _media.Position = _start; // 最後まで来たら繰り返す
        _media.Play();
    }

    void Media_Failed(object? sender, ExceptionRoutedEventArgs e)
    {
        if (sender is MediaElement m && m == _media) Fail(m);
    }

    /// <summary>開けなかった。元のファイルなら、プレビュー用の映像を作って再生し直す。</summary>
    void Fail(MediaElement media)
    {
        if (media != _media || media.Tag is not Source src) return;
        CloseMedia();
        if (!src.IsClip && _pending != null && _needsClip.Add(src.Original))
        {
            _ = StartAsync(); // 同じサムネイルのまま、作った映像で
            return;
        }
        Report(src.Original, "");
    }

    // ================= 曲の試聴 =================

    MediaPlayer? _audio;
    string? _audioPath;
    TimeSpan _audioDuration;
    DateTime _audioStarted;
    FrameworkElement? _audioBar;   // ジャケットの下端の進み具合
    readonly DispatcherTimer _audioTick = new() { Interval = TimeSpan.FromMilliseconds(50) };
    /// <summary>音を少しずつ大きくする時間。</summary>
    static readonly TimeSpan FadeIn = TimeSpan.FromMilliseconds(700);

    async Task StartMusicAsync(VideoItem item, Border slot)
    {
        // 曲を再生中は試聴しない（プレーヤーの音を邪魔しない）。ただし「一時停止して試聴」の設定なら、ほかの曲は試聴する
        bool Blocked() => (_musicPlaying() || _musicPausedByUs) && item == NowPlaying?.Invoke()
                          || _musicPlaying() && !InterruptMusic;
        if (Blocked()) return;
        int gen = _generation;
        var path = await Task.Run(() => item.Locations.FirstOrDefault(File.Exists));
        if (gen != _generation || path == null || _failed.Contains(path) || Blocked()) return;

        var mp = new MediaPlayer { Volume = 0, IsMuted = MusicMuted?.Invoke() == true };
        mp.MediaOpened += Audio_Opened;
        mp.MediaEnded += Audio_Ended;
        mp.MediaFailed += Audio_Failed;
        _audio = mp;
        _audioPath = path;
        _slot = slot;
        mp.Open(new Uri(path));
        _openWatch.Stop();
        _openWatch.Start();
    }

    void Audio_Opened(object? sender, EventArgs e)
    {
        if (sender != _audio || _audio == null || _slot == null) return;
        _openWatch.Stop();
        // 音楽を再生中なら一時停止してから（設定がオフ、または止められなければ試聴しない）
        if (!MakeRoomForSound()) { CloseMedia(); return; }
        _audioDuration = _audio.NaturalDuration.HasTimeSpan ? _audio.NaturalDuration.TimeSpan : TimeSpan.Zero;
        // 設定の位置から（既定は 3 割あたり＝サビに近いことが多い）。30 秒に満たない短い曲は頭から
        _start = _audioDuration.TotalSeconds >= 30 ? TimeSpan.FromTicks((long)(_audioDuration.Ticks * MusicStartRatio)) : TimeSpan.Zero;
        _audio.Position = _start;
        _audio.Volume = 0;
        _audio.Play();
        _audioStarted = DateTime.UtcNow;
        ShowAudioOverlay(_slot);
        _audioTick.Start();
    }

    /// <summary>音量を少しずつ上げ、進み具合のバーを動かす。</summary>
    void UpdateAudio()
    {
        if (_audio == null) { _audioTick.Stop(); return; }
        double target = Math.Clamp(_settings().MusicVolume, 0, 1);
        double k = Math.Min(1, (DateTime.UtcNow - _audioStarted).TotalMilliseconds / FadeIn.TotalMilliseconds);
        _audio.Volume = target * k * k; // 耳には後半ほどゆっくりに聞こえる
        if (_audioBar != null && _slot != null && _audioDuration > TimeSpan.Zero)
            _audioBar.Width = Math.Clamp(_audio.Position.TotalMilliseconds / _audioDuration.TotalMilliseconds, 0, 1) * _slot.ActualWidth;
    }

    void Audio_Ended(object? sender, EventArgs e)
    {
        if (sender != _audio) return;
        CloseMedia(); // 曲の最後まで来たら止める（同じジャケットに乗せたままならもう鳴らさない）
    }

    void Audio_Failed(object? sender, ExceptionEventArgs e)
    {
        if (sender != _audio) return;
        AudioFail(e.ErrorException?.HResult == unchecked((int)0x8889000A) || e.ErrorException?.HResult == unchecked((int)0xC00D36E6)
            ? Loc.T("（音声の出力先が見つかりません）") : "");
    }

    void AudioFail(string detail)
    {
        var path = _audioPath;
        CloseMedia();
        if (path != null && _failed.Add(path))
            _status(Loc.F("「{0}」は試聴できませんでした{1}", Path.GetFileName(path), detail));
    }

    /// <summary>ジャケットの上に「試聴中」の印と進み具合のバーを出す。</summary>
    void ShowAudioOverlay(Border slot)
    {
        var accent = slot.TryFindResource("AccentFillColorDefaultBrush") as Brush ?? Brushes.DeepSkyBlue;
        var grid = new Grid { IsHitTestVisible = false, ClipToBounds = true };
        double radius = slot.CornerRadius.TopLeft;
        grid.SizeChanged += (_, _) =>
            grid.Clip = new RectangleGeometry(new Rect(0, 0, grid.ActualWidth, grid.ActualHeight), radius, radius);
        bool small = slot.ActualHeight < 72; // 詳細リストの小さなジャケット
        var icon = new TextBlock
        {
            Text = "\uE995", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = small ? 12 : 13, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center,
        };
        var badge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xB0, 0, 0, 0)),
            CornerRadius = new CornerRadius(small ? 10 : 4),
            Padding = small ? new Thickness(4) : new Thickness(6, 2, 8, 3),
            Margin = new Thickness(small ? 0 : 6),
            // 左上はお気に入り、右上は再生回数、下は重複数・文字が出るので、上の真ん中に
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = small ? VerticalAlignment.Center : VerticalAlignment.Top,
        };
        if (small) badge.Child = icon;
        else
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            icon.Margin = new Thickness(0, 1, 5, 0);
            row.Children.Add(icon);
            row.Children.Add(new TextBlock { Text = Loc.T("試聴中"), FontSize = 12, FontWeight = FontWeights.Medium, Foreground = Brushes.White });
            badge.Child = row;
        }
        grid.Children.Add(badge);
        var bar = new Border
        {
            Height = small ? 2 : 3, Width = 0, Background = accent,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
        };
        grid.Children.Add(bar);
        _audioBar = bar;
        slot.Child = grid;
    }

    static void FadeOutAndClose(MediaPlayer mp)
    {
        double v0 = mp.Volume;
        int step = 0;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        t.Tick += (_, _) =>
        {
            if (++step >= 6) { t.Stop(); try { mp.Stop(); mp.Close(); } catch { } return; }
            mp.Volume = v0 * (1 - step / 6.0);
        };
        t.Start();
    }

    void Report(string path, string detail)
    {
        if (_failed.Add(path))
            _status(Loc.F("「{0}」はプレビューできませんでした{1}", Path.GetFileName(path), detail));
    }
}
