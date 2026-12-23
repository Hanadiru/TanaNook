using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace VideoShelf;

public partial class MainWindow : Window, IItemToolTipHost
{
    /// <summary>サムネイルの大きさ（DIP）。Grid=サムネイル一覧、List=詳細リスト。</summary>
    static readonly Dictionary<string, (double GridW, double GridH, double ListW, double ListH)> ThumbSizes = new()
    {
        ["S"] = (184, 104, 96, 54),
        ["M"] = (256, 144, 144, 81),
        ["L"] = (352, 198, 208, 117),
        ["XL"] = (480, 270, 288, 162),
    };

    static readonly string[] ViewModes = ["Grid", "Thumbs", "Folder", "List", "Tag"];

    readonly AppSettings _settings;
    readonly LibraryFile _library;
    readonly ObservableCollection<LibraryTab> _tabs = new();
    LibraryTab? _tab; // 選択中のタブ

    readonly CancellationTokenSource _closing = new();
    readonly DispatcherTimer _searchTimer;
    bool _uiReady;
    bool _suppressUi; // タブ切替でコントロールに値を入れている最中

    public MainWindow()
    {
        // 前回「バックアップから復元」を選んでいたら、データを読む前に置き換える
        var restored = Backup.ApplyPending(Environment.GetCommandLineArgs(), BackupDirOf(TryLoadSettings()));
        _settings = DataStore.Load<AppSettings>(DataStore.SettingsFileName);
        _similarLevel = Math.Clamp(_settings.SimilarLevel, 0, 2);
        _library = DataStore.Load<LibraryFile>(DataStore.LibraryFileName);
        _brokenAtStart = DataStore.LoadFailures.Any(f => f is DataStore.SettingsFileName or DataStore.LibraryFileName);
        MigrateSettings();
        ApplyThemeMode(_settings.Theme); // 画面を作る前に（一瞬違う色で表示されないように）
        ApplyDesignState();
        ApplyRenderMode();

        InitializeComponent();
        if (Loc.IsEnglish)
        {
            // 英語は見出しが長いので、詳細リストの短い列を少し広げる
            DelColumn.Width = 152; CountColumn.Width = 96; DupColumn.Width = 96;
        }
        TileList.Overlay = MarqueeLayer;
        ApplyGlassPalette();
        // Windows のライト／ダーク・アクセント色が変わったら、ガラスの色も合わせる
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        UpdateThemeUi();
        PrefetchMenuItem.IsChecked = _settings.PrefetchThumbnails;
        Ffmpeg.Configure(_settings.FfmpegPath);
        Ffmpeg.Changed += OnFfmpegChanged;
        Closed += (_, _) => Ffmpeg.Changed -= OnFfmpegChanged;
        ThumbnailService.Instance.PrefetchProgress += OnPrefetchProgress;
        ThumbnailService.Instance.SetMemoryBudget(_settings.ThumbMemoryMB); PreviewClips.ApplyLimit(_settings.PreviewCacheMB);
        KnownKeys.BeginLoad();
        ApplyRibbon();
        LayoutUpdated += (_, _) => { UpdateRibbonCompact(); PlaceFolderKind(); UpdateLensInset(); };

        // サムネイルにカーソルを乗せている間のプレビュー
        _hover = new HoverPreview(() => _settings, text => { if (_tab != null) SetStatus(_tab, text); }, () => _player.IsPlaying);
        _player.StateChanged += () => _hover.ApplySettings(); // 曲を再生し始めたら、プレビューの音・試聴を止める
        // 音楽の再生中も試聴・音ありのプレビューをする（設定）：その間は音楽を一時停止して、終わったら再開
        _hover.PauseMusic = () => _player.PauseForPreview();
        _hover.ResumeMusic = () => _player.ResumeAfterPreview();
        _hover.NowPlaying = () => _player.Current;
        _hover.MusicMuted = () => _player.IsMuted;
        PreviewMouseMove += (_, e) => _hover.OnMouseMove(e.OriginalSource);
        // ファイル情報のポップアップ：出す／出さない（設定）と、出す位置（サムネイルの左端に合わせて上か下）
        ToolTipPlacer.Register();
        MouseLeave += (_, _) => _hover.Stop();
        Deactivated += (_, _) => _hover.Stop();
        PreviewMouseWheel += (_, _) => _hover.Stop();
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.VerticalChange != 0 || e.HorizontalChange != 0) _hover.Stop(); // 仮想化でタイルが入れ替わるので止める
        }), true);

        RestoreWindowPlacement();

        foreach (var ts in _settings.Tabs) _tabs.Add(new LibraryTab(ts, _closing.Token));
        TabList.ItemsSource = _tabs;
        UpdateCanClose();
        DeleteOrphanIndexes();

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); ApplyFilter(); };

        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseDown += (_, e) =>
        {
            // マウスの「戻る」ボタンで上のフォルダへ
            if (e.ChangedButton == MouseButton.XButton1 && Mode == "Folder") { NavigateUp(); e.Handled = true; }
        };
        Loaded += (_, _) =>
        {
            TabList.SelectedIndex = Math.Clamp(_settings.ActiveTab, 0, _tabs.Count - 1); // → ActivateTab
            if (restored != null)
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () => MessageBox.Show(this, restored, Loc.T("TanaNook - 復元"),
                    MessageBoxButton.OK, restored.StartsWith(Loc.T("復元できませんでした: ")) ? MessageBoxImage.Warning : MessageBoxImage.Information));
            else if (_brokenAtStart)
                Dispatcher.BeginInvoke(DispatcherPriority.Background, OfferRestoreAfterBrokenLoad);
        };
        DpiChanged += (_, _) => ApplyThumbSize();
        Closing += (_, _) => OnClosingWindow();
        InitMedia();

        _uiReady = true;
    }

    /// <summary>
    /// 旧バージョンの設定を移行する。タブ導入前のフォルダ1組 → 1つ目のタブ、
    /// 全体共通だった表示形式・サイズ → 各タブ。
    /// </summary>
    void MigrateSettings()
    {
        MigrateLegacyRoots();
        foreach (var t in _settings.Tabs)
        {
            t.ViewMode ??= _settings.ViewMode ?? "Grid";
            t.ThumbSize ??= _settings.ThumbSize ?? "M";
            if (!ViewModes.Contains(t.ViewMode)) t.ViewMode = "Grid";
            if (!ThumbSizes.ContainsKey(t.ThumbSize)) t.ThumbSize = "M";
            t.Media = MediaKinds.Normalize(t.Media);
            // ID はファイル名に使うので、英数字以外（書き換えられた設定など）なら作り直す
            if (!DataStore.IsSafeId(t.Id)) t.Id = Guid.NewGuid().ToString("N")[..12];
            // 書き換えられた・壊れた設定で空や null の項目があっても落ちないように
            t.Roots = (t.Roots ?? new List<string>()).Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
            t.Excludes = (t.Excludes ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            t.FavoriteFolders ??= new List<FolderFavorite>();
        }
        _settings.ViewMode = null;
        _settings.ThumbSize = null;
        if (_settings.Theme is not ("System" or "Light" or "Dark")) _settings.Theme = "System";
        if (_settings.DesignStyle is not (DesignState.Standard or DesignState.Glass or DesignState.GlassLens)) _settings.DesignStyle = DesignState.Standard;
    }

    void MigrateLegacyRoots()
    {
        if (_settings.Tabs.Count == 0)
        {
            var tab = new TabSettings
            {
                Roots = _settings.Roots ?? new List<string>(),
                SortKey = _settings.SortKey ?? "Name",
                Descending = _settings.Descending ?? false,
            };
            var legacyIndex = DataStore.PathOf("index.json");
            if (File.Exists(legacyIndex))
            {
                try { File.Move(legacyIndex, DataStore.PathOf($"index-{tab.Id}.json"), overwrite: true); } catch { }
            }
            _settings.Tabs.Add(tab);
            _settings.ActiveTab = 0;
        }
        _settings.Roots = null;
        _settings.SortKey = null;
        _settings.Descending = null;
    }

    /// <summary>閉じたタブの一覧キャッシュが残っていれば消す。</summary>
    void DeleteOrphanIndexes()
    {
        var keep = _tabs.Select(t => t.IndexFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Task.Run(() =>
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(DataStore.Dir, "index-*.json"))
                    if (!keep.Contains(Path.GetFileName(f)))
                        try { File.Delete(f); } catch { }
            }
            catch { }
        });
    }

    void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        // 画像ビューアーを開いている間はビューアーの操作を優先
        if (Viewer.IsOpen && Viewer.HandleKey(e)) return;
        if (HandlePlayerKey(e)) { e.Handled = true; return; }

        if (e.Key == Key.Enter && _tab?.Media != MediaKinds.Video && !(Keyboard.FocusedElement is TextBox)
            && SelectedVideos() is { Count: 1 } one)
        {
            OpenItem(one[0], Keyboard.FocusedElement as ListBoxItem); // 画像はビューアー、曲は再生
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && _tab?.Media == MediaKinds.Video
            && SelectionList is { IsKeyboardFocusWithin: true } selList && !(Keyboard.FocusedElement is TextBox)
            && !selList.SelectedItems.OfType<FolderNode>().Any()
            && SelectedVideosInClickOrder() is { Count: > 0 } videos)
        {
            // 動画: 選んだ順に再生（1本ならその動画）
            PlayInOrder(videos);
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            if (_tab != null) _ = RescanAsync(_tab);
        }
        else if (e.Key == Key.System && e.SystemKey == Key.Enter && !(Keyboard.FocusedElement is TextBox))
        {
            // Alt+Enter: 選択中の動画（なければ選択中のフォルダ）のプロパティ
            if (SelectedVideos() is { Count: > 0 } sel) ShowItemProperties(sel);
            else if (TileList.SelectedItems.OfType<FolderNode>().Select(f => f.Path).Where(p => p.Length > 0).ToList() is { Count: > 0 } folders)
                ShowProperties(folders);
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.F)
        {
            if (_settings.RibbonCollapsed) { SetRibbonCollapsed(false); UpdateLayout(); }
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
        else if (ctrl && !shift && e.Key == Key.E && !(Keyboard.FocusedElement is TextBox) && !Viewer.IsOpen)
        {
            // Ctrl+E: 選んだもののタグを編集（複数ならまとめて）
            EditTags(SelectedVideos());
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SearchBox.IsKeyboardFocused && SearchBox.Text.Length > 0)
        {
            SearchBox.Clear();
        }
        else if (ctrl && shift && e.Key == Key.D)
        {
            // ライト ⇔ ダーク
            SetTheme(IsDarkNow() ? "Light" : "Dark");
        }
        else if (ctrl && e.Key == Key.T)
        {
            NewTab();
        }
        else if (ctrl && e.Key == Key.W)
        {
            if (_tab != null) CloseTab(_tab);
        }
        else if (ctrl && e.Key == Key.Tab && _tabs.Count > 1)
        {
            int i = TabList.SelectedIndex + (shift ? -1 : 1);
            TabList.SelectedIndex = (i + _tabs.Count) % _tabs.Count;
        }
        else if (ctrl && shift && e.Key >= Key.D1 && e.Key <= Key.D5)
        {
            // Ctrl+Shift+1〜4: 表示モード（エクスプローラーの「表示」の切り替えと同じ指の位置）。5 は音楽タブのタグ表示
            SelectViewMode(e.Key - Key.D1);
        }
        else if (ctrl && shift && e.Key == Key.V && !(Keyboard.FocusedElement is TextBox))
        {
            // Ctrl+Shift+V: 表示モードを順に切り替える
            SelectViewMode(-1);
        }
        else if (ctrl && e.Key >= Key.D1 && e.Key <= Key.D9)
        {
            int i = e.Key == Key.D9 ? _tabs.Count - 1 : e.Key - Key.D1; // Ctrl+9 は最後のタブ
            if (i < _tabs.Count) TabList.SelectedIndex = i;
        }
        else if (e.Key == Key.F2 && _tab != null && !(Keyboard.FocusedElement is TextBox))
        {
            BeginRename(_tab);
        }
        else if (e.Key == Key.Delete && !(Keyboard.FocusedElement is TextBox) && SelectedVideos() is { Count: > 0 } sel)
        {
            // 削除候補の印を付ける／外す（ファイルは削除しない）
            SetDeleteCandidate(sel, !sel.All(i => i.IsDeleteCandidate));
        }
        else if (ctrl && e.Key == Key.F1)
        {
            SetRibbonCollapsed(!_settings.RibbonCollapsed);
        }
        else if (Mode == "Folder" && !(Keyboard.FocusedElement is TextBox)
                 && (e.Key == Key.Back || (e.Key == Key.System && e.SystemKey == Key.Up)))
        {
            NavigateUp(); // Backspace / Alt+↑
        }
        else
        {
            return;
        }
        e.Handled = true;
    }

    // ================= タブ =================

    void TabList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_uiReady && TabList.SelectedItem is LibraryTab tab) ActivateTab(tab);
    }

    async void ActivateTab(LibraryTab tab)
    {
        if (_tab == tab) return;
        RememberViewState();
        _tab = tab;
        _settings.ActiveTab = _tabs.IndexOf(tab);
        Viewer.Close();
        ApplyMedia();

        // タブごとの表示形式・サイズ・並び順・検索語を画面に反映
        _suppressUi = true;
        (tab.Settings.ViewMode switch
        {
            "List" => ViewListButton, "Folder" => ViewFolderButton, "Thumbs" => ViewThumbsButton,
            "Tag" => ViewTagButton, _ => ViewGridButton,
        }).IsChecked = true;
        UpdateFavFilterButton();
        (tab.Settings.ThumbSize switch { "S" => SizeSButton, "L" => SizeLButton, "XL" => SizeXLButton, _ => SizeMButton }).IsChecked = true;
        SortCombo.SelectedIndex = SortIndex(tab.Settings.SortKey);
        SearchBox.Text = tab.SearchText;
        _suppressUi = false;
        SearchPlaceholder.Visibility = tab.SearchText.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSortDirButton();

        ApplyViewMode();
        RestoreViewState(tab, tab.SelectedKey, tab.ScrollOffset);
        StatusText.Text = tab.Status;
        UpdateScanUi();
        UpdateCount();
        TabList.ScrollIntoView(tab);
        QueuePrefetch();

        if (!tab.IndexLoaded) await LoadTabAsync(tab);
    }

    /// <summary>初めて開いたタブ：キャッシュを即表示 → 差分スキャン。</summary>
    async Task LoadTabAsync(LibraryTab tab)
    {
        tab.IndexLoaded = true;
        SetStatus(tab, Loc.T("キャッシュを読み込み中..."));
        var sw = Stopwatch.StartNew();
        tab.Index = await Task.Run(() => DataStore.Load<IndexFile>(tab.IndexFileName));
        BuildItems(tab);
        SetStatus(tab, tab.Items.Count > 0
            ? Loc.F("キャッシュから表示しました（{0} ms）。更新を確認中...", sw.ElapsedMilliseconds)
            : "");

        if (tab.Settings.Roots.Count > 0) await RescanAsync(tab);
        else UpdateCount();
    }

    void NewTab_Click(object sender, RoutedEventArgs e) => NewTab();

    void NewTab()
    {
        // 表示形式・サイズは今のタブを引き継ぐ
        var tab = new LibraryTab(new TabSettings
        {
            ViewMode = _tab?.Settings.ViewMode ?? "Grid",
            ThumbSize = _tab?.Settings.ThumbSize ?? "M",
            ThumbInfo = _tab?.Settings.ThumbInfo,
            FolderStyle = _tab?.Settings.FolderStyle,
            Media = _tab?.Settings.Media ?? MediaKinds.Video,          // 種類も今のタブを引き継ぐ（フォルダ設定で変えられる）
            SortKey = _tab?.Settings.SortKey ?? "Name",
            Descending = _tab?.Settings.Descending ?? false,
        }, _closing.Token);
        _tabs.Add(tab);
        UpdateCanClose();
        TabList.SelectedItem = tab;
        SaveSettings();
        // 追加したらすぐフォルダを選べるように
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => OpenFoldersDialog(tab));
    }

    void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LibraryTab tab) CloseTab(tab);
        e.Handled = true;
    }

    void CloseTabMenu_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LibraryTab tab) CloseTab(tab);
    }

    void Tab_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 中クリックで閉じる
        if (e.ChangedButton == MouseButton.Middle && (sender as FrameworkElement)?.DataContext is LibraryTab tab)
        {
            CloseTab(tab);
            e.Handled = true;
        }
    }

    void CloseTab(LibraryTab tab)
    {
        if (_tabs.Count <= 1) return;
        if (tab.Settings.Roots.Count > 0 && MessageBox.Show(this,
                Loc.F("タブ「{0}」を閉じますか？\n\nこのタブのフォルダ設定は削除されます（ファイルと再生回数は削除されません）。", tab.Name),
                "TanaNook", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        int index = _tabs.IndexOf(tab);
        bool wasActive = tab == _tab;
        tab.Closed = true;
        tab.Cts.Cancel();
        if (wasActive)
        {
            _tab = null;
            TileList.ItemsSource = null;
            DetailList.ItemsSource = null;
        }
        _tabs.RemoveAt(index);
        if (wasActive) TabList.SelectedIndex = Math.Min(index, _tabs.Count - 1);

        var file = DataStore.PathOf(tab.IndexFileName);
        Task.Run(() => { try { File.Delete(file); } catch { } });
        UpdateCanClose();
        SaveSettings();
    }

    void UpdateCanClose()
    {
        foreach (var t in _tabs) t.CanClose = _tabs.Count > 1;
    }

    void TabStripHost_SizeChanged(object sender, SizeChangedEventArgs e)
        => TabList.MaxWidth = Math.Max(120, TabStripHost.ActualWidth - TabStripRight.ActualWidth - 48); // ＋ボタンと右端のボタンの分を残す

    // ================= リボン（上部のコマンドバー）の折りたたみ =================

    void Ribbon_Click(object sender, RoutedEventArgs e) => SetRibbonCollapsed(!_settings.RibbonCollapsed);

    void SetRibbonCollapsed(bool collapsed)
    {
        _settings.RibbonCollapsed = collapsed;
        ApplyRibbon();
        SaveSettings();
    }

    void ApplyRibbon()
    {
        bool collapsed = _settings.RibbonCollapsed;
        CommandBar.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        RibbonIcon.Text = collapsed ? "" : "";
        RibbonButton.ToolTip = collapsed ? Loc.T("リボンを表示（Ctrl+F1）") : Loc.T("リボンを折りたたむ（Ctrl+F1）");
    }

    /// <summary>リボンに「見せ方」を置いても、検索欄にこれだけの幅が残ること。</summary>
    const double MinSearchWidth = 140;

    /// <summary>
    /// フォルダ表示の「見せ方」アイコンを、リボンの表示切替の右に置く。
    /// リボンを折りたたんでいるとき・ウィンドウが狭くて検索欄が潰れるときは、パンくずの行の右に置く。
    /// </summary>
    void PlaceFolderKind()
    {
        bool folder = Mode == "Folder";
        bool top = folder && !_settings.RibbonCollapsed && FolderKindFitsInRibbon();
        var host = top ? FolderKindTopHost : FolderKindCrumbHost;
        if (FolderKindGroup.Parent != host)
        {
            ((Border)FolderKindGroup.Parent).Child = null;
            host.Child = FolderKindGroup;
            double h = top ? 32 : 28;
            foreach (var b in ((Panel)FolderKindGroup.Child).Children.OfType<FrameworkElement>()) b.Height = h;
        }
        var vis = top ? Visibility.Visible : Visibility.Collapsed;
        if (FolderKindTopHost.Visibility != vis) FolderKindTopHost.Visibility = vis;
    }

    // 動画・フォルダのタイルや行のポップアップ（ファイル情報）：有無と位置（ToolTipPlacer から聞かれる）
    bool IItemToolTipHost.ItemToolTipsEnabled => _settings.ItemToolTips;
    FrameworkElement IItemToolTipHost.ItemToolTipArea => ListArea;

    double _lensInset = -1;

    /// <summary>
    /// ガラス（屈折あり）では一覧をリボン・パンくずの下まで広げるので、一番上にいるときに隠れないよう
    /// サムネイル一覧の上に板の高さ分の空きを入れる（空きもスクロールするので、下へ送ると板の下を通る）。
    /// 棚・詳細リストは板の下から始める（下を流さない）。スクロールバーも板の下から。
    /// </summary>
    void UpdateLensInset()
    {
        UpdateLensStack();
        double inset = 0;
        if (DesignState.Current.IsLens)
        {
            foreach (var bar in new FrameworkElement[] { CommandBar, BreadcrumbBar })
            {
                if (!bar.IsVisible || bar.ActualHeight <= 0) continue;
                try { inset = Math.Max(inset, bar.TransformToVisual(ListArea).Transform(new Point(0, bar.ActualHeight)).Y + bar.Margin.Bottom); }
                catch (InvalidOperationException) { }
            }
        }
        if (Math.Abs(inset - _lensInset) < 0.5) return;
        var panel = FindDescendant<VirtualizingTilePanel>(TileList);
        var scroll = FindDescendant<ScrollViewer>(TileList);
        if (panel == null || scroll == null) return; // まだ一覧ができていない（次のレイアウトで）
        _lensInset = inset;
        panel.TopInset = inset > 0 ? inset + 12 : 0;
        TileList.Padding = inset > 0 ? new Thickness(12, 0, 12, 12) : new Thickness(12);
        ShelfList.Margin = DetailList.Margin = new Thickness(0, inset, 0, 0);
        if (scroll.Template?.FindName("PART_VerticalScrollBar", scroll) is FrameworkElement bar2)
            bar2.Margin = new Thickness(0, inset, 0, 0);
    }

    /// <summary>
    /// 屈折ありでリボンとパンくずが2段とも出ているときは、リボンの板をパンくずの下端まで延ばして1枚の板にし、
    /// パンくず側の板は消す（2枚の板が並んで2列に見えないように）。
    /// </summary>
    void UpdateLensStack()
    {
        bool stacked = DesignState.Current.IsLens && CommandBar.IsVisible && BreadcrumbBar.IsVisible;
        if (DesignState.Current.IsLensStacked != stacked) DesignState.Current.IsLensStacked = stacked;
        double extend = 0;
        if (stacked)
        {
            try { extend = Math.Max(0, BreadcrumbBar.TransformToVisual(CommandBar).Transform(new Point(0, BreadcrumbBar.ActualHeight)).Y - CommandBar.ActualHeight); }
            catch (InvalidOperationException) { }
            if (CrumbBackdrop.Visibility != Visibility.Collapsed) CrumbBackdrop.Visibility = Visibility.Collapsed;
        }
        else if (CrumbBackdrop.ReadLocalValue(VisibilityProperty) != DependencyProperty.UnsetValue)
            CrumbBackdrop.ClearValue(VisibilityProperty); // スタイル（屈折ありのときだけ出す）に戻す
        if (Math.Abs(CommandBackdrop.ExtendBottom - extend) > 0.5) CommandBackdrop.ExtendBottom = extend;
    }

    static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(root); i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit) return hit;
            if (FindDescendant<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    bool _ribbonCompact;

    /// <summary>ボタンの文字の幅。レイアウトのたび（スクロール中も）に使うので、文字・書体・DPI が同じなら測り直さない。</summary>
    double RibbonLabelWidth(TextBlock l, double dip)
    {
        var key = (l.Text, l.FontFamily, l.FontStyle, l.FontWeight, l.FontStretch, l.FontSize, dip);
        if (_ribbonLabelWidths.TryGetValue(l, out var known) && known.Key.Equals(key)) return known.Width;
        var ft = new FormattedText(l.Text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(l.FontFamily, l.FontStyle, l.FontWeight, l.FontStretch), l.FontSize, Brushes.Black, dip);
        _ribbonLabelWidths[l] = (key, ft.WidthIncludingTrailingWhitespace);
        return ft.WidthIncludingTrailingWhitespace;
    }
    readonly Dictionary<TextBlock, ((string, FontFamily, FontStyle, FontWeight, FontStretch, double, double) Key, double Width)> _ribbonLabelWidths = new();

    /// <summary>
    /// ウィンドウが狭くて検索欄が MinSearchWidth を切るときは、操作ボタン（フォルダ・サイズ変更・移動）の文字を隠して
    /// アイコンだけにする。文字を出したときの幅で判定するので、出す／隠すを行き来しない。
    /// </summary>
    void UpdateRibbonCompact()
    {
        if (CommandBar.ActualWidth <= 0 || !CommandBar.IsVisible) return;
        var labels = new[] { FoldersLabel, ResizeLabel, MoveLabel };
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double hidden = 0;
        if (_ribbonCompact)
            foreach (var l in labels)
            {
                if (((FrameworkElement)l.Parent).IsVisible == false) continue; // ボタンごと出ていない
                hidden += RibbonLabelWidth(l, dip) + l.Margin.Left;
            }
        // 「サムネイル内の文字」をリボンから外しているときは、その分も足して「全部出したときの幅」で考える
        // （隠している間は大きさが測れないので、出ていたときの幅を覚えておく）
        if (ThumbInfoGroup.IsVisible && ThumbInfoGroup.DesiredSize.Width > 0) _thumbInfoWidth = ThumbInfoGroup.DesiredSize.Width + ThumbInfoGroup.Margin.Right;
        double info = _thumbInfoByMode ? _thumbInfoWidth : 0;
        // タグ表示のまとめ方のアイコンも、パンくずの行へ移しているときはその幅を足す
        if (TagGroupHost.IsVisible && TagGroupHost.Parent == TagGroupTopSlot && TagGroupHost.DesiredSize.Width > 0)
            _tagGroupWidth = TagGroupHost.DesiredSize.Width + TagGroupHost.Margin.Right;
        double tag = IsTagView ? _tagGroupWidth : 0;
        // サムネイルの大きさのボタンも同じ（パンくずの行へ移しているときはその幅を足す）
        if (SizeGroup.Parent == SizeTopSlot && SizeGroup.DesiredSize.Width > 0)
            _sizeGroupWidth = SizeGroup.DesiredSize.Width + SizeGroup.Margin.Right;
        double now = RibbonRight.DesiredSize.Width - (FolderKindTopHost.IsVisible ? FolderKindTopHost.DesiredSize.Width : 0);
        if (SizeCompactHost.IsVisible && SizeCompactHost.DesiredSize.Width > 0)
            _sizeCompactWidth = SizeCompactHost.DesiredSize.Width + SizeCompactHost.Margin.Right;
        double full = now + hidden + (_thumbInfoSqueezed ? info : 0) + (_tagGroupInCrumb ? tag : 0) + (_sizeInCrumb ? _sizeGroupWidth : 0)
                      + (_sizeCompact ? _sizeGroupWidth - _sizeCompactWidth : 0);
        double labelsWidth = 0;
        foreach (var l in labels)
        {
            if (((FrameworkElement)l.Parent).IsVisible == false) continue;
            labelsWidth += RibbonLabelWidth(l, dip) + l.Margin.Left;
        }
        double filters = ((FrameworkElement)FavFilterButton.Parent).DesiredSize.Width + 8;
        double available = CommandBar.ActualWidth - CommandBar.Padding.Left - CommandBar.Padding.Right - 16;
        double search = Math.Min(380, available - full) - filters;
        // 1段目：ボタンの文字（フォルダ・サイズ変更・移動）を消してアイコンだけにする
        bool compact = search < MinSearchWidth + (_ribbonCompact ? 4 : 0);
        // 2段目：それでも足りないときは「サムネイル内の文字」をリボンから外す（⋯ メニューから同じものを選べる）。
        // 外さないと左の絞り込みボタン（RAW+JPEG など）や検索欄が切れる
        double searchCompact = Math.Min(380, available - (full - labelsWidth)) - filters;
        bool squeeze = compact && info > 0 && searchCompact < MinSearchWidth + (_thumbInfoSqueezed ? 4 : 0);
        if (squeeze != _thumbInfoSqueezed) { _thumbInfoSqueezed = squeeze; ApplyThumbInfoVisibility(); }
        // 3段目：まだ検索欄が狭いときは、タグ表示のまとめ方のアイコンをパンくずの行へ移す（フォルダの見せ方と同じ）
        double searchNoInfo = Math.Min(380, available - (full - labelsWidth - (squeeze ? info : 0))) - filters;
        bool tagCrumb = tag > 0 && compact && searchNoInfo < MinSearchWidth + (_tagGroupInCrumb ? 4 : 0);
        if (tagCrumb != _tagGroupInCrumb) PlaceTagGroup(tagCrumb);
        // 4段目：それでも狭いとき（画像タブのタグ表示など、ボタンが多いとき）は、サムネイルの大きさのボタンもパンくずの行へ。
        // パンくずの行が出ている表示（フォルダ・タグ表示）のときだけ
        double searchNoTag = searchNoInfo + (tagCrumb ? tag : 0);
        bool sizeCrumb = compact && BreadcrumbBar.Visibility == Visibility.Visible
                         && searchNoTag < MinSearchWidth + (_sizeInCrumb ? 4 : 0);
        if (sizeCrumb != _sizeInCrumb) PlaceSizeGroup(sizeCrumb);
        // 5段目：パンくずの行が無い表示（一覧・サムネイルのみ）でまだ狭いときは、大きさのボタンを1つにまとめる
        double gain = _sizeGroupWidth - _sizeCompactWidth;
        bool sizeCompact = compact && !sizeCrumb && searchNoTag < MinSearchWidth + (_sizeCompact ? 4 : 0) && gain > 0;
        if (sizeCompact != _sizeCompact)
        {
            _sizeCompact = sizeCompact;
            SizeTopSlot.Visibility = sizeCompact ? Visibility.Collapsed : Visibility.Visible;
            SizeCompactHost.Visibility = sizeCompact ? Visibility.Visible : Visibility.Collapsed;
        }
        if (compact == _ribbonCompact) return;
        _ribbonCompact = compact;
        foreach (var l in labels) l.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    bool _thumbInfoByMode, _thumbInfoSqueezed, _tagGroupInCrumb, _sizeInCrumb, _sizeCompact;
    double _sizeCompactWidth = 64;

    static string SizeLabel(string? size) => size switch { "S" => Loc.T("小"), "L" => Loc.T("大"), "XL" => Loc.T("特大"), _ => Loc.T("中") };

    void SizeCompact_Click(object sender, RoutedEventArgs e)
    {
        SizeCompactButton.IsChecked = true; // 見た目はいつも選択中（メニューで選ぶ）
        var menu = SizeCompactButton.ContextMenu;
        foreach (var mi in menu.Items.OfType<MenuItem>()) mi.IsChecked = (string)mi.Tag == (_tab?.Settings.ThumbSize ?? "M");
        menu.PlacementTarget = SizeCompactButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    void SizeCompactItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string size }) return;
        (size switch { "S" => SizeSButton, "L" => SizeLButton, "XL" => SizeXLButton, _ => SizeMButton }).IsChecked = true; // ThumbSize_Checked が反映する
    }
    double _sizeGroupWidth = 190; // 一度も測っていないときの目安

    void PlaceSizeGroup(bool crumb)
    {
        _sizeInCrumb = crumb;
        var slot = crumb ? SizeCrumbSlot : SizeTopSlot;
        if (SizeGroup.Parent == slot) return;
        ((Border)SizeGroup.Parent).Child = null;
        SizeGroup.Margin = crumb ? new Thickness(0, 0, 8, 0) : new Thickness(0, 0, 12, 0);
        slot.Child = SizeGroup;
    }
    double _tagGroupWidth = 180; // 一度も出ていないときの目安

    void PlaceTagGroup(bool crumb)
    {
        _tagGroupInCrumb = crumb;
        var slot = crumb ? TagGroupCrumbSlot : TagGroupTopSlot;
        if (TagGroupHost.Parent == slot) return;
        ((Border)TagGroupHost.Parent).Child = null;
        slot.Child = TagGroupHost;
    }
    double _thumbInfoWidth = 150; // 一度も出ていないときの目安

    void ApplyThumbInfoVisibility()
    {
        var vis = _thumbInfoByMode && !_thumbInfoSqueezed ? Visibility.Visible : Visibility.Collapsed;
        if (ThumbInfoGroup.Visibility != vis) ThumbInfoGroup.Visibility = vis;
    }

    /// <summary>リボンの右側に「見せ方」を足しても、左の検索欄（＋絞り込みボタン）が MinSearchWidth 以上残るか。</summary>
    bool FolderKindFitsInRibbon()
    {
        if (CommandBar.ActualWidth <= 0) return true;
        FolderKindGroup.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double kind = FolderKindGroup.DesiredSize.Width + 8;
        // 置き場所によって変わらない幅（今リボンに入っていればその分を引く）
        double others = RibbonRight.DesiredSize.Width - (FolderKindTopHost.IsVisible ? FolderKindTopHost.DesiredSize.Width : 0);
        double filters = ((FrameworkElement)FavFilterButton.Parent).DesiredSize.Width + 8;
        double available = CommandBar.ActualWidth - CommandBar.Padding.Left - CommandBar.Padding.Right - 16; // 16 = 間の余白の最小
        double searchGroup = Math.Min(380, available - others - kind);
        return searchGroup - filters >= MinSearchWidth;
    }

    // ================= 設定（プロパティ） =================

    void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    /// <summary>設定を開く。page を渡すとその項目から（"General" など）。</summary>
    internal void OpenSettings(string? page = null)
    {
        _hover.Stop();
        var dlg = new SettingsWindow(_settings, ApplyStackScale, CleanUnusedThumbsAsync) { Owner = this };
        if (page != null) dlg.SelectPage(page);
        if (dlg.ShowDialog() != true) return;
        Ffmpeg.Configure(_settings.FfmpegPath);
        ApplyStackScale(_settings.StackScale);
        if (_similarLevel != _settings.SimilarLevel)
        {
            _similarLevel = _settings.SimilarLevel;
            if (_tab != null && Mode == "Folder" && TagGroupOf(_tab) == "Similar") { ShowFolder(_tab); UpdateCount(); SetStatus(_tab, SimilarStatus(_tab)); }
        }
        ThumbnailService.Instance.SetMemoryBudget(_settings.ThumbMemoryMB); PreviewClips.ApplyLimit(_settings.PreviewCacheMB);
        _hover.ApplySettings();
        SaveSettings();
        if (Loc.Resolve(_settings.Language) != Loc.Lang)
        {
            // 言語は起動時に決めるので、再起動して反映する（どちらの言語の人にも読めるよう両方で出す）
            var ask = "表示言語の変更は、アプリを再起動すると反映されます。今すぐ再起動しますか？\n\n"
                    + "The display language changes after TanaNook restarts. Restart now?";
            if (MessageBox.Show(this, ask, "TanaNook", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                try { Backup.Relaunch(); Close(); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning); }
            }
        }
    }

    /// <summary>
    /// ffmpeg が使えるようになったら、前に作れなかったサムネイルを作り直せるようにする
    /// （作れなかった印を消して、今の一覧のサムネイルを頼み直す）。
    /// </summary>
    void OnFfmpegChanged()
    {
        if (Ffmpeg.Path == null) return;
        Dispatcher.BeginInvoke(async () =>
        {
            int n = await Task.Run(ThumbnailService.ForgetFailures);
            if (n > 0 && _tab != null)
            {
                foreach (var item in _tab.Items.Where(i => i.Thumbnail == null)) ThumbnailService.Instance.Request(item);
                SetStatus(_tab, Loc.F("ffmpeg を使えるようになりました。作れなかったサムネイル {0:N0} 件を作り直します。", n));
            }
        });
    }

    void CleanThumbs_Click(object sender, RoutedEventArgs e) => _ = CleanUnusedThumbsAsync();

    /// <summary>どのタブからも使われていないサムネイルを数え、確認してから削除する。結果の説明を返す（やめたら null）。</summary>
    async Task<string?> CleanUnusedThumbsAsync()
    {
        if (_tabs.Any(t => t.Scanning))
        {
            MessageBox.Show(this, Loc.T("スキャン中です。終わってからもう一度お試しください。"), "TanaNook", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        var (files, bytes) = await Task.Run(() => ThumbnailService.FindUnused(KeysInUse()));
        if (files.Count == 0)
        {
            MessageBox.Show(this, Loc.T("使われていないサムネイルはありません。"), "TanaNook", MessageBoxButton.OK, MessageBoxImage.Information);
            return Loc.T("使われていないサムネイルはありません。");
        }
        var owner = OwnedWindows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? (Window)this;
        if (MessageBox.Show(owner,
                Loc.F("どのタブのファイルにも当てはまらないサムネイルが {0:N0} 個（{1:N1} MB）あります。削除しますか？\n\n", files.Count, bytes / 1048576.0) +
                Loc.T("削除されたファイル・タブから外したフォルダのファイルのものです（接続できない NAS のファイルのものは含みません）。\n") +
                Loc.T("ファイルが戻ってきたときは、もう一度作り直します。"),
                "TanaNook", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return null;
        int deleted = await Task.Run(() =>
        {
            int n = 0;
            foreach (var f in files) try { File.Delete(f); n++; } catch { }
            return n;
        });
        var msg = Loc.F("使われていないサムネイル {0:N0} 個（{1:N1} MB）を削除しました。", deleted, bytes / 1048576.0);
        if (_tab != null) SetStatus(_tab, msg);
        return msg;
    }

    void TabList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // タブが多くてはみ出したらホイールで横スクロール
        if (FindScrollViewer(TabList) is { } sv)
        {
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta / 2.0);
            e.Handled = true;
        }
    }

    // ---- 名前の変更（ダブルクリック / F2 / 右クリック） ----

    void Tab_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && (sender as FrameworkElement)?.DataContext is LibraryTab { IsRenaming: false } tab)
        {
            BeginRename(tab);
            e.Handled = true;
        }
    }

    void RenameTab_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LibraryTab tab) BeginRename(tab);
    }

    void BeginRename(LibraryTab tab)
    {
        TabList.SelectedItem = tab;
        tab.EditName = tab.Name;
        tab.IsRenaming = true;
    }

    void RenameBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } box)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { box.Focus(); box.SelectAll(); });
    }

    void RenameBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not LibraryTab tab) return;
        if (e.Key == Key.Enter) { EndRename(tab, commit: true); e.Handled = true; }
        else if (e.Key == Key.Escape) { EndRename(tab, commit: false); e.Handled = true; }
    }

    void RenameBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LibraryTab { IsRenaming: true } tab) EndRename(tab, commit: true);
    }

    void EndRename(LibraryTab tab, bool commit)
    {
        if (!tab.IsRenaming) return;
        tab.IsRenaming = false;
        if (!commit) return;
        var name = tab.EditName.Trim();
        // 空にしたら自動の名前（最初のフォルダ名）に戻す
        tab.Settings.CustomName = name.Length > 0;
        tab.Settings.Name = name.Length > 0 ? name : LibraryTab.DefaultName(tab.Settings.Roots);
        tab.RefreshHeader();
        SaveSettings();
    }

    void TabFolders_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LibraryTab tab)
        {
            TabList.SelectedItem = tab;
            OpenFoldersDialog(tab);
        }
    }

    void TabRescan_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not LibraryTab tab) return;
        TabList.SelectedItem = tab;
        if (tab.IndexLoaded) _ = RescanAsync(tab);
    }

    // ================= スキャン・一覧の構築 =================

    async Task RescanAsync(LibraryTab tab)
    {
        if (tab.Closed) return;
        if (tab.Scanning) { tab.RescanPending = true; return; }
        tab.Scanning = true;
        if (tab == _tab) UpdateScanUi();
        try
        {
            do
            {
                tab.RescanPending = false;
                var sw = Stopwatch.StartNew();
                var roots = tab.Settings.Roots.ToList();
                var excludes = tab.Settings.Excludes.ToList();
                var media = tab.Media;
                var known = await Task.Run(() => KnownEntries(tab));
                var progress = new Progress<string>(s => SetStatus(tab, s));
                var result = await Task.Run(() => Scanner.ScanAsync(roots, known, progress, tab.Cts.Token, MediaKinds.Extensions(media), excludes));
                if (tab.Closed) return;
                if (tab.Media != media) { tab.RescanPending = true; continue; } // スキャン中に種類が変わった → やり直す

                var removed = DeletedEntries(tab.Index.Entries, result, roots, excludes);
                tab.Index = new IndexFile { Entries = result.Entries };
                var snapshot = tab.Index;
                var found = result.Entries;
                _ = Task.Run(() =>
                {
                    KnownKeys.Remove(removed.Select(e => e.Path));
                    KnownKeys.Add(found);
                });
                foreach (var e in removed) _orphanCandidates.Add(e.Key);
                var file = tab.IndexFileName;
                _ = Task.Run(() =>
                {
                    try { DataStore.Save(file, snapshot, compact: true); } catch { }
                });

                BuildItems(tab);

                var msg = Loc.F("スキャン完了 {0:0.0} 秒 ・ ファイル {1:N0} 個（重複をまとめて {2:N0} 件）", sw.Elapsed.TotalSeconds, result.Entries.Count, tab.Items.Count);
                if (result.Hashed > 0) msg += Loc.F(" ・ 新規 {0:N0}", result.Hashed);
                if (result.Failed > 0) msg += Loc.F(" ・ 読めないファイル {0:N0}", result.Failed);
                if (result.OfflineRoots.Count > 0)
                    msg += Loc.T(" ・ ⚠ 接続できないため前回の情報を表示: ") + string.Join(", ", result.OfflineRoots);
                SetStatus(tab, msg);
            } while (tab.RescanPending && !tab.Cts.IsCancellationRequested);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SetStatus(tab, Loc.T("スキャンに失敗しました: ") + ex.Message);
        }
        finally
        {
            tab.Scanning = false;
            if (tab == _tab) UpdateScanUi();
            if (!_tabs.Any(t => t.Scanning)) _ = DeleteOrphanThumbnailsAsync();
        }
    }

    // ================= 削除されたファイルのサムネイル =================

    /// <summary>削除された（かもしれない）ファイルの内容キー。どのタブにも無くなったらサムネイルを消す。</summary>
    readonly HashSet<string> _orphanCandidates = new();

    /// <summary>
    /// 前回あって今回のスキャンで見つからなかったファイル（＝削除・移動・名前変更）。
    /// 接続できなかったフォルダと、タブから外したフォルダの分は含めない（戻ってきたときにサムネイルを使えるように）。
    /// </summary>
    static List<IndexEntry> DeletedEntries(List<IndexEntry> before, ScanResult result, List<string> roots, List<string> excludes)
    {
        // 除外しただけのファイルは削除ではない（サムネイルも識別情報も残し、除外を戻したらすぐ出せるようにする）
        var rules = new ExcludeRules(excludes);
        var now = result.Entries.Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var online = roots.Except(result.OfflineRoots, StringComparer.OrdinalIgnoreCase)
                          .Select(r => r.EndsWith('\\') ? r : r + "\\").ToList();
        return before.Where(e => !now.Contains(e.Path) && !rules.ExcludesFile(e.Path)
                                 && online.Any(r => e.Path.StartsWith(r, StringComparison.OrdinalIgnoreCase)))
                     .ToList();
    }

    /// <summary>全タブ（まだ開いていないタブはキャッシュファイル）で使われている内容キー。</summary>
    HashSet<string> KeysInUse()
    {
        var used = new HashSet<string>();
        foreach (var t in _tabs)
        {
            var entries = t.IndexLoaded ? t.Index.Entries : LoadIndexQuiet(t.IndexFileName);
            foreach (var e in entries) used.Add(e.Key);
        }
        return used;
    }

    static List<IndexEntry> LoadIndexQuiet(string file)
    {
        try { return DataStore.LoadFrom<IndexFile>(DataStore.PathOf(file)).Entries; }
        catch { return []; }
    }

    bool _cleaning;

    /// <summary>削除されたファイルのうち、どのタブにも残っていないもののサムネイルを消す。</summary>
    /// <param name="quiet">消した数を表示しない（タグを書き込んで内容キーが変わった分など、ファイルは消えていないとき）。</param>
    async Task DeleteOrphanThumbnailsAsync(bool quiet = false)
    {
        if (_cleaning || _orphanCandidates.Count == 0) return;
        _cleaning = true;
        try
        {
            var candidates = _orphanCandidates.ToList();
            _orphanCandidates.Clear();
            var loaded = _tabs.Where(t => t.IndexLoaded).SelectMany(t => t.Index.Entries).Select(e => e.Key).ToHashSet();
            var unloaded = _tabs.Where(t => !t.IndexLoaded).Select(t => t.IndexFileName).ToList();
            int n = await Task.Run(() =>
            {
                foreach (var file in unloaded)
                    foreach (var e in LoadIndexQuiet(file)) loaded.Add(e.Key);
                return ThumbnailService.DeleteFromDisk(candidates.Where(k => !loaded.Contains(k)));
            });
            if (n > 0 && !quiet && _tab != null && !_tab.Scanning)
                SetStatus(_tab, _tab.Status + Loc.F(" ・ 削除されたファイルのサムネイル {0:N0} 枚を削除", n));
        }
        finally { _cleaning = false; }
    }

    /// <summary>
    /// スキャン時に再利用できる既知のファイル情報。このタブの分を優先し、他のタブの分も使う
    /// （同じフォルダを別タブでも登録しているときにハッシュを計算し直さない）。
    /// </summary>
    IndexFile KnownEntries(LibraryTab tab)
    {
        var entries = new List<IndexEntry>(tab.Index.Entries);
        foreach (var other in _tabs)
            if (other != tab && other.IndexLoaded) entries.AddRange(other.Index.Entries);
        // 閉じたタブ・外したフォルダ・まだ開いていないタブの分も（keys.json）
        entries.AddRange(KnownKeys.Snapshot());
        return new IndexFile { Entries = entries };
    }

    /// <summary>一覧キャッシュから表示用の項目を作る。同じ内容キーは1つにまとめ、最初に見つかった場所を参照先にする。</summary>
    void BuildItems(LibraryTab tab)
    {
        bool active = tab == _tab;
        // 起動直後（前回終了時の選択・スクロール位置をまだ戻していない）なら覚えておいた値を使う
        bool pending = active && tab.PendingRestore;
        var selectedKey = active && !pending ? (ActiveList.SelectedItem as VideoItem)?.Key : tab.SelectedKey;
        var offset = active && !pending ? CurrentScrollOffset() : tab.ScrollOffset;
        var previous = tab.ItemsByKey;

        var entries = tab.Index.Entries;
        var items = new List<VideoItem>(entries.Count);
        var byKey = new Dictionary<string, VideoItem>(entries.Count);
        var locations = new Dictionary<string, List<string>>(entries.Count);

        foreach (var e in entries)
        {
            if (locations.TryGetValue(e.Key, out var locs))
            {
                locs.Add(e.Path); // 2つ目以降の場所
                continue;
            }

            var modified = new DateTime(e.MtimeUtcTicks, DateTimeKind.Utc).ToLocalTime();
            // 同じものは使い回す（サムネイルの再読み込み・ちらつきを防ぐ）
            var item = previous.TryGetValue(e.Key, out var prev)
                       && string.Equals(prev.Path, e.Path, StringComparison.OrdinalIgnoreCase)
                       && prev.Size == e.Size && prev.Modified == modified && prev.Media == tab.Media
                ? prev
                : new VideoItem(e.Key, e.Path, e.Size, modified, tab.Media);

            ApplyLibrary(item);

            locations[e.Key] = new List<string> { e.Path };
            byKey[e.Key] = item;
            items.Add(item);
        }
        foreach (var item in items) item.SetLocations(locations[item.Key]);
        CollapseRawJpegPairs(tab, items, byKey);

        tab.Items = items;
        tab.ItemsByKey = byKey;
        tab.View = new ListCollectionView(items)
        {
            CustomSort = CreateComparer(tab.Settings),
            Filter = o => FilterItem(tab, o),
        };
        tab.Tree = null; // フォルダ表示は必要になったら作り直す
        // 曲はタイトル・アーティスト・アルバムで並べ替え・検索するので、まだ読んでいない情報を裏で読む
        if (tab.Media == MediaKinds.Music) MetaService.Instance.RequestAll(items);

        if (active)
        {
            BindActiveList();
            RestoreViewState(tab, selectedKey, offset);
            UpdateCount();
        }
        else
        {
            tab.SelectedKey = selectedKey;
        }
        QueuePrefetch();
    }

    // ---- タブ切替・再構築で表示位置を保つ ----

    void RememberViewState()
    {
        if (_tab == null || _tab.PendingRestore) return; // まだ一覧が出来ていない：前回の値を残す
        _tab.SelectedKey = (ActiveList.SelectedItem as VideoItem)?.Key;
        _tab.ScrollOffset = CurrentScrollOffset();
    }

    void RestoreViewState(LibraryTab tab, string? selectedKey, double offset)
    {
        if (tab.ItemsByKey.Count > 0) tab.PendingRestore = false; // 一覧が出来て戻した（以後は今の画面を覚える）
        if (selectedKey != null && tab.ItemsByKey.TryGetValue(selectedKey, out var sel))
            ActiveList.SelectedItem = sel;
        // レイアウトが済んでからスクロール位置を戻す。起動直後は一覧の高さがまだ決まっていないことがあるので、
        // その位置までスクロールできるようになるまで少し待って繰り返す（最大 約3秒）
        _scrollTarget = offset > 0 ? (tab, offset) : null;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_tab == tab) FindScrollViewer(ActiveList)?.ScrollToVerticalOffset(offset);
            if (_scrollTarget?.Tab == tab) RetryScrollTarget(0);
        });
    }

    (LibraryTab Tab, double Offset)? _scrollTarget;

    void RetryScrollTarget(int tries)
    {
        if (_scrollTarget is not var (tab, offset) || _tab != tab) { _scrollTarget = null; return; }
        var sv = FindScrollViewer(ActiveList);
        if (sv != null && sv.ScrollableHeight + 1 >= offset)
        {
            sv.ScrollToVerticalOffset(offset);
            _scrollTarget = null;
            return;
        }
        if (tries >= 30) { sv?.ScrollToVerticalOffset(offset); _scrollTarget = null; return; }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) => { timer.Stop(); RetryScrollTarget(tries + 1); };
        timer.Start();
    }

    /// <summary>今のスクロール位置（位置を戻している途中なら、戻そうとしている位置）。</summary>
    double CurrentScrollOffset()
        => _scrollTarget is var (tab, offset) && tab == _tab ? offset : FindScrollViewer(ActiveList)?.VerticalOffset ?? 0;

    static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv) return sv;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    readonly HoverPreview _hover;

    void SetStatus(LibraryTab tab, string text)
    {
        tab.Status = text;
        if (tab == _tab) StatusText.Text = text;
    }

    void UpdateScanUi()
    {
        bool scanning = _tab?.Scanning == true;
        RescanButton.IsEnabled = !scanning;
        ScanProgress.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
        UpdateEmptyState();
    }

    // ---- ウィンドウの位置・大きさ・最大化（終了時の状態で開く） ----

    WindowState _lastShownState = WindowState.Normal;

    void RestoreWindowPlacement()
    {
        if (_settings.WindowWidth > 300 && _settings.WindowHeight > 200)
        {
            Width = _settings.WindowWidth;
            Height = _settings.WindowHeight;
        }
        // 位置は、タイトルバーのあたりが今の画面のどこかに見えるときだけ戻す（外したモニターの上には出さない）
        if (_settings.WindowLeft is double left && _settings.WindowTop is double top)
        {
            var grip = new Rect(left + 40, top, Math.Max(60, Width - 80), 32);
            var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                                  SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (screen.IntersectsWith(grip) && Rect.Intersect(screen, grip) is { Width: >= 60, Height: >= 16 })
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }
        if (_settings.WindowMaximized) WindowState = WindowState.Maximized; // 位置を決めてから最大化（同じモニターで開く）
        _lastShownState = WindowState;
        StateChanged += (_, _) => { if (WindowState != WindowState.Minimized) _lastShownState = WindowState; };
    }

    void SaveWindowPlacement()
    {
        // 最大化・最小化中は、元の大きさに戻したときの位置と大きさを覚える
        var b = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (!b.IsEmpty && b.Width > 300 && b.Height > 200 && !double.IsNaN(b.Left))
        {
            _settings.WindowWidth = b.Width;
            _settings.WindowHeight = b.Height;
            _settings.WindowLeft = Math.Round(b.Left);
            _settings.WindowTop = Math.Round(b.Top);
        }
        _settings.WindowMaximized = WindowState == WindowState.Maximized
            || (WindowState == WindowState.Minimized && _lastShownState == WindowState.Maximized);
    }

    void OnClosingWindow()
    {
        _videoPlayer?.Close(); // 見ていた位置を記録してから
        _closing.Cancel();
        if (_restoring)
        {
            // 復元を予約した：次の起動で置き換えるので、ここでは何も書かない
            DataStore.Frozen = true;
            return;
        }
        SaveWindowPlacement();
        RememberViewState();
        foreach (var t in _tabs) t.SaveViewState();
        SaveSettings();
        TitleService.FlushIfCreated();
        MetaService.FlushIfCreated();
        SimilarService.FlushIfCreated();
        try { _player.Stop(); } catch { }
        try
        {
            var used = KeysInUse();
            ThumbnailService.DeleteFromDisk(_orphanCandidates.Where(k => !used.Contains(k)));
            KnownKeys.Save(used);
        }
        catch { }
        SaveLibrary();
        AutoExport();
    }

    // ================= 終了時の自動エクスポート =================

    /// <summary>
    /// 既定の保存先（ドキュメント\TanaNook バックアップ）。旧名（MediaNook・VideoShelf）のフォルダしか無ければ、名前を変えて引き継ぐ。
    /// </summary>
    public static string DefaultExportDir => _defaultExportDir.Value;

    static readonly Lazy<string> _defaultExportDir = new(() =>
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return DataStore.Adopt(DataStore.Names.Select(n => Path.Combine(docs, n + " バックアップ")).ToArray());
    });

    string ExportDir => BackupDirOf(_settings);

    static string BackupDirOf(AppSettings? s) =>
        string.IsNullOrWhiteSpace(s?.AutoExportDir) ? DefaultExportDir : s.AutoExportDir;

    static AppSettings? TryLoadSettings()
    {
        try { return DataStore.LoadFrom<AppSettings>(DataStore.PathOf(DataStore.SettingsFileName)); }
        catch { return null; }
    }

    bool _restoring;      // 復元を予約して終了するところ
    readonly bool _brokenAtStart; // 起動時に設定か再生回数が壊れていて読めなかった

    /// <summary>
    /// 終了時の自動バックアップ。設定・タブ・再生回数・お気に入り・削除候補などデータを丸ごと zip に入れる
    /// （1日1ファイル。新しい7日分を残す）。起動時にデータが壊れていたときは、その日の正常なバックアップを
    /// 上書きしないよう時刻付きの別ファイルにする（数えず、消さない）。
    /// </summary>
    void AutoExport()
    {
        if (!_settings.AutoExport) return;
        try
        {
            var name = _brokenAtStart
                ? $"{Backup.Prefix}{DateTime.Now:yyyyMMdd-HHmmss}.zip"
                : $"{Backup.Prefix}{DateTime.Now:yyyyMMdd}.zip";
            Backup.Create(ExportDir, name); // 失敗したら例外で下の削除まで行かない（古いものを消して数が減ることはない）
            Backup.PruneDaily(ExportDir);
        }
        catch { }
    }

    void BackupNow_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SaveSettings();
            SaveLibrary();
            TitleService.FlushIfCreated();
            // 手動のバックアップは毎日の 7 つとは別に残す（自動では消さない）
            var path = Backup.Create(ExportDir, $"{Backup.Prefix}{DateTime.Now:yyyyMMdd-HHmmss}.zip");
            if (_tab != null) SetStatus(_tab, Loc.T("バックアップしました: ") + path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Loc.T("バックアップできませんでした: ") + ex.Message, "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void Restore_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.T("バックアップから復元"),
            Filter = Loc.T("TanaNook バックアップ (*.zip)|*.zip"),
        };
        if (Directory.Exists(ExportDir)) dlg.InitialDirectory = ExportDir;
        if (dlg.ShowDialog(this) != true) return;
        ConfirmRestore(dlg.FileName, null);
    }

    /// <summary>起動時に設定か再生回数が読めなかったとき、最新のバックアップから戻すか聞く。</summary>
    void OfferRestoreAfterBrokenLoad()
    {
        var latest = Backup.Latest(ExportDir);
        var broken = string.Join(Loc.T("・"), DataStore.LoadFailures.Where(f => f is DataStore.SettingsFileName or DataStore.LibraryFileName));
        if (latest == null)
        {
            MessageBox.Show(this, Loc.F("データ（{0}）が壊れていて読めませんでした。壊れたファイルはデータフォルダに「.broken-日時」を付けて残しています。\n\n", broken)
                + Loc.T("バックアップの保存先にバックアップが見つかりませんでした。別の場所にある場合は「⋯ → バックアップから復元...」で選んでください。"),
                "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ConfirmRestore(latest.FullName, Loc.F("データ（{0}）が壊れていて読めませんでした。\n\n", broken));
    }

    void ConfirmRestore(string path, string? reason)
    {
        Backup.Manifest m;
        try { m = Backup.Inspect(path); }
        catch (Exception ex)
        {
            MessageBox.Show(this, Loc.T("このバックアップは読めませんでした: ") + ex.Message, "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var msg = (reason ?? "")
            + Loc.F("バックアップ（{0:yyyy/MM/dd HH:mm}）の状態に戻しますか？\n", m.CreatedLocal)
            + Loc.F("・タブ {0} 個（読み込むフォルダ・表示の設定を含む）\n", m.Tabs)
            + Loc.F("・再生回数・お気に入り・削除候補・タグ・動画の再生位置の記録 {0:N0} 件", m.LibraryItems)
            + (m.PlaybackItems > 0 ? Loc.F("（うち再生位置・再生済み {0:N0} 件）", m.PlaybackItems) : "") + "\n\n"
            + Loc.T("今の設定・タブ・再生回数などは、すべてこのバックアップの内容に置き換わります。")
            + Loc.T("今の状態は「…-復元前.zip」としてバックアップの保存先に控えを残すので、やり直すこともできます。\n\n")
            + Loc.T("アプリを再起動して復元します。");
        if (MessageBox.Show(this, msg, Loc.T("TanaNook - 復元"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        try
        {
            Backup.Schedule(path);
            Backup.Relaunch();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Loc.T("復元を始められませんでした: ") + ex.Message, "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _restoring = true;
        Close();
    }

    /// <summary>タブの並び・各タブの設定・選択中のタブを保存（次回起動時に復元）。</summary>
    void SaveSettings()
    {
        _settings.Tabs = _tabs.Select(t => t.Settings).ToList();
        if (_tab != null) _settings.ActiveTab = _tabs.IndexOf(_tab);
        try { DataStore.Save(DataStore.SettingsFileName, _settings); } catch { }
    }

    // ================= 表示切替（サムネイル一覧／フォルダ／詳細）・サイズ（タブごと） =================

    /// <summary>選択中のタブの表示形式。</summary>
    /// <summary>表示モード。タグ表示（音楽タブ）は中身がフォルダ表示なので "Folder" として扱う（IsTagView で見分ける）。</summary>
    string Mode => _tab?.Settings.ViewMode is "Tag" ? "Folder" : _tab?.Settings.ViewMode ?? "Grid";

    bool IsTagView => _tab is { Settings.ViewMode: "Tag" };

    ListBox ActiveList => Mode == "List" ? DetailList : TileList;

    void BindActiveList()
    {
        var mode = Mode;
        BreadcrumbBar.Visibility = mode == "Folder" && _tab?.Settings.Roots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // サムネイルのみ表示（と文字ありのフォルダ表示）は見た目（テンプレート）だけが違う。切り替えたらタイルを作り直す
        bool thumbsOnly = DenseTiles;
        var templates = (DataTemplateSelector)FindResource(thumbsOnly ? "ThumbOnlyTemplateSelector" : "TileTemplateSelector");
        if (TileList.ItemTemplateSelector != templates)
        {
            TileList.ItemsSource = null;
            TileList.ItemTemplateSelector = templates;
            TileList.ItemContainerStyleSelector = (StyleSelector)FindResource(thumbsOnly ? "ThumbOnlyStyleSelector" : "TileStyleSelector");
        }

        // 見えていない側は切り離しておく（無駄なサムネイル読み込みをしない）
        DetailList.ItemsSource = mode == "List" ? _tab?.View : null;
        if (mode == "Folder" && _tab != null)
        {
            ShowFolder(_tab);
        }
        else
        {
            TileList.ItemsSource = mode is "Grid" or "Thumbs" ? _tab?.View : null;
            UpdateShelfVisibility();
        }
    }

    /// <summary>表示モードを選ぶ（0=サムネイル一覧 / 1=サムネイルのみ / 2=フォルダ表示 / 3=詳細リスト、-1 は次のモードへ）。</summary>
    void SelectViewMode(int index)
    {
        if (_tab == null) return;
        RadioButton[] buttons = [ViewGridButton, ViewThumbsButton, ViewFolderButton, ViewListButton, ViewTagButton];
        if (index < 0)
        {
            // 画面の並び（タグ表示はフォルダ表示の次）で、出ているものだけを順に
            var order = new[] { ViewGridButton, ViewThumbsButton, ViewFolderButton, ViewTagButton, ViewListButton }
                .Where(b => b.Visibility == Visibility.Visible).ToList();
            int cur = order.FindIndex(b => b.IsChecked == true);
            index = Array.IndexOf(buttons, order[(cur + 1) % order.Count]);
        }
        if (index >= buttons.Length || buttons[index].Visibility != Visibility.Visible || buttons[index].IsChecked == true) return;
        buttons[index].IsChecked = true; // ViewMode_Checked が表示を作り直して保存する
        var label = index switch { 0 => Loc.T("サムネイル一覧"), 1 => Loc.T("サムネイルのみ"), 2 => Loc.T("フォルダ表示"), 4 => Loc.T("タグ表示"), _ => Loc.T("詳細リスト") };
        SetStatus(_tab, Loc.F("表示: {0}（Ctrl+Shift+1〜{1} で切り替え、Ctrl+Shift+V で順に切り替え）", label, (ViewTagButton.Visibility == Visibility.Visible ? 5 : 4)));
    }

    void ViewMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _suppressUi || _tab == null || sender is not RadioButton { Tag: string mode }) return;
        var selected = ActiveList.SelectedItem as VideoItem;
        _tab.Settings.ViewMode = mode;
        UpdateTagGroupUi();
        ApplyViewMode();
        if (selected != null && Mode != "Folder")
        {
            ActiveList.SelectedItem = selected;
            ActiveList.ScrollIntoView(selected);
        }
        SaveSettings();
        QueuePrefetch();
    }

    void ApplyViewMode()
    {
        var mode = Mode;
        TileList.Visibility = mode != "List" ? Visibility.Visible : Visibility.Collapsed;
        DetailList.Visibility = mode == "List" ? Visibility.Visible : Visibility.Collapsed;
        BindActiveList();
        ApplyThumbSize();
        UpdateCount();
    }

    void ThumbSize_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _suppressUi || _tab == null || sender is not RadioButton { Tag: string size }) return;
        _tab.Settings.ThumbSize = size;
        ApplyThumbSize();
        SaveSettings();
    }

    // ================= サムネイル内の文字（サムネイルのみ・フォルダ表示、タブごと） =================

    string ThumbInfo => _tab?.Settings.ThumbInfo ?? "None";

    /// <summary>
    /// 画像を隙間なく敷き詰めるタイル（サムネイルのみ表示、またはサムネイル内に文字を出すフォルダ表示）。
    /// フォルダ表示で文字を「表示しない」ときは、これまでどおり名前をサムネイルの下に出す。
    /// </summary>
    bool DenseTiles => Mode == "Thumbs" || (Mode == "Folder" && ThumbInfo != "None");

    void ApplyThumbInfo()
    {
        var info = ThumbInfo;
        // 「ファイル名」はタイトルタグ優先（なければ拡張子なしのファイル名）。「＋詳細」は正式なファイル名を出す
        bool useTitle = info == "Name";
        if (VideoItem.UseTitleTag != useTitle)
        {
            VideoItem.UseTitleTag = useTitle;
            if (_tab != null)
                foreach (var item in _tab.Items) item.RefreshOverlayTitle();
        }
        Resources["ThumbInfoVisibility"] = info != "None" ? Visibility.Visible : Visibility.Collapsed;
        Resources["ThumbDetailVisibility"] = info == "Detail" ? Visibility.Visible : Visibility.Collapsed;

        // 文字の大きさはサムネイルの大きさに合わせる（小は1行、それ以外は2行まで）
        var (font, line, lines) = (_tab?.Settings.ThumbSize ?? "M") switch
        {
            "S" => (12.0, 16.0, 1),
            "L" or "XL" => (14.0, 20.0, 2),
            _ => (13.0, 18.0, 2),
        };
        Resources["ThumbInfoFontSize"] = font;
        Resources["ThumbInfoLineHeight"] = line;
        Resources["ThumbInfoMaxHeight"] = line * lines;

        bool folder = Mode == "Folder";
        _thumbInfoByMode = Mode is "Thumbs" or "Folder";
        ApplyThumbInfoVisibility();
        // 「表示しない」はフォルダ表示では「名前をサムネイルの下に表示」（従来の見た目）
        InfoNoneIcon.Visibility = folder ? Visibility.Collapsed : Visibility.Visible;
        InfoBelowIcon.Visibility = folder ? Visibility.Visible : Visibility.Collapsed;
        InfoNoneButton.ToolTip = folder ? Loc.T("名前をサムネイルの下に表示") : Loc.T("文字を表示しない");
        MenuInfoNone.Header = folder ? Loc.T("サムネイルの下に表示（フォルダ表示）／表示しない") : Loc.T("表示しない");

        bool was = _suppressUi;
        _suppressUi = true;
        (info switch { "Name" => InfoNameButton, "Detail" => InfoDetailButton, _ => InfoNoneButton }).IsChecked = true;
        _suppressUi = was;
        MenuInfoNone.IsChecked = info == "None";
        MenuInfoName.IsChecked = info == "Name";
        MenuInfoDetail.IsChecked = info == "Detail";
    }

    void ThumbInfo_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _suppressUi || sender is not RadioButton { Tag: string info }) return;
        SetThumbInfo(info);
    }

    void ThumbInfoItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string info }) return;
        // 文字はサムネイルのみ・フォルダ表示で使うので、他の表示から選んだらサムネイルのみ表示へ切り替える
        if (info != "None" && Mode is not ("Thumbs" or "Folder") && _tab != null)
        {
            _tab.Settings.ThumbInfo = info;
            ViewThumbsButton.IsChecked = true;   // ViewMode_Checked が表示を作り直して保存する
            return;
        }
        SetThumbInfo(info);
    }

    void SetThumbInfo(string info)
    {
        if (_tab == null) return;
        bool denseBefore = DenseTiles;
        _tab.Settings.ThumbInfo = info == "None" ? null : info;
        if (DenseTiles != denseBefore)
        {
            // フォルダ表示で見た目（タイルの種類）が変わる → 選択を保って作り直す
            var selected = TileList.SelectedItem;
            BindActiveList();
            ApplyThumbSize();
            UpdateCount();
            if (selected != null && TileList.Items.Contains(selected))
            {
                TileList.SelectedItem = selected;
                TileList.ScrollIntoView(selected);
            }
        }
        else
        {
            ApplyThumbInfo();
        }
        SaveSettings();
    }

    void ApplyThumbSize()
    {
        SizeCompactLabel.Text = SizeLabel(_tab?.Settings.ThumbSize);
        ApplyThumbInfo();
        ApplyFolderKind();
        var s = ThumbSizes.TryGetValue(_tab?.Settings.ThumbSize ?? "M", out var v) ? v : ThumbSizes["M"];
        // 曲のジャケットは正方形、写真は 4:3。詳細リストの曲は行を詰めて小さなジャケットにする
        switch (_tab?.Media)
        {
            case MediaKinds.Music:
                s = (s.GridW * 0.75, s.GridW * 0.75, Math.Max(36, s.ListH * 0.6), Math.Max(36, s.ListH * 0.6));
                break;
            case MediaKinds.Image:
                s = (s.GridW, Math.Round(s.GridW * 0.75), s.ListW, Math.Round(s.ListW * 0.75));
                break;
        }
        Resources["ThumbWidth"] = s.GridW;
        Resources["ThumbHeight"] = s.GridH;
        // 棚表示の動画：文字をサムネイル内に出すなら画像だけのタイル、出さないなら名前つきのタイル
        bool shelfDense = ThumbInfo != "None";
        Resources["ShelfItemStyle"] = FindResource(shelfDense ? "ShelfThumbItemStyle" : "TileItemStyle");
        Resources["ShelfItemTemplate"] = FindResource(shelfDense ? "ThumbOnlyTemplate" : "TileTemplate");
        // サムネイルのみ表示は隙間 2 × 2 で敷き詰める。フォルダ表示は文字をサムネイル内に出しても、
        // 下に出すとき（枠の余白 margin 4 + padding 8）と同じ間隔にする
        double gap = Mode == "Folder" ? 12 : 2;
        Resources["DenseItemMargin"] = new Thickness(gap);
        Resources["ShelfTileWidth"] = s.GridW + gap * 2;
        Resources["ShelfTileHeight"] = s.GridH + gap * 2;
        Resources["TileStretch"] = DenseTiles;
        if (DenseTiles)
        {
            // 列数はこの大きさで決め、余った幅はタイルを拡大して埋める
            Resources["TileWidth"] = s.GridW + gap * 2;
            Resources["TileHeight"] = s.GridH + gap * 2;
        }
        else
        {
            Resources["TileWidth"] = s.GridW + 26;   // 枠の余白（margin 4 + padding 8 + border 1）× 2
            Resources["TileHeight"] = s.GridH + 92;  // + 名前2行 + 日付・サイズ行
        }
        Resources["ListThumbWidth"] = s.ListW;
        Resources["ListThumbHeight"] = s.ListH;
        ThumbColumn.Width = s.ListW + 16;

        // 画面の DPI に合わせて必要な解像度だけデコードする
        double dpi = IsLoaded ? VisualTreeHelper.GetDpi(this).DpiScaleX : 1.0;
        double width = Mode == "List" ? s.ListW : s.GridW;
        ThumbnailService.Instance.SetDecodeWidth((int)Math.Ceiling(width * dpi));
    }

    // ================= フォルダ表示 =================

    static string PathKey(string path) => path.TrimEnd('\\');

    /// <summary>動画の参照先パスからフォルダの木を作る（動画のないフォルダは出さない）。</summary>
    static void EnsureTree(LibraryTab tab)
    {
        var group = TagGroupOf(tab);
        if (tab.Tree != null && tab.TreeGroup == group
            && (group == "Folder" || (tab.TreeGeneration == MetaService.Instance.Generation
                && (group != "Similar" || (tab.TreeSimilarGeneration == SimilarService.Instance.Generation
                                           && tab.TreeSimilarLevel == _similarLevel))
                && (group != "MyTag" || tab.TreeTagGeneration == _userTagGeneration)))) return;
        if (group != "Folder")
        {
            BuildTagTree(tab, group);
            return;
        }
        tab.TreeGroup = "Folder";
        var byPath = new Dictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase);
        var roots = tab.Settings.Roots;

        // 最上位：フォルダが1つならそのフォルダ、複数なら全部をまとめた仮のノード
        FolderNode? top = roots.Count == 1 ? null : new FolderNode("", roots.Count == 0 ? tab.Name : Loc.T("すべてのフォルダ"), null);
        var rootNodes = new List<FolderNode>();
        foreach (var r in roots)
        {
            if (byPath.ContainsKey(PathKey(r))) continue;
            var node = new FolderNode(r, LibraryTab.DefaultName([r]), top);
            rootNodes.Add(node);
            byPath[PathKey(r)] = node;
        }
        top ??= rootNodes[0];
        // 入れ子に登録されたフォルダは長い方（内側）に入れる
        var matchOrder = rootNodes.OrderByDescending(n => PathKey(n.Path).Length).ToList();

        foreach (var item in tab.Items)
        {
            var dir = item.Folder;
            if (!byPath.TryGetValue(PathKey(dir), out var node))
            {
                var root = matchOrder.FirstOrDefault(n =>
                    dir.StartsWith(PathKey(n.Path) + "\\", StringComparison.OrdinalIgnoreCase));
                if (root == null) continue;
                node = root;
                foreach (var seg in dir[(PathKey(root.Path).Length + 1)..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!node.ChildrenByName.TryGetValue(seg, out var child))
                    {
                        child = new FolderNode(PathKey(node.Path) + "\\" + seg, seg, node);
                        node.ChildrenByName[seg] = child;
                        node.Children.Add(child);
                        byPath[PathKey(child.Path)] = child;
                    }
                    node = child;
                }
            }
            node.Videos.Add(item);
        }

        if (top.Path == "")
        {
            foreach (var r in rootNodes) { top.Children.Add(r); top.ChildrenByName[r.Path] = r; }
        }
        Summarize(top);
        top.Children.RemoveAll(c => c.TotalCount == 0); // 接続できない・空のフォルダ

        // お気に入りのフォルダに印を付ける
        var favs = FavoriteFolderPaths(tab);
        foreach (var n in byPath.Values) n.IsFavorite = favs.Contains(PathKey(n.Path));

        tab.Tree = top;
        tab.NodesByPath = byPath;
    }

    // ================= タグ表示：音楽はタグ、画像は EXIF でまとめる =================

    static readonly (string Key, string Label)[] TagGroups =
        [("Folder", Loc.T("フォルダ")), ("Artist", Loc.T("アーティスト")), ("Album", Loc.T("アルバム")), ("Genre", Loc.T("ジャンル")), ("Year", Loc.T("年")),
         ("Date", Loc.T("撮影日")), ("Camera", Loc.T("カメラ")), ("Lens", Loc.T("レンズ")), ("Similar", Loc.T("似ている写真")), ("MyTag", Loc.T("自分のタグ"))];

    static string TagGroupLabel(string key) => TagGroups.FirstOrDefault(g => g.Key == key).Label ?? Loc.T("フォルダ");

    static bool IsImageGroup(string group) => group is "Date" or "Camera" or "Lens" or "Similar";

    /// <summary>フォルダ表示のまとめ方（タグ表示のときだけ "Folder" 以外）。動画は自分用のタグだけ。</summary>
    static string TagGroupOf(LibraryTab tab)
    {
        if (tab.Settings.ViewMode != "Tag") return "Folder";
        return tab.Media switch
        {
            MediaKinds.Music => tab.Settings.MusicGroup is "Artist" or "Album" or "Genre" or "Year" or "MyTag" ? tab.Settings.MusicGroup : "Artist",
            MediaKinds.Image => tab.Settings.ImageGroup is { } g && (IsImageGroup(g) || g == "MyTag") ? g : "Date",
            _ => "MyTag",
        };
    }

    /// <summary>自分用のタグが変わった回数（タグ表示の木を作り直す目印）。</summary>
    static int _userTagGeneration;

    /// <summary>
    /// 自分用のタグでまとめる（タグ → ファイル。タグが複数あればそれぞれに入る）。タグの無いものは「（タグなし）」にまとめて最後に。
    /// </summary>
    static void BuildMyTagTree(LibraryTab tab)
    {
        var byKey = new Dictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase);
        var top = new FolderNode("", Loc.T("自分のタグ"), null) { IsVirtual = true, NavKey = @"#tag\MyTag", ChildNoun = Loc.T("タグ") };
        FolderNode Child(string seg, string name, bool last)
        {
            if (!top.ChildrenByName.TryGetValue(seg, out var child))
            {
                child = new FolderNode("", name, top) { IsVirtual = true, NavKey = top.NavKey + "\\" + seg, SortLast = last, VirtualGlyph = "\uE8EC" };
                top.ChildrenByName[seg] = child;
                top.Children.Add(child);
                byKey[PathKey(child.NavKey)] = child;
            }
            return child;
        }
        foreach (var item in tab.Items)
        {
            if (item.UserTags.Count == 0) { Child("\u0001", Loc.T("（タグなし）"), true).Videos.Add(item); continue; }
            foreach (var t in item.UserTags) Child(t.Replace('\\', '＼'), t, false).Videos.Add(item);
        }
        Summarize(top);
        top.TotalCount = tab.Items.Count; // タグが複数あるものを重ねて数えない
        tab.Tree = top;
        tab.NodesByPath = byKey;
        tab.TreeGroup = "MyTag";
        tab.TreeGeneration = MetaService.Instance.Generation;
        tab.TreeTagGeneration = _userTagGeneration;
    }

    /// <summary>
    /// 画像の EXIF から仮のフォルダの木を作る。
    /// 撮影日：年 → 月 → 日 ／ カメラ：カメラ → 年月 ／ レンズ：レンズ → 年月。
    /// 撮影日時が無い画像は、ファイル名の日付、それも無ければ作成・更新日時の古い方で代用する（まだ読んでいない間は更新日時）。
    /// カメラ・レンズの情報が無い画像は「（〜情報なし）」にまとめて最後に置く。
    /// </summary>
    static void BuildImageTagTree(LibraryTab tab, string group)
    {
        MetaService.Instance.RequestAll(tab.Items); // まだ読んでいない画像の EXIF を裏で読む（読み終わると作り直す）
        if (group == "Similar") { BuildSimilarTree(tab); return; }
        var byKey = new Dictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase);
        const string glyph = "\uE91B";
        var top = new FolderNode("", Loc.F("{0}別", TagGroupLabel(group)), null)
        {
            IsVirtual = true,
            NavKey = @"#tag\" + group,
            ChildNoun = group switch { "Date" => Loc.T("年"), "Camera" => Loc.T("カメラ"), _ => Loc.T("レンズ") },
            VirtualGlyph = glyph,
            Hint = group == "Date"
                ? Loc.T("撮影日時（EXIF）が無い画像は、ファイル名の日付、それも無ければ作成日時・更新日時の古い方で代用しています")
                : Loc.F("{0}の情報（EXIF）が無い画像は「（{1}情報なし）」にまとめています", TagGroupLabel(group), TagGroupLabel(group)),
        };

        FolderNode Child(FolderNode parent, string seg, string? name, string unknown, string childNoun, long sortValue = 0)
        {
            seg = seg.Replace('\\', '＼');
            if (!parent.ChildrenByName.TryGetValue(seg, out var child))
            {
                child = new FolderNode("", name ?? unknown, parent)
                {
                    IsVirtual = true,
                    NavKey = parent.NavKey + "\\" + seg,
                    SortLast = name == null,
                    ChildNoun = childNoun,
                    VirtualGlyph = glyph,
                    SortValue = sortValue,
                };
                parent.ChildrenByName[seg] = child;
                parent.Children.Add(child);
                byKey[PathKey(child.NavKey)] = child;
            }
            return child;
        }

        FolderNode Month(FolderNode parent, DateTime d)
            => Child(parent, d.ToString("yyyy-MM"), Loc.F("{0}年{1}月", d.Year, d.Month), "", Loc.T("画像"), new DateTime(d.Year, d.Month, 1).Ticks);

        foreach (var item in tab.Items)
        {
            var m = item.MetaIfLoaded;
            var d = item.PhotoDateIfLoaded;
            FolderNode node;
            if (group == "Date")
            {
                var y = Child(top, d.Year.ToString(), Loc.F("{0}年", d.Year), "", Loc.T("月"), new DateTime(d.Year, 1, 1).Ticks);
                var mo = Child(y, d.Month.ToString("00"), Loc.F("{0}月", d.Month), "", Loc.T("日"), new DateTime(d.Year, d.Month, 1).Ticks);
                node = Child(mo, d.Day.ToString("00"), Loc.F("{0}日", d.Day), "", Loc.T("画像"), d.Date.Ticks);
            }
            else
            {
                var name = group == "Camera" ? CameraName(m) : m?.Lens;
                node = Month(Child(top, name ?? "\u0001", name, Loc.F("（{0}情報なし）", TagGroupLabel(group)), Loc.T("年月")), d);
            }
            node.Videos.Add(item);
        }

        Summarize(top);
        tab.Tree = top;
        tab.NodesByPath = byKey;
        tab.TreeGroup = group;
        tab.TreeGeneration = MetaService.Instance.Generation;
    }

    /// <summary>カメラの名前（「Canon EOS R6」「NIKON Z 6」「Apple iPhone 13」。機種名にメーカー名が入っていれば重ねない）。</summary>
    static string? CameraName(MediaMeta? m)
    {
        var make = m?.CameraMake;
        var model = m?.CameraModel;
        if (model == null) return make;
        if (make == null) return model;
        var first = make.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]; // 「NIKON CORPORATION」→「NIKON」
        return model.StartsWith(first, StringComparison.OrdinalIgnoreCase) ? model : $"{first} {model}";
    }

    /// <summary>
    /// 曲のタグから仮のフォルダの木を作る。
    /// アーティスト → アルバム → 曲 ／ アルバム → 曲 ／ ジャンル → アルバム → 曲 ／ 年 → アルバム → 曲。
    /// タグが無い曲は「（〜不明）」にまとめて最後に置く。まだ情報を読んでいない曲も「不明」に入り、読み終わると作り直す。
    /// </summary>
    static void BuildTagTree(LibraryTab tab, string group)
    {
        if (group == "MyTag") { BuildMyTagTree(tab); return; }
        if (IsImageGroup(group)) { BuildImageTagTree(tab, group); return; }
        var byKey = new Dictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase);
        var top = new FolderNode("", Loc.F("{0}別", TagGroupLabel(group)), null)
        {
            IsVirtual = true,
            NavKey = @"#tag\" + group,
            ChildNoun = group == "Album" ? Loc.T("アルバム") : TagGroupLabel(group),
        };

        FolderNode Child(FolderNode parent, string? name, string unknown, string key, string childNoun)
        {
            var seg = (key.Length > 0 ? key : name ?? "\u0001").Replace('\\', '＼');
            if (!parent.ChildrenByName.TryGetValue(seg, out var child))
            {
                child = new FolderNode("", name ?? unknown, parent)
                {
                    IsVirtual = true,
                    NavKey = parent.NavKey + "\\" + seg,
                    SortLast = name == null,
                    ChildNoun = childNoun,
                };
                parent.ChildrenByName[seg] = child;
                parent.Children.Add(child);
                byKey[PathKey(child.NavKey)] = child;
            }
            return child;
        }

        // アルバムは同じ名前でもアーティストが違えば別のアルバム
        FolderNode Album(FolderNode parent, MediaMeta? m)
        {
            var album = m?.Album;
            var by = m?.AlbumArtist ?? m?.Artist ?? "";
            return Child(parent, album, Loc.T("（アルバム不明）"), album == null ? "" : album + "\u0001" + by, Loc.T("アルバム"));
        }

        foreach (var item in tab.Items)
        {
            var m = item.MetaIfLoaded;
            var node = group switch
            {
                "Artist" => Album(Child(top, m?.AlbumArtist ?? m?.Artist, Loc.T("（アーティスト不明）"), "", Loc.T("アルバム")), m),
                "Genre" => Album(Child(top, FirstValue(m?.Genre), Loc.T("（ジャンル不明）"), "", Loc.T("アルバム")), m),
                "Year" => Album(Child(top, m is { Year: > 0 } ? m.Year.ToString() : null, Loc.T("（年不明）"), "", Loc.T("アルバム")), m),
                _ => Album(top, m),
            };
            node.Videos.Add(item);
        }

        // 同じ階層に同じ名前のアルバムが並ぶときは、アーティスト名を添えて見分ける
        var stack = new Stack<FolderNode>([top]);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            foreach (var dup in n.Children.Where(c => !c.SortLast).GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                foreach (var c in dup)
                {
                    var m = c.Videos.FirstOrDefault()?.MetaIfLoaded;
                    if ((m?.AlbumArtist ?? m?.Artist) is { } by) c.Name = Loc.F("{0}（{1}）", c.Name, by);
                }
            foreach (var c in n.Children) stack.Push(c);
        }

        Summarize(top);
        tab.Tree = top;
        tab.NodesByPath = byKey;
        tab.TreeGroup = group;
        tab.TreeGeneration = MetaService.Instance.Generation;
    }

    /// <summary>「A; B」のように複数入ったタグの最初の値。</summary>
    /// <summary>似ている写真の判定の段階（設定。木を作るときに使う）。</summary>
    static int _similarLevel = 1;

    /// <summary>
    /// 似ている写真のグループを仮のフォルダにする（2枚以上のグループだけ。新しい順）。
    /// 指紋はサムネイルから裏で作り、出来た分から入る。削除候補以外が1枚以下のグループは「整理済み」として最後に。
    /// </summary>
    static void BuildSimilarTree(LibraryTab tab)
    {
        var svc = SimilarService.Instance;
        svc.RequestAll(tab.Items);
        var byKey = new Dictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase);
        const string glyph = "\uE8B9";
        var top = new FolderNode("", Loc.T("似ている写真"), null)
        {
            IsVirtual = true,
            NavKey = @"#tag\Similar",
            ChildNoun = Loc.T("グループ"),
            VirtualGlyph = glyph,
            Hint = Loc.F("見た目がよく似ている写真（連写・同じ構図・サイズ違いで保存したものなど）をまとめています（判定：{0}）。\n", SimilarService.LevelLabel(_similarLevel))
                   + Loc.T("グループを開いて写真をダブルクリックすると、2枚を並べて比べられます"),
        };
        var groups = svc.Group(tab.Items, _similarLevel);
        foreach (var g in groups)
        {
            g.Sort((a, b) => a.PhotoDateIfLoaded != b.PhotoDateIfLoaded ? a.PhotoDateIfLoaded.CompareTo(b.PhotoDateIfLoaded)
                                                                         : Natural.StrCmpLogicalW(a.Name, b.Name));
            var first = g[0];
            var d = first.PhotoDateIfLoaded;
            bool done = g.Where(i => !i.IsDeleteCandidate).Select(SimilarService.ShotKey).Distinct().Count() <= 1;
            var seg = first.Key[..Math.Min(16, first.Key.Length)];
            var node = new FolderNode("", $"{d:yyyy/MM/dd HH:mm}　{first.NameWithoutExtension}{(done ? Loc.T("（整理済み）") : "")}", top)
            {
                IsVirtual = true,
                NavKey = top.NavKey + "\\" + seg,
                ChildNoun = Loc.T("画像"),
                VirtualGlyph = glyph,
                SortLast = done,
                SortValue = Math.Max(1, d.Ticks),
                Hint = string.Join("\n", g.Take(8).Select(i => i.Name)) + (g.Count > 8 ? Loc.F("\nほか {0:N0} 枚", g.Count - 8) : ""),
            };
            node.Videos.AddRange(g);
            top.ChildrenByName[seg] = node;
            top.Children.Add(node);
            byKey[PathKey(node.NavKey)] = node;
        }
        Summarize(top);
        tab.Tree = top;
        tab.NodesByPath = byKey;
        tab.TreeGroup = "Similar";
        tab.TreeGeneration = MetaService.Instance.Generation;
        tab.TreeSimilarGeneration = svc.Generation;
        tab.TreeSimilarLevel = _similarLevel;
    }

    /// <summary>似ている写真の表示の説明（ステータスバー）。</summary>
    static string SimilarStatus(LibraryTab tab)
    {
        int groups = tab.TreeGroup == "Similar" && tab.Tree != null ? tab.Tree.Children.Count : 0;
        var head = Loc.F("見た目が似ている写真をまとめて表示しています（判定：{0}。「⋯ → 設定」で変更）", SimilarService.LevelLabel(_similarLevel));
        if (SimilarService.Instance.Busy) return head + Loc.T("。写真を調べています（調べ終わった分から入ります）");
        return groups == 0 ? head + Loc.T("。似ている写真は見つかりませんでした") : head + Loc.F("。{0:N0} グループ", groups);
    }

    static string? FirstValue(string? s)
        => s?.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

    /// <summary>タグ表示のボタン（音楽・画像タブだけ）と、タグ表示のときに左に出す「まとめ方」のアイコン。</summary>
    void UpdateTagGroupUi()
    {
        bool music = _tab?.Media == MediaKinds.Music;
        bool image = _tab?.Media == MediaKinds.Image;
        ViewTagButton.Visibility = _tab != null ? Visibility.Visible : Visibility.Collapsed;
        ViewTagButton.ToolTip = image
            ? Loc.T("タグ表示（Ctrl+Shift+5）\n画像を EXIF（撮影日・カメラ・レンズ）や、見た目が似ている写真、自分用のタグでまとめる。まとめ方は左のアイコンで選ぶ\n撮影日時が無い画像はファイル名の日付・作成日時などで代用")
            : music
            ? Loc.T("タグ表示（Ctrl+Shift+5）\n曲のタグ（アーティスト・アルバム・ジャンル・年）や自分用のタグでまとめる。まとめ方は左のアイコンで選ぶ")
            : Loc.T("タグ表示（Ctrl+Shift+5）\n動画を自分用のタグでまとめる（タグは右クリック →「タグを編集」、または Ctrl+E で付ける）");
        TagMusicGroups.Visibility = music ? Visibility.Visible : Visibility.Collapsed;
        TagImageGroups.Visibility = image ? Visibility.Visible : Visibility.Collapsed;
        // 自分用のタグのボタンは、そのタブの種類のボタンと同じグループにする（どれか1つだけが選ばれるように）
        TagMyButton.GroupName = image ? "TagGroupImage" : music ? "TagGroup" : "TagGroupVideo";
        TagGroupHost.Visibility = IsTagView ? Visibility.Visible : Visibility.Collapsed;
        if (!IsTagView)
        {
            if (_tagGroupInCrumb) PlaceTagGroup(false);
            return;
        }
        bool was = _suppressUi;
        _suppressUi = true;
        (TagGroupOf(_tab!) switch
        {
            "Album" => TagAlbumButton, "Genre" => TagGenreButton, "Year" => TagYearButton,
            "Date" => TagDateButton, "Camera" => TagCameraButton, "Lens" => TagLensButton, "Similar" => TagSimilarButton,
            "MyTag" => TagMyButton, _ => TagArtistButton,
        }).IsChecked = true;
        _suppressUi = was;
    }

    void TagGroup_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _suppressUi || sender is not RadioButton { Tag: string group }) return;
        SetTagGroup(group);
    }

    /// <summary>タグ表示のまとめ方を変える。</summary>
    void SetTagGroup(string group)
    {
        if (_tab is not { } tab) return;
        bool image = tab.Media == MediaKinds.Image;
        bool ok = group == "MyTag" || (image ? IsImageGroup(group) : tab.Media == MediaKinds.Music && group is "Artist" or "Album" or "Genre" or "Year");
        if (!ok || TagGroupOf(tab) == group) return;
        if (image) tab.Settings.ImageGroup = group;
        else if (tab.Media == MediaKinds.Music) tab.Settings.MusicGroup = group;
        tab.Settings.FolderPath = null;
        tab.Tree = null;
        if (IsTagView)
        {
            ShowFolder(tab);
            UpdateCount();
            TileList.Focus();
        }
        SaveSettings();
        QueuePrefetch();
        SetStatus(tab, group == "MyTag"
            ? Loc.F("{0}を自分用のタグでまとめて表示しています（タグは右クリック →「タグを編集」、または Ctrl+E で付けます。タグが複数あればそれぞれに入ります）", MediaKinds.Noun(tab.Media))
            : image
            ? group == "Similar"
                ? SimilarStatus(tab)
            : group == "Date"
                ? Loc.T("画像を撮影日（EXIF）でまとめて表示しています（撮影日時が無い画像は、ファイル名の日付・作成日時などで代用します）")
                : Loc.F("画像を EXIF の「{0}」でまとめて表示しています（情報が無い画像は「情報なし」にまとめます）", TagGroupLabel(group))
            : Loc.F("曲をタグの「{0}」でまとめて表示しています（タグの無い曲は「不明」にまとめます）", TagGroupLabel(group)));
    }
    // ================= フォルダのお気に入り =================

    /// <summary>お気に入りのフォルダの今のフルパス（登録フォルダ＋相対パス）。</summary>
    static HashSet<string> FavoriteFolderPaths(LibraryTab tab)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = tab.Settings.Roots;
        foreach (var f in tab.Settings.FavoriteFolders)
        {
            if (f.Root < 0 || f.Root >= roots.Count) continue;
            set.Add(PathKey(f.Rel.Length == 0 ? roots[f.Root] : PathKey(roots[f.Root]) + "\\" + f.Rel));
        }
        return set;
    }

    /// <summary>フォルダのパスを「何番目の登録フォルダ＋相対パス」にする（入れ子の登録なら内側の方）。</summary>
    static FolderFavorite? ToFolderFavorite(LibraryTab tab, string path)
    {
        path = PathKey(path);
        var roots = tab.Settings.Roots;
        int best = -1;
        for (int i = 0; i < roots.Count; i++)
        {
            var r = PathKey(roots[i]);
            bool inside = path.Equals(r, StringComparison.OrdinalIgnoreCase)
                          || path.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase);
            if (inside && (best < 0 || r.Length > PathKey(roots[best]).Length)) best = i;
        }
        if (best < 0) return null;
        var root = PathKey(roots[best]);
        return new FolderFavorite { Root = best, Rel = path.Length == root.Length ? "" : path[(root.Length + 1)..] };
    }

    void SetFolderFavorite(FolderNode node, bool favorite)
    {
        if (_tab == null || node.Path == "" || ToFolderFavorite(_tab, node.Path) is not { } fav) return;
        var list = _tab.Settings.FavoriteFolders;
        list.RemoveAll(f => f.Root == fav.Root && string.Equals(f.Rel, fav.Rel, StringComparison.OrdinalIgnoreCase));
        if (favorite) list.Add(fav);
        node.IsFavorite = favorite;
        SaveSettings();
        SetStatus(_tab, favorite ? Loc.F("フォルダ「{0}」をお気に入りに追加しました", node.Name) : Loc.F("フォルダ「{0}」をお気に入りから外しました", node.Name));
        if (Mode == "Folder" && _tab.Settings.FavoritesOnly) ShowFolder(_tab);
        UpdateCount();
    }

    void FolderFavoriteMenu_Click(object sender, RoutedEventArgs e)
    {
        if (FolderTarget(sender) is { } node) SetFolderFavorite(node, !node.IsFavorite);
    }

    void FolderMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu || menu.DataContext is not FolderNode node) return;
        foreach (var mi in menu.Items.OfType<MenuItem>().Where(m => (m.Tag as string) == "fav"))
        {
            mi.Header = node.IsFavorite ? Loc.T("お気に入りから外す") : Loc.T("お気に入りに追加");
            ((TextBlock)mi.Icon).Text = node.IsFavorite ? "" : "";
            mi.IsEnabled = node.Path != "";
        }

        // タグでまとめた仮のフォルダには実際の場所がない
        foreach (var mi in menu.Items.OfType<MenuItem>().Where(m => (m.Tag as string) == "real"))
            mi.IsEnabled = !node.IsVirtual;
        // タグ表示のグループは中身をまとめて移動できる
        foreach (var mi in menu.Items.OfType<MenuItem>().Where(m => (m.Tag as string) == "groupmove"))
        {
            mi.Visibility = node.IsVirtual ? Visibility.Visible : Visibility.Collapsed;
            int groups = node.IsVirtual ? GroupTargets(node).Count : 0;
            mi.Header = groups > 1 ? Loc.F("選択した {0} グループを指定フォルダへ移動...", groups) : Loc.T("このグループを指定フォルダへ移動...");
        }
        foreach (var sep in menu.Items.OfType<Separator>().Where(s => (s.Tag as string) == "groupmove"))
            sep.Visibility = node.IsVirtual ? Visibility.Visible : Visibility.Collapsed;

        // 除外：最上位（登録フォルダそのもの・まとめた仮のフォルダ）は除外ではなくタブの設定で外す
        bool isRoot = _tab != null && _tab.Settings.Roots.Any(r => SamePath(r, node.Path));
        foreach (var mi in menu.Items.OfType<MenuItem>().Where(m => (m.Tag as string) == "exclude"))
        {
            mi.IsEnabled = node.Path != "" && !isRoot;
            mi.ToolTip = isRoot ? Loc.T("登録したフォルダそのものです。外すときは「フォルダ設定」から") : null;
            ToolTipService.SetShowOnDisabled(mi, true);
        }

        // ほかのタブの表示対象に追加：タブの一覧を作る
        foreach (var mi in menu.Items.OfType<MenuItem>().Where(m => (m.Tag as string) == "addto"))
        {
            mi.Items.Clear();
            mi.IsEnabled = node.Path != "";
            foreach (var t in _tabs.Where(t => t != _tab && !t.Closed))
            {
                bool covered = CoversFolder(t.Settings, node.Path);
                var item = new MenuItem
                {
                    Header = Loc.F("{0}（{1}）", t.Name, MediaKinds.Label(t.Settings.Media)) + (covered ? Loc.T(" ・ 表示済み") : ""),
                    Tag = t,
                    IsEnabled = !covered,
                    Icon = new TextBlock { Style = (Style)FindResource("IconText"), Text = MediaKinds.Glyph(t.Settings.Media) },
                };
                item.Click += AddFolderToTabMenu_Click;
                mi.Items.Add(item);
            }
            if (mi.Items.Count > 0) mi.Items.Add(new Separator());
            var newTab = new MenuItem
            {
                Header = Loc.T("新しいタブを作って追加"),
                Icon = new TextBlock { Style = (Style)FindResource("IconText"), Text = "" },
            };
            newTab.Click += AddFolderToNewTabMenu_Click;
            mi.Items.Add(newTab);
        }
    }

    static bool SamePath(string a, string b)
        => a.Length > 0 && b.Length > 0 && string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    static bool IsSameOrUnder(string path, string root)
    {
        var r = root.TrimEnd('\\');
        return path.Equals(r, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>このタブで、このフォルダの中身が一覧に出るか（登録フォルダの中にあり、除外されていない）。</summary>
    static bool CoversFolder(TabSettings s, string path)
    {
        if (!s.Roots.Any(r => IsSameOrUnder(path, r))) return false;
        var rules = new ExcludeRules(s.Excludes);
        // 登録フォルダそのものなら名前の除外は効かない（スキャンは登録フォルダの中から名前を見る）
        if (s.Roots.Any(r => SamePath(r, path))) return !rules.ExcludesPath(path);
        return !rules.ExcludesFile(Path.Combine(path, "_"));
    }

    /// <summary>右クリック →「このフォルダを除外」：今のタブの除外するフォルダに入れて、スキャンし直す。</summary>
    void ExcludeFolderMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_tab is not { } tab || FolderTarget(sender) is not { Path.Length: > 0 } node) return;
        if (MessageBox.Show(this,
                Loc.F("フォルダ「{0}」を、タブ「{1}」の一覧から除外しますか？\n\n{2}\n\n", node.Name, tab.Name, node.Path) +
                Loc.T("中のファイルも一覧に出なくなります（ファイルは削除しません）。\n「フォルダ設定」の「除外するフォルダ」からいつでも戻せます。"),
                "TanaNook", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        var path = node.Path.Length > 3 ? node.Path.TrimEnd('\\') : node.Path;
        if (!tab.Settings.Excludes.Any(x => SamePath(x, path))) tab.Settings.Excludes.Add(path);
        SaveSettings();
        SetStatus(tab, Loc.F("フォルダ「{0}」を除外しました。一覧を更新しています...", node.Name));
        _ = RescanAsync(tab);
    }

    /// <summary>右クリック →「ほかのタブの表示対象に追加」→ タブ。</summary>
    void AddFolderToTabMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: LibraryTab target } mi || mi.DataContext is not FolderNode { Path.Length: > 0 } node) return;
        AddFolderToTab(target, node);
    }

    void AddFolderToTab(LibraryTab target, FolderNode node)
    {
        if (target.Closed) return;
        var s = target.Settings;
        var path = node.Path.Length > 3 ? node.Path.TrimEnd('\\') : node.Path;

        // このフォルダそのものが除外されていたら、除外をやめる
        int unexcluded = s.Excludes.RemoveAll(x => SamePath(x, path));
        if (!CoversFolder(s, path)) s.Roots.Add(path);

        if (!CoversFolder(s, path))
        {
            // 親フォルダが除外されているなど（親の除外を外すと、ほかのフォルダまで出てしまうので自動では外さない）
            MessageBox.Show(this,
                Loc.F("タブ「{0}」の除外の設定により、このフォルダは表示されません。\n\n{1}\n\n", target.Name, path) +
                Loc.T("「フォルダ設定」の「除外するフォルダ」を見直してください。"),
                "TanaNook", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        if (!s.CustomName) s.Name = LibraryTab.DefaultName(s.Roots);
        target.RefreshHeader();
        SaveSettings();
        if (target.IndexLoaded) _ = RescanAsync(target); // まだ開いていないタブは、開いたときに読み込む

        if (_tab != null)
            SetStatus(_tab, Loc.F("フォルダ「{0}」をタブ「{1}」の表示対象に追加しました", node.Name, target.Name) + (unexcluded > 0 ? Loc.T("（除外をやめました）") : ""));
    }

    /// <summary>右クリック →「ほかのタブの表示対象に追加」→「新しいタブを作って追加」。今のタブの種類・表示を引き継ぐ。</summary>
    void AddFolderToNewTabMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.DataContext is not FolderNode { Path.Length: > 0 } node) return;
        var path = node.Path.Length > 3 ? node.Path.TrimEnd('\\') : node.Path;
        var tab = new LibraryTab(new TabSettings
        {
            Roots = [path],
            ViewMode = _tab?.Settings.ViewMode ?? "Grid",
            ThumbSize = _tab?.Settings.ThumbSize ?? "M",
            ThumbInfo = _tab?.Settings.ThumbInfo,
            FolderStyle = _tab?.Settings.FolderStyle,
            Media = _tab?.Settings.Media ?? MediaKinds.Video,
            SortKey = _tab?.Settings.SortKey ?? "Name",
            Descending = _tab?.Settings.Descending ?? false,
        }, _closing.Token);
        _tabs.Add(tab);
        UpdateCanClose();
        TabList.SelectedItem = tab; // 切り替えると読み込みが始まる
        SaveSettings();
    }

    /// <summary>今のフォルダより下にあるお気に入りのフォルダ（検索語があれば名前・パスで絞る）。</summary>
    static IEnumerable<FolderNode> FavoriteFoldersUnder(LibraryTab tab, FolderNode folder)
    {
        var stack = new Stack<FolderNode>(folder.Children);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (n.IsFavorite && tab.Terms.All(t => n.Path.Contains(t, StringComparison.OrdinalIgnoreCase)))
                yield return n;
            foreach (var c in n.Children) stack.Push(c);
        }
    }

    static void Summarize(FolderNode node)
    {
        int count = node.Videos.Count;
        var latest = node.Videos.Count > 0 ? node.Videos.Max(v => v.Modified) : DateTime.MinValue;
        foreach (var c in node.Children)
        {
            Summarize(c);
            count += c.TotalCount;
            if (c.Latest > latest) latest = c.Latest;
        }
        node.TotalCount = count;
        node.Latest = latest;
    }

    /// <summary>保存されている場所を開く。消えていたら残っている親フォルダ、なければ最上位。</summary>
    static FolderNode ResolveFolder(LibraryTab tab)
    {
        var p = tab.Settings.FolderPath;
        while (!string.IsNullOrEmpty(p))
        {
            if (tab.NodesByPath.TryGetValue(PathKey(p), out var n) && (n.Parent != null || n == tab.Tree)) return n;
            p = Path.GetDirectoryName(p);
        }
        return tab.Tree!;
    }

    /// <summary>今のフォルダの中身（サブフォルダ → 動画）を作って表示する。検索中は配下の動画をまとめて表示。</summary>
    void ShowFolder(LibraryTab tab)
    {
        EnsureTree(tab);
        var folder = ResolveFolder(tab);
        tab.CurrentFolder = folder;
        var comparer = new ItemComparer(tab.Settings.SortKey, tab.Settings.Descending);
        var list = new List<object>();

        if (IsFiltering(tab))
        {
            // お気に入りだけ表示のときは、お気に入りのフォルダ → お気に入りの動画の順
            if (tab.Settings.FavoritesOnly && !tab.Settings.DeleteOnly && !tab.Settings.DuplicatesOnly)
            {
                int previewCount = FolderPreview.PreviewCount(FolderKind);
                foreach (var f in FavoriteFoldersUnder(tab, folder).OrderBy(f => f.Name, Comparer<string>.Create(Natural.StrCmpLogicalW)))
                {
                    f.Previews = f.AllVideos().Order(comparer).Take(previewCount).ToList();
                    list.Add(f);
                }
            }
            list.AddRange(folder.AllVideos().Where(v => FilterItem(tab, v)).Order(comparer));
        }
        else
        {
            var plays = tab.Settings.SortKey == "PlayCount"
                ? folder.Children.ToDictionary(c => c, c => c.TotalPlays())
                : null;
            var folders = folder.Children.ToList();
            if (folder.Path != "" || folder.IsVirtual || tab.Settings.SortKey != "Name" || tab.Settings.Descending)
                folders.Sort((a, b) =>
                {
                    if (a.SortLast != b.SortLast) return a.SortLast ? 1 : -1; // 「不明」はいつも最後
                    if (a.SortValue != 0 && b.SortValue != 0)
                    {
                        // 日付のまとまり（画像のタグ表示）は新しい順。撮影日時順・日付順で昇順を選んでいるときだけ古い順
                        int byDate = b.SortValue.CompareTo(a.SortValue);
                        return tab.Settings.SortKey is "Taken" or "Date" && !tab.Settings.Descending ? -byDate : byDate;
                    }
                    int c = tab.Settings.SortKey switch
                    {
                        "Date" => a.Latest.CompareTo(b.Latest),
                        "PlayCount" => plays![a].CompareTo(plays[b]),
                        _ => Natural.StrCmpLogicalW(a.Name, b.Name),
                    };
                    if (tab.Settings.Descending) c = -c;
                    return c != 0 ? c : Natural.StrCmpLogicalW(a.Name, b.Name);
                });
            // （複数フォルダの最上位を名前順で見るときは、登録した順のまま）

            bool shelf = tab == _tab && ShelfMode;
            int previewCount = FolderPreview.PreviewCount(FolderKind);
            var rows = new List<ShelfRow>();
            var loose = folder.Videos.Order(comparer).ToList();
            if (shelf && loose.Count > 0)
                rows.Add(new ShelfRow(null, Loc.F("このフォルダの{0}", MediaKinds.N), loose, $"{loose.Count:N0} {MediaKinds.U}"));

            foreach (var f in folders)
            {
                // タイルに並べるサムネイルも今の並び順の先頭から（日付順なら新しい動画）
                var ordered = f.AllVideos().Order(comparer);
                if (shelf)
                {
                    var all = ordered.ToList();
                    f.Previews = all.Take(previewCount).ToList();
                    rows.Add(new ShelfRow(f, f.Name, all, f.MetaText));
                }
                else
                {
                    f.Previews = ordered.Take(previewCount).ToList();
                }
                list.Add(f);
            }
            list.AddRange(loose);
            if (shelf) ShelfList.ItemsSource = rows;
        }

        tab.FolderItems = list;
        TileList.ItemsSource = list;
        UpdateShelfVisibility();
        UpdateBreadcrumb(tab);
    }

    // ================= フォルダの見せ方（タブごと） =================

    string FolderKind => _tab?.Settings.FolderStyle ?? "Scrub";

    // フォルダ名を重ねる帯（下に出すとき / 上に出すとき）。コードで作って固定しておく
    static readonly Brush OverlayBottomBrush = OverlayBrush(new Point(0, 0), new Point(0, 1));
    static readonly Brush OverlayTopBrush = OverlayBrush(new Point(0, 1), new Point(0, 0));

    static Brush OverlayBrush(Point start, Point end)
    {
        var b = new LinearGradientBrush(new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 0),
            new GradientStop(Color.FromArgb(0xA6, 0, 0, 0), 0.45),
            new GradientStop(Color.FromArgb(0xE0, 0, 0, 0), 1),
        }, start, end);
        b.Freeze();
        return b;
    }

    /// <summary>棚表示（検索・お気に入り絞り込み中は、見つかった動画をタイルで並べる）。</summary>
    bool ShelfMode => Mode == "Folder" && FolderKind == "Shelf" && _tab != null && !IsFiltering(_tab);

    void UpdateShelfVisibility()
    {
        bool shelf = ShelfMode;
        ShelfList.Visibility = shelf ? Visibility.Visible : Visibility.Collapsed;
        TileList.Visibility = Mode == "List" || shelf ? Visibility.Collapsed : Visibility.Visible;
        if (!shelf) ShelfList.ItemsSource = null;
        _shelfSelection = null;
    }

    void ApplyFolderKind()
    {
        var kind = FolderKind;
        Resources["FolderPreviewKind"] = kind == "Shelf" ? "Scrub" : kind;
        ApplyStackScale(_settings.StackScale);
        // 「重ねたカード」は部品が自分で重ねて描くので、タイルの飾り（上の重なり）は出さない
        Resources["FolderDecorationVisibility"] = kind == "Stack" ? Visibility.Collapsed : Visibility.Visible;
        Resources["FolderPreviewMargin"] = kind == "Stack" ? new Thickness(0) : new Thickness(0, 10, 0, 0);
        // フィルム帯は下に帯があるので、本数のバッジは左上へ
        Resources["FolderBadgeVAlign"] = kind == "Film" ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        Resources["FolderBadgeMargin"] = kind == "Film" ? new Thickness(8, 18, 8, 8) : new Thickness(8);
        // サムネイル内に文字を出すフォルダのタイルも、フィルム帯のときは名前を上に
        bool top = kind == "Film";
        Resources["FolderOverlayVAlign"] = top ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        Resources["FolderOverlayCorner"] = top ? new CornerRadius(6, 6, 0, 0) : new CornerRadius(0, 0, 6, 6);
        Resources["FolderOverlayPadding"] = top ? new Thickness(10, 7, 10, 22) : new Thickness(10, 22, 10, 7);
        Resources["FolderOverlayBrush"] = top ? OverlayTopBrush : OverlayBottomBrush;

        bool was = _suppressUi;
        _suppressUi = true;
        (kind switch
        {
            "MainSub" => FolderMainSubButton,
            "Film" => FolderFilmButton,
            "Stack" => FolderStackButton,
            "Grid4" => FolderGrid4Button,
            "Shelf" => FolderShelfButton,
            _ => FolderScrubButton,
        }).IsChecked = true;
        _suppressUi = was;
    }

    /// <summary>重ねたカードの手前のカードの大きさ。サムネイル内の名前も手前のカードの幅に合わせる。</summary>
    void ApplyStackScale(double scale)
    {
        scale = Math.Clamp(scale, 0.5, 0.95);
        Resources["FolderStackScale"] = scale;
        bool stack = FolderKind == "Stack";
        Resources["FolderOverlayFront"] = new GridLength(stack ? scale : 1, GridUnitType.Star);
        Resources["FolderOverlayRest"] = new GridLength(stack ? 1 - scale : 0, GridUnitType.Star);
    }

    void FolderKind_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _suppressUi || _tab == null || sender is not RadioButton { Tag: string kind }) return;
        _tab.Settings.FolderStyle = kind;
        ApplyFolderKind();
        if (Mode == "Folder")
        {
            // サムネイルの数や行の作り方が変わるので作り直す（選択は保つ）
            var selected = TileList.SelectedItem;
            ShowFolder(_tab);
            UpdateCount();
            if (selected != null && !ShelfMode && TileList.Items.Contains(selected))
            {
                TileList.SelectedItem = selected;
                TileList.ScrollIntoView(selected);
            }
        }
        SaveSettings();
        QueuePrefetch();
    }

    /// <summary>棚表示で、最後に選択した行の一覧（選択はいつも1行の中だけ）。</summary>
    ListBox? _shelfSelection;

    /// <summary>選択を調べる一覧：棚表示なら選択している行、それ以外は今の一覧。</summary>
    ListBox? SelectionList => ShelfMode ? _shelfSelection : ActiveList;

    void ShelfRowList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        TrackSelectionOrder(sender, e);
        if (sender is not ListBox row || e.AddedItems.Count == 0 && row != _shelfSelection) return;
        if (e.AddedItems.Count > 0 && row != _shelfSelection)
        {
            // 別の行を選んだら前の行の選択は外す（エクスプローラーで別のフォルダを選んだときと同じ）
            var previous = _shelfSelection;
            _shelfSelection = row;
            if (previous != null && previous.IsLoaded) previous.UnselectAll();
        }
        UpdateCount();
    }

    void ShelfOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ShelfRow { Node: { } node }) OpenFolder(node);
    }

    /// <summary>棚の行の上でのホイール：普段は縦スクロール（行を送る）、Shift を押しながらで行の中を横スクロール。</summary>
    void ShelfRow_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            if (sender is DependencyObject row && FindScrollViewer(row) is { } inner)
                inner.ScrollToHorizontalOffset(inner.HorizontalOffset - e.Delta);
        }
        else if (FindScrollViewer(ShelfList) is { } outer)
        {
            outer.ScrollToVerticalOffset(outer.VerticalOffset - e.Delta);
        }
        e.Handled = true;
    }

    void UpdateBreadcrumb(LibraryTab tab)
    {
        var folder = tab.CurrentFolder;
        CrumbPanel.Children.Clear();
        if (folder == null) return;

        var chain = new List<FolderNode>();
        for (var n = folder; n != null; n = n.Parent) chain.Insert(0, n);
        for (int i = 0; i < chain.Count; i++)
        {
            var node = chain[i];
            if (i > 0)
            {
                var chevron = new TextBlock { Text = "", FontSize = 10, Margin = new Thickness(2, 1, 2, 0) };
                chevron.Style = (Style)FindResource("IconText");
                chevron.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
                CrumbPanel.Children.Add(chevron);
            }

            object content = node.Name;
            if (i == 0)
            {
                var icon = new TextBlock
                {
                    Text = node.Path == "" ? "" : node.Path.StartsWith(@"\\") ? "" : "",
                    Margin = new Thickness(0, 1, 8, 0),
                    Style = (Style)FindResource("IconText"),
                };
                var sp = new StackPanel { Orientation = Orientation.Horizontal };
                sp.Children.Add(icon);
                sp.Children.Add(new TextBlock { Text = node.Name, VerticalAlignment = VerticalAlignment.Center });
                content = sp;
            }
            var button = new Button
            {
                Content = content,
                Tag = node,
                Style = (Style)FindResource("CrumbButton"),
                ToolTip = node.Path == "" ? null : node.Path,
            };
            if (node == folder)
            {
                button.FontWeight = FontWeights.Medium;
                button.SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
            }
            button.Click += (_, _) => NavigateTo(node);
            CrumbPanel.Children.Add(button);
        }
        UpButton.IsEnabled = folder.Parent != null;
        int favFolders = tab.FolderItems.Count(o => o is FolderNode);
        int videos = tab.FolderItems.Count - favFolders;
        var found = favFolders == 0 ? $"{videos:N0} {MediaKinds.U}"
            : videos == 0 ? Loc.F("フォルダ {0:N0}", favFolders)
            : Loc.F("フォルダ {0:N0}・{1} {2:N0} {3}", favFolders, MediaKinds.N, videos, MediaKinds.U);
        FolderSummary.Text = !IsFiltering(tab) ? folder.MetaText
            : tab.Terms.Length == 0 ? Loc.F("このフォルダ以下の{0} {1}", FlagFilterLabel(tab), found)
            : Loc.F("このフォルダ以下で「{0}」を含む{1} {2}", tab.SearchText.Trim(), FlagFilterLabel(tab) ?? MediaKinds.N, found);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => CrumbScroll.ScrollToRightEnd());
    }

    void NavigateTo(FolderNode node, FolderNode? select = null)
    {
        if (_tab == null || Mode != "Folder") return;
        _tab.Settings.FolderPath = node == _tab.Tree ? null : node.NavKey;
        ShowFolder(_tab);
        UpdateCount();
        if (select != null)
        {
            // 上に戻ったら、いま出てきたフォルダを選択しておく（エクスプローラーと同じ）
            TileList.SelectedItem = select;
            TileList.ScrollIntoView(select);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                (TileList.ItemContainerGenerator.ContainerFromItem(select) as ListBoxItem)?.Focus());
        }
        else
        {
            TileList.Focus();
        }
        SaveSettings();
        QueuePrefetch();
    }

    /// <summary>
    /// フォルダを開くとき：直下に動画が無くサブフォルダが1つだけの階層は飛ばして、その先まで進む
    /// （動画がある・フォルダが2つ以上ある階層で止まる）。
    /// </summary>
    static FolderNode SkipSingleFolders(FolderNode node)
    {
        while (node.Videos.Count == 0 && node.Children.Count == 1) node = node.Children[0];
        return node;
    }

    /// <summary>フォルダを開く（ダブルクリック・Enter・「開く」）。フォルダ1つだけの階層は飛ばす。</summary>
    void OpenFolder(FolderNode node)
    {
        // お気に入りだけ表示中にフォルダを開いたら、絞り込みを解いてフォルダの中身を見せる
        if (_tab is { Settings.FavoritesOnly: true })
        {
            _tab.Settings.FavoritesOnly = false;
            UpdateFavFilterButton();
            _tab.View?.Refresh();
        }
        NavigateTo(SkipSingleFolders(node));
    }

    void NavigateUp()
    {
        if (_tab?.CurrentFolder is not { Parent: { } parent } current) return;
        // 上に戻るときも、フォルダ1つだけ（＝今来たフォルダだけ）の階層は飛ばす
        var from = current;
        while (parent.Parent != null && parent.Videos.Count == 0 && parent.Children.Count == 1)
        {
            from = parent;
            parent = parent.Parent;
        }
        NavigateTo(parent, select: from);
    }

    void Up_Click(object sender, RoutedEventArgs e) => NavigateUp();

    void TileList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && TileList.SelectedItem is FolderNode node)
        {
            OpenFolder(node);
            e.Handled = true;
        }
    }

    /// <summary>クリップボードにコピー（他のアプリが使用中で失敗したら、少し待ってもう一度。それでもだめならステータスに出す）。</summary>
    void TrySetClipboard(string text)
    {
        for (int i = 0; i < 3; i++)
        {
            try { Clipboard.SetText(text); return; }
            catch (System.Runtime.InteropServices.ExternalException) { Thread.Sleep(60); }
        }
        if (_tab != null) SetStatus(_tab, Loc.T("クリップボードが他のアプリで使用中のため、コピーできませんでした"));
    }

    static FolderNode? FolderTarget(object sender) => (sender as FrameworkElement)?.DataContext as FolderNode;

    void OpenFolderNode_Click(object sender, RoutedEventArgs e)
    {
        if (FolderTarget(sender) is { } node) OpenFolder(node);
    }

    void FolderNodeExplorer_Click(object sender, RoutedEventArgs e)
    {
        // フォルダであることを確かめてから開く（ファイルを渡すとエクスプローラーがそれを実行してしまうため）
        if (FolderTarget(sender) is { Path.Length: > 0 } node && Directory.Exists(node.Path)) Explorer.Open(node.Path);
    }

    void FolderNodeCopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (FolderTarget(sender) is { Path.Length: > 0 } node) TrySetClipboard(node.Path);
    }

    void FolderNodeProperties_Click(object sender, RoutedEventArgs e)
    {
        if (FolderTarget(sender) is { Path.Length: > 0 } node) ShowProperties([node.Path]);
    }

    void CurrentFolderProperties_Click(object sender, RoutedEventArgs e)
    {
        // フォルダ表示なら今いるフォルダ、それ以外はタブの登録フォルダ
        if (_tab == null) return;
        List<string> paths = Mode == "Folder" && _tab.CurrentFolder is { Path.Length: > 0 } cur
            ? [cur.Path]
            : _tab.Settings.Roots.ToList();
        ShowProperties(paths);
    }

    void ItemProperties_Click(object sender, RoutedEventArgs e) => ShowItemProperties(MenuTargets(sender));

    /// <summary>動画のプロパティ（エクスプローラーと同じ画面）。重複は今アクセスできる場所を使う。</summary>
    void ShowItemProperties(IReadOnlyList<VideoItem> items)
    {
        if (items.Count == 0) return;
        ShowProperties(items.Select(i => i.Locations.FirstOrDefault(File.Exists) ?? i.Path).ToList());
    }

    void ShowProperties(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        if (!ShellProperties.Show(this, paths))
            MessageBox.Show(this, Loc.T("プロパティを開けませんでした（ファイルやフォルダが見つからないか、接続されていません）。"),
                "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ================= サムネイルのまとめて作成 =================

    /// <summary>
    /// サムネイルを先に作っておく動画を、優先する順に渡す：
    /// 選択中のタブの今の表示 → そのタブの残り → 他のタブ。
    /// </summary>
    void QueuePrefetch()
    {
        if (!_settings.PrefetchThumbnails)
        {
            ThumbnailService.Instance.Prefetch([]);
            return;
        }
        var list = new List<VideoItem>();
        if (_tab != null)
        {
            if (Mode == "Folder" && _tab.CurrentFolder != null)
            {
                foreach (var o in _tab.FolderItems)
                {
                    if (o is VideoItem v) list.Add(v);
                    else if (o is FolderNode f) list.AddRange(f.Previews);
                }
                list.AddRange(_tab.CurrentFolder.AllVideos());
            }
            if (_tab.View != null) list.AddRange(_tab.View.Cast<VideoItem>());
            list.AddRange(_tab.Items);
        }
        foreach (var t in _tabs)
            if (t != _tab) list.AddRange(t.Items);
        ThumbnailService.Instance.Prefetch(list);
    }

    void OnPrefetchProgress(int done, int total)
    {
        bool running = total > 0 && done < total;
        ThumbProgressPanel.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        if (!running) return;
        ThumbProgressText.Text = Loc.F("サムネイル作成中 {0:N0} / {1:N0}", done, total);
        ThumbProgressBar.Maximum = total;
        ThumbProgressBar.Value = done;
    }

    void Prefetch_Click(object sender, RoutedEventArgs e)
    {
        _settings.PrefetchThumbnails = PrefetchMenuItem.IsChecked;
        SaveSettings();
        QueuePrefetch();
    }

    // ================= テーマ =================

    /// <summary>
    /// 描画方法。既定はソフトウェア描画（GPU の描画結果が画面に出ず真っ白になる PC があるため）。
    /// 設定の「GPU で描画する」か、起動オプション --gpu / --software で切り替える。ウィンドウを作る前に呼ぶ。
    /// </summary>
    void ApplyRenderMode()
    {
        var args = Environment.GetCommandLineArgs();
        bool gpu = args.Contains("--gpu") || (_settings.GpuRendering && !args.Contains("--software"));
        System.Windows.Media.RenderOptions.ProcessRenderMode = gpu
            ? System.Windows.Interop.RenderMode.Default
            : System.Windows.Interop.RenderMode.SoftwareOnly;
    }

    static void ApplyThemeMode(string theme)
    {
        Application.Current.ThemeMode = theme switch
        {
            "Light" => ThemeMode.Light,
            "Dark" => ThemeMode.Dark,
            _ => ThemeMode.System,
        };
        App.UseWideVerticalScrollBar();
    }

    void UpdateThemeUi()
    {
        var theme = _settings.Theme;
        ThemeIcon.Text = theme switch { "Light" => "", "Dark" => "", _ => "" };
        ThemeLabel.Text = theme switch { "Light" => Loc.T("ライト"), "Dark" => Loc.T("ダーク"), _ => IsDarkNow() ? Loc.T("自動（ダーク）") : Loc.T("自動（ライト）") };
        ThemeSystemItem.IsChecked = MenuThemeSystem.IsChecked = theme == "System";
        ThemeLightItem.IsChecked = MenuThemeLight.IsChecked = theme == "Light";
        ThemeDarkItem.IsChecked = MenuThemeDark.IsChecked = theme == "Dark";
        var design = _settings.DesignStyle;
        DesignStandardItem.IsChecked = MenuDesignStandard.IsChecked = design == DesignState.Standard;
        DesignGlassItem.IsChecked = MenuDesignGlass.IsChecked = design == DesignState.Glass;
        DesignLensItem.IsChecked = MenuDesignLens.IsChecked = design == DesignState.GlassLens;
        if (design == DesignState.Glass) ThemeLabel.Text += Loc.T("・ガラス");
        else if (design == DesignState.GlassLens) ThemeLabel.Text += Loc.T("・ガラス（屈折）");
    }

    /// <summary>いまダークで表示しているか（「システムに合わせる」なら Windows の設定）。</summary>
    bool IsDarkNow()
    {
        if (_settings.Theme == "Dark") return true;
        if (_settings.Theme == "Light") return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    void SetTheme(string theme)
    {
        _settings.Theme = theme;
        ApplyThemeMode(theme);
        ApplyGlassPalette();
        UpdateThemeUi();
        SaveSettings();
    }

    /// <summary>デザイン（標準／ガラス）を切り替える。ライト／ダークとは別に選べる。</summary>
    void SetDesign(string design)
    {
        _settings.DesignStyle = design is DesignState.Glass or DesignState.GlassLens ? design : DesignState.Standard;
        ApplyGlassPalette();
        ApplyDesignState();
        UpdateThemeUi();
        SaveSettings();
    }

    void DesignItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string design }) SetDesign(design);
    }

    void ApplyDesignState()
    {
        DesignState.Current.IsLens = _settings.DesignStyle == DesignState.GlassLens;
        DesignState.Current.IsGlass = _settings.DesignStyle is DesignState.Glass or DesignState.GlassLens;
    }

    /// <summary>ガラスの色・背景をいまのライト／ダークとアクセント色で作り直す（標準のときは何もしない）。</summary>
    void ApplyGlassPalette()
    {
        if (_settings.DesignStyle == DesignState.Standard) return;
        var accent = TryFindResource("SystemAccentColor") is Color c ? c : SystemParameters.WindowGlassColor;
        GlassPalette.Apply(Resources, IsDarkNow(), accent);
    }

    void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category is Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.Color or Microsoft.Win32.UserPreferenceCategory.VisualStyle)
            Dispatcher.BeginInvoke(() => { ApplyGlassPalette(); UpdateThemeUi(); }, DispatcherPriority.Background);
    }

    void Theme_Click(object sender, RoutedEventArgs e)
    {
        var menu = ThemeButton.ContextMenu;
        menu.PlacementTarget = ThemeButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    void ThemeItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string theme }) SetTheme(theme);
    }

    // ================= 再生 =================

    void Item_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if ((sender as FrameworkElement)?.DataContext is VideoItem item)
        {
            OpenItem(item, sender); // 動画は既定のプレーヤー、画像はビューアー、曲はミニプレーヤー（回数をカウントする）
            e.Handled = true;
        }
        else if ((sender as FrameworkElement)?.DataContext is FolderNode node)
        {
            OpenFolder(node);
            e.Handled = true;
        }
    }

    static VideoItem? MenuTarget(object sender) => (sender as FrameworkElement)?.DataContext as VideoItem;

    void PlayNoCount_Click(object sender, RoutedEventArgs e)
    {
        if (MenuTarget(sender) is not { } item) return;
        if (item.IsVideo)
        {
            // 右クリックからはカウントしない。選択中の動画を右クリックしたら、選んだ順に続けて再生
            var ordered = SelectedVideosInClickOrder();
            PlayInOrder(ordered.Contains(item) ? ordered : [item], countUp: false);
        }
        else OpenItem(item, null);                     // 画像はビューアー、曲はアプリ内で再生
    }

    void Play(VideoItem item, bool countUp)
    {
        _playRequest++;
        // 参照先（最初に見つかった場所）を優先。消えていれば他の場所を使う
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
        // 動画はアプリ内のプレーヤーで（再生位置を記録して、次は続きから）
        if (item.IsVideo && _settings.InternalVideoPlayer)
        {
            OpenInPlayer(item, path);
            if (countUp) CountUp(item);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Loc.T("再生できませんでした: ") + ex.Message, "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (countUp) CountUp(item);
    }

    /// <summary>再生回数・お気に入りを表示用の項目に反映する。</summary>
    void ApplyLibrary(VideoItem item)
    {
        _library.Items.TryGetValue(item.Key, out var lib);
        item.PlayCount = lib?.PlayCount ?? 0;
        item.LastPlayed = lib?.LastPlayedUtc?.ToLocalTime();
        item.IsFavorite = lib?.Favorite == true;
        item.IsDeleteCandidate = lib?.DeleteCandidate == true;
        item.UserTags = lib?.Tags is { Count: > 0 } tags ? tags.ToArray() : [];
        item.SetPlayback(lib?.ResumeSeconds ?? 0, lib?.LengthSeconds ?? 0, lib?.Watched == true);
    }

    /// <summary>同じ動画が他のタブにもあれば、そちらの表示も揃える。</summary>
    void SyncLibrary(string key)
    {
        foreach (var tab in _tabs)
            if (tab.ItemsByKey.TryGetValue(key, out var it)) ApplyLibrary(it);
    }

    LibraryEntry EntryFor(VideoItem item)
    {
        if (!_library.Items.TryGetValue(item.Key, out var entry))
            _library.Items[item.Key] = entry = new LibraryEntry { Name = item.Name };
        return entry;
    }

    // ================= お気に入り =================

    /// <summary>☆ ボタン（その動画だけを切り替える）。</summary>
    void Fav_Click(object sender, RoutedEventArgs e)
    {
        var dc = (sender as FrameworkElement)?.DataContext;
        if (dc is VideoItem item) SetFavorite([item], !item.IsFavorite);
        else if (dc is FolderNode node) SetFolderFavorite(node, !node.IsFavorite);
        e.Handled = true;
    }

    /// <summary>右クリック → お気に入り（選択中の全部）。1つでもお気に入りでなければ追加、全部お気に入りなら外す。</summary>
    void FavoriteMenu_Click(object sender, RoutedEventArgs e)
    {
        var items = MenuTargets(sender);
        if (items.Count > 0) SetFavorite(items, !items.All(i => i.IsFavorite));
    }

    void SetFavorite(IReadOnlyList<VideoItem> items, bool favorite)
    {
        foreach (var item in items)
        {
            var entry = EntryFor(item);
            entry.Favorite = favorite;
            if (entry.IsEmpty) _library.Items.Remove(item.Key);
            SyncLibrary(item.Key);
        }
        SaveLibrary();
        if (_tab != null)
        {
            SetStatus(_tab, items.Count == 1
                ? Loc.F("「{0}」を{1}", items[0].Name, (favorite ? Loc.T("お気に入りに追加しました") : Loc.T("お気に入りから外しました")))
                : Loc.F("{0:N0} {1}を{2}", items.Count, MediaKinds.U, (favorite ? Loc.T("お気に入りに追加しました") : Loc.T("お気に入りから外しました"))));
            // お気に入りだけ表示中に外したものは一覧から消す
            if (_tab.Settings.FavoritesOnly && !favorite) ApplyFilter();
        }
    }

    // ================= 削除候補 =================

    void DeleteCandidateMenu_Click(object sender, RoutedEventArgs e)
    {
        var items = MenuTargets(sender);
        if (items.Count > 0) SetDeleteCandidate(items, !items.All(i => i.IsDeleteCandidate));
    }

    /// <summary>今開いている「似ている写真」のグループ（その写真が入っていれば）。</summary>
    FolderNode? SimilarGroupOf(VideoItem item)
    {
        if (_tab is not { } tab || Mode != "Folder" || TagGroupOf(tab) != "Similar" || tab.Tree == null) return null;
        var folder = ResolveFolder(tab);
        return folder != tab.Tree && folder.Videos.Contains(item) ? folder : null;
    }

    /// <summary>似ている写真のグループで、選んだ1枚を残してほかを削除候補にする（選んだものは削除候補から外す）。</summary>
    void KeepThisOne_Click(object sender, RoutedEventArgs e)
    {
        var items = MenuTargets(sender);
        if (items.Count != 1 || SimilarGroupOf(items[0]) is not { } group) return;
        KeepOnly(items[0], group.Videos);
    }

    internal void KeepOnly(VideoItem keep, IReadOnlyList<VideoItem> group)
    {
        // 同じ名前の RAW と JPEG（両方表示のとき）は一緒に残す
        var shot = SimilarService.ShotKey(keep);
        var keepSet = group.Where(i => SimilarService.ShotKey(i) == shot).ToList();
        var others = group.Where(i => SimilarService.ShotKey(i) != shot && !i.IsDeleteCandidate).ToList();
        var revive = keepSet.Where(i => i.IsDeleteCandidate).ToList();
        if (revive.Count > 0) SetDeleteCandidate(revive, false);
        if (others.Count > 0) SetDeleteCandidate(others, true);
        if (_tab != null)
            SetStatus(_tab, others.Count > 0
                ? Loc.F("「{0}」{1}を残して、ほかの {2:N0} 枚を削除候補にしました（ファイルは削除していません。「移動 → 削除候補を移動」でまとめて移動できます）", keep.Name, (keepSet.Count > 1 ? Loc.T("（と同じ名前の RAW/JPEG）") : ""), others.Count)
                : Loc.F("「{0}」を残します（ほかはすでに削除候補です）", keep.Name));
        Viewer.RefreshFlags();
    }

    /// <summary>削除候補の印を付ける・外す（ファイルは削除しない）。</summary>
    void SetDeleteCandidate(IReadOnlyList<VideoItem> items, bool flag)
    {
        foreach (var item in items)
        {
            var entry = EntryFor(item);
            entry.DeleteCandidate = flag;
            if (entry.IsEmpty) _library.Items.Remove(item.Key);
            SyncLibrary(item.Key);
        }
        SaveLibrary();
        if (_tab == null) return;
        var what = items.Count == 1 ? Loc.F("「{0}」", items[0].Name) : $"{items.Count:N0} {MediaKinds.U}";
        SetStatus(_tab, flag ? Loc.F("{0}を削除候補にしました（ファイルは削除していません。「移動 → 削除候補を移動」でまとめて移動できます）", what)
                             : Loc.F("{0}を削除候補から外しました", what));
        if (_tab.Settings.DeleteOnly && !flag) ApplyFilter();
    }

    void DelFilter_Changed(object sender, RoutedEventArgs e)
    {
        bool on = DelFilterButton.IsChecked == true;
        if (_tab == null || _tab.Settings.DeleteOnly == on) return;  // タブ切り替えで表示を合わせただけ
        _tab.Settings.DeleteOnly = on;
        UpdateFavFilterButton();
        ApplyFilter();
        SaveSettings();
        QueuePrefetch();
    }

    void MoveDeleteCandidates_Click(object sender, RoutedEventArgs e)
    {
        if (_tab == null) return;
        var items = _tab.Items.Where(i => i.IsDeleteCandidate).Order(new ItemComparer(_tab.Settings.SortKey, _tab.Settings.Descending)).ToList();
        _ = OpenMoveDialog(MoveKind.DeleteCandidates, items);
    }

    void DupFilter_Changed(object sender, RoutedEventArgs e)
    {
        bool on = DupFilterButton.IsChecked == true;
        if (_tab == null || _tab.Settings.DuplicatesOnly == on) return;  // タブ切り替えで表示を合わせただけ
        _tab.Settings.DuplicatesOnly = on;
        UpdateFavFilterButton();
        ApplyFilter();
        SaveSettings();
        QueuePrefetch();
    }

    void ProgressFilter_Changed(object sender, RoutedEventArgs e)
    {
        bool on = ProgressFilterButton.IsChecked == true;
        if (_tab == null || _tab.Settings.InProgressOnly == on) return;  // タブ切り替えで表示を合わせただけ
        _tab.Settings.InProgressOnly = on;
        UpdateFavFilterButton();
        ApplyFilter();
        SaveSettings();
        QueuePrefetch();
    }

    void FavFilter_Changed(object sender, RoutedEventArgs e)
    {
        bool on = FavFilterButton.IsChecked == true;
        if (_tab == null || _tab.Settings.FavoritesOnly == on) return;  // タブ切り替えで表示を合わせただけ
        _tab.Settings.FavoritesOnly = on;
        UpdateFavFilterButton();
        ApplyFilter();
        SaveSettings();
        QueuePrefetch();
    }

    void UpdateFavFilterButton()
    {
        bool on = _tab?.Settings.FavoritesOnly == true;
        FavFilterButton.IsChecked = on;
        FavFilterIcon.Text = on ? "" : "";
        FavFilterButton.ToolTip = on ? Loc.T("お気に入りだけ表示中（クリックで解除）") : Loc.T("お気に入りだけ表示");
        bool del = _tab?.Settings.DeleteOnly == true;
        DelFilterButton.IsChecked = del;
        DelFilterButton.ToolTip = del ? Loc.T("削除候補だけ表示中（クリックで解除）") : Loc.T("削除候補だけ表示");
        bool progress = _tab?.Settings.InProgressOnly == true;
        ProgressFilterButton.Visibility = _tab?.Media == MediaKinds.Video ? Visibility.Visible : Visibility.Collapsed;
        ProgressFilterButton.IsChecked = progress;
        ProgressFilterButton.ToolTip = progress ? Loc.T("再生途中の動画だけ表示中（クリックで解除）")
            : Loc.T("再生途中の動画だけ表示（アプリ内のプレーヤーで途中まで見たもの）");
        bool dup = _tab?.Settings.DuplicatesOnly == true;
        DupFilterButton.IsChecked = dup;
        DupFilterButton.ToolTip = dup ? Loc.F("重複のある{0}だけ表示中（クリックで解除）", MediaKinds.N)
            : Loc.F("重複のある{0}だけ表示（同じ内容のファイルが2か所以上にあるもの）", MediaKinds.N);
    }

    // ================= 複数選択 =================

    /// <summary>選択中の動画（表示順）。フォルダは含まない。</summary>
    List<VideoItem> SelectedVideos()
    {
        var list = SelectionList;
        if (list == null || list.SelectedItems.Count == 0) return [];
        if (list.SelectedItems.Count == 1) return list.SelectedItems.OfType<VideoItem>().ToList();
        var set = list.SelectedItems.OfType<VideoItem>().ToHashSet();
        return list.Items.OfType<VideoItem>().Where(set.Contains).ToList();
    }

    /// <summary>右クリックした動画が選択中なら選択中の全部、そうでなければその動画だけ（エクスプローラーと同じ）。</summary>
    List<VideoItem> MenuTargets(object sender)
    {
        var target = MenuTarget(sender);
        var selected = SelectedVideos();
        if (target == null) return selected;
        return selected.Contains(target) ? selected : [target];
    }

    void ItemMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        var items = MenuTargets(menu);
        int n = items.Count;
        foreach (var mi in menu.Items.OfType<MenuItem>())
        {
            switch (mi.Tag)
            {
                case "play":
                    // 動画は複数選んでいても出す（選んだ順に続けて再生）
                    mi.Visibility = n == 1 || n > 1 && MediaKinds.Current == MediaKinds.Video && items.All(i => i.IsVideo) ? Visibility.Visible : Visibility.Collapsed;
                    mi.Header = MediaKinds.Current switch
                    {
                        MediaKinds.Image => Loc.T("ビューアーで表示"),
                        MediaKinds.Music => Loc.T("再生"),
                        _ => Loc.T("再生（回数にカウントしない）"),
                    };
                    ((TextBlock)mi.Icon).Text = MediaKinds.Current == MediaKinds.Image ? "" : "";
                    break;
                case "ext":
                    // 画像・曲・（アプリ内のプレーヤーで再生する設定の）動画はアプリ内で開くので、外部のアプリで開く項目も出す
                    mi.Visibility = n == 1 && (MediaKinds.Current != MediaKinds.Video || _settings.InternalVideoPlayer) ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "fromstart":
                    mi.Visibility = n == 1 && items[0] is { IsVideo: true, IsInProgress: true } && _settings.InternalVideoPlayer
                        ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "watched":
                {
                    // 押すたびに「再生済み」をオン・オフ。アイコンはチェックボックス（全部が再生済みならチェック入り）
                    var videos = items.Where(i => i.IsVideo).ToList();
                    mi.Visibility = videos.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                    bool allWatched = videos.Count > 0 && videos.All(i => i.IsWatched);
                    ((TextBlock)mi.Icon).Text = allWatched ? "\uE73A" : "\uE739";
                    mi.Header = Loc.T("再生済み") + (videos.Count > 1 ? Loc.F("（{0:N0} 本）", videos.Count) : "");
                    mi.ToolTip = allWatched ? Loc.T("クリックで再生済みの印を外す（途中の位置は残る）") : Loc.T("クリックで再生済みにする（途中の位置は消える）");
                    break;
                }
                case "clearpos":
                {
                    var inProgress = items.Count(i => i.IsVideo && i.IsInProgress);
                    mi.Visibility = inProgress > 0 ? Visibility.Visible : Visibility.Collapsed;
                    mi.Header = Loc.T("再生位置の記録を消す") + (inProgress > 1 ? Loc.F("（{0:N0} 本）", inProgress) : "");
                    break;
                }
                case "infolder":
                    // 絞り込み中・タグ表示中でも、そのファイルがあるフォルダの中身（同じシリーズのほかの回など）を出せる
                    mi.Visibility = n == 1 && _tab?.Settings.Roots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "fav":
                    bool remove = n > 0 && items.All(i => i.IsFavorite);
                    mi.Header = (remove ? Loc.T("お気に入りから外す") : Loc.T("お気に入りに追加")) + (n > 1 ? Loc.F("（{0:N0} {1}）", n, MediaKinds.U) : "");
                    ((TextBlock)mi.Icon).Text = remove ? "" : "";
                    break;
                case "del":
                    bool undel = n > 0 && items.All(i => i.IsDeleteCandidate);
                    mi.Header = (undel ? Loc.T("削除候補から外す") : Loc.T("削除候補にする")) + (n > 1 ? Loc.F("（{0:N0} {1}）", n, MediaKinds.U) : "");
                    break;
                case "tags":
                    mi.Header = n > 1 ? Loc.F("選択した {0:N0} {1}のタグをまとめて編集...", n, MediaKinds.U) : Loc.T("タグを編集...");
                    break;
                case "keep":
                    // 似ている写真のグループの中で1枚だけ選んだとき
                    mi.Visibility = n == 1 && SimilarGroupOf(items[0]) is { Videos.Count: > 1 } ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "move":
                    mi.Header = n > 1 ? Loc.F("選択した {0:N0} {1}を指定フォルダへ移動...", n, MediaKinds.U) : Loc.T("指定フォルダへ移動...");
                    break;
                case "exif":
                    mi.Visibility = MediaKinds.Current == MediaKinds.Image ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "resize":
                    mi.Visibility = MediaKinds.Current == MediaKinds.Image ? Visibility.Visible : Visibility.Collapsed;
                    mi.Header = n > 1 ? Loc.F("画像のサイズを変更（{0:N0} 枚）...", n) : Loc.T("画像のサイズを変更...");
                    break;
                case "copy":
                    mi.Header = n > 1 ? Loc.F("パスをコピー（{0:N0} {1}）", n, MediaKinds.U) : Loc.T("パスをコピー");
                    break;
                case "reset":
                    var label = MediaKinds.CountLabel(MediaKinds.Current);
                    mi.Header = n > 1 ? Loc.F("{0}をリセット（{1:N0} {2}）", label, n, MediaKinds.U) : Loc.F("{0}をリセット", label);
                    break;
            }
        }
    }

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        TrackSelectionOrder(sender, e);
        if (sender == ActiveList) UpdateCount();
    }

    void SaveLibrary()
    {
        try
        {
            DataStore.Save(DataStore.LibraryFileName, _library);
        }
        catch (Exception ex)
        {
            if (_tab != null) SetStatus(_tab, Loc.T("再生回数を保存できませんでした: ") + ex.Message);
        }
    }

    // ================= 動画の右クリックメニュー =================

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (MenuTarget(sender) is not { } item) return;
        var path = item.Locations.FirstOrDefault(File.Exists) ?? item.Path;
        Explorer.Select(path);
    }

    void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        var items = MenuTargets(sender);
        if (items.Count > 0) TrySetClipboard(string.Join(Environment.NewLine, items.Select(i => i.Path)));
    }

    void ResetCount_Click(object sender, RoutedEventArgs e)
    {
        var items = MenuTargets(sender);
        if (items.Count == 0) return;
        var what = items.Count == 1 ? Loc.F("「{0}」", items[0].Name) : Loc.F("選択した {0:N0} {1}", items.Count, MediaKinds.U);
        if (MessageBox.Show(this, Loc.F("{0}の{1}を 0 に戻しますか？", what, MediaKinds.CountLabel(MediaKinds.Current)), "TanaNook",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        foreach (var item in items)
        {
            if (!_library.Items.TryGetValue(item.Key, out var entry)) continue;
            entry.PlayCount = 0;
            entry.LastPlayedUtc = null;
            if (entry.IsEmpty) _library.Items.Remove(item.Key); // お気に入りは残す
            SyncLibrary(item.Key);
        }
        SaveLibrary();
    }

    // ================= 指定フォルダへ移動 =================

    void MoveMenu_Click(object sender, RoutedEventArgs e)
    {
        int n = SelectedVideos().Count;
        MoveSelectedMenuItem.IsEnabled = n > 0;
        MoveSelectedMenuItem.Header = n > 0 ? Loc.F("選択した {0:N0} {1}を移動...", n, MediaKinds.U) : Loc.F("選択した{0}を移動...（未選択）", MediaKinds.N);
        // タグ表示でグループの中にいるときは、そのグループを丸ごと移動できる
        bool inGroup = IsTagView && _tab is { CurrentFolder: { IsVirtual: true, Parent: not null } };
        MoveGroupMenuItem.Visibility = inGroup ? Visibility.Visible : Visibility.Collapsed;
        if (inGroup) MoveGroupMenuItem.Header = Loc.F("表示中のグループ「{0}」を移動...", _tab!.CurrentFolder!.Name);
        var menu = MoveButton.ContextMenu;
        menu.PlacementTarget = MoveButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    void MoveFavorites_Click(object sender, RoutedEventArgs e)
    {
        if (_tab == null) return;
        var favorites = _tab.Items.Where(i => i.IsFavorite).Order(new ItemComparer(_tab.Settings.SortKey, _tab.Settings.Descending)).ToList();
        _ = OpenMoveDialog(MoveKind.Favorites, favorites);
    }

    void MoveTop_Click(object sender, RoutedEventArgs e)
    {
        if (_tab == null) return;
        // 再生回数の多い順（同じなら最近再生した方が上）
        var ranked = _tab.Items.Where(i => i.PlayCount > 0).Order(new ItemComparer("PlayCount", descending: true)).ToList();
        _ = OpenMoveDialog(MoveKind.TopPlayed, ranked);
    }

    void MoveSelected_Click(object sender, RoutedEventArgs e) => _ = OpenMoveDialog(MoveKind.Selection, MenuTargets(sender));

    // ---- タグ表示のグループ（仮のフォルダ）をまとめて移動 ----

    /// <summary>右クリックしたグループ。それが選択中なら、選択中のグループ全部。</summary>
    List<FolderNode> GroupTargets(FolderNode node)
    {
        var selected = TileList.SelectedItems.OfType<FolderNode>().Where(n => n.IsVirtual && n.Parent != null).ToList();
        return selected.Contains(node) ? selected : [node];
    }

    void MoveGroupMenu_Click(object sender, RoutedEventArgs e)
    {
        if (FolderTarget(sender) is { IsVirtual: true } node) MoveGroups(GroupTargets(node));
    }

    /// <summary>移動 ▾ →「表示中のグループを移動」：タグ表示で今開いているグループ。</summary>
    void MoveCurrentGroup_Click(object sender, RoutedEventArgs e)
    {
        if (_tab is { CurrentFolder: { IsVirtual: true, Parent: not null } cur }) MoveGroups([cur]);
    }

    void MoveGroups(List<FolderNode> groups)
    {
        if (_tab == null || groups.Count == 0) return;
        var comparer = new ItemComparer(_tab.Settings.SortKey, _tab.Settings.Descending);
        var items = groups.SelectMany(g => g.AllVideos().Order(comparer)).Distinct().ToList();
        _ = OpenMoveDialog(MoveKind.Group, items, groups);
    }

    void MoveSelectedToolbar_Click(object sender, RoutedEventArgs e) => _ = OpenMoveDialog(MoveKind.Selection, SelectedVideos());

    async Task OpenMoveDialog(MoveKind kind, IReadOnlyList<VideoItem> items, IReadOnlyList<FolderNode>? groups = null)
    {
        if (_tab == null) return;
        if (_moving)
        {
            MessageBox.Show(this, Loc.T("移動中です。終わるまでお待ちください。"), "TanaNook", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        bool del = kind == MoveKind.DeleteCandidates;
        var dlg = new MoveWindow(kind, items, del ? _settings.DeleteDestination : _settings.MoveDestination, _settings.MoveTopCount,
                                 groups, _settings.MoveGroupFolders) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (groups != null) _settings.MoveGroupFolders = dlg.GroupFolders;

        if (del) _settings.DeleteDestination = dlg.Destination;
        else _settings.MoveDestination = dlg.Destination;
        if (kind == MoveKind.TopPlayed) _settings.MoveTopCount = dlg.TopCount;
        SaveSettings();
        var files = dlg.RowsToMove.SelectMany(r => r.Sources.Select(s => (s, r.Item.Name, r.Sub))).ToList();
        // RAW+JPEG をまとめて表示しているものは、隠している相方（同じフォルダの同じ名前）も一緒に移動する
        var partners = dlg.RowsToMove.Where(r => r.Item.PairPartner != null)
            .SelectMany(r => r.Sources.Select(s => (Path: Path.Combine(Path.GetDirectoryName(s)!, Path.GetFileName(r.Item.PairPartner!)), r.Sub)))
            .ToList();
        if (partners.Count > 0)
            files.AddRange((await Task.Run(() => partners.Where(p => File.Exists(p.Path)).ToList())).Select(p => (p.Path, Path.GetFileName(p.Path), p.Sub)));
        await MoveVideosAsync(files, dlg.Destination);
    }

    bool _moving;

    /// <summary>ファイルを移動し、終わったら読み込み済みのタブを再スキャンする（回数・お気に入りは内容キーで引き継ぐ）。</summary>
    async Task MoveVideosAsync(List<(string Source, string Name, string? Sub)> files, string dest)
    {
        if (files.Count == 0 || _tab == null) return;
        var tab = _tab;
        _moving = true;
        MoveButton.IsEnabled = false;
        var progress = new Progress<(int Done, int Total, string Name)>(p =>
        {
            if (p.Done < p.Total) SetStatus(tab, Loc.F("移動中 {0:N0} / {1:N0}: {2}", p.Done + 1, p.Total, p.Name));
        });
        FileMover.Result result;
        try
        {
            result = await Task.Run(() => FileMover.Move(files, dest, progress, _closing.Token));
        }
        finally
        {
            _moving = false;
            MoveButton.IsEnabled = true;
        }

        var subs = files.Select(f => f.Sub).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var msg = Loc.F("{0:N0} ファイルを {1} へ移動しました。", result.Moved, dest)
                  + (subs.Count == 1 ? Loc.F("（「{0}」フォルダの中）", subs[0]) : subs.Count > 1 ? Loc.F("（グループごとの {0} フォルダに分けて）", subs.Count) : "");
        if (result.Failed.Count > 0) msg += Loc.F(" 移動できなかったもの {0:N0} 個。", result.Failed.Count);
        SetStatus(tab, msg);
        foreach (var t in _tabs)
            if (t.IndexLoaded && !t.Closed) _ = RescanAsync(t);

        if (result.Failed.Count > 0)
            MessageBox.Show(this, msg + "\n\n" + string.Join("\n", result.Failed.Take(15))
                                  + (result.Failed.Count > 15 ? Loc.F("\n…ほか {0} 件", result.Failed.Count - 15) : ""),
                "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ================= 並び替え・検索（タブごと） =================

    string CurrentSortKey => (SortCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Name";

    void Sort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _suppressUi || _tab == null) return;
        _tab.Settings.SortKey = CurrentSortKey;
        // 既定の向き：名前・タイトルなどは昇順、日付は新しい順、再生回数は多い順、長さは長い順
        _tab.Settings.Descending = DefaultDescending(CurrentSortKey);
        ApplySort();
    }

    void SortDir_Click(object sender, RoutedEventArgs e)
    {
        if (_tab == null) return;
        _tab.Settings.Descending = !_tab.Settings.Descending;
        ApplySort();
    }

    void Header_Click(object sender, RoutedEventArgs e)
    {
        if (_tab == null || e.OriginalSource is not GridViewColumnHeader { Column.Header: string header }) return;
        var key = HeaderSortKey(header);
        if (key == null) return;
        if (key == _tab.Settings.SortKey)
        {
            _tab.Settings.Descending = !_tab.Settings.Descending;
            ApplySort();
        }
        else
        {
            SortCombo.SelectedIndex = SortIndex(key); // → Sort_Changed
        }
    }

    void ApplySort()
    {
        UpdateSortDirButton();
        if (_tab?.View != null) _tab.View.CustomSort = CreateComparer(_tab.Settings);
        if (Mode == "Folder" && _tab != null) ShowFolder(_tab);
        SaveSettings();
    }

    void UpdateSortDirButton()
    {
        bool desc = _tab?.Settings.Descending == true;
        SortDirIcon.Text = desc ? "" : ""; // ↓ / ↑
        SortDirButton.ToolTip = desc ? Loc.T("降順（クリックで昇順）") : Loc.T("昇順（クリックで降順）");
    }

    static IComparer CreateComparer(TabSettings s) => new ItemComparer(s.SortKey, s.Descending);

    sealed class ItemComparer(string key, bool descending) : IComparer, IComparer<VideoItem>
    {
        public int Compare(object? x, object? y) => Compare((VideoItem)x!, (VideoItem)y!);

        public int Compare(VideoItem? a, VideoItem? b)
        {
            if (a == null || b == null) return 0;
            int c = key switch
            {
                "Date" => a.Modified.CompareTo(b.Modified),
                "PlayCount" => a.PlayCount != b.PlayCount
                    ? a.PlayCount.CompareTo(b.PlayCount)
                    : Nullable.Compare(a.LastPlayed, b.LastPlayed),
                "Title" => Natural.StrCmpLogicalW(a.SortTitle, b.SortTitle),
                // アーティスト → アルバム → トラック番号。アルバム → トラック番号。空欄は後ろへ
                "Artist" => Chain(Text(a.SortArtist, b.SortArtist), Text(a.SortAlbum, b.SortAlbum), a.SortTrack.CompareTo(b.SortTrack),
                                  Natural.StrCmpLogicalW(a.SortTitle, b.SortTitle)),
                "Album" => Chain(Text(a.SortAlbum, b.SortAlbum), a.SortTrack.CompareTo(b.SortTrack),
                                 Natural.StrCmpLogicalW(a.SortTitle, b.SortTitle)),
                "Duration" => a.SortDuration.CompareTo(b.SortDuration),
                "Taken" => a.SortTaken.CompareTo(b.SortTaken),
                _ => Natural.StrCmpLogicalW(a.Name, b.Name),
            };
            if (descending) c = -c;
            if (c == 0) c = Natural.StrCmpLogicalW(a.Name, b.Name);
            if (c == 0) c = string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            return c;
        }

        static int Chain(params int[] results) => results.FirstOrDefault(r => r != 0);

        /// <summary>自然順の文字列比較。空欄は後ろへ。</summary>
        static int Text(string a, string b)
            => a.Length == 0 || b.Length == 0
                ? (a.Length == 0).CompareTo(b.Length == 0)
                : Natural.StrCmpLogicalW(a, b);
    }

    void Search_Changed(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_suppressUi || _tab == null) return;
        _tab.SearchText = SearchBox.Text;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    void ApplyFilter()
    {
        if (_tab == null) return;
        _tab.Terms = _tab.SearchText.Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries);
        _tab.View?.Refresh();
        if (Mode == "Folder") ShowFolder(_tab);
        UpdateCount();
    }

    /// <summary>検索語かお気に入りで絞り込んでいるか。</summary>
    static bool IsFiltering(LibraryTab tab)
        => tab.Terms.Length > 0 || tab.Settings.FavoritesOnly || tab.Settings.DeleteOnly || tab.Settings.DuplicatesOnly || InProgressFilter(tab);

    /// <summary>再生途中だけ表示（動画のタブだけ）。</summary>
    static bool InProgressFilter(LibraryTab tab) => tab.Settings.InProgressOnly && tab.Media == MediaKinds.Video;

    /// <summary>
    /// 絞り込みの種類の言い方（「お気に入り」「削除候補」「お気に入りかつ削除候補」「重複している動画」
    /// 「重複しているお気に入り」など）。なければ null。
    /// </summary>
    static string? FlagFilterLabel(LibraryTab tab)
    {
        var flag = (tab.Settings.FavoritesOnly, tab.Settings.DeleteOnly) switch
        {
            (true, true) => Loc.T("お気に入りかつ削除候補"),
            (true, false) => Loc.T("お気に入り"),
            (false, true) => Loc.T("削除候補"),
            _ => null,
        };
        if (Loc.IsEnglish)
        {
            // 英語は「重複している」「再生途中の」を前に付けるだけでは言えないので、ここで組み立てる
            flag = (tab.Settings.FavoritesOnly, tab.Settings.DeleteOnly) switch
            {
                (true, true) => "favorites marked for deletion",
                (true, false) => "favorites",
                (false, true) => "deletion candidates",
                _ => null,
            };
            if (tab.Settings.DuplicatesOnly) flag = "duplicate " + (flag ?? MediaKinds.N);
            if (InProgressFilter(tab)) flag = "partly watched " + (flag ?? MediaKinds.N);
            return flag;
        }
        if (tab.Settings.DuplicatesOnly) flag = "重複している" + (flag ?? $"{MediaKinds.N}");
        if (InProgressFilter(tab)) flag = "再生途中の" + (flag ?? $"{MediaKinds.N}");
        return flag;
    }

    static bool FilterItem(LibraryTab tab, object o)
    {
        var item = (VideoItem)o;
        if (tab.Settings.FavoritesOnly && !item.IsFavorite) return false;
        if (tab.Settings.DeleteOnly && !item.IsDeleteCandidate) return false;
        if (tab.Settings.DuplicatesOnly && item.Locations.Count < 2) return false;
        if (InProgressFilter(tab) && !item.IsInProgress) return false;
        foreach (var t in tab.Terms)
            if (!item.Name.Contains(t, StringComparison.OrdinalIgnoreCase)
                && !item.Folder.Contains(t, StringComparison.OrdinalIgnoreCase)
                && !(item.IsMusic && (item.SortTitle.Contains(t, StringComparison.OrdinalIgnoreCase)       // 曲はタイトル・
                                      || item.SortArtist.Contains(t, StringComparison.OrdinalIgnoreCase)  // アーティスト・
                                      || item.SortAlbum.Contains(t, StringComparison.OrdinalIgnoreCase))) // アルバムでも探す
                && !item.UserTags.Any(g => g.Contains(t, StringComparison.OrdinalIgnoreCase)))             // 自分用のタグでも探す
                return false;
        return true;
    }

    void UpdateCount()
    {
        if (_tab == null) { CountText.Text = ""; return; }
        CountText.Text = IsFiltering(_tab) && _tab.View != null
            ? Loc.F("{0:N0} / {1:N0} 件", VisibleCount(_tab), _tab.Items.Count)
            : Loc.F("{0:N0} 件", _tab.Items.Count);
        int selected = SelectionList?.SelectedItems.Count ?? 0;
        if (selected > 1) CountText.Text += Loc.F("  ·  {0:N0} 件を選択", selected);
        if (_tab.PairCount > 0) CountText.Text += Loc.F("  ·  RAW+JPEG {0:N0} 組を1枚に", _tab.PairCount);
        UpdateEmptyState();
    }

    /// <summary>検索で絞り込んだ後の件数（フォルダ表示では今のフォルダ以下）。</summary>
    int VisibleCount(LibraryTab tab)
        => tab == _tab && Mode == "Folder" ? tab.FolderItems.Count : tab.View?.Count ?? 0;

    /// <summary>一覧が空のときの案内表示。</summary>
    void UpdateEmptyState()
    {
        string? title = null, text = null, icon = "";
        bool showButton = false;
        var tab = _tab;

        if (tab == null)
        {
        }
        else if (tab.Settings.Roots.Count == 0)
        {
            title = Loc.F("{0}のフォルダを登録しましょう", MediaKinds.Label(MediaKinds.Current));
            text = Loc.F("PC や NAS のフォルダを追加すると、このタブに{0}をサムネイル付きで一覧表示します。", MediaKinds.N);
            showButton = true;
        }
        else if (tab.Items.Count == 0 && (tab.Scanning || !tab.IndexLoaded))
        {
            title = Loc.F("{0}を探しています...", MediaKinds.N);
            text = Loc.T("初回はフォルダ内のファイル数によって時間がかかります。");
            icon = "";
        }
        else if (tab.Items.Count == 0)
        {
            title = Loc.F("{0}が見つかりませんでした", MediaKinds.N);
            text = Loc.F("登録したフォルダに対応する{0}ファイルがないか、フォルダに接続できません。", MediaKinds.Label(MediaKinds.Current));
            showButton = true;
        }
        else if (tab.View != null && VisibleCount(tab) == 0 && InProgressFilter(tab) && tab.Terms.Length == 0)
        {
            title = Loc.F("{0}はありません", FlagFilterLabel(tab));
            text = Loc.T("アプリ内のプレーヤーで途中まで見て閉じた動画が、ここに並びます（サムネイルの下のバーが、見たところまでの位置です）。最後まで見た動画には ✓ が付きます。");
            icon = "\uE768";
        }
        else if (tab.View != null && VisibleCount(tab) == 0 && tab.Settings.DuplicatesOnly && tab.Terms.Length == 0)
        {
            var flag = FlagFilterLabel(tab)!;
            title = Loc.F("{0}はありません", flag);
            text = Loc.T("同じ内容のファイルが登録フォルダの中に2か所以上あると、1件にまとめて「×2」のように表示します。ここにはそれだけを並べます。");
            icon = "";
        }
        else if (tab.View != null && VisibleCount(tab) == 0 && tab.Settings.DeleteOnly && tab.Terms.Length == 0)
        {
            title = tab.Settings.FavoritesOnly ? Loc.T("お気に入りの削除候補はありません") : Loc.T("削除候補はありません");
            text = Loc.F("{0}を右クリック →「削除候補にする」か、選んで Delete キーで印を付けられます（ファイルは削除されません）。", MediaKinds.N);
            icon = "";
        }
        else if (tab.View != null && VisibleCount(tab) == 0 && tab.Settings.FavoritesOnly && tab.Terms.Length == 0)
        {
            title = Loc.T("お気に入りはまだありません");
            text = Mode == "Folder"
                ? Loc.F("{0}やフォルダにマウスを乗せて ☆ を押すか、右クリック →「お気に入りに追加」で登録できます。", MediaKinds.N)
                : Loc.F("{0}にマウスを乗せて ☆ を押すか、右クリック →「お気に入りに追加」で登録できます（フォルダのお気に入りはフォルダ表示で見られます）。", MediaKinds.N);
            icon = "";
        }
        else if (tab.View != null && VisibleCount(tab) == 0)
        {
            title = Loc.F("一致する{0}はありません", MediaKinds.N);
            var flag = FlagFilterLabel(tab);
            var noun = flag == null ? MediaKinds.N : flag.EndsWith(MediaKinds.N) || Loc.IsEnglish ? flag : flag + "の" + MediaKinds.N;
            var what = Loc.F("「{0}」を含む{1}", tab.SearchText.Trim(), noun);
            text = Mode == "Folder" && tab.CurrentFolder?.Parent != null
                ? Loc.F("このフォルダ以下に{0}は見つかりませんでした。", what)
                : Loc.F("{0}は見つかりませんでした。", what);
            icon = "";
        }

        EmptyState.Visibility = title == null ? Visibility.Collapsed : Visibility.Visible;
        if (title == null) return;
        EmptyTitle.Text = title;
        EmptyText.Text = text;
        EmptyIcon.Text = icon;
        EmptyButton.Visibility = showButton ? Visibility.Visible : Visibility.Collapsed;
    }

    // ================= コマンドバー =================

    void Rescan_Click(object sender, RoutedEventArgs e)
    {
        if (_tab != null) _ = RescanAsync(_tab);
    }

    void Folders_Click(object sender, RoutedEventArgs e)
    {
        if (_tab != null) OpenFoldersDialog(_tab);
    }

    void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = MoreButton.ContextMenu;
        menu.PlacementTarget = MoreButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>
    /// フォルダの設定画面を出す（保存したら true）。出している間にもう一度「フォルダ」ボタンを押したら、保存せずに閉じる。
    /// 設定画面が出ている間このウィンドウは操作を受け付けないが、押されたことは WM_SETCURSOR（HTERROR）で届くので、それで見分ける。
    /// </summary>
    bool ShowFoldersDialog(FoldersWindow dlg)
    {
        const int WM_SETCURSOR = 0x20, HTERROR = -2, WM_LBUTTONDOWN = 0x201;
        var source = System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        var opened = Environment.TickCount64;
        bool closing = false;

        IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WM_SETCURSOR || (short)(lParam.ToInt64() & 0xFFFF) != HTERROR || ((lParam.ToInt64() >> 16) & 0xFFFF) != WM_LBUTTONDOWN)
                return IntPtr.Zero;
            // フォルダを選ぶ画面や確認のメッセージが上に出ているときは閉じない
            if (closing || !IsWindowEnabled(new System.Windows.Interop.WindowInteropHelper(dlg).Handle)) return IntPtr.Zero;
            // ダブルクリックで開いたときの2回目では閉じない
            if (Environment.TickCount64 - opened < GetDoubleClickTime()) return IntPtr.Zero;
            if (!FoldersButton.IsVisible || !GetCursorPos(out var pt)) return IntPtr.Zero;
            if (!new Rect(FoldersButton.RenderSize).Contains(FoldersButton.PointFromScreen(new Point(pt.X, pt.Y)))) return IntPtr.Zero;
            closing = true;
            handled = true; // 警告音を鳴らさない
            Dispatcher.BeginInvoke(dlg.Close);
            return new IntPtr(1);
        }

        source?.AddHook(Hook);
        try { return dlg.ShowDialog() == true; }
        finally { source?.RemoveHook(Hook); }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct CursorPoint { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetCursorPos(out CursorPoint point);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetDoubleClickTime();

    void OpenFoldersDialog(LibraryTab tab)
    {
        if (tab.Closed) return;
        var dlg = new FoldersWindow(tab.Settings.Roots, tab.Settings.Excludes, tab.Settings.CustomName ? tab.Name : "", tab.Media) { Owner = this };
        if (!ShowFoldersDialog(dlg)) return;
        ChangeTabMedia(tab, dlg.Media); // 種類が変わったら一覧を作り直す

        tab.Settings.Roots = dlg.Roots;
        tab.Settings.Excludes = dlg.Excludes;
        tab.Settings.CustomName = dlg.TabName.Length > 0;
        tab.Settings.Name = dlg.TabName.Length > 0 ? dlg.TabName : LibraryTab.DefaultName(tab.Settings.Roots);
        tab.RefreshHeader();
        SaveSettings();
        UpdateEmptyState();

        if (tab.IndexLoaded) _ = RescanAsync(tab);
        else if (tab == _tab) _ = LoadTabAsync(tab);
    }

    void Export_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = Loc.T("再生回数をエクスポート"),
            Filter = Loc.T("TanaNook 再生回数 (*.json)|*.json"),
            FileName = $"TanaNook-playcounts-{DateTime.Now:yyyyMMdd}.json",
        };
        if (dlg.ShowDialog(this) != true) return;
        DataStore.SaveTo(dlg.FileName, _library);
        if (_tab != null) SetStatus(_tab, Loc.F("{0:N0} 件の再生回数をエクスポートしました: {1}", _library.Items.Count, dlg.FileName));
    }

    void Import_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.T("再生回数をインポート"),
            Filter = Loc.T("TanaNook 再生回数・バックアップ (*.json;*.zip)|*.json;*.zip"),
        };
        if (dlg.ShowDialog(this) != true) return;

        LibraryFile imported;
        try
        {
            imported = dlg.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? Backup.ReadLibrary(dlg.FileName)
                : DataStore.LoadFrom<LibraryFile>(dlg.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Loc.T("読み込めませんでした: ") + ex.Message, "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 統合：同じ動画は多い方の回数・新しい方の最終再生日時を採用
        int changed = 0;
        foreach (var (key, src) in imported.Items)
        {
            if (!_library.Items.TryGetValue(key, out var dst))
            {
                _library.Items[key] = src.Copy();
                changed++;
                continue;
            }
            if (src.PlayCount > dst.PlayCount) { dst.PlayCount = src.PlayCount; changed++; }
            if (src.LastPlayedUtc > (dst.LastPlayedUtc ?? DateTime.MinValue)) dst.LastPlayedUtc = src.LastPlayedUtc;
            if (src.Favorite && !dst.Favorite) { dst.Favorite = true; changed++; }
            if (src.DeleteCandidate && !dst.DeleteCandidate) { dst.DeleteCandidate = true; changed++; }
            dst.Name ??= src.Name;
            // 再生位置：最後まで見た印は足す。途中の位置は、こちらに無いか、向こうの方が新しく再生していれば採用
            if (src.Watched && !dst.Watched) { dst.Watched = true; changed++; }
            if (src.ResumeSeconds > 0 && (dst.ResumeSeconds <= 0 || src.LastPlayedUtc > (dst.LastPlayedUtc ?? DateTime.MinValue)))
            {
                if (dst.ResumeSeconds != src.ResumeSeconds) changed++;
                dst.ResumeSeconds = VideoItem.SaneSeconds(src.ResumeSeconds);
                dst.LengthSeconds = VideoItem.SaneSeconds(src.LengthSeconds);
            }
            if (src.Tags is { Count: > 0 } && src.Tags.Except(dst.Tags ?? [], StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } add)
            {
                (dst.Tags ??= []).AddRange(add);
                changed++;
            }
        }
        SaveLibrary();

        foreach (var tab in _tabs)
        {
            foreach (var item in tab.Items) ApplyLibrary(item);
            tab.View?.Refresh();
        }
        if (_tab != null) SetStatus(_tab, Loc.F("インポートしました（{0:N0} 件中 {1:N0} 件を更新）", imported.Items.Count, changed));
    }

    void ClearThumbs_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, Loc.T("サムネイルキャッシュを削除して作り直しますか？"), "TanaNook",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _hover.Stop();
        ThumbnailService.Instance.ClearCache();
        PreviewClips.Clear(); // プレビュー用に作った動画も
        if (_tab != null) SetStatus(_tab, Loc.T("サムネイルキャッシュを削除しました。"));
        QueuePrefetch();
    }

    void OpenDataDir_Click(object sender, RoutedEventArgs e)
        => Explorer.Open(DataStore.Dir);
}
