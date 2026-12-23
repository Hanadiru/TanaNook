using System.Windows;

namespace VideoShelf;

/// <summary>
/// 動画をアプリ内のプレーヤーで再生し、再生位置を記録する。
/// 途中で閉じた位置は library.json に内容キーごとに保存（移動・名前変更しても消えない。バックアップにも入る）。
/// </summary>
public partial class MainWindow
{
    VideoPlayerWindow? _videoPlayer;

    /// <summary>続けて再生する動画（選んだ順）。1本だけ再生しているときは空。</summary>
    List<VideoItem> _playQueue = [];
    int _playQueueIndex;
    int _playRequest; // 再生を始めるたびに増える番号（古い準備を捨てる）
    /// <summary>続けて再生する動画を、再生回数に数えるか（右クリックからの再生は数えない）。</summary>
    bool _playQueueCountUp = true;

    /// <summary>アプリ内のプレーヤーで開く。fromStart なら記録した位置を使わずに最初から。keepQueue でなければ続けて再生をやめる。</summary>
    void OpenInPlayer(VideoItem item, string path, bool fromStart = false, bool keepQueue = false)
    {
        _hover.Stop();
        if (!keepQueue) _playQueue = [];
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
                _playQueue = [];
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
        bool queued = _playQueue.Count > 1;
        _videoPlayer.Step = queued ? StepQueue : null;
        _videoPlayer.QueueText = queued ? $"{_playQueueIndex + 1}/{_playQueue.Count}" : null;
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

    // ---- 選んだ順に続けて再生 ----

    /// <summary>
    /// 選んだ順に再生する（Enter）。1本ならいつもどおり。アプリ内のプレーヤーなら続けて再生し、
    /// 既定のアプリで開く設定なら再生リスト（.m3u8）にして渡す。
    /// </summary>
    async void PlayInOrder(List<VideoItem> items, bool countUp = true)
    {
        int request = ++_playRequest;
        if (items.Count == 1) { Play(items[0], countUp); return; }
        // たくさん選んだときや NAS で画面が固まらないよう、ファイルがあるかは裏で確かめる
        var found = await Task.Run(() => items
            .Select(i => (Item: i, Path: i.Locations.FirstOrDefault(System.IO.File.Exists)))
            .Where(f => f.Path != null && MediaKinds.IsKnownMediaFile(f.Path)).ToList());
        if (request != _playRequest || _closing.IsCancellationRequested) return; // 待っている間に別の再生を始めた・終了した
        var playable = found.Select(f => f.Item).ToList();
        if (playable.Count == 0) { Play(items[0], countUp); return; } // 見つからないことを知らせる
        int skipped = items.Count - playable.Count;
        if (skipped > 0 && _tab != null)
            SetStatus(_tab, Loc.F("見つからない {0:N0} 本を飛ばして再生します", skipped));
        if (playable.Count == 1) { Play(playable[0], countUp); return; }

        if (_settings.InternalVideoPlayer)
        {
            _playQueue = playable;
            _playQueueIndex = -1;
            _playQueueCountUp = countUp;
            StepQueue(1);
            return;
        }
        OpenPlaylistExternally(found, countUp);
    }

    /// <summary>続けて再生している動画の、次（+1）・前（-1）へ。ファイルが見つからないものは飛ばす。移れたら true。</summary>
    bool StepQueue(int delta)
    {
        var queue = _playQueue;
        for (int i = _playQueueIndex + delta; i >= 0 && i < queue.Count; i += delta)
        {
            var item = queue[i];
            if (item.Locations.FirstOrDefault(System.IO.File.Exists) is not { } path) continue;
            _playQueueIndex = i;
            OpenInPlayer(item, path, keepQueue: true);
            if (_playQueueCountUp) CountUp(item);
            return true;
        }
        return false;
    }

    /// <summary>既定のアプリで開く設定のとき：一時フォルダに再生リストを作って、既定のアプリで開く。</summary>
    void OpenPlaylistExternally(List<(VideoItem Item, string? Path)> items, bool countUp)
    {
        try
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "TanaNook");
            System.IO.Directory.CreateDirectory(dir);
            var file = System.IO.Path.Combine(dir, "playlist.m3u8");
            var lines = new List<string> { "#EXTM3U" };
            foreach (var (item, path) in items)
            {
                lines.Add("#EXTINF:" + (item.Duration.TotalSeconds > 0 ? ((int)item.Duration.TotalSeconds).ToString() : "-1") + "," + item.Name);
                lines.Add(path!);
            }
            System.IO.File.WriteAllLines(file, lines, new System.Text.UTF8Encoding(false));
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Loc.T("再生できませんでした: ") + ex.Message, "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!countUp) return;
        foreach (var (item, _) in items) CountUp(item, save: false);
        SaveLibrary(); // 1本ごとではなく、最後に1回だけ
    }

    // ---- 選んだ順を覚える ----

    /// <summary>選んだ順（Ctrl+クリックで選んだ順）。どの一覧の選択かも覚える。</summary>
    readonly List<VideoItem> _selectionOrder = [];
    readonly HashSet<VideoItem> _selectionOrderSet = []; // _selectionOrder と同じ中身（あるかどうかをすぐ調べる）
    System.Windows.Controls.ListBox? _selectionOrderList;

    void TrackSelectionOrder(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (sender is not System.Windows.Controls.ListBox list || e.OriginalSource != sender) return;
        if (list != _selectionOrderList)
        {
            // 別の一覧に移った：今の選択（表示順）から始める
            _selectionOrderList = list;
            _selectionOrder.Clear();
            var set = list.SelectedItems.OfType<VideoItem>().ToHashSet();
            _selectionOrder.AddRange(list.Items.OfType<VideoItem>().Where(set.Contains));
            _selectionOrderSet.Clear();
            _selectionOrderSet.UnionWith(_selectionOrder);
            return;
        }
        // 数千件をまとめて選ぶ・外すこともあるので、1件ずつ一覧を探さない
        var removed = e.RemovedItems.OfType<VideoItem>().Where(_selectionOrderSet.Remove).ToHashSet();
        if (removed.Count > 0) _selectionOrder.RemoveAll(removed.Contains);
        // 範囲選択・囲んで選択は表示順に足す
        var added = e.AddedItems.OfType<VideoItem>().Where(_selectionOrderSet.Add).ToList();
        if (added.Count > 1)
        {
            var addedSet = added.ToHashSet();
            added = list.Items.OfType<VideoItem>().Where(addedSet.Contains).ToList();
        }
        _selectionOrder.AddRange(added);
    }

    /// <summary>選択中の動画を、選んだ順に。順番がわからないもの（一覧の作り直しなど）は後ろに表示順で。</summary>
    List<VideoItem> SelectedVideosInClickOrder()
    {
        var shown = SelectedVideos();
        if (shown.Count <= 1 || SelectionList != _selectionOrderList) return shown;
        var selected = shown.ToHashSet();
        var ordered = _selectionOrder.Where(selected.Contains).Distinct().ToList();
        var known = ordered.ToHashSet();
        ordered.AddRange(shown.Where(v => !known.Contains(v)));
        return ordered;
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
