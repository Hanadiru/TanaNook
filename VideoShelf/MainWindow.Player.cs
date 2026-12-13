using System.Windows;

namespace VideoShelf;

/// <summary>
/// 動画をアプリ内のプレーヤーで再生し、再生位置を記録する。
/// 途中で閉じた位置は library.json に内容キーごとに保存（移動・名前変更しても消えない。バックアップにも入る）。
/// </summary>
public partial class MainWindow
{
    VideoPlayerWindow? _videoPlayer;

    /// <summary>アプリ内のプレーヤーで開く。fromStart なら記録した位置を使わずに最初から。</summary>
    void OpenInPlayer(VideoItem item, string path, bool fromStart = false)
    {
        _hover.Stop();
        if (_videoPlayer == null)
        {
            var w = new VideoPlayerWindow(() => _settings)
            {
                Owner = this,
                Record = RecordPlayback,
                OpenExternal = OpenWithDefaultApp,
                OpenFfmpegSettings = () => OpenSettings("Ffmpeg"),
            };
            // 音楽を再生中なら、動画を見ている間は一時停止して、閉じたら続きから再開する
            bool pausedMusic = _player.PauseForPreview();
            w.Closed += (_, _) =>
            {
                _videoPlayer = null;
                SaveSettings();
                if (pausedMusic) _player.ResumeAfterPreview();
                if (IsLoaded) Activate();
            };
            _videoPlayer = w;
            w.Show();
        }
        else
        {
            if (_videoPlayer.WindowState == WindowState.Minimized) _videoPlayer.WindowState = WindowState.Normal;
            _videoPlayer.Activate();
        }
        double resume = !fromStart && _settings.VideoResume && item.IsInProgress ? Math.Max(0, item.ResumeSeconds - 2) : 0; // 少し前から
        _videoPlayer.Load(item, path, resume);
    }

    /// <summary>
    /// プレーヤーから：再生位置を記録する。ほぼ最後まで見たら「再生済み」にして途中の位置は消す。
    /// 始まってすぐ（10 秒未満）で閉じたら途中扱いにしない。
    /// </summary>
    void RecordPlayback(VideoItem item, double position, double length, bool ended)
    {
        if (length <= 0) length = item.Duration.TotalSeconds;
        var entry = EntryFor(item);
        bool wasInProgress = entry.ResumeSeconds > 0;
        bool nearEnd = ended || (length > 0 && (position >= length * 0.95 || length - position <= Math.Min(30, length * 0.1)));
        if (nearEnd)
        {
            entry.Watched = true;
            entry.ResumeSeconds = 0;
            entry.LengthSeconds = 0;
        }
        else if (position < Math.Min(10, length > 0 ? length * 0.05 : 10))
        {
            entry.ResumeSeconds = 0;
            entry.LengthSeconds = 0;
        }
        else
        {
            entry.ResumeSeconds = Math.Round(position, 1);
            entry.LengthSeconds = Math.Round(length, 1);
        }
        entry.Name = item.Name;
        if (entry.IsEmpty) _library.Items.Remove(item.Key);
        SyncLibrary(item.Key);
        SaveLibrary();
        // 「再生途中だけ」で表示中なら、途中でなくなった・途中になったものを出し入れする
        if (wasInProgress != entry.ResumeSeconds > 0 && _tab is { } tab && InProgressFilter(tab)) ApplyFilter();
    }

    // ---- 右クリック ----

    void PlayFromStart_Click(object sender, RoutedEventArgs e)
    {
        if (MenuTarget(sender) is not { IsVideo: true } item) return;
        var path = item.Locations.FirstOrDefault(System.IO.File.Exists);
        if (path == null) { Play(item, countUp: false); return; } // 見つからないことを知らせる
        OpenInPlayer(item, path, fromStart: true);
    }

    /// <summary>
    /// 右クリック →「再生済み」：チェックの付け外しで再生済みの印をオン・オフ。
    /// オンにしたら途中の位置は消す（見終わった扱い）。オフにしても途中の位置は残す。
    /// </summary>
    void WatchedMenu_Click(object sender, RoutedEventArgs e)
    {
        var items = MenuTargets(sender).Where(i => i.IsVideo).ToList();
        if (items.Count == 0 || _tab == null) return;
        bool on = !items.All(i => i.IsWatched);
        foreach (var item in items)
        {
            var entry = EntryFor(item);
            entry.Watched = on;
            if (on) { entry.ResumeSeconds = 0; entry.LengthSeconds = 0; }
            if (entry.IsEmpty) _library.Items.Remove(item.Key);
            SyncLibrary(item.Key);
        }
        SaveLibrary();
        if (InProgressFilter(_tab)) ApplyFilter();
        var what = items.Count == 1 ? Loc.F("「{0}」", items[0].Name) : Loc.F("{0:N0} 本", items.Count);
        SetStatus(_tab, on ? Loc.F("{0}を再生済みにしました", what) : Loc.F("{0}の再生済みの印を外しました", what));
    }

    /// <summary>右クリック →「再生位置の記録を消す」：途中の位置を消す（再生済みの印はそのまま）。</summary>
    void ClearPositionMenu_Click(object sender, RoutedEventArgs e)
    {
        var items = MenuTargets(sender).Where(i => i.IsVideo && i.IsInProgress).ToList();
        if (items.Count == 0 || _tab == null) return;
        foreach (var item in items)
        {
            var entry = EntryFor(item);
            entry.ResumeSeconds = 0;
            entry.LengthSeconds = 0;
            if (entry.IsEmpty) _library.Items.Remove(item.Key);
            SyncLibrary(item.Key);
        }
        SaveLibrary();
        if (InProgressFilter(_tab)) ApplyFilter();
        SetStatus(_tab, Loc.F("{0}の再生位置の記録を消しました（次は最初から再生します）", items.Count == 1 ? Loc.F("「{0}」", items[0].Name) : Loc.F("{0:N0} 本", items.Count)));
    }

    // ---- このファイルのフォルダを表示 ----

    void ShowInFolderView_Click(object sender, RoutedEventArgs e)
    {
        if (MenuTarget(sender) is { } item) ShowInFolderView(item);
    }

    /// <summary>
    /// そのファイルがあるフォルダを、アプリの中のフォルダ表示で開いて選択する。
    /// 「再生途中だけ」などの絞り込みや検索は解く（同じフォルダのほかのファイル＝次の話などが見えるように）。
    /// </summary>
    void ShowInFolderView(VideoItem item)
    {
        if (_tab is not { } tab) return;
        var cleared = new List<string>();
        if (tab.Settings.InProgressOnly) { tab.Settings.InProgressOnly = false; cleared.Add(Loc.T("再生途中だけ")); }
        if (tab.Settings.FavoritesOnly) { tab.Settings.FavoritesOnly = false; cleared.Add(Loc.T("お気に入りだけ")); }
        if (tab.Settings.DeleteOnly) { tab.Settings.DeleteOnly = false; cleared.Add(Loc.T("削除候補だけ")); }
        if (tab.Settings.DuplicatesOnly) { tab.Settings.DuplicatesOnly = false; cleared.Add(Loc.T("重複だけ")); }
        if (tab.SearchText.Trim().Length > 0) cleared.Add(Loc.T("検索"));
        tab.SearchText = "";
        SearchBox.Text = "";
        UpdateFavFilterButton();
        tab.Terms = [];
        tab.View?.Refresh();

        // フォルダ表示へ（タグ表示・サムネイル一覧などから）
        if (Mode != "Folder" || IsTagView)
        {
            tab.Settings.FolderPath = null;
            ViewFolderButton.IsChecked = true; // 表示を作り直して保存する
        }
        EnsureTree(tab);
        var dir = System.IO.Path.GetDirectoryName(item.Path) ?? "";
        var node = tab.NodesByPath.TryGetValue(PathKey(dir), out var n) ? n : tab.Tree!;
        NavigateTo(node);
        ActiveList.SelectedItem = item;
        ActiveList.ScrollIntoView(item);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            (ActiveList.ItemContainerGenerator.ContainerFromItem(item) as System.Windows.Controls.ListBoxItem)?.Focus());
        SetStatus(tab, Loc.F("「{0}」フォルダを表示しています", node.Name)
            + (cleared.Count > 0 ? Loc.F("（{0}の絞り込みを解除しました）", string.Join(Loc.T("・"), cleared)) : ""));
    }
}
