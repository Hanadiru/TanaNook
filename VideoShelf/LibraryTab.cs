using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;

namespace VideoShelf;

/// <summary>
/// タブ1つ分の状態。参照フォルダ・並び順は <see cref="Settings"/> に保存され、
/// 一覧キャッシュは index-{Id}.json にタブごとに保存される。
/// 再生回数とサムネイルは内容キー単位なので、全タブで共通。
/// </summary>
public sealed class LibraryTab : INotifyPropertyChanged
{
    public LibraryTab(TabSettings settings, CancellationToken appClosing)
    {
        Settings = settings;
        Cts = CancellationTokenSource.CreateLinkedTokenSource(appClosing);
        if (!settings.CustomName || string.IsNullOrWhiteSpace(settings.Name))
            settings.Name = DefaultName(settings.Roots);
        // 前回終了時の画面（検索語・選んでいた項目・スクロール位置）
        SearchText = settings.SearchText ?? "";
        Terms = SearchText.Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries);
        SelectedKey = settings.SelectedKey;
        ScrollOffset = Math.Max(0, settings.ScrollOffset);
        PendingRestore = SelectedKey != null || ScrollOffset > 0;
    }

    /// <summary>前回終了時の選択・スクロール位置を、一覧が出来たときに戻す（まだ戻していない）。</summary>
    public bool PendingRestore { get; set; }

    /// <summary>終了時：今の画面の状態を設定へ書き出す。</summary>
    public void SaveViewState()
    {
        Settings.SearchText = string.IsNullOrEmpty(SearchText) ? null : SearchText;
        Settings.SelectedKey = SelectedKey;
        Settings.ScrollOffset = Math.Round(Math.Max(0, ScrollOffset), 1);
    }

    public TabSettings Settings { get; }
    /// <summary>タブを閉じたらスキャンを止める。</summary>
    public CancellationTokenSource Cts { get; }
    public string IndexFileName => $"index-{(DataStore.IsSafeId(Settings.Id) ? Settings.Id : DataStore.HashName(Settings.Id))}.json";

    // ---- タブの見出し ----
    public string Name => Settings.Name;
    public string Icon => Scanning ? ""                           // 更新中
        : MediaKinds.Glyph(Settings.Media);                            // 動画・画像・音楽
    public string Media => MediaKinds.Normalize(Settings.Media);
    public string ToolTipText => Loc.F("{0}のタブ\n", MediaKinds.Label(Settings.Media)) + (Settings.Roots.Count == 0
        ? Loc.T("フォルダ未登録")
        : string.Join("\n", Settings.Roots));

    bool _canClose;
    public bool CanClose { get => _canClose; set { if (_canClose != value) { _canClose = value; OnChanged(); } } }

    bool _isRenaming;
    public bool IsRenaming { get => _isRenaming; set { if (_isRenaming != value) { _isRenaming = value; OnChanged(); } } }

    string _editName = "";
    public string EditName { get => _editName; set { _editName = value; OnChanged(); } }

    bool _scanning;
    public bool Scanning
    {
        get => _scanning;
        set { if (_scanning != value) { _scanning = value; OnChanged(); OnChanged(nameof(Icon)); } }
    }

    // ---- 一覧の状態 ----
    public bool RescanPending { get; set; }
    public bool IndexLoaded { get; set; }
    public bool Closed { get; set; }
    public IndexFile Index { get; set; } = new();
    public List<VideoItem> Items { get; set; } = new();
    public Dictionary<string, VideoItem> ItemsByKey { get; set; } = new();
    public ListCollectionView? View { get; set; }

    // ---- フォルダ表示 ----
    /// <summary>最上位（フォルダが1つならそのフォルダ、複数なら全フォルダをまとめた仮のノード）。null は未作成。</summary>
    public FolderNode? Tree { get; set; }
    /// <summary>Tree を作ったときのまとめ方（"Folder" かタグの種類）と、曲の情報の番号（変わったら作り直す）。</summary>
    public string TreeGroup { get; set; } = "Folder";
    public int TreeGeneration { get; set; }
    /// <summary>似ている写真の木を作ったときの指紋の番号・判定の段階。</summary>
    public int TreeSimilarGeneration { get; set; } = -1;
    public int TreeSimilarLevel { get; set; } = -1;
    /// <summary>木を作ったときの自分用タグの世代（タグが変わったら作り直す）。</summary>
    public int TreeTagGeneration { get; set; } = -1;
    public Dictionary<string, FolderNode> NodesByPath { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public FolderNode? CurrentFolder { get; set; }
    /// <summary>今表示しているフォルダの中身（サブフォルダ → 動画）。</summary>
    public List<object> FolderItems { get; set; } = new();

    // ---- タブを切り替えても戻せるように覚えておくもの ----
    public string Status { get; set; } = "";
    public string SearchText { get; set; } = "";
    public string[] Terms { get; set; } = [];
    public string? SelectedKey { get; set; }
    /// <summary>同じ名前の RAW と JPEG を1つにまとめている組の数（画像タブ）。</summary>
    public int PairCount { get; set; }
    public double ScrollOffset { get; set; }

    /// <summary>名前・フォルダが変わったら見出しを更新する。</summary>
    public void RefreshHeader()
    {
        OnChanged(nameof(Name));
        OnChanged(nameof(Icon));
        OnChanged(nameof(ToolTipText));
    }

    /// <summary>自動のタブ名：最初のフォルダ名（複数なら「ほかN」）。</summary>
    public static string DefaultName(IReadOnlyList<string> roots)
    {
        if (roots.Count == 0) return Loc.T("新しいタブ");
        var name = System.IO.Path.GetFileName(roots[0].TrimEnd('\\'));
        if (string.IsNullOrEmpty(name)) name = roots[0]; // "D:\" など
        return roots.Count > 1 ? Loc.F("{0} ほか{1}", name, roots.Count - 1) : name;
    }

    /// <summary>読み上げソフト等でタブ名として使われる。</summary>
    public override string ToString() => Name;

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
