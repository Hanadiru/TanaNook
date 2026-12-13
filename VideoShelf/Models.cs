using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace VideoShelf;

/// <summary>一覧キャッシュの1エントリ（1ファイル＝1パス）。</summary>
public sealed class IndexEntry
{
    [JsonPropertyName("p")] public string Path { get; set; } = "";
    [JsonPropertyName("s")] public long Size { get; set; }
    [JsonPropertyName("m")] public long MtimeUtcTicks { get; set; }
    /// <summary>内容キー（サイズ＋部分ハッシュ）。同じ内容なら場所が違っても同じ値。</summary>
    [JsonPropertyName("k")] public string Key { get; set; } = "";
}

public sealed class IndexFile
{
    public int Version { get; set; } = 1;
    /// <summary>登録フォルダ順 → パス順に並んでいる（先にあるものが「最初に見つかった場所」）。</summary>
    public List<IndexEntry> Entries { get; set; } = new();
}

/// <summary>内容キーごとの再生情報。パスを持たないのでドライブを移動しても引き継がれる。</summary>
public sealed class LibraryEntry
{
    public int PlayCount { get; set; }
    public DateTime? LastPlayedUtc { get; set; }
    /// <summary>お気に入り（内容キーに紐づくので、移動・リネームしても外れない）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Favorite { get; set; }
    /// <summary>削除候補（後でまとめて確認・移動するための印。ファイルは削除しない）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool DeleteCandidate { get; set; }
    /// <summary>自分用のタグ（アプリの中だけ。ファイルは変えない）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? Tags { get; set; }
    /// <summary>参考用（最後に再生したときのファイル名）。</summary>
    public string? Name { get; set; }
    /// <summary>動画：途中で閉じた位置（秒）。0 なら途中ではない（最後まで見た・まだ見ていない）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double ResumeSeconds { get; set; }
    /// <summary>動画：その位置を記録したときの長さ（秒。進み具合の割合に使う）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double LengthSeconds { get; set; }
    /// <summary>動画：最後まで（ほぼ最後まで）見た。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Watched { get; set; }

    /// <summary>回数も お気に入り も 削除候補 も タグ も 再生位置 も無ければ記録しておく必要はない。</summary>
    [JsonIgnore] public bool IsEmpty => PlayCount == 0 && !Favorite && !DeleteCandidate && Tags is not { Count: > 0 } && ResumeSeconds <= 0 && !Watched;

    /// <summary>内容が変わった（内容キーが変わった）ファイルへ引き継ぐための写し。</summary>
    public LibraryEntry Copy() => new()
    {
        PlayCount = PlayCount, LastPlayedUtc = LastPlayedUtc, Favorite = Favorite,
        DeleteCandidate = DeleteCandidate, Tags = Tags?.ToList(), Name = Name,
        ResumeSeconds = ResumeSeconds, LengthSeconds = LengthSeconds, Watched = Watched,
    };
}

public sealed class LibraryFile
{
    public int Version { get; set; } = 1;
    public Dictionary<string, LibraryEntry> Items { get; set; } = new();
}

/// <summary>タブ1つ分の設定（終了しても保持される）。</summary>
public sealed class TabSettings
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "";
    /// <summary>ユーザーが名前を付けたか（false なら最初のフォルダ名から自動で付ける）。</summary>
    public bool CustomName { get; set; }
    public List<string> Roots { get; set; } = new();
    /// <summary>
    /// 一覧に入れないフォルダ。フルパス（D:\Videos\作業中）ならそのフォルダ以下、
    /// フォルダ名だけ（@eaDir、#recycle、*.tmp など）ならどの階層でもその名前のフォルダを除く。
    /// </summary>
    public List<string> Excludes { get; set; } = new();
    /// <summary>このタブで扱うメディア："Video"（既定）/ "Image" / "Music"。</summary>
    public string Media { get; set; } = MediaKinds.Video;
    public string SortKey { get; set; } = "Name";
    public bool Descending { get; set; }
    /// <summary>"Grid"（サムネイル一覧・既定）/ "Thumbs"（サムネイルのみ）/ "Folder"（フォルダ表示）/ "List"（詳細）。null は旧設定から移行。</summary>
    public string? ViewMode { get; set; }
    /// <summary>お気に入りだけ表示する。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool FavoritesOnly { get; set; }
    /// <summary>削除候補だけ表示する。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool DeleteOnly { get; set; }
    /// <summary>再生途中の動画だけ表示する。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool InProgressOnly { get; set; }
    /// <summary>重複のある（同じ内容のファイルが2か所以上にある）動画だけ表示する。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool DuplicatesOnly { get; set; }
    /// <summary>画像タブで同じ名前の RAW と JPEG があるとき：null（両方表示・既定）/ "Jpeg"（JPEG だけ）/ "Raw"（RAW だけ）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? RawJpeg { get; set; }
    /// <summary>"S" / "M" / "L" / "XL"。</summary>
    public string? ThumbSize { get; set; }
    /// <summary>サムネイルのみ表示で画像の上に出す文字："None"（既定）/ "Name"（ファイル名）/ "Detail"（ファイル名＋日付・サイズ・フォルダ）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ThumbInfo { get; set; }
    /// <summary>フォルダ表示の見せ方："Scrub"（既定）/ "MainSub" / "Film" / "Stack" / "Grid4" / "Shelf"。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FolderStyle { get; set; }
    /// <summary>フォルダ表示で開いているフォルダ（null は最上位）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FolderPath { get; set; }
    /// <summary>音楽タブのフォルダ表示のまとめ方：null（フォルダ・既定）/ "Artist" / "Album" / "Genre" / "Year"（タグで仮のフォルダを作る）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? MusicGroup { get; set; }
    /// <summary>画像タブのタグ表示のまとめ方："Date"（撮影日・既定）/ "Camera" / "Lens"。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ImageGroup { get; set; }
    /// <summary>お気に入りのフォルダ。登録フォルダからの相対パスで覚える（ドライブ文字・NAS のアドレスが変わっても残る）。</summary>
    public List<FolderFavorite> FavoriteFolders { get; set; } = new();
    /// <summary>終了時の画面：検索欄の文字・選んでいた項目（内容キー）・スクロール位置。次の起動で戻す。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SearchText { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SelectedKey { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double ScrollOffset { get; set; }
}

/// <summary>お気に入りのフォルダ：何番目の登録フォルダの、どの相対パスか（"" は登録フォルダそのもの）。</summary>
public sealed class FolderFavorite
{
    public int Root { get; set; }
    public string Rel { get; set; } = "";
}

public sealed class AppSettings
{
    public List<TabSettings> Tabs { get; set; } = new();
    public int ActiveTab { get; set; }

    /// <summary>"System" / "Light" / "Dark"。</summary>
    public string Theme { get; set; } = "System";

    /// <summary>画面の言語。"auto"（Windows の表示言語に合わせる）/ "ja" / "en"。変えたら再起動で反映。</summary>
    public string Language { get; set; } = "auto";
    /// <summary>画面のデザイン："Standard"（標準）／"Glass"（ガラス・Liquid Glass 風）。ライト／ダークとは別に選ぶ。</summary>
    public string DesignStyle { get; set; } = "Standard";
    /// <summary>見えていない動画のサムネイルもバックグラウンドで先に作っておく。</summary>
    public bool PrefetchThumbnails { get; set; } = true;
    /// <summary>「指定フォルダへ移動」で前回使った移動先と、再生回数上位の件数。</summary>
    public string MoveDestination { get; set; } = "";
    /// <summary>タグ表示のグループを移動するとき、移動先にグループ名のフォルダを作って入れる。</summary>
    public bool MoveGroupFolders { get; set; } = true;
    public int MoveTopCount { get; set; } = 10;
    /// <summary>「削除候補を移動」で前回使った移動先。</summary>
    public string DeleteDestination { get; set; } = "";
    /// <summary>上部のコマンドバー（リボン）を折りたたむ。</summary>
    public bool RibbonCollapsed { get; set; }
    /// <summary>フォルダ表示「重ねたカード」の手前のカードの大きさ（タイルに対する割合）。</summary>
    public double StackScale { get; set; } = 0.8;
    /// <summary>終了時に再生回数・お気に入り・削除候補を自動でエクスポートする。</summary>
    public bool AutoExport { get; set; } = true;
    /// <summary>自動エクスポートの保存先（空ならドキュメント\TanaNook バックアップ）。</summary>
    public string AutoExportDir { get; set; } = "";
    /// <summary>ffmpeg.exe の場所（空なら自動で探す）。</summary>
    public string FfmpegPath { get; set; } = "";
    /// <summary>表示用にメモリへ置くサムネイルの上限（MB）。</summary>
    public int ThumbMemoryMB { get; set; } = 256;
    /// <summary>サムネイルにカーソルを乗せている間、プレビューする（音なし）。</summary>
    public bool HoverPreview { get; set; } = true;
    /// <summary>プレビューの速さ（1 = 等速）。</summary>
    public double HoverPreviewSpeed { get; set; } = 1.0;
    /// <summary>プレビューを始める位置（全体に対する割合。0 = 先頭）。</summary>
    public double HoverPreviewStart { get; set; } = 0.1;
    /// <summary>プレビュー用に ffmpeg で作った映像を保存しておく上限（MB）。0 = 保存しない（再生が終わったら消す）。</summary>
    public int PreviewCacheMB { get; set; } = 500;
    /// <summary>プレビューで音を出す（音楽を再生中は出さない）。</summary>
    public bool HoverPreviewSound { get; set; }
    /// <summary>音楽タブ：曲のジャケットにカーソルを乗せている間、試聴する（音量は音楽プレーヤーと同じ）。</summary>
    public bool MusicHoverPreview { get; set; } = true;
    /// <summary>音楽の再生中も、ほかの曲の試聴・音ありのプレビューをする（その間は音楽を一時停止し、終わったら続きから再開）。</summary>
    public bool PreviewPausesMusic { get; set; } = true;
    /// <summary>動画をアプリ内のプレーヤーで再生する（再生位置を記憶する）。false なら既定のアプリで開く。</summary>
    public bool InternalVideoPlayer { get; set; } = true;
    /// <summary>途中まで見た動画は続きから再生する。</summary>
    public bool VideoResume { get; set; } = true;
    /// <summary>アプリ内のプレーヤーの音量・消音。</summary>
    public double VideoVolume { get; set; } = 0.8;
    public bool VideoMuted { get; set; }
    /// <summary>アプリ内のプレーヤーのウィンドウの大きさ（0 なら初回）。</summary>
    public double PlayerWidth { get; set; }
    public double PlayerHeight { get; set; }
    /// <summary>試聴を始める位置（曲全体に対する割合。既定は 3 割＝サビに近いことが多い）。</summary>
    public double MusicPreviewStart { get; set; } = 0.3;
    /// <summary>似ている写真の判定（0 = 厳しめ、1 = ふつう、2 = ゆるめ）。</summary>
    public int SimilarLevel { get; set; } = 1;

    /// <summary>ファイルのタグを書き込むとき、ファイルの更新日時を変えない。</summary>
    public bool TagKeepModified { get; set; } = true;
    /// <summary>サムネイル・行にカーソルを乗せたとき、ファイル情報のポップアップを出す。</summary>
    public bool ItemToolTips { get; set; } = true;
    /// <summary>音楽プレーヤーの音量（0～1）・繰り返し（"Off" / "All" / "One"）・シャッフル。</summary>
    public double MusicVolume { get; set; } = 0.8;
    public string MusicRepeat { get; set; } = "All";
    public bool MusicShuffle { get; set; }
    /// <summary>画像ビューアーのスライドショーの間隔（秒）。</summary>
    /// <summary>スライドショーで1枚をくっきり表示しておく時間（フェードの時間は別）。</summary>
    public double SlideshowSeconds { get; set; } = 4;
    /// <summary>スライドショーの切り替えのフェードにかける時間（0 ならすぐ切り替え）。</summary>
    public double SlideshowFadeSeconds { get; set; } = 2;
    /// <summary>画像ビューアーの情報パネル（撮影情報）を出しておくか。</summary>
    public bool ViewerInfo { get; set; }
    /// <summary>GPU で描画する（既定はオフ＝ソフトウェア描画。次の起動から反映）。</summary>
    public bool GpuRendering { get; set; }
    /// <summary>画像のサイズ変更で前回選んだもの。</summary>
    public string ResizeMode { get; set; } = "LongEdge";
    public int ResizeLongEdge { get; set; } = 1920;
    public int ResizePercent { get; set; } = 50;
    public bool ResizeNoUpscale { get; set; } = true;
    public bool ResizeToJpeg { get; set; }
    public int ResizeQuality { get; set; } = 90;
    /// <summary>"Subfolder" / "Folder" / "Overwrite"。</summary>
    public string ResizeSave { get; set; } = "Subfolder";
    public string ResizeFolder { get; set; } = "";
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    /// <summary>ウィンドウの位置（最大化していたときは元の大きさに戻したときの位置）と、最大化していたか。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? WindowLeft { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? WindowTop { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool WindowMaximized { get; set; }

    // ---- 旧バージョンの設定。読み込み時にタブへ移行する ----
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? Roots { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SortKey { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Descending { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ViewMode { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ThumbSize { get; set; }
}

/// <summary>
/// フォルダ表示の1フォルダ。動画の参照先パスから組み立てる（動画を含まないフォルダは出さない）。
/// </summary>
public sealed class FolderNode : INotifyPropertyChanged
{
    public FolderNode(string path, string name, FolderNode? parent)
    {
        Path = path;
        Name = name;
        Parent = parent;
    }

    /// <summary>実際のフォルダのパス（タグでまとめた仮のフォルダは ""）。</summary>
    public string Path { get; }
    public string Name { get; internal set; }
    public FolderNode? Parent { get; }

    string? _navKey;
    /// <summary>開いている場所として覚えるキー（ふつうはパス。仮のフォルダは "#tag\..."）。</summary>
    public string NavKey { get => _navKey ?? Path; init => _navKey = value; }
    /// <summary>タグでまとめた仮のフォルダ（エクスプローラーで開く・除外などはできない）。</summary>
    public bool IsVirtual { get; init; }
    /// <summary>「不明」のまとまり（並べるときは最後に）。</summary>
    public bool SortLast { get; init; }
    /// <summary>中のまとまりを数えるときの呼び名（「フォルダ 3」「アルバム 3」など）。</summary>
    public string ChildNoun { get; init; } = Loc.T("フォルダ");
    /// <summary>タイルのツールチップ（実際のフォルダはパス、仮のフォルダは出さない）。</summary>
    public string? ToolTipText => Path.Length > 0 ? Path : (IsVirtual ? Hint : null);
    /// <summary>仮のフォルダのポップアップに出す説明（代用した日付のことなど）。</summary>
    public string? Hint { get; init; }
    /// <summary>仮のフォルダのバッジのアイコン（曲は音符、画像は写真）。</summary>
    public string VirtualGlyph { get; init; } = "\uEC4F";
    /// <summary>並べる順の値（日付のまとまりは名前ではなく日付で並べる。0 は名前で）。</summary>
    public long SortValue { get; init; }
    /// <summary>本数のバッジのアイコン（フォルダ／タグでまとめた曲は音符）。</summary>
    public string BadgeGlyph => IsVirtual ? VirtualGlyph : "\uE8B7";
    /// <summary>サブフォルダ（追加順）。</summary>
    public List<FolderNode> Children { get; } = new();
    public Dictionary<string, FolderNode> ChildrenByName { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>このフォルダ直下の動画。</summary>
    public List<VideoItem> Videos { get; } = new();

    /// <summary>サブフォルダも含めた動画の数。</summary>
    public int TotalCount { get; set; }
    /// <summary>サブフォルダも含めた最新の更新日時（日付順の並び替え用）。</summary>
    public DateTime Latest { get; set; }

    /// <summary>タイルに並べるサムネイル（最大4つ）。一覧を作るときに並び順に合わせて決める。</summary>
    public IReadOnlyList<VideoItem> Previews { get; set; } = [];
    public int PreviewColumns => Previews.Count >= 2 ? 2 : 1;
    public int PreviewRows => Previews.Count >= 3 ? 2 : 1;

    public string CountText => $"{TotalCount:N0}";
    public string MetaText => Children.Count > 0
        ? (Loc.IsEnglish ? $"{TotalCount:N0} {MediaKinds.U}  ·  {ChildNoun}: {Children.Count:N0}" : $"{MediaKinds.N} {TotalCount:N0} {MediaKinds.U}  ·  {ChildNoun} {Children.Count:N0}")
        : (Loc.IsEnglish ? $"{TotalCount:N0} {MediaKinds.U}" : $"{MediaKinds.N} {TotalCount:N0} {MediaKinds.U}");

    public IEnumerable<VideoItem> AllVideos()
    {
        foreach (var v in Videos) yield return v;
        foreach (var c in Children)
            foreach (var v in c.AllVideos()) yield return v;
    }

    public int TotalPlays()
    {
        int n = 0;
        foreach (var v in AllVideos()) n += v.PlayCount;
        return n;
    }

    public override string ToString() => Name;

    bool _isFavorite;
    /// <summary>お気に入りのフォルダか。</summary>
    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (_isFavorite == value) return;
            _isFavorite = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFavorite)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>フォルダ表示「棚」の1行（サブフォルダ1つ、または今のフォルダ直下の動画）。</summary>
public sealed class ShelfRow : INotifyPropertyChanged
{
    public ShelfRow(FolderNode? node, string title, IReadOnlyList<VideoItem> videos, string meta)
    {
        Node = node;
        Title = title;
        Videos = videos;
        MetaText = meta;
    }

    /// <summary>クリックで開くフォルダ（今のフォルダ直下の動画の行は null）。</summary>
    public FolderNode? Node { get; }
    public string Title { get; }
    public string MetaText { get; }
    public IReadOnlyList<VideoItem> Videos { get; }
    public bool CanOpen => Node != null;

    public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
}

/// <summary>画面に表示する1動画（重複をまとめたもの）。</summary>
public sealed class VideoItem : INotifyPropertyChanged
{
    public VideoItem(string key, string path, long size, DateTime modified, string media = MediaKinds.Video)
    {
        Media = MediaKinds.Normalize(media);
        Key = key;
        Path = path;
        Size = size;
        Modified = modified;
        Name = System.IO.Path.GetFileName(path);
        Folder = System.IO.Path.GetDirectoryName(path) ?? "";
        Locations = new List<string> { path };
    }

    public string Key { get; }
    /// <summary>"Video" / "Image" / "Music"（どのタブで作られたか）。</summary>
    public string Media { get; }
    public bool IsMusic => Media == MediaKinds.Music;
    public bool IsImage => Media == MediaKinds.Image;
    public bool IsVideo => Media == MediaKinds.Video;
    /// <summary>
    /// 敷き詰める表示（サムネイルのみ）での縮め方。画像は切り取らずに全体を見せる（縦長・小さい画像が一部の拡大にならないように）。
    /// 動画・音楽はタイルを埋める。
    /// </summary>
    public System.Windows.Media.Stretch ThumbStretch => IsImage ? System.Windows.Media.Stretch.Uniform : System.Windows.Media.Stretch.UniformToFill;
    /// <summary>参照先（最初に見つかった場所）。</summary>
    public string Path { get; }
    public string Name { get; }
    public string Folder { get; }
    public long Size { get; }
    public DateTime Modified { get; }

    /// <summary>同一内容のファイルが存在する全ての場所。先頭が参照先。</summary>
    public IReadOnlyList<string> Locations { get; private set; }

    public void SetLocations(List<string> locations)
    {
        Locations = locations;
        OnChanged(nameof(Locations));
        OnChanged(nameof(DuplicateText));
        OnChanged(nameof(LocationsText));
        OnChanged(nameof(InfoText));
    }

    public string DuplicateText => Locations.Count > 1 ? $"×{Locations.Count}" : "";
    public string LocationsText => Locations.Count > 1
        ? Loc.F("同じ{0}の場所:\n", MediaKinds.Noun(Media)) + string.Join("\n", Locations)
        : Path;

    /// <summary>タイル下段の補足（日付・サイズ）。</summary>
    public string MetaText => $"{Modified:yyyy/MM/dd}  ·  {SizeText}";

    /// <summary>タイルの1行目（曲はタイトル、それ以外はファイル名）。</summary>
    public string PrimaryText => IsMusic ? DisplayTitle : Name;

    /// <summary>タイルの2行目（曲はアーティスト・長さ、画像は寸法・日付、動画は日付・サイズ）。</summary>
    public string SecondaryText => Media switch
    {
        MediaKinds.Music => JoinParts(Artist, DurationText) is { Length: > 0 } s ? s : MetaText,
        MediaKinds.Image => JoinParts(DimensionsText, PhotoDate.ToString("yyyy/MM/dd")),
        _ => MetaText,
    };

    static string JoinParts(params string[] parts) => string.Join("  ·  ", parts.Where(p => !string.IsNullOrEmpty(p)));

    /// <summary>サムネイルが無いときのアイコン。</summary>
    public string PlaceholderGlyph => MediaKinds.Glyph(Media);

    // ---- 同じ名前の RAW と JPEG を1つにまとめて表示しているとき ----

    string _pairText = "";
    /// <summary>まとめているときのバッジ（"RAW+JPEG"）。まとめていなければ空。</summary>
    public string PairText
    {
        get => _pairText;
        set { if (_pairText != value) { _pairText = value; OnChanged(); OnChanged(nameof(DetailText)); } }
    }

    /// <summary>隠している相方のファイル（参照先と同じフォルダ）。移動するときは一緒に動かす。</summary>
    public string? PairPartner { get; set; }

    /// <summary>回数バッジのアイコン（画像は目、それ以外は再生）。</summary>
    public string CountGlyph => IsImage ? "" : "";

    // 並び替え用（読み込み済みの情報だけ使う）
    internal string SortTitle => MetaIfLoaded?.Title is { Length: > 0 } t ? t : NameWithoutExtension;
    internal string SortArtist => MetaIfLoaded?.Artist ?? "";
    internal string SortAlbum => MetaIfLoaded?.Album ?? "";
    internal int SortTrack => MetaIfLoaded?.Track ?? 0;
    internal long SortDuration => MetaIfLoaded?.Duration ?? 0;
    internal DateTime SortTaken => PhotoDateIfLoaded.ToUniversalTime();

    /// <summary>
    /// 画像の撮影日（ローカル時刻）。EXIF の撮影日時、無ければファイル名の日付、それも無ければ作成・更新日時の古い方で代用する。
    /// まだ情報を読んでいないときは、ファイル名の日付か更新日時。
    /// </summary>
    internal DateTime PhotoDateIfLoaded
    {
        get
        {
            var m = MetaIfLoaded;
            if (m is { Taken: > 0 }) return new DateTime(m.Taken, DateTimeKind.Utc).ToLocalTime();
            if (m is { AltDate: > 0 }) return new DateTime(m.AltDate, DateTimeKind.Utc).ToLocalTime();
            return NameDate ?? Modified;
        }
    }

    DateTime? _nameDate;
    bool _nameDateParsed;
    /// <summary>ファイル名に入っている日付（一度だけ調べる）。</summary>
    DateTime? NameDate
    {
        get
        {
            if (!_nameDateParsed) { _nameDate = MediaMeta.DateFromFileName(Name); _nameDateParsed = true; }
            return _nameDate;
        }
    }

    /// <summary>入っているフォルダの名前（ドライブ直下ならドライブ名）。</summary>
    public string FolderName
    {
        get
        {
            var trimmed = Folder.TrimEnd('\\', '/');
            var name = System.IO.Path.GetFileName(trimmed);
            return string.IsNullOrEmpty(name) ? Folder : name;
        }
    }

    /// <summary>サムネイル内に重ねる2行目（日付・サイズ・フォルダ・重複数）。</summary>
    public string InfoText => (Media switch
    {
        MediaKinds.Music => JoinParts(Artist, Album, DurationText) is { Length: > 0 } s ? s : $"{Modified:yyyy/MM/dd}  ·  {SizeText}",
        MediaKinds.Image => JoinParts(DimensionsText, PhotoDate.ToString("yyyy/MM/dd"), SizeText),
        _ => $"{Modified:yyyy/MM/dd}  ·  {SizeText}",
    }) + $"  ·  {FolderName}" + (Locations.Count > 1 ? $"  ·  {DuplicateText}" : "");

    public string SizeText
    {
        get
        {
            double s = Size;
            string[] units = ["B", "KB", "MB", "GB", "TB"];
            int i = 0;
            while (s >= 1024 && i < units.Length - 1) { s /= 1024; i++; }
            return i == 0 ? $"{s:0} {units[i]}" : $"{s:0.0} {units[i]}";
        }
    }

    int _playCount;
    public int PlayCount
    {
        get => _playCount;
        set { if (_playCount != value) { _playCount = value; OnChanged(); OnChanged(nameof(DetailText)); } }
    }

    DateTime? _lastPlayed;
    public DateTime? LastPlayed
    {
        get => _lastPlayed;
        set { if (_lastPlayed != value) { _lastPlayed = value; OnChanged(); } }
    }

    bool _isFavorite;
    public bool IsFavorite
    {
        get => _isFavorite;
        set { if (_isFavorite != value) { _isFavorite = value; OnChanged(); } }
    }

    bool _isDeleteCandidate;
    /// <summary>削除候補の印（ファイルは削除しない）。</summary>
    public bool IsDeleteCandidate
    {
        get => _isDeleteCandidate;
        set { if (_isDeleteCandidate != value) { _isDeleteCandidate = value; OnChanged(); OnChanged(nameof(DetailText)); } }
    }

    // ---- 動画の再生位置 ----

    double _resumeSeconds, _lengthSeconds;
    bool _isWatched;

    /// <summary>再生位置の記録を表示に反映する。</summary>
    public void SetPlayback(double resumeSeconds, double lengthSeconds, bool watched)
    {
        resumeSeconds = SaneSeconds(resumeSeconds);
        lengthSeconds = SaneSeconds(lengthSeconds);
        if (_resumeSeconds == resumeSeconds && _lengthSeconds == lengthSeconds && _isWatched == watched) return;
        _resumeSeconds = resumeSeconds;
        _lengthSeconds = lengthSeconds;
        _isWatched = watched;
        OnChanged(nameof(ResumeSeconds)); OnChanged(nameof(WatchProgress)); OnChanged(nameof(IsInProgress));
        OnChanged(nameof(IsWatched)); OnChanged(nameof(PlaybackText)); OnChanged(nameof(DetailText));
    }

    /// <summary>
    /// 記録の秒数として使える値にする（負・数でない・極端に大きい値は 0）。
    /// 書き換えられたデータや読み込んだバックアップに変な値があっても、時間の表示や再生位置の計算で落ちないように。
    /// </summary>
    public static double SaneSeconds(double s) => double.IsFinite(s) && s > 0 && s < 10_000_000 ? s : 0;

    /// <summary>途中で閉じた位置（秒）。0 なら途中ではない。</summary>
    public double ResumeSeconds => _resumeSeconds;
    /// <summary>再生途中か（続きから再生できる）。</summary>
    public bool IsInProgress => _resumeSeconds > 0;
    /// <summary>最後まで見たか。</summary>
    public bool IsWatched => _isWatched;
    /// <summary>サムネイル下のバー（0～1）。途中ならその位置、見終わっていれば 1、まだなら 0。</summary>
    public double WatchProgress
    {
        get
        {
            if (_resumeSeconds > 0)
            {
                double len = _lengthSeconds > 0 ? _lengthSeconds : Duration.TotalSeconds;
                return len > 0 ? Math.Clamp(_resumeSeconds / len, 0.01, 1) : 0;
            }
            return _isWatched ? 1 : 0;
        }
    }
    /// <summary>「途中（12:34 / 45:00・28%）」「再生済み」など。どちらでもなければ空。</summary>
    public string PlaybackText
    {
        get
        {
            if (_resumeSeconds > 0)
            {
                double len = _lengthSeconds > 0 ? _lengthSeconds : Duration.TotalSeconds;
                var at = FormatTime(TimeSpan.FromSeconds(_resumeSeconds));
                return len > 0 ? Loc.F("途中まで再生（{0} / {1}・{2:0%}）{3}", at, FormatTime(TimeSpan.FromSeconds(len)), _resumeSeconds / len, (_isWatched ? Loc.T("・前に最後まで再生済み") : ""))
                               : Loc.F("途中まで再生（{0}）", at);
            }
            return _isWatched ? Loc.T("再生済み（最後まで）") : "";
        }
    }

    IReadOnlyList<string> _userTags = [];
    /// <summary>自分用のタグ（アプリの中だけ）。</summary>
    public IReadOnlyList<string> UserTags
    {
        get => _userTags;
        set
        {
            if (_userTags.SequenceEqual(value)) return;
            _userTags = value;
            OnChanged(); OnChanged(nameof(UserTagsText)); OnChanged(nameof(HasUserTags)); OnChanged(nameof(DetailText));
        }
    }
    public string UserTagsText => string.Join(Loc.T("、"), _userTags);
    public bool HasUserTags => _userTags.Count > 0;

    /// <summary>サムネイルのみ表示のときのツールチップ。</summary>
    public string DetailText => (IsMusic ? $"{DisplayTitle}\n" + (Artist.Length > 0 ? $"{Artist}\n" : "") : HasTitle ? $"{_title}\n" : "")
                                + $"{Name}{(PairText.Length > 0 && PairPartner != null ? Loc.F("（＋{0}）", System.IO.Path.GetFileName(PairPartner)) : "")}\n{(IsImage && DimensionsText.Length > 0 ? DimensionsText + "  ·  " : "")}{MetaText}"
                                + (PlayCount > 0 ? Loc.F("  ·  {0} {1} 回", MediaKinds.Verb(Media), PlayCount) : "")
                                + (IsVideo && PlaybackText.Length > 0 ? (IsInProgress ? "\n▶ " : "\n✓ ") + PlaybackText : "")
                                + (IsDeleteCandidate ? Loc.T("\n🗑 削除候補") : "")
                                + (HasUserTags ? "\n🏷 " + UserTagsText : "")
                                + "\n" + LocationsText;

    // ---- タイトルタグ（サムネイル内の文字が「ファイル名」のとき使う。必要になったら読む） ----

    /// <summary>サムネイル内の名前をタイトルタグ優先にするか（選択中のタブの設定に合わせて画面側が切り替える）。</summary>
    public static bool UseTitleTag { get; set; }

    string? _title;       // null はまだ読んでいない、"" はタグなし
    bool HasTitle => !string.IsNullOrWhiteSpace(_title);

    /// <summary>拡張子を除いたファイル名。</summary>
    public string NameWithoutExtension => System.IO.Path.GetFileNameWithoutExtension(Name);

    /// <summary>サムネイル内に重ねる名前。ファイル名モードではタイトルタグ → なければ拡張子なしのファイル名。</summary>
    public string OverlayTitle
    {
        get
        {
            if (IsMusic) return DisplayTitle; // 曲はいつもタイトル（タグがなければファイル名）
            if (!UseTitleTag) return Name;
            if (_title == null)
            {
                if (TitleService.Instance.TryGet(Key, out var cached)) _title = cached;
                else TitleService.Instance.Request(this);   // 読めたら SetTitle で表示が変わる
            }
            return HasTitle ? _title! : NameWithoutExtension;
        }
    }

    /// <summary>タイトルを読み終えたとき（UI スレッド）。</summary>
    public void SetTitle(string title)
    {
        if (_title == title) return;
        _title = title;
        OnChanged(nameof(OverlayTitle));
        OnChanged(nameof(DetailText));
    }

    /// <summary>UseTitleTag を切り替えたあと、表示中のものに読み直させる。</summary>
    public void RefreshOverlayTitle() => OnChanged(nameof(OverlayTitle));

    // ---- 曲・画像の情報（必要になったら読む） ----

    MediaMeta? _meta;
    bool _metaRequested;

    MediaMeta? Meta
    {
        get
        {
            if (_meta == null && !_metaRequested && !IsVideo)
            {
                _metaRequested = true;
                if (MetaService.Instance.TryGet(Key, out var cached)) _meta = cached;
                else MetaService.Instance.Request(this);
            }
            return _meta;
        }
    }

    /// <summary>読み込み済みの情報があれば使う（並び替え用。読みに行かない）。</summary>
    internal MediaMeta? MetaIfLoaded
    {
        get
        {
            if (_meta == null && !IsVideo && MetaService.Instance.TryGet(Key, out var cached)) _meta = cached;
            return _meta;
        }
    }

    internal void SetMeta(MediaMeta meta)
    {
        _meta = meta;
        foreach (var p in new[] { nameof(DisplayTitle), nameof(Artist), nameof(Album), nameof(TrackText), nameof(DurationText),
                                  nameof(DimensionsText), nameof(TakenText), nameof(PrimaryText), nameof(SecondaryText),
                                  nameof(InfoText), nameof(OverlayTitle), nameof(DetailText) })
            OnChanged(p);
    }

    /// <summary>曲のタイトル（タグがなければ拡張子なしのファイル名）。</summary>
    public string DisplayTitle => Meta?.Title is { Length: > 0 } t ? t : NameWithoutExtension;
    public string Artist => Meta?.Artist ?? "";
    public string Album => Meta?.Album ?? "";
    public int Track => Meta?.Track ?? 0;
    public string TrackText => Track > 0 ? Track.ToString() : "";
    public TimeSpan Duration => TimeSpan.FromTicks(Meta?.Duration ?? 0);
    public string DurationText => Duration > TimeSpan.Zero ? FormatTime(Duration) : "";
    public string DimensionsText => Meta is { Width: > 0, Height: > 0 } m ? $"{m.Width} × {m.Height}" : "";
    public DateTime? Taken => Meta is { Taken: > 0 } m ? new DateTime(m.Taken, DateTimeKind.Utc).ToLocalTime() : null;
    public string TakenText => Taken?.ToString("yyyy/MM/dd HH:mm") ?? "";
    /// <summary>画像の撮影日（EXIF。無ければファイル名の日付・作成/更新日時で代用）。タイルの日付に使う。</summary>
    public DateTime PhotoDate => Taken ?? (Meta is { AltDate: > 0 } m ? new DateTime(m.AltDate, DateTimeKind.Utc).ToLocalTime() : NameDate ?? Modified);

    public static string FormatTime(TimeSpan t)
        => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    bool _isNowPlaying;
    /// <summary>ミニプレーヤーで再生中の曲。</summary>
    public bool IsNowPlaying
    {
        get => _isNowPlaying;
        set { if (_isNowPlaying != value) { _isNowPlaying = value; OnChanged(); } }
    }

    // ---- サムネイル（表示されたときに遅延読み込み） ----
    ImageSource? _thumbnail;
    bool _thumbRequested;
    int _thumbTicket; // 読み込みの依頼番号。取り消すと変わり、古い依頼は読み込まずに飛ばされる

    /// <summary>今の読み込みの依頼番号（ThumbnailService が、依頼がまだ有効かを見る）。</summary>
    internal int ThumbTicket => Volatile.Read(ref _thumbTicket);

    public ImageSource? Thumbnail
    {
        get
        {
            if (_thumbnail == null && !_thumbRequested)
            {
                _thumbRequested = true;
                ThumbnailService.Instance.Request(this);
            }
            return _thumbnail;
        }
    }

    /// <summary>
    /// まだ読み込んでいないサムネイルの依頼を取り消す（UI スレッド。一覧でタイルが画面から外れたとき）。
    /// ファイルが多い一覧でスクロールバーを大きく動かすと、通り過ぎただけのタイルの分まで読み込んで画面に渡し、
    /// スクロールが重くなるため。また表示されたら頼み直す。
    /// </summary>
    internal void CancelThumbnailRequest()
    {
        if (_thumbnail != null || !_thumbRequested) return;
        _thumbRequested = false;
        Interlocked.Increment(ref _thumbTicket);
    }

    internal void SetThumbnail(ImageSource image)
    {
        _thumbnail = image;
        OnChanged(nameof(Thumbnail));
    }

    internal void ReleaseThumbnail()
    {
        _thumbnail = null;
        _thumbRequested = false;
        OnChanged(nameof(Thumbnail));
    }

    /// <summary>読み上げソフト等で動画名として使われる。</summary>
    public override string ToString() => Name;

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
