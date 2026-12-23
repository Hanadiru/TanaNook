using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace VideoShelf;

/// <summary>
/// タブごとのメディア（動画・画像・音楽）に合わせた画面と、画像ビューアー・音楽プレーヤーのつなぎ込み。
/// </summary>
public partial class MainWindow
{
    readonly MusicPlayer _player = new();
    DispatcherTimer? _playerTimer;
    bool _seekDragging;
    bool _seekUpdating;

    /// <summary>並び順の選択肢（種類ごと）。</summary>
    static (string Key, string Label)[] SortOptions(string media) => MediaKinds.Normalize(media) switch
    {
        MediaKinds.Music =>
        [
            ("Album", Loc.T("アルバム順")), ("Artist", Loc.T("アーティスト順")), ("Title", Loc.T("タイトル順")), ("Name", Loc.T("ファイル名順")),
            ("Duration", Loc.T("長さ順")), ("Date", Loc.T("日付順")), ("PlayCount", Loc.T("再生回数順")),
        ],
        MediaKinds.Image =>
        [
            ("Name", Loc.T("名前順")), ("Taken", Loc.T("撮影日時順")), ("Date", Loc.T("日付順")), ("PlayCount", Loc.T("表示回数順")),
        ],
        _ => [("Name", Loc.T("名前順")), ("Date", Loc.T("日付順")), ("PlayCount", Loc.T("再生回数順"))],
    };

    /// <summary>種類を切り替えたときの既定の並び順。</summary>
    static string DefaultSortKey(string media) => MediaKinds.Normalize(media) == MediaKinds.Music ? "Album" : "Name";

    /// <summary>新しい順・多い順が自然な並び。</summary>
    static bool DefaultDescending(string key) => key is "Date" or "PlayCount" or "Taken" or "Duration";

    void InitMedia()
    {
        // ---- 画像ビューアー ----
        Viewer.Shown = item => CountUp(item);
        Viewer.ToggleFavorite = item => SetFavorite([item], !item.IsFavorite);
        Viewer.ToggleDeleteCandidate = item => SetDeleteCandidate([item], !item.IsDeleteCandidate);
        Viewer.OpenExternal = item => OpenWithDefaultApp(item);
        Viewer.ShowInExplorer = item => RevealInExplorer(item);
        Viewer.SlideSeconds = () => _settings.SlideshowSeconds;
        Viewer.SlideFadeSeconds = () => _settings.SlideshowFadeSeconds;
        Viewer.ResizeImage = item => ResizeImages([item]);
        Viewer.InfoVisible = _settings.ViewerInfo;
        Viewer.InfoVisibleChanged = v => { _settings.ViewerInfo = v; SaveSettings(); };
        Viewer.Closed = last =>
        {
            // 最後に見ていた画像を一覧で選んでおく
            if (last != null && ActiveList.Items.Contains(last))
            {
                ActiveList.SelectedItem = last;
                ActiveList.ScrollIntoView(last);
            }
            (ActiveList.ItemContainerGenerator.ContainerFromItem(last) as UIElement ?? ActiveList).Focus();
        };

        // ---- 音楽プレーヤー ----
        _player.Volume = Math.Clamp(_settings.MusicVolume, 0, 1);
        _player.Repeat = _settings.MusicRepeat is "Off" or "One" ? _settings.MusicRepeat : "All";
        _player.Shuffle = _settings.MusicShuffle;
        PlayerVolume.Value = _player.Volume;
        _player.StateChanged += UpdatePlayerUi;
        _player.TrackStarted += item => CountUp(item);
        _player.Message += text => { if (_tab != null) SetStatus(_tab, text); };
        _playerTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background,
            (_, _) => UpdatePlayerPosition(), Dispatcher);
        _playerTimer.Stop();
        UpdatePlayerUi();

        // 似ている写真を調べ終わった分から、グループを作り直す
        SimilarService.Instance.Updated += () =>
        {
            if (_tab?.View == null || Mode != "Folder" || TagGroupOf(_tab) != "Similar" || Viewer.IsOpen) return;
            ShowFolder(_tab);
            UpdateCount();
            if (!SimilarService.Instance.Busy) SetStatus(_tab, SimilarStatus(_tab));
        };
        SimilarService.Instance.Progress += (done, total) =>
        {
            if (_tab == null || Mode != "Folder" || TagGroupOf(_tab) != "Similar") return;
            SetStatus(_tab, done < total
                ? Loc.F("似ている写真を探しています… {0:N0} / {1:N0} 枚（調べ終わった分から表示します）", done, total)
                : SimilarStatus(_tab));
        };

        // 曲の情報を読み終わったら並び順・検索をやり直す
        MetaService.Instance.Updated += () =>
        {
            if (_tab?.View == null || _tab.Media == MediaKinds.Video) return;
            bool grouped = Mode == "Folder" && TagGroupOf(_tab) != "Folder"; // タグでまとめた木は作り直す
            if (grouped || _tab.Settings.SortKey is "Title" or "Artist" or "Album" or "Duration" or "Taken" || _tab.Terms.Length > 0)
            {
                _tab.View.CustomSort = CreateComparer(_tab.Settings);
                if (Mode == "Folder") ShowFolder(_tab);
                UpdateCount();
            }
        };

        // メディアキー（キーボードの再生ボタンなど）
        CommandBindings.Add(new CommandBinding(MediaCommands.TogglePlayPause, (_, _) => _player.TogglePlayPause(), (_, e) => e.CanExecute = _player.Current != null));
        CommandBindings.Add(new CommandBinding(MediaCommands.Play, (_, _) => { if (!_player.IsPlaying) _player.TogglePlayPause(); }, (_, e) => e.CanExecute = _player.Current != null));
        CommandBindings.Add(new CommandBinding(MediaCommands.Pause, (_, _) => { if (_player.IsPlaying) _player.TogglePlayPause(); }, (_, e) => e.CanExecute = _player.Current != null));
        CommandBindings.Add(new CommandBinding(MediaCommands.NextTrack, (_, _) => _player.Next(), (_, e) => e.CanExecute = _player.Current != null));
        CommandBindings.Add(new CommandBinding(MediaCommands.PreviousTrack, (_, _) => _player.Previous(), (_, e) => e.CanExecute = _player.Current != null));
        CommandBindings.Add(new CommandBinding(MediaCommands.Stop, (_, _) => _player.Stop(), (_, e) => e.CanExecute = _player.Current != null));
    }

    /// <summary>選択中のタブの種類に合わせて、並び順の選択肢・詳細リストの列・文言を切り替える。</summary>
    void ApplyMedia()
    {
        var media = _tab?.Media ?? MediaKinds.Video;
        MediaKinds.Current = media;
        if (media != MediaKinds.Video) _hover.Stop();

        // 並び順の選択肢
        bool was = _suppressUi;
        _suppressUi = true;
        var options = SortOptions(media);
        if (SortCombo.Items.Count != options.Length
            || !SortCombo.Items.OfType<ComboBoxItem>().Select(i => (string)i.Tag).SequenceEqual(options.Select(o => o.Key)))
        {
            SortCombo.Items.Clear();
            foreach (var (key, label) in options) SortCombo.Items.Add(new ComboBoxItem { Content = label, Tag = key });
        }
        SortCombo.SelectedIndex = SortIndex(_tab?.Settings.SortKey ?? "Name");
        _suppressUi = was;

        ApplyMediaColumns(media);
        UpdateRawJpegButton();
        UpdateTagGroupUi();
        ResizeButton.Visibility = media == MediaKinds.Image ? Visibility.Visible : Visibility.Collapsed;

        var noun = MediaKinds.Noun(media);
        MoveButton.ToolTip = Loc.F("{0}を指定フォルダへ移動", noun);
        ThumbProgressPanel.ToolTip = Loc.F("見えていない{0}のサムネイルも先に作っています（… メニューで止められます）", noun);
    }

    int SortIndex(string key)
    {
        for (int i = 0; i < SortCombo.Items.Count; i++)
            if (SortCombo.Items[i] is ComboBoxItem { Tag: string k } && k == key) return i;
        return 0;
    }

    /// <summary>詳細リストの列を種類ごとに並べる（幅はそのまま保つ）。</summary>
    void ApplyMediaColumns(string media)
    {
        GridViewColumn[] columns = media switch
        {
            MediaKinds.Music => [NowColumn, ThumbColumn, FavColumn, DelColumn, TrackColumn, TitleColumn, ArtistColumn, AlbumColumn,
                                 DurationColumn, CountColumn, NameColumn, DateColumn, SizeColumn, DupColumn, PlaceColumn],
            MediaKinds.Image => [ThumbColumn, FavColumn, DelColumn, NameColumn, DimColumn, TakenColumn, CountColumn,
                                 DateColumn, SizeColumn, DupColumn, PlaceColumn],
            _ => [ThumbColumn, FavColumn, DelColumn, NameColumn, CountColumn, DateColumn, SizeColumn, DupColumn, PlaceColumn],
        };
        if (!DetailGrid.Columns.SequenceEqual(columns))
        {
            DetailGrid.Columns.Clear();
            foreach (var c in columns) DetailGrid.Columns.Add(c);
            NameColumn.Width = media == MediaKinds.Music ? 240 : 400;
        }
        NameColumn.Header = media == MediaKinds.Music ? Loc.T("ファイル名") : Loc.T("名前");
        CountColumn.Header = MediaKinds.CountLabel(media);
    }

    /// <summary>詳細リストの見出し → 並び順。</summary>
    static string? HeaderSortKey(string header)
    {
        if (header == "#") return "Album";
        foreach (var (ja, key) in HeaderSortKeys)
            if (header == Loc.T(ja)) return key;
        return null;
    }

    static readonly (string Ja, string Key)[] HeaderSortKeys =
    {
        ("名前", "Name"), ("ファイル名", "Name"), ("更新日時", "Date"), ("再生回数", "PlayCount"), ("表示回数", "PlayCount"),
        ("タイトル", "Title"), ("アーティスト", "Artist"), ("アルバム", "Album"), ("長さ", "Duration"), ("撮影日時", "Taken"),
    };

    /// <summary>
    /// タブの種類を変えた：前の種類の一覧は捨てて（サムネイルは消さない）、その種類に合う表示・並び順にして探し直す。
    /// </summary>
    void ChangeTabMedia(LibraryTab tab, string media)
    {
        media = MediaKinds.Normalize(media);
        if (tab.Media == media) return;
        tab.Settings.Media = media;
        tab.Settings.ViewMode = MediaKinds.DefaultView(media);
        tab.Settings.SortKey = DefaultSortKey(media);
        tab.Settings.Descending = false;
        tab.Settings.FolderPath = null;
        tab.CurrentFolder = null;
        tab.SelectedKey = null;
        tab.ScrollOffset = 0;
        // 前の種類のファイルは「削除された」わけではないので、サムネイル掃除の対象にしない
        tab.Index = new IndexFile();
        tab.ItemsByKey = new();
        BuildItems(tab);
        if (tab == _tab)
        {
            _tab = null;          // ActivateTab で画面を全部合わせ直す
            ActivateTab(tab);
        }
        tab.RefreshHeader();
    }

    // ================= RAW と JPEG（画像タブ） =================

    /// <summary>
    /// 同じフォルダに同じ名前（拡張子違い）の RAW と JPEG があれば、タブの設定に合わせて片方だけを一覧に残す。
    /// 残した方には「RAW+JPEG」の印と、隠した相方のパスを持たせる（移動のときは一緒に動かす）。
    /// </summary>
    static void CollapseRawJpegPairs(LibraryTab tab, List<VideoItem> items, Dictionary<string, VideoItem> byKey)
    {
        tab.PairCount = 0;
        foreach (var item in items) { item.PairText = ""; item.PairPartner = null; }
        if (tab.Media != MediaKinds.Image || tab.Settings.RawJpeg is not ("Jpeg" or "Raw")) return;

        bool keepJpeg = tab.Settings.RawJpeg == "Jpeg";
        var hidden = new HashSet<VideoItem>();
        var groups = items.Where(i => MediaKinds.IsRaw(i.Path) || MediaKinds.IsJpeg(i.Path))
                          .GroupBy(i => Path.Combine(i.Folder, i.NameWithoutExtension), StringComparer.OrdinalIgnoreCase);
        foreach (var g in groups)
        {
            var raws = g.Where(i => MediaKinds.IsRaw(i.Path)).ToList();
            var jpegs = g.Where(i => MediaKinds.IsJpeg(i.Path)).ToList();
            if (raws.Count == 0 || jpegs.Count == 0) continue;
            var (keep, hide) = keepJpeg ? (jpegs, raws) : (raws, jpegs);
            foreach (var k in keep) { k.PairText = "RAW+JPEG"; k.PairPartner = hide[0].Path; }
            foreach (var h in hide) hidden.Add(h);
            tab.PairCount++;
        }
        if (hidden.Count == 0) return;
        items.RemoveAll(hidden.Contains);
        foreach (var h in hidden) byKey.Remove(h.Key);
    }

    void RawJpeg_Click(object sender, RoutedEventArgs e)
    {
        UpdateRawJpegButton(); // トグルの見た目は設定に合わせ直す（メニューで選ぶ）
        var menu = RawJpegButton.ContextMenu;
        menu.PlacementTarget = RawJpegButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    void RawJpegItem_Click(object sender, RoutedEventArgs e)
    {
        if (_tab == null || sender is not MenuItem { Tag: string mode }) return;
        var value = mode == "Both" ? null : mode;
        if (_tab.Settings.RawJpeg == value) return;
        _tab.Settings.RawJpeg = value;
        BuildItems(_tab);
        if (Mode == "Folder") ShowFolder(_tab);
        UpdateRawJpegButton();
        SaveSettings();
        SetStatus(_tab, value switch
        {
            "Jpeg" => _tab.PairCount > 0 ? Loc.F("同じ名前の RAW と JPEG {0:N0} 組を、JPEG だけにまとめて表示しています", _tab.PairCount) : Loc.T("同じ名前の RAW と JPEG の組はありません"),
            "Raw" => _tab.PairCount > 0 ? Loc.F("同じ名前の RAW と JPEG {0:N0} 組を、RAW だけにまとめて表示しています", _tab.PairCount) : Loc.T("同じ名前の RAW と JPEG の組はありません"),
            _ => Loc.T("RAW と JPEG を両方表示しています"),
        });
    }

    void UpdateRawJpegButton()
    {
        bool image = _tab?.Media == MediaKinds.Image;
        RawJpegButton.Visibility = image ? Visibility.Visible : Visibility.Collapsed;
        var mode = _tab?.Settings.RawJpeg;
        RawJpegButton.IsChecked = mode is "Jpeg" or "Raw";
        RawJpegLabel.Text = mode switch { "Jpeg" => "JPEG", "Raw" => "RAW", _ => "RAW+JPEG" };
        RawJpegButton.ToolTip = mode switch
        {
            "Jpeg" => Loc.T("同じ名前の RAW と JPEG は JPEG だけ表示中（クリックで変更）"),
            "Raw" => Loc.T("同じ名前の RAW と JPEG は RAW だけ表示中（クリックで変更）"),
            _ => Loc.T("同じ名前の RAW と JPEG を両方表示中（クリックでどちらかだけにできます）"),
        };
        RawJpegBothItem.IsChecked = mode is not ("Jpeg" or "Raw");
        RawJpegJpegItem.IsChecked = mode == "Jpeg";
        RawJpegRawItem.IsChecked = mode == "Raw";
    }

    // ================= 画像ファイルのサイズ変更 =================

    void ResizeToolbar_Click(object sender, RoutedEventArgs e) => ResizeImages(SelectedVideos());

    void ResizeMenu_Click(object sender, RoutedEventArgs e) => ResizeImages(MenuTargets(sender));

    /// <summary>右クリック「撮影情報（EXIF）を表示」：ビューアーを情報パネル付きで開く。</summary>
    void ExifMenu_Click(object sender, RoutedEventArgs e)
    {
        if (MenuTarget(sender) is not { } item) return;
        if (!Viewer.InfoVisible)
        {
            Viewer.InfoVisible = true;
            _settings.ViewerInfo = true;
            SaveSettings();
        }
        OpenViewer(item, null);
    }

    /// <summary>選んだ画像ファイルの大きさ（ピクセル数）を変える。上書きしたものはお気に入りなどを引き継ぐ。</summary>
    async void ResizeImages(IReadOnlyList<VideoItem> items)
    {
        if (_tab == null) return;
        if (items.Count == 0)
        {
            MessageBox.Show(this, Loc.T("サイズを変える画像を選んでから押してください（Ctrl・Shift で複数選べます）。"), "TanaNook",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _hover.Stop();
        var tab = _tab;
        var dlg = new ResizeWindow(items, _settings) { Owner = this };
        bool ok = dlg.ShowDialog() == true;
        SaveSettings(); // 選び方は中止しても覚える
        if (!ok || dlg.Results.Count == 0) return;

        var results = dlg.Results;
        bool overwrite = dlg.UsedOptions?.Save == ImageResizer.SaveMode.Overwrite;
        int resized = results.Count(r => r.Result.Outcome == ImageResizer.Outcome.Resized);
        int skipped = results.Count(r => r.Result.Outcome == ImageResizer.Outcome.Skipped);
        var failed = results.Where(r => r.Result.Outcome == ImageResizer.Outcome.Failed).ToList();

        if (overwrite && resized > 0)
        {
            if (Viewer.IsOpen) Viewer.Close(); // 中身が変わったので開き直してもらう
            // 内容が変わる（内容キーが変わる）ので、お気に入り・表示回数・削除候補を新しいキーへ引き継ぐ
            var changed = results.Where(r => r.Result is { Outcome: ImageResizer.Outcome.Resized, Output: not null }).ToList();
            var keys = await Task.Run(() => changed.Select(r =>
            {
                try { return (r.Item, NewKey: (string?)ContentHasher.Compute(r.Result.Output!)); }
                catch { return (r.Item, NewKey: (string?)null); }
            }).ToList());
            foreach (var (item, newKey) in keys)
            {
                if (newKey == null || !_library.Items.TryGetValue(item.Key, out var old)) continue;
                _library.Items[newKey] = old.Copy();
                if (item.Locations.Count <= 1) _library.Items.Remove(item.Key); // ほかの場所のコピーが無ければ古いキーは不要
            }
            SaveLibrary();
        }

        var msg = Loc.F("{0:N0} 枚のサイズを変更しました", resized);
        if (!overwrite && resized > 0)
            msg += dlg.UsedOptions?.Save == ImageResizer.SaveMode.Folder ? Loc.F("（保存先: {0}）", dlg.UsedOptions.Folder) : Loc.T("（各画像と同じ場所の resized フォルダ）");
        if (skipped > 0) msg += Loc.F(" ・ そのままのもの {0:N0} 枚", skipped);
        if (failed.Count > 0) msg += Loc.F(" ・ できなかったもの {0:N0} 枚", failed.Count);
        if (results.Count < items.Count) msg += Loc.F(" ・ 中止（残り {0:N0} 枚）", items.Count - results.Count);
        SetStatus(tab, msg);

        var notes = failed.Concat(results.Where(r => r.Result.Outcome == ImageResizer.Outcome.Skipped
                                                     && r.Result.Message == Loc.T("この形式は上書きできません（別の場所に保存してください）"))).ToList();
        if (notes.Count > 0)
        {
            var lines = notes.Take(15).Select(r => $"{r.Item.Name}: {r.Result.Message}");
            MessageBox.Show(this, msg + "\n\n" + string.Join("\n", lines) + (notes.Count > 15 ? Loc.F("\n…ほか {0} 件", notes.Count - 15) : ""),
                "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // 保存した画像が登録フォルダの中なら一覧に出るように、読み込み済みの画像タブを探し直す
        // （終わったら結果の表示に戻す。スキャン完了の表示で消えないように）
        if (resized > 0)
        {
            await Task.WhenAll(_tabs.Where(t => t.IndexLoaded && !t.Closed && t.Media == MediaKinds.Image).ToList().Select(RescanAsync));
            SetStatus(tab, msg);
        }
    }

    // ================= 開く（種類ごと） =================

    /// <summary>ダブルクリック・Enter：動画は既定のプレーヤー、画像はビューアー、曲はミニプレーヤー。</summary>
    void OpenItem(VideoItem item, object? source)
    {
        if (item.IsImage) OpenViewer(item, source);
        else if (item.IsMusic) PlayMusic(item, source);
        else Play(item, countUp: true);
    }

    /// <summary>一緒に並んでいるもの（ビューアーの前後・曲のキュー）。表示中の並び順のまま。</summary>
    List<VideoItem> SiblingsOf(VideoItem item, object? source)
    {
        ItemsControl? owner = null;
        if (source is DependencyObject d) owner = ItemsControl.ItemsControlFromItemContainer(d);
        owner ??= SelectionList ?? ActiveList;
        var list = owner.Items.OfType<VideoItem>().ToList();
        return list.Contains(item) ? list : [item];
    }

    void OpenViewer(VideoItem item, object? source)
    {
        _hover.Stop();
        // 似ている写真のグループからは、最初から2枚を並べて比べる
        if (SimilarGroupOf(item) is { } group)
        {
            var members = group.Videos;
            Viewer.Open(SiblingsOf(item, source), item, compare: true, keepOne: keep => KeepOnly(keep, members));
            return;
        }
        Viewer.Open(SiblingsOf(item, source), item);
    }

    void PlayMusic(VideoItem item, object? source)
    {
        if (_player.Current == item) { _player.TogglePlayPause(); return; }
        _player.Play(SiblingsOf(item, source), item);
    }

    /// <summary>曲のタイルの ▶（再生中の曲なら一時停止／再開）。</summary>
    void PlayTrack_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not VideoItem item) return;
        DependencyObject? container = sender as DependencyObject;
        while (container != null && container is not ListBoxItem) container = System.Windows.Media.VisualTreeHelper.GetParent(container);
        PlayMusic(item, container);
        e.Handled = true;
    }

    void OpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (MenuTarget(sender) is { } item) OpenWithDefaultApp(item);
    }

    /// <summary>既定のアプリで開く（回数は数えない）。</summary>
    void OpenWithDefaultApp(VideoItem item)
    {
        var path = item.Locations.FirstOrDefault(File.Exists);
        if (path == null)
        {
            MessageBox.Show(this, Loc.T("ファイルが見つかりません（ドライブや NAS が接続されているか確認してください）。\n\n") + item.LocationsText,
                "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!MediaKinds.IsKnownMediaFile(path))
        {
            MessageBox.Show(this, Loc.T("動画・画像・音楽ではないファイルは開きません。\n\n") + path, "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            MessageBox.Show(this, Loc.T("開けませんでした: ") + ex.Message, "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    static void RevealInExplorer(VideoItem item)
    {
        var path = item.Locations.FirstOrDefault(File.Exists) ?? item.Path;
        Explorer.Select(path);
    }

    /// <summary>再生（表示）回数を1つ増やす。</summary>
    void CountUp(VideoItem item, bool save = true)
    {
        if (!_library.Items.TryGetValue(item.Key, out var entry))
            _library.Items[item.Key] = entry = new LibraryEntry();
        entry.PlayCount = item.PlayCount + 1;
        entry.LastPlayedUtc = DateTime.UtcNow;
        entry.Name = item.Name;
        SyncLibrary(item.Key);
        if (save) SaveLibrary(); // まとめて数えるときは、呼んだ側が最後に1回だけ保存する
    }

    // ================= ミニプレーヤー =================

    void UpdatePlayerUi()
    {
        var item = _player.Current;
        PlayerBar.Visibility = item != null ? Visibility.Visible : Visibility.Collapsed;
        PlayerBar.DataContext = item;
        if (item == null) { _playerTimer?.Stop(); return; }

        PlayerSubText.Text = string.Join("  ·  ", new[] { item.Artist, item.Album }.Where(s => s.Length > 0)) is { Length: > 0 } sub
            ? sub : item.Folder;
        PlayPauseIcon.Text = _player.IsPlaying ? "" : "";
        PlayPauseButton.ToolTip = _player.IsPlaying ? Loc.T("一時停止（Space）")
            : _player.PausedForPreview ? Loc.T("プレビュー・試聴の間だけ一時停止しています（終わると続きから再開。Space で今すぐ再生）")
            : Loc.T("再生（Space）");

        var accent = (System.Windows.Media.Brush)FindResource("AccentTextFillColorPrimaryBrush");
        var normal = (System.Windows.Media.Brush)FindResource("TextFillColorPrimaryBrush");
        ShuffleIcon.Foreground = _player.Shuffle ? accent : normal;
        ShuffleButton.ToolTip = _player.Shuffle ? Loc.T("シャッフル：オン") : Loc.T("シャッフル：オフ");
        RepeatIcon.Text = _player.Repeat == "One" ? "" : "";
        RepeatIcon.Foreground = _player.Repeat == "Off" ? normal : accent;
        RepeatButton.ToolTip = _player.Repeat switch
        {
            "One" => Loc.T("1曲リピート（クリックでオフ）"),
            "Off" => Loc.T("リピート：オフ（クリックで全曲リピート）"),
            _ => Loc.T("全曲リピート（クリックで1曲リピート）"),
        };
        MuteIcon.Text = _player.IsMuted || _player.Volume == 0 ? "" : "";
        MuteButton.ToolTip = _player.IsMuted ? Loc.T("ミュート解除") : Loc.T("ミュート");

        if (_player.IsPlaying) _playerTimer?.Start(); else _playerTimer?.Stop();
        UpdatePlayerPosition();
    }

    void UpdatePlayerPosition()
    {
        if (_player.Current == null) return;
        var dur = _player.Duration;
        var pos = _player.Position;
        PlayerDurText.Text = dur > TimeSpan.Zero ? VideoItem.FormatTime(dur) : "-:--";
        if (_seekDragging) return;
        PlayerPosText.Text = VideoItem.FormatTime(pos);
        _seekUpdating = true;
        PlayerSeek.Maximum = Math.Max(1, dur.TotalSeconds);
        PlayerSeek.Value = Math.Min(pos.TotalSeconds, PlayerSeek.Maximum);
        _seekUpdating = false;
    }

    void PlayerPlayPause_Click(object sender, RoutedEventArgs e) => _player.TogglePlayPause();
    void PlayerNext_Click(object sender, RoutedEventArgs e) => _player.Next();
    void PlayerPrev_Click(object sender, RoutedEventArgs e) => _player.Previous();
    void PlayerClose_Click(object sender, RoutedEventArgs e) => _player.Stop();

    void PlayerShuffle_Click(object sender, RoutedEventArgs e)
    {
        _player.Shuffle = !_player.Shuffle;
        _settings.MusicShuffle = _player.Shuffle;
        SaveSettings();
        UpdatePlayerUi();
    }

    void PlayerRepeat_Click(object sender, RoutedEventArgs e)
    {
        _player.Repeat = _player.Repeat switch { "All" => "One", "One" => "Off", _ => "All" };
        _settings.MusicRepeat = _player.Repeat;
        SaveSettings();
        UpdatePlayerUi();
    }

    void PlayerMute_Click(object sender, RoutedEventArgs e) => _player.IsMuted = !_player.IsMuted;

    void PlayerVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady) return;
        _player.Volume = e.NewValue;
        if (_player.IsMuted && e.NewValue > 0) _player.IsMuted = false;
        _settings.MusicVolume = e.NewValue;
        MuteIcon.Text = _player.IsMuted || e.NewValue == 0 ? "" : "";
    }

    void PlayerSeek_DragStarted(object sender, DragStartedEventArgs e) => _seekDragging = true;

    void PlayerSeek_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _seekDragging = false;
        _player.Seek(TimeSpan.FromSeconds(PlayerSeek.Value));
    }

    void PlayerSeek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_seekUpdating) return;
        if (_seekDragging) { PlayerPosText.Text = VideoItem.FormatTime(TimeSpan.FromSeconds(e.NewValue)); return; }
        _player.Seek(TimeSpan.FromSeconds(e.NewValue)); // バーをクリックした位置へ
    }

    /// <summary>ジャケット・曲名をクリック：一覧でその曲を選んで見せる。</summary>
    void PlayerJump_Click(object sender, MouseButtonEventArgs e)
    {
        if (_player.Current is not { } item) return;
        var target = _tabs.FirstOrDefault(t => t.Items.Contains(item))
                     ?? _tabs.FirstOrDefault(t => t.ItemsByKey.ContainsKey(item.Key));
        if (target == null) return;
        if (target != _tab) TabList.SelectedItem = target;
        var shown = target.ItemsByKey.TryGetValue(item.Key, out var it) ? it : item;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!ActiveList.Items.Contains(shown)) return;
            ActiveList.SelectedItem = shown;
            ActiveList.ScrollIntoView(shown);
        });
    }

    /// <summary>メディアキー・Space（音楽タブ）でプレーヤーを操作する。処理したら true。</summary>
    bool HandlePlayerKey(KeyEventArgs e)
    {
        if (_player.Current == null) return false;
        switch (e.Key)
        {
            case Key.MediaPlayPause: _player.TogglePlayPause(); return true;
            case Key.MediaNextTrack: _player.Next(); return true;
            case Key.MediaPreviousTrack: _player.Previous(); return true;
            case Key.MediaStop: _player.Stop(); return true;
            case Key.Space when _tab?.Media == MediaKinds.Music && Keyboard.Modifiers == ModifierKeys.None
                                && Keyboard.FocusedElement is not TextBox:
                _player.TogglePlayPause();
                return true;
        }
        return false;
    }
}
