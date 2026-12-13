using System.IO;
using System.Windows;

namespace VideoShelf;

/// <summary>
/// タグの編集（右クリック →「タグを編集」・Ctrl+E）。動画・画像・曲のどれでも、選んだものをまとめて編集できる。
/// 自分用のタグは library.json に内容キーごとに保存（移動・名前変更しても外れない）。
/// ファイルのタグはファイルに書き込み、内容が変わる（内容キーが変わる）ので、お気に入りなどの記録を新しいキーへ引き継ぐ。
/// </summary>
public partial class MainWindow
{
    void EditTagsMenu_Click(object sender, RoutedEventArgs e) => EditTags(MenuTargets(sender));

    /// <summary>これまでに使った自分用のタグ（よく使う順）。</summary>
    List<string> AllUserTags()
        => _library.Items.Values.Where(e => e.Tags != null).SelectMany(e => e.Tags!)
                   .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                   .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.CurrentCulture)
                   .Select(g => g.First()).ToList();

    async void EditTags(IReadOnlyList<VideoItem> items)
    {
        if (_tab == null) return;
        if (items.Count == 0)
        {
            MessageBox.Show(this, Loc.T("タグを編集するものを選んでから押してください（Ctrl・Shift で複数選ぶと、まとめて編集できます）。"), "TanaNook",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _hover.Stop();
        var tab = _tab;
        var dlg = new TagEditWindow(items, AllUserTags(), _settings.TagKeepModified, tab.Media) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        _settings.TagKeepModified = dlg.KeepModified;
        SaveSettings();

        string? tagMsg = null;
        if (dlg.AddTags.Count + dlg.RemoveTags.Count > 0)
        {
            ApplyUserTags(items, dlg.AddTags, dlg.RemoveTags);
            var parts = new List<string>();
            if (dlg.AddTags.Count > 0) parts.Add(Loc.F("「{0}」を付けました", string.Join(Loc.T("」「"), dlg.AddTags)));
            if (dlg.RemoveTags.Count > 0) parts.Add(Loc.F("「{0}」を外しました", string.Join(Loc.T("」「"), dlg.RemoveTags)));
            tagMsg = Loc.F("{0}に{1}", items.Count == 1 ? Loc.F("「{0}」", items[0].Name) : $"{items.Count:N0} {MediaKinds.Unit(tab.Media)}", string.Join(Loc.T("・"), parts));
            SetStatus(tab, tagMsg);
        }
        if (dlg.FileValues.Count > 0 || dlg.ArtworkChange != null)
            await WriteFileTagsAsync(tab, items, dlg.FileValues, dlg.ArtworkChange, dlg.KeepModified, tagMsg);
        else if (tagMsg == null)
            SetStatus(tab, Loc.T("タグは変わりませんでした"));
    }

    /// <summary>自分用のタグを付ける・外す（選んだ全部に）。</summary>
    void ApplyUserTags(IReadOnlyList<VideoItem> items, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove)
    {
        foreach (var item in items)
        {
            var entry = EntryFor(item);
            var tags = entry.Tags ?? [];
            tags.RemoveAll(t => remove.Contains(t, StringComparer.OrdinalIgnoreCase));
            foreach (var t in add)
                if (!tags.Contains(t, StringComparer.OrdinalIgnoreCase)) tags.Add(t);
            entry.Tags = tags.Count > 0 ? tags : null;
            if (entry.IsEmpty) _library.Items.Remove(item.Key);
            SyncLibrary(item.Key);
        }
        SaveLibrary();
        _userTagGeneration++;
        RefreshAfterTagChange();
    }

    /// <summary>タグが変わったら、タグ表示と検索の結果を合わせる。</summary>
    void RefreshAfterTagChange()
    {
        if (_tab is not { } tab) return;
        if (tab.Terms.Length > 0) ApplyFilter();
        if (IsTagView && TagGroupOf(tab) == "MyTag" && !Viewer.IsOpen)
        {
            ShowFolder(tab);
            UpdateCount();
        }
    }

    sealed record WriteOutcome(VideoItem Item, string Path, IndexEntry? Entry, string? Error, List<TagField> NotCleared, bool ArtWritten, bool ArtSkipped);

    /// <summary>ファイルのタグを書き込み、記録を新しい内容キーへ引き継いで一覧を作り直す。</summary>
    async Task WriteFileTagsAsync(LibraryTab tab, IReadOnlyList<VideoItem> items, IReadOnlyDictionary<TagField, string> values,
                                  ArtworkEdit? art, bool keepModified, string? tagMsg)
    {
        // 書き込める形式のもの（同じ内容が別の場所にもあれば、そのコピーにも書く。中身を揃えておくため）
        bool Writable(string p) => values.Count > 0 && FileTags.CanWrite(p) || art != null && Artwork.CanWrite(p);
        var targets = items.Where(i => i.Locations.Any(Writable)).ToList();
        int notWritable = items.Count - targets.Count;
        if (targets.Count == 0) return;

        // 開いているものは閉じる（ファイルを使っていると書き込めない）
        if (Viewer.IsOpen) Viewer.Close();
        if (_player.Current is { } playing && targets.Contains(playing)) _player.Stop();
        _hover.Stop();

        int total = targets.Count;
        SetStatus(tab, Loc.F("タグを書き込んでいます… 0 / {0:N0}", total));
        var progress = new Progress<int>(n => SetStatus(tab, Loc.F("タグを書き込んでいます… {0:N0} / {1:N0}", n, total)));
        var outcomes = await Task.Run(() =>
        {
            var list = new List<WriteOutcome>();
            int done = 0;
            foreach (var item in targets)
            {
                foreach (var path in item.Locations.Where(Writable))
                {
                    DateTime? modified = null;
                    if (keepModified) try { modified = File.GetLastWriteTimeUtc(path); } catch { }
                    string? error = null;
                    List<TagField> notCleared = [];
                    bool wrote = false, artWritten = false, artSkipped = false;
                    if (values.Count > 0 && FileTags.CanWrite(path))
                    {
                        error = FileTags.Write(path, values, false, out notCleared);
                        wrote = error == null;
                    }
                    if (error == null && art != null)
                    {
                        if (!Artwork.CanWrite(path)) artSkipped = true;
                        else
                        {
                            error = Artwork.Write(path, art.Jpeg);
                            artWritten = error == null;
                            wrote |= artWritten;
                        }
                    }
                    // 更新日時を戻す（スキャンで変更に気づけるよう 100ns だけずらす）
                    if (wrote && modified is { } m) try { File.SetLastWriteTimeUtc(path, m.AddTicks(1)); } catch { }
                    IndexEntry? entry = null;
                    if (wrote)
                    {
                        try
                        {
                            var fi = new FileInfo(path);
                            entry = new IndexEntry { Path = path, Size = fi.Length, MtimeUtcTicks = fi.LastWriteTimeUtc.Ticks, Key = ContentHasher.Compute(path) };
                        }
                        catch { }
                    }
                    list.Add(new WriteOutcome(item, path, entry, error, notCleared, artWritten, artSkipped));
                }
                ((IProgress<int>)progress).Report(++done);
            }
            return list;
        });

        // ---- 記録（お気に入り・回数・削除候補・自分用のタグ）とサムネイル・似ている写真の指紋を新しいキーへ ----
        var changedPaths = new Dictionary<string, IndexEntry>(StringComparer.OrdinalIgnoreCase);
        var keyMap = new Dictionary<string, string>();
        foreach (var group in outcomes.GroupBy(o => o.Item))
        {
            var item = group.Key;
            var written = group.Where(o => o.Entry != null).ToList();
            foreach (var o in written) changedPaths[o.Path] = o.Entry!;
            var newKeys = written.Select(o => o.Entry!.Key).Where(k => k != item.Key).Distinct().ToList();
            if (newKeys.Count == 0) continue;
            keyMap[item.Key] = newKeys[0];
            bool allChanged = item.Locations.All(l => written.Any(o => string.Equals(o.Path, l, StringComparison.OrdinalIgnoreCase)));
            if (_library.Items.TryGetValue(item.Key, out var old))
            {
                foreach (var k in newKeys) _library.Items.TryAdd(k, old.Copy());
                if (allChanged) _library.Items.Remove(item.Key); // ほかの場所に元の中身が残っていなければ古いキーは不要
            }
            bool artChanged = written.Any(o => o.ArtWritten);
            foreach (var k in newKeys)
            {
                // アートワークを変えたものは新しい画像から作る（消したものは作り直させる）。それ以外は今のサムネイルを使い回す
                if (!artChanged) ThumbnailService.CopyOnDisk(item.Key, k);
                else if (art?.Jpeg != null) ThumbnailService.StoreFromImage(k, art.Jpeg);
                if (item.IsImage) SimilarService.Instance.CopyEntry(item.Key, k);
            }
            if (allChanged) _orphanCandidates.Add(item.Key);
        }
        if (keyMap.Count > 0) SaveLibrary();

        // ---- 一覧キャッシュの場所の情報を新しいキーに（スキャンし直さなくても正しく出るように） ----
        if (changedPaths.Count > 0)
        {
            var selectedKeys = tab == _tab ? SelectedVideos().Select(i => keyMap.GetValueOrDefault(i.Key, i.Key)).ToList() : [];
            foreach (var t in _tabs.Where(t => t.IndexLoaded && !t.Closed))
            {
                bool touched = false;
                foreach (var e in t.Index.Entries)
                {
                    if (!changedPaths.TryGetValue(e.Path, out var ne)) continue;
                    e.Key = ne.Key;
                    e.Size = ne.Size;
                    e.MtimeUtcTicks = ne.MtimeUtcTicks;
                    touched = true;
                }
                if (!touched) continue;
                var snapshot = t.Index;
                var file = t.IndexFileName;
                _ = Task.Run(() =>
                {
                    try { DataStore.Save(file, snapshot, compact: true); } catch { }
                });
                BuildItems(t);
            }
            var known = changedPaths.Values.ToList();
            _ = Task.Run(() => KnownKeys.Add(known));
            _userTagGeneration++; // 木を作り直す（中身の項目が新しくなったので）
            if (tab == _tab) Reselect(tab, selectedKeys);
            _ = DeleteOrphanThumbnailsAsync(quiet: true);
        }

        // ---- 結果 ----
        int ok = outcomes.Where(o => o.Entry != null).Select(o => o.Item).Distinct().Count();
        var failed = outcomes.Where(o => o.Error != null).ToList();
        var notCleared = outcomes.Where(o => o.Error == null && o.NotCleared.Count > 0).ToList();
        var msg = values.Count > 0 ? Loc.F("{0:N0} 件のファイルにタグを書き込みました", ok)
                  : art?.Jpeg != null ? Loc.F("{0:N0} 件のファイルにアートワークを埋め込みました", ok)
                  : Loc.F("{0:N0} 件のファイルからアートワークを消しました", ok);
        if (failed.Count > 0) msg += Loc.F(" ・ 書き込めなかったもの {0:N0} 件", failed.Select(o => o.Item).Distinct().Count());
        if (notWritable > 0) msg += Loc.F(" ・ 書き込めない形式 {0:N0} 件", notWritable);
        int artSkipped = outcomes.Where(o => o.ArtSkipped).Select(o => o.Item).Distinct().Count();
        if (artSkipped > 0) msg += Loc.F(" ・ アートワークを書き込めない形式 {0:N0} 件", artSkipped);
        if (tagMsg != null) msg = tagMsg + Loc.T(" ・ ") + msg;
        SetStatus(tab, msg);

        if (failed.Count > 0 || notCleared.Count > 0)
        {
            var lines = failed.Take(15).Select(o => $"{System.IO.Path.GetFileName(o.Path)}: {o.Error}").ToList();
            if (failed.Count > 15) lines.Add(Loc.F("…ほか {0} 件", failed.Count - 15));
            if (notCleared.Count > 0)
            {
                var fields = notCleared.SelectMany(o => o.NotCleared).Distinct().Select(FileTags.Label);
                var exts = notCleared.Select(o => System.IO.Path.GetExtension(o.Path).TrimStart('.').ToUpperInvariant()).Distinct();
                lines.Add("");
                lines.Add(Loc.F("{0:N0} 件（{1}）は、Windows ではこの形式の「{2}」を消せないため、元の値が残っています。", notCleared.Count, string.Join(Loc.T("・"), exts), string.Join(Loc.T("」「"), fields)));
            }
            MessageBox.Show(this, msg + "\n\n" + string.Join("\n", lines), "TanaNook", MessageBoxButton.OK,
                failed.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
    }

    /// <summary>作り直した一覧で、さっき選んでいたものを選び直す。</summary>
    void Reselect(LibraryTab tab, List<string> keys)
    {
        if (keys.Count == 0 || ActiveList is not { } list) return;
        try
        {
            var items = keys.Select(k => tab.ItemsByKey.GetValueOrDefault(k)).OfType<VideoItem>().Where(list.Items.Contains).ToList();
            if (items.Count == 0) return;
            list.SelectedItems.Clear();
            foreach (var i in items) list.SelectedItems.Add(i);
            list.ScrollIntoView(items[0]);
        }
        catch { }
    }
}
