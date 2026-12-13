using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace VideoShelf;

public partial class FoldersWindow : Window
{
    /// <summary>一覧の1行（優先順位の番号とアイコン付き）。</summary>
    public sealed record RootRow(string Path, int Order)
    {
        // NAS（UNC パス）はネットワークのアイコン
        public string Icon => Path.StartsWith(@"\\") ? "\uE968" : "\uE8B7";
    }

    /// <summary>除外の一覧の1行。</summary>
    public sealed record ExcludeRow(string Text, string Note)
    {
        public string Icon => ExcludeRules.IsPathRule(Text) ? "\uE8B7" : "\uE8EC"; // パス＝フォルダ、名前＝タグ
    }

    readonly List<string> _roots;
    readonly List<string> _excludes;

    public List<string> Roots => _roots.ToList();
    public List<string> Excludes => _excludes.ToList();

    /// <summary>入力されたタブ名。空なら自動（最初のフォルダ名）。</summary>
    public string TabName => TabNameBox.Text.Trim();

    /// <summary>このタブで扱うメディア（"Video" / "Image" / "Music"）。</summary>
    public string Media { get; private set; }

    public FoldersWindow(IEnumerable<string> roots, IEnumerable<string> excludes, string tabName, string media)
    {
        InitializeComponent();
        _roots = roots.ToList();
        _excludes = excludes.ToList();
        TabNameBox.Text = tabName;
        Media = MediaKinds.Normalize(media);
        (Media switch { MediaKinds.Image => MediaImageButton, MediaKinds.Music => MediaMusicButton, _ => MediaVideoButton }).IsChecked = true;
        UpdateMediaNote();
        Refresh();
        Loaded += (_, _) => PathBox.Focus();
    }

    void Refresh(int select = -1)
    {
        RootList.ItemsSource = _roots.Select((p, i) => new RootRow(p, i + 1)).ToList();
        if (select >= 0 && select < _roots.Count) RootList.SelectedIndex = select;
        ListPlaceholder.Visibility = _roots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateTabNamePlaceholder();
        RefreshExcludes();
    }

    // ================= 除外するフォルダ =================

    void RefreshExcludes(int select = -1)
    {
        ExcludeList.ItemsSource = _excludes.Select(x => new ExcludeRow(x, ExcludeNote(x))).ToList();
        if (select >= 0 && select < _excludes.Count) ExcludeList.SelectedIndex = select;
        ExcludePlaceholderList.Visibility = _excludes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>行の右に出す補足（名前の除外か、対象フォルダの外か）。</summary>
    string ExcludeNote(string x)
    {
        if (!ExcludeRules.IsPathRule(x)) return Loc.T("この名前のフォルダはすべて除外");
        return _roots.Count > 0 && !_roots.Any(r => IsInside(x, r)) ? Loc.T("対象フォルダの外です（効果はありません）") : "";
    }

    static bool IsInside(string path, string root)
    {
        var r = root.TrimEnd('\\');
        return path.Equals(r, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase);
    }

    void AddExclude(string input)
    {
        var x = input.Trim().Trim('"');
        if (x.Length == 0) return;
        if (ExcludeRules.IsPathRule(x))
        {
            try { x = Path.GetFullPath(x); }
            catch
            {
                MessageBox.Show(this, Loc.T("フォルダのパスとして正しくありません。"), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (x.Length > 3) x = x.TrimEnd('\\');
            if (_roots.Any(r => string.Equals(r.TrimEnd('\\'), x.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                && MessageBox.Show(this, Loc.F("{0}\n\nこれは対象フォルダそのものです。除外すると、このフォルダのファイルはすべて一覧に出なくなります。除外しますか？", x),
                    Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
        }
        else
        {
            x = x.TrimEnd('\\', '/');
            if (x.Length == 0 || x.IndexOfAny(Path.GetInvalidFileNameChars().Where(c => c is not '*' and not '?').ToArray()) >= 0)
            {
                MessageBox.Show(this, Loc.T("フォルダ名に使えない文字が入っています。"), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        int existing = _excludes.FindIndex(e => string.Equals(e, x, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0) { RefreshExcludes(existing); return; }
        _excludes.Add(x);
        RefreshExcludes(_excludes.Count - 1);
    }

    void AddExclude_Click(object sender, RoutedEventArgs e)
    {
        AddExclude(ExcludeBox.Text);
        ExcludeBox.Clear();
    }

    void ExcludeBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ExcludeBox.Text.Trim().Length == 0) return;
        AddExclude(ExcludeBox.Text);
        ExcludeBox.Clear();
        e.Handled = true; // 入力中の Enter では「保存」を押させない
    }

    void ExcludeBox_TextChanged(object sender, TextChangedEventArgs e)
        => ExcludePlaceholder.Visibility = ExcludeBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    void BrowseExclude_Click(object sender, RoutedEventArgs e)
    {
        // 選んでいる対象フォルダ（なければ最初のフォルダ）から選び始める
        var start = RootList.SelectedItem is RootRow row ? row.Path : _roots.FirstOrDefault();
        var dlg = new OpenFolderDialog { Title = Loc.T("除外するフォルダを選択（複数可）"), Multiselect = true };
        try { if (start != null && Directory.Exists(start)) dlg.InitialDirectory = start; } catch { }
        if (dlg.ShowDialog(this) == true)
            foreach (var f in dlg.FolderNames) AddExclude(f);
    }

    void RemoveExclude_Click(object sender, RoutedEventArgs e)
    {
        int i = ExcludeList.SelectedIndex;
        if (i < 0) return;
        _excludes.RemoveAt(i);
        RefreshExcludes(Math.Min(i, _excludes.Count - 1));
    }

    void TabNameBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateTabNamePlaceholder();

    void Media_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string media }) Media = media;
        UpdateMediaNote();
    }

    /// <summary>選んだ種類で何ができるかの説明。</summary>
    void UpdateMediaNote()
    {
        if (MediaNote == null) return;
        MediaNote.Text = Media switch
        {
            MediaKinds.Image => Loc.T("画像（JPEG・PNG・GIF・WebP・HEIC・RAW など）を一覧にします。ダブルクリックでアプリ内のビューアーで大きく表示し、← → で前後へ、スライドショーもできます。"),
            MediaKinds.Music => Loc.T("音楽（MP3・AAC/M4A・FLAC・WAV・WMA・OGG など）を一覧にします。曲名・アーティスト・アルバム・長さを表示し、ダブルクリックでアプリ内のプレーヤーで続けて再生します。"),
            _ => Loc.T("動画を一覧にします。ダブルクリックで既定のプレーヤーで再生し、サムネイルにカーソルを乗せるとプレビューします。"),
        };
    }

    /// <summary>未入力のときは自動で付く名前を薄く表示する。</summary>
    void UpdateTabNamePlaceholder()
    {
        TabNamePlaceholder.Text = Loc.F("自動（{0}）", LibraryTab.DefaultName(_roots));
        TabNamePlaceholder.Visibility = TabNameBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void AddRoot(string input)
    {
        var p = input.Trim().Trim('"');
        if (p.Length == 0) return;
        try { p = Path.GetFullPath(p); }
        catch
        {
            MessageBox.Show(this, Loc.T("フォルダのパスとして正しくありません。"), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (p.Length > 3) p = p.TrimEnd('\\'); // "D:\" はそのまま

        int existing = _roots.FindIndex(r => string.Equals(r, p, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0) { Refresh(existing); return; }

        bool exists;
        try { exists = Directory.Exists(p); } catch { exists = false; }
        if (!exists && MessageBox.Show(this, Loc.F("{0}\n\n現在アクセスできません（NAS の電源・接続を確認してください）。このまま登録しますか？", p),
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _roots.Add(p);
        Refresh(_roots.Count - 1);
    }

    void AddPath_Click(object sender, RoutedEventArgs e)
    {
        AddRoot(PathBox.Text);
        PathBox.Clear();
    }

    void PathBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || PathBox.Text.Trim().Length == 0) return;
        AddRoot(PathBox.Text);
        PathBox.Clear();
        e.Handled = true; // 入力中の Enter では「保存」を押させない
    }

    void PathBox_TextChanged(object sender, TextChangedEventArgs e)
        => PathPlaceholder.Visibility = PathBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = Loc.F("{0}のフォルダを選択（複数可）", MediaKinds.Label(Media)), Multiselect = true };
        if (dlg.ShowDialog(this) == true)
            foreach (var f in dlg.FolderNames) AddRoot(f);
    }

    void Remove_Click(object sender, RoutedEventArgs e)
    {
        int i = RootList.SelectedIndex;
        if (i < 0) return;
        _roots.RemoveAt(i);
        Refresh(Math.Min(i, _roots.Count - 1));
    }

    void Up_Click(object sender, RoutedEventArgs e) => Move(-1);
    void Down_Click(object sender, RoutedEventArgs e) => Move(+1);

    void Move(int delta)
    {
        int i = RootList.SelectedIndex;
        int j = i + delta;
        if (i < 0 || j < 0 || j >= _roots.Count) return;
        (_roots[i], _roots[j]) = (_roots[j], _roots[i]);
        Refresh(j);
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(PathBox.Text)) AddRoot(PathBox.Text);
        if (!string.IsNullOrWhiteSpace(ExcludeBox.Text)) AddExclude(ExcludeBox.Text);
        DialogResult = true;
    }
}
