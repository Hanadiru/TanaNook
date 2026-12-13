using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace VideoShelf;

/// <summary>何を移動するか。</summary>
public enum MoveKind { Favorites, TopPlayed, Selection, DeleteCandidates, Group }

/// <summary>
/// 動画を指定フォルダへ移動する前の確認画面。移動先と（再生回数上位なら）何位までを決め、
/// 移動する動画を一覧で確認してから実行する。
/// </summary>
public partial class MoveWindow : Window
{
    // 選択中のタブの種類に合わせた言い方（動画／画像／曲、本／枚／曲、再生／表示）
    static string N => MediaKinds.N;
    static string U => MediaKinds.U;
    static string C => MediaKinds.CountLabel(MediaKinds.Current);
    static string V => MediaKinds.Verb(MediaKinds.Current);

    /// <param name="sources">移動するファイル（重複のコピーもまとめて動かすときは複数）。</param>
    public sealed class Row(int rank, VideoItem item, IReadOnlyList<string> sources, bool found, bool alreadyThere, MoveKind kind, string? sub = null)
    {
        public VideoItem Item { get; } = item;
        /// <summary>移動先の中に作るフォルダ（グループ名）。null なら移動先の直下。</summary>
        public string? Sub { get; } = sub;
        public IReadOnlyList<string> Sources { get; } = sources;
        public bool Found { get; } = found;
        public bool AlreadyThere { get; } = alreadyThere;
        public string RankText { get; } = kind == MoveKind.TopPlayed ? $"{rank}" : "";
        public string StateText => (Sub != null ? $"→ {Sub}\\  " : "") + (!Found ? Loc.T("⚠ 見つかりません（接続を確認）")
            : AlreadyThere ? Loc.F("移動先に同じ{0}があります（そのまま）", N)
            : Sources.Count > 1 ? Loc.F("{0} ほか {1} か所", System.IO.Path.GetDirectoryName(Sources[0]), Sources.Count - 1)
            : System.IO.Path.GetDirectoryName(Sources[0]) ?? "");
        public bool WillMove => Sources.Count > 0;
    }

    /// <summary>移動先フォルダ（直下）にすでにある、移動する動画と同じサイズのファイルの内容キー。</summary>
    sealed class DestInfo
    {
        public HashSet<string> Keys { get; } = new();
    }

    readonly MoveKind _kind;
    readonly IReadOnlyList<VideoItem> _candidates;
    List<Row> _rows = new();
    readonly Dictionary<VideoItem, List<string>> _existing = new();     // 今開ける場所（参照先が先頭）
    readonly Dictionary<string, DestInfo?> _destCache = new(StringComparer.OrdinalIgnoreCase);
    readonly DispatcherTimer _destTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    bool _ready;

    /// <summary>移動する動画（実行時に使う元のパス付き）。</summary>
    public IReadOnlyList<Row> RowsToMove => _rows.Where(r => r.WillMove).ToList();
    public string Destination => NormalizeDest(DestBox.Text) ?? "";
    public int TopCount => int.TryParse(TopBox.Text, out var n) ? Math.Clamp(n, 1, 99999) : 10;

    /// <param name="candidates">対象の動画。TopPlayed なら再生回数の多い順に並べたもの。</param>
    /// <summary>グループの移動：中身 → グループ名（フォルダ名に使える形）。2つ以上のグループに入っているものは最初のグループ。</summary>
    readonly Dictionary<VideoItem, string>? _groupOf;
    readonly int _overlap;

    /// <summary>グループ名のフォルダを作って入れるか。</summary>
    public bool GroupFolders => _groupOf != null && GroupFoldersBox.IsChecked == true;

    /// <param name="groups">タグ表示のグループ（仮のフォルダ）を移動するとき、そのグループ。candidates はその中身。</param>
    public MoveWindow(MoveKind kind, IReadOnlyList<VideoItem> candidates, string destination, int topCount,
                      IReadOnlyList<FolderNode>? groups = null, bool groupFolders = true)
    {
        InitializeComponent();
        if (groups is { Count: > 0 })
        {
            _groupOf = new Dictionary<VideoItem, string>();
            foreach (var g in groups)
            {
                var name = FolderName(g.Name);
                foreach (var v in g.AllVideos())
                    if (!_groupOf.TryAdd(v, name)) _overlap++;
            }
            var names = groups.Select(g => g.Name).ToList();
            GroupFoldersBox.Content = names.Count == 1
                ? Loc.F("移動先に「{0}」フォルダを作って入れる", FolderName(names[0]))
                : Loc.F("移動先にグループごとのフォルダ（{0}{1}）を作って入れる", string.Join(Loc.T("・"), names.Take(3).Select(FolderName)), (names.Count > 3 ? Loc.T(" など") : ""));
            GroupFoldersBox.IsChecked = groupFolders;
            GroupFoldersBox.Visibility = Visibility.Visible;
        }
        TopLabel.Text = Loc.F("{0}の上位", C);
        CountColumn.Header = V;
        AllCopiesBox.Content = Loc.F("同じ{0}が複数の場所にあるときは、コピーも全部移動する", N);
        _kind = kind;
        _candidates = candidates;

        (HeaderIcon.Text, HeaderText.Text, DescriptionText.Text) = kind switch
        {
            MoveKind.Favorites => ("", Loc.T("お気に入りを移動"),
                Loc.F("このタブのお気に入りの{0}を、指定したフォルダへ移動します。", N)),
            MoveKind.TopPlayed => ("", Loc.F("{0}の上位を移動", C),
                Loc.F("このタブで{0}の多い{1}を、指定した順位まで移動します（回数が同じときは最近{2}した方が上）。", C, N, V)),
            MoveKind.DeleteCandidates => ("", Loc.T("削除候補を移動"),
                Loc.F("このタブで削除候補にした{0}を、指定したフォルダへ移動します（中身を確かめてから、移動先でまとめて削除できます）。\n削除候補の印は移動後も残ります。", N)),
            MoveKind.Group => ("", groups!.Count == 1 ? Loc.F("「{0}」を移動", groups[0].Name) : Loc.F("{0} グループを移動", groups.Count),
                groups.Count == 1
                    ? Loc.F("タグ表示のグループ「{0}」の{1}を、指定したフォルダへ移動します。", groups[0].Name, N)
                    : Loc.F("タグ表示の {0} グループ（{1}{2}）の{3}を、指定したフォルダへ移動します。", groups.Count, string.Join(Loc.T("・"), groups.Take(5).Select(g => g.Name)), (groups.Count > 5 ? Loc.T(" など") : ""), N)),
            _ => ("", Loc.F("選択した{0}を移動", N),
                Loc.F("選択した{0}を、指定したフォルダへ移動します。", N)),
        };
        DescriptionText.Text += Loc.F("\n{0}・お気に入り・自分用のタグ・サムネイルは移動後もそのまま引き継がれます。", C);
        TopPanel.Visibility = kind == MoveKind.TopPlayed ? Visibility.Visible : Visibility.Collapsed;
        RankColumn.Width = kind == MoveKind.TopPlayed ? 52 : 0;
        TopBox.Text = Math.Max(1, topCount).ToString();
        DestBox.Text = destination;
        // 重複のコピーもまとめて動かす：削除候補（まとめて消す用）は既定でオン
        AllCopiesBox.IsChecked = kind == MoveKind.DeleteCandidates;
        AllCopiesBox.Visibility = candidates.Any(c => c.Locations.Count > 1) ? Visibility.Visible : Visibility.Collapsed;
        _destTimer.Tick += async (_, _) => { _destTimer.Stop(); await LoadDestAsync(); };

        _ready = true;
        Refresh();
        Loaded += (_, _) =>
        {
            if (kind == MoveKind.TopPlayed) { TopBox.Focus(); TopBox.SelectAll(); }
            else DestBox.Focus();
        };
    }

    /// <summary>グループ名をフォルダ名に使える形に（使えない文字は全角などに置き換え）。</summary>
    public static string FolderName(string name)
    {
        var s = name.Replace('\\', '＼').Replace('/', '／').Replace(':', '：').Replace('*', '＊').Replace('?', '？')
                    .Replace('"', '”').Replace('<', '＜').Replace('>', '＞').Replace('|', '｜');
        s = new string(s.Where(c => c >= ' ').ToArray()).Trim().TrimEnd('.', ' ');
        if (s.Length > 80) s = s[..80].TrimEnd('.', ' ');
        if (s.Length == 0 || s is "." or "..") s = Loc.T("グループ");
        // 予約されている名前（CON・NUL など）は後ろに _ を付ける
        var stem = s.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])))
            s += "_";
        return s;
    }

    /// <summary>その項目の移動先のフォルダ（グループごとのフォルダを作るなら その中）。</summary>
    string? TargetDir(string? dest, VideoItem item, out string? sub)
    {
        sub = GroupFolders && _groupOf!.TryGetValue(item, out var g) ? g : null;
        return dest == null ? null : sub == null ? dest : Path.Combine(dest, sub);
    }

    static string? NormalizeDest(string text)
    {
        var p = text.Trim().Trim('"');
        if (p.Length == 0) return null;
        try { p = Path.GetFullPath(p); } catch { return null; }
        return p.Length > 3 ? p.TrimEnd('\\') : p;
    }

    void Refresh()
    {
        if (!_ready) return;
        var dest = NormalizeDest(DestBox.Text);
        // 移動先にすでにある動画を調べる（入力が落ち着いてからバックグラウンドで。グループごとのフォルダならそれぞれ）
        if (NeededFolders(dest).Any(f => !_destCache.ContainsKey(f))) { _destTimer.Stop(); _destTimer.Start(); }
        bool allCopies = AllCopiesBox.IsChecked == true;

        var list = _kind == MoveKind.TopPlayed ? _candidates.Take(TopCount) : _candidates;
        _rows = list.Select((item, i) =>
        {
            // 今開ける場所（参照先が先頭。NAS で何度も確認しないよう覚えておく）
            if (!_existing.TryGetValue(item, out var existing))
                _existing[item] = existing = item.Locations.Where(File.Exists).ToList();
            var target = TargetDir(dest, item, out var sub);
            if (existing.Count == 0) return new Row(i + 1, item, [], false, false, _kind, sub);
            _destCache.TryGetValue(target ?? "", out var destInfo);

            bool InDest(string p) => target != null &&
                string.Equals(Path.GetDirectoryName(p)?.TrimEnd('\\'), target.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            // 移動先に同じ動画（同じ内容キー）がある：登録フォルダの中のコピー、または移動先に置いてあるファイル
            bool sameInDest = existing.Any(InDest) || destInfo?.Keys.Contains(item.Key) == true;

            List<string> sources = allCopies
                ? existing.Where(p => !InDest(p)).ToList()                 // コピーを全部（移動先にあるものは除く）
                : sameInDest ? [] : [existing[0]];                        // 1つだけ。移動先にあれば動かさない
            return new Row(i + 1, item, sources, true, sources.Count == 0, _kind, sub);
        }).ToList();
        ItemList.ItemsSource = _rows;

        if (_kind == MoveKind.TopPlayed)
            TopNote.Text = Loc.F("{0}したことのある{1}は {2:N0} {3}", V, N, _candidates.Count, U);

        ListPlaceholder.Text = _kind switch
        {
            MoveKind.Favorites => Loc.F("このタブにはお気に入りの{0}がありません。\n{1}の ☆ を押すとお気に入りになります。", N, N),
            MoveKind.TopPlayed => Loc.F("このタブにはまだ{0}した{1}がありません。", V, N),
            MoveKind.DeleteCandidates => Loc.F("このタブには削除候補の{0}がありません。\n{1}を右クリック →「削除候補にする」（または Delete キー）で印を付けられます。", N, N),
            MoveKind.Group => Loc.F("このグループには{0}がありません。", N),
            _ => Loc.F("{0}が選択されていません。", N),
        };
        ListPlaceholder.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var moving = _rows.Where(r => r.WillMove).ToList();
        int files = moving.Sum(r => r.Sources.Count);
        long bytes = moving.Sum(r => r.Item.Size * r.Sources.Count);
        int missing = _rows.Count(r => !r.Found);
        int there = _rows.Count(r => r.AlreadyThere);
        var summary = moving.Count == 0 ? Loc.F("移動する{0}はありません。", N)
            : files > moving.Count ? Loc.F("{0:N0} {1}（重複のコピーを含めて {2:N0} ファイル・合計 {3}）を移動します。", moving.Count, U, files, SizeText(bytes))
            : Loc.F("{0:N0} {1}（合計 {2}）を移動します。", moving.Count, U, SizeText(bytes));
        if (there > 0) summary += Loc.F(" 移動先に同じ{0}がある {1:N0} {2}はそのままです。", N, there, U);
        if (missing > 0) summary += Loc.F(" 見つからない {0:N0} {1}は移動できません。", missing, U);
        if (_overlap > 0) summary += Loc.F(" 2つ以上のグループに入っている {0:N0} {1}は、最初のグループ{2}へ1つだけ移動します。", _overlap, U, (GroupFolders ? Loc.T("のフォルダ") : ""));
        summary += Loc.T("\n同じ名前のファイルがあるときは「名前 (2).mp4」のように名前を変えます。同じ名前の字幕ファイル（.srt など）も一緒に移動します。");
        if (AllCopiesBox.Visibility == Visibility.Visible)
            summary += allCopies
                ? Loc.F("\n同じ{0}が複数の場所にあるものは、全部のコピーを移動します（移動先に同じ{1}が複数並ぶことがあります）。", N, N)
                : Loc.F("\n同じ{0}が複数の場所にあるものは、参照先のファイルを1つだけ移動します（ほかのコピーは元の場所に残ります）。", N);
        SummaryText.Text = summary;

        OkText.Text = moving.Count > 0 ? Loc.F("{0:N0} {1}を移動", moving.Count, U) : Loc.T("移動");
        OkButton.IsEnabled = moving.Count > 0 && dest != null;
        DestPlaceholder.Visibility = DestBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static string SizeText(long size)
    {
        double s = size;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int i = 0;
        while (s >= 1024 && i < units.Length - 1) { s /= 1024; i++; }
        return i == 0 ? $"{s:0} {units[i]}" : $"{s:0.0} {units[i]}";
    }

    void DestBox_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

    void AllCopies_Changed(object sender, RoutedEventArgs e) => Refresh();

    /// <summary>
    /// 移動先フォルダ（直下）のファイルを調べ、移動する動画と同じサイズのものだけ内容キーを計算する
    /// （登録フォルダの外に置いてある同じ動画も「移動先にある」と分かるように）。
    /// </summary>
    async Task LoadDestAsync()
    {
        var dest = NormalizeDest(DestBox.Text);
        var folders = NeededFolders(dest).Where(f => !_destCache.ContainsKey(f)).ToList();
        if (folders.Count == 0) return;
        var sizes = _candidates.Select(c => c.Size).ToHashSet();
        var infos = await Task.Run(() => folders.Select(folder =>
        {
            try
            {
                if (!Directory.Exists(folder)) return (folder, (DestInfo?)null);
                var d = new DestInfo();
                foreach (var f in new DirectoryInfo(folder).EnumerateFiles())
                {
                    if (!sizes.Contains(f.Length)) continue;
                    try { d.Keys.Add(ContentHasher.Compute(f.FullName)); } catch { }
                }
                return (folder, d);
            }
            catch { return (folder, (DestInfo?)null); }
        }).ToList());
        foreach (var (folder, info) in infos) _destCache[folder] = info;
        if (string.Equals(NormalizeDest(DestBox.Text), dest, StringComparison.OrdinalIgnoreCase)) Refresh();
    }

    /// <summary>移動先として調べるフォルダ（グループごとのフォルダを作るなら、その全部）。</summary>
    IEnumerable<string> NeededFolders(string? dest)
    {
        if (dest == null) return [];
        if (!GroupFolders) return [dest];
        return _groupOf!.Values.Distinct(StringComparer.OrdinalIgnoreCase).Select(g => Path.Combine(dest, g));
    }

    void TopBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
        => e.Handled = !e.Text.All(char.IsAsciiDigit);

    void TopBox_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

    void TopBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Up) { StepTop(+1); e.Handled = true; }
        else if (e.Key == Key.Down) { StepTop(-1); e.Handled = true; }
    }

    void TopUp_Click(object sender, RoutedEventArgs e) => StepTop(+1);
    void TopDown_Click(object sender, RoutedEventArgs e) => StepTop(-1);

    void StepTop(int delta) => TopBox.Text = Math.Max(1, TopCount + delta).ToString();

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = Loc.T("移動先のフォルダを選択") };
        if (NormalizeDest(DestBox.Text) is { } cur && Directory.Exists(cur)) dlg.InitialDirectory = cur;
        if (dlg.ShowDialog(this) == true) DestBox.Text = dlg.FolderName;
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        var dest = NormalizeDest(DestBox.Text);
        if (dest == null)
        {
            MessageBox.Show(this, Loc.T("移動先のフォルダのパスが正しくありません。"), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        bool exists;
        try { exists = Directory.Exists(dest); } catch { exists = false; }
        if (!exists)
        {
            if (MessageBox.Show(this, Loc.F("{0}\n\nこのフォルダはありません。作成して移動しますか？", dest), Title,
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            try { Directory.CreateDirectory(dest); }
            catch (Exception ex)
            {
                MessageBox.Show(this, Loc.T("フォルダを作成できませんでした: ") + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        DestBox.Text = dest;
        DialogResult = true;
    }
}

/// <summary>ファイルの移動（バックグラウンドで実行）。</summary>
public static class FileMover
{
    static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup", ".smi" };

    public sealed record Result(int Moved, List<string> Failed);

    /// <summary>
    /// source を destDir へ移動する（Sub があれば destDir の中のそのフォルダへ。無ければ作る）。同名があれば「名前 (2)」にする。
    /// 同じフォルダにある同名の字幕ファイルも一緒に移動する。
    /// </summary>
    public static Result Move(IReadOnlyList<(string Source, string Name, string? Sub)> files, string destDir,
                              IProgress<(int Done, int Total, string Name)> progress, CancellationToken ct)
    {
        int moved = 0;
        var failed = new List<string>();
        for (int i = 0; i < files.Count; i++)
        {
            if (ct.IsCancellationRequested) { failed.Add(Loc.F("{0}: 中止しました", files[i].Name)); continue; }
            var (source, name, sub) = files[i];
            progress.Report((i, files.Count, name));
            try
            {
                var dir = sub == null ? destDir : Path.Combine(destDir, sub);
                Directory.CreateDirectory(dir);
                var target = UniquePath(dir, Path.GetFileName(source));
                File.Move(source, target); // 別ドライブ・NAS ならコピーして元を削除
                moved++;
                MoveSidecars(source, target);
            }
            catch (Exception ex)
            {
                failed.Add($"{name}: {ex.Message}");
            }
        }
        progress.Report((files.Count, files.Count, ""));
        return new Result(moved, failed);
    }

    static string UniquePath(string dir, string fileName)
    {
        var path = Path.Combine(dir, fileName);
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int n = 2; ; n++)
        {
            path = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
        }
    }

    static void MoveSidecars(string source, string target)
    {
        try
        {
            var dir = Path.GetDirectoryName(source)!;
            var stem = Path.GetFileNameWithoutExtension(source);
            var newStem = Path.GetFileNameWithoutExtension(target);
            var destDir = Path.GetDirectoryName(target)!;
            foreach (var f in Directory.EnumerateFiles(dir, stem + ".*"))
            {
                if (!SubtitleExtensions.Contains(Path.GetExtension(f))) continue;
                var rest = Path.GetFileName(f)[stem.Length..]; // ".srt" や ".en.srt"
                var dest = Path.Combine(destDir, newStem + rest);
                if (!File.Exists(dest)) try { File.Move(f, dest); } catch { }
            }
        }
        catch { }
    }
}
