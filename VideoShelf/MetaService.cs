using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Threading;

namespace VideoShelf;

/// <summary>曲・画像の情報（Windows のプロパティから読む）。読めなかった項目は null / 0。</summary>
public sealed class MediaMeta
{
    [JsonPropertyName("t"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Title { get; set; }
    [JsonPropertyName("a"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Artist { get; set; }
    [JsonPropertyName("al"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Album { get; set; }
    [JsonPropertyName("n"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Track { get; set; }
    /// <summary>長さ（100ns 単位）。</summary>
    [JsonPropertyName("d"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public long Duration { get; set; }
    [JsonPropertyName("w"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Width { get; set; }
    [JsonPropertyName("h"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Height { get; set; }
    /// <summary>撮影日時（UTC の Ticks）。</summary>
    [JsonPropertyName("dt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public long Taken { get; set; }
    /// <summary>アルバムアーティスト（曲）。</summary>
    [JsonPropertyName("aa"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AlbumArtist { get; set; }
    /// <summary>ジャンル（曲。複数あるときは「; 」でつなぐ）。</summary>
    [JsonPropertyName("g"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Genre { get; set; }
    /// <summary>年（曲）。</summary>
    [JsonPropertyName("y"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Year { get; set; }
    /// <summary>どの版の読み方で読んだか（曲は MusicVersion より古ければ読み直す）。</summary>
    [JsonPropertyName("v"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int V { get; set; }
    /// <summary>カメラのメーカー・機種・レンズ（画像の EXIF）。</summary>
    [JsonPropertyName("cm"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CameraMake { get; set; }
    [JsonPropertyName("ck"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CameraModel { get; set; }
    [JsonPropertyName("ln"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Lens { get; set; }
    /// <summary>撮影日時が無い画像の代わりの日時（UTC の Ticks）と出どころ（"name" = ファイル名の日付、"file" = 作成・更新日時の古い方）。</summary>
    [JsonPropertyName("ad"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public long AltDate { get; set; }
    [JsonPropertyName("as"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AltSource { get; set; }

    /// <summary>曲の情報の版。2 = アルバムアーティスト・ジャンル・年も読む。</summary>
    public const int MusicVersion = 2;
    /// <summary>画像の情報の版。2 = カメラ・レンズと、撮影日時が無いときの代わりの日時も読む。</summary>
    public const int ImageVersion = 3;

    /// <summary>古い版で読んだ情報（まとめ表示に使う項目が足りないので読み直す）。</summary>
    public static bool IsStale(MediaMeta meta, string media)
        => (media == MediaKinds.Music && meta.V < MusicVersion)
           || (media == MediaKinds.Image && (meta.V < 2
               // 版 3：Windows が読めない RAW（新しいカメラの ARW など）を自前で読む・1980/01/01（未設定の日時）を使わない。
               // 日付もカメラも取れていなかったものだけ読み直す
               || (meta.V < ImageVersion && meta.Taken == 0 && (meta.AltDate == 0 || meta.CameraModel == null))));

    static readonly System.Text.RegularExpressions.Regex NameDate = new(
        @"(?<!\d)(?<y>(?:19|20)\d{2})[-_.]?(?<mo>0[1-9]|1[0-2])[-_.]?(?<d>0[1-9]|[12]\d|3[01])(?:[ _T.-]?(?<h>[01]\d|2[0-3])[-_.:h]?(?<mi>[0-5]\d)(?:[-_.:m]?(?<s>[0-5]\d))?)?(?!\d)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// ファイル名に入っている日付（IMG_20240512_103000、Screenshot 2024-05-12 103000、2024.05.12 など）。
    /// 1990 年〜明日までの、実在する日付だけ。時刻があれば使う。ローカル時刻として読む。
    /// </summary>
    public static DateTime? DateFromFileName(string fileName)
    {
        foreach (System.Text.RegularExpressions.Match m in NameDate.Matches(System.IO.Path.GetFileNameWithoutExtension(fileName)))
        {
            int y = int.Parse(m.Groups["y"].Value), mo = int.Parse(m.Groups["mo"].Value), d = int.Parse(m.Groups["d"].Value);
            if (y < 1990 || d > DateTime.DaysInMonth(y, mo)) continue;
            int h = m.Groups["h"].Success ? int.Parse(m.Groups["h"].Value) : 0;
            int mi = m.Groups["mi"].Success ? int.Parse(m.Groups["mi"].Value) : 0;
            int s = m.Groups["s"].Success ? int.Parse(m.Groups["s"].Value) : 0;
            var dt = new DateTime(y, mo, d, h, mi, s, DateTimeKind.Local);
            if (dt > DateTime.Now.AddDays(1)) continue;
            return dt;
        }
        return null;
    }
}

public sealed class MetaCache
{
    public int Version { get; set; } = 1;
    public Dictionary<string, MediaMeta> Items { get; set; } = new();
}

/// <summary>
/// 曲（タイトル・アーティスト・アルバム・トラック番号・長さ）と画像（寸法・撮影日時）の情報を読む。
/// 内容キーごとに meta.json に保存するので、2回目以降・移動後はファイルを開かない。
/// </summary>
public sealed class MetaService
{
    const string FileName = "meta.json";

    static MetaService? _instance;
    public static MetaService Instance => _instance ??= new MetaService(Application.Current.Dispatcher);

    readonly Dispatcher _ui;
    readonly Dictionary<string, MediaMeta> _items;   // lock(_items)
    readonly HashSet<string> _pending = new();       // lock(_items)
    readonly WorkStack<VideoItem> _queue = new();
    readonly DispatcherTimer _updated;
    int _dirty;
    Timer? _saveTimer;

    /// <summary>情報を読むたびに増える番号（UI スレッドで更新。まとめ表示の作り直しの目印）。</summary>
    public int Generation { get; private set; }

    /// <summary>読み終わりが続いたあと静かになったとき（並び替えの更新用。UI スレッド）。</summary>
    public event Action? Updated;

    MetaService(Dispatcher ui)
    {
        _ui = ui;
        _items = DataStore.Load<MetaCache>(FileName).Items;
        _updated = new DispatcherTimer(TimeSpan.FromSeconds(1.2), DispatcherPriority.Background, (_, _) =>
        {
            _updated!.Stop();
            Updated?.Invoke();
        }, ui);
        _updated.Stop();
        for (int i = 0; i < 2; i++)
        {
            var t = new Thread(Loop) { IsBackground = true, Name = "meta", Priority = ThreadPriority.BelowNormal };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }
    }

    public bool TryGet(string key, out MediaMeta meta)
    {
        lock (_items) return _items.TryGetValue(key, out meta!);
    }

    public void Request(VideoItem item)
    {
        lock (_items)
        {
            if ((_items.TryGetValue(item.Key, out var known) && !MediaMeta.IsStale(known, item.Media)) || !_pending.Add(item.Key)) return;
        }
        _queue.Push(item);
    }

    /// <summary>まだ読んでいないものをまとめて読みに行く（並び替え・検索用。先頭のものから）。</summary>
    public void RequestAll(IReadOnlyList<VideoItem> items)
    {
        for (int i = items.Count - 1; i >= 0; i--) Request(items[i]);
    }

    void Loop()
    {
        while (true)
        {
            var item = _queue.Pop();
            MediaMeta? meta = null;
            try
            {
                var source = item.Locations.FirstOrDefault(File.Exists);
                if (source != null) meta = Read(source, item.Media);
            }
            catch { }

            lock (_items)
            {
                _pending.Remove(item.Key);
                if (meta != null) _items[item.Key] = meta; // オフラインのときは覚えない
            }
            if (meta == null) continue;
            _ui.BeginInvoke(DispatcherPriority.Background, () =>
            {
                item.SetMeta(meta);
                Generation++;
                _updated.Stop();
                _updated.Start();
            });
            ScheduleSave();
        }
    }

    void ScheduleSave()
    {
        Interlocked.Exchange(ref _dirty, 1);
        var timer = _saveTimer ??= new Timer(_ => Flush());
        timer.Change(2000, Timeout.Infinite);
    }

    public void Flush()
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0) return;
        MetaCache snapshot;
        lock (_items) snapshot = new MetaCache { Items = new Dictionary<string, MediaMeta>(_items) };
        try { DataStore.Save(FileName, snapshot, compact: true); } catch { }
    }

    public static void FlushIfCreated() => _instance?.Flush();

    // ---------- Windows のプロパティ ----------

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
        public PropertyKey(string guid, uint id) { FormatId = new Guid(guid); PropertyId = id; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropVariant
    {
        public ushort VarType;
        public ushort Reserved1, Reserved2, Reserved3;
        public IntPtr Pointer;
        public IntPtr Pointer2;
    }

    const ushort VT_LPWSTR = 31, VT_BSTR = 8, VT_UI4 = 19, VT_UI8 = 21, VT_FILETIME = 64, VT_VECTOR = 0x1000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bindCtx, int flags, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);

    [DllImport("ole32.dll")]
    static extern int PropVariantClear(ref PropVariant pv);

    static readonly PropertyKey PkTitle = new("F29F85E0-4FF9-1068-AB91-08002B27B3D9", 2);
    static readonly PropertyKey PkArtist = new("56A3372E-CE9C-11D2-9F0E-006097C686F6", 2);
    static readonly PropertyKey PkAlbumArtist = new("56A3372E-CE9C-11D2-9F0E-006097C686F6", 13);
    static readonly PropertyKey PkAlbum = new("56A3372E-CE9C-11D2-9F0E-006097C686F6", 4);
    static readonly PropertyKey PkGenre = new("56A3372E-CE9C-11D2-9F0E-006097C686F6", 11);
    static readonly PropertyKey PkYear = new("56A3372E-CE9C-11D2-9F0E-006097C686F6", 5);
    static readonly PropertyKey PkTrack = new("56A3372E-CE9C-11D2-9F0E-006097C686F6", 7);
    static readonly PropertyKey PkDuration = new("64440490-4C8B-11D1-8B70-080036B11A03", 3);
    static readonly PropertyKey PkWidth = new("6444048F-4C8B-11D1-8B70-080036B11A03", 3);
    static readonly PropertyKey PkHeight = new("6444048F-4C8B-11D1-8B70-080036B11A03", 4);
    static readonly PropertyKey PkDateTaken = new("14B81DA1-0135-4D31-96D9-6CBFC9671A99", 36867);
    static readonly PropertyKey PkCameraMake = new("14B81DA1-0135-4D31-96D9-6CBFC9671A99", 271);
    static readonly PropertyKey PkCameraModel = new("14B81DA1-0135-4D31-96D9-6CBFC9671A99", 272);
    /// <summary>レンズ（System.Photo.LensModel。古い Windows には無いので名前から引く）。</summary>
    static readonly PropertyKey? PkLens = PSGetPropertyKeyFromName("System.Photo.LensModel", out var k) == 0 ? k : null;

    [DllImport("propsys.dll", CharSet = CharSet.Unicode)]
    static extern int PSGetPropertyKeyFromName(string name, out PropertyKey key);

    static MediaMeta? Read(string path, string media)
    {
        IPropertyStore? store = null;
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, 0, ref iid, out store) != 0) store = null;
            var m = new MediaMeta(); // 読めない形式でも「読んだ」ことは覚える
            if (store == null)
            {
                if (media == MediaKinds.Image) FinishImage(path, m);
                return m;
            }
            if (media == MediaKinds.Music)
            {
                m.Title = Clean(GetString(store, PkTitle));
                m.AlbumArtist = Clean(GetString(store, PkAlbumArtist));
                m.Artist = Clean(GetString(store, PkArtist)) ?? m.AlbumArtist;
                m.Genre = Clean(GetString(store, PkGenre));
                m.Year = (int)GetUInt(store, PkYear);
                m.V = MediaMeta.MusicVersion;
                m.Album = Clean(GetString(store, PkAlbum));
                m.Track = (int)GetUInt(store, PkTrack);
                m.Duration = (long)GetUInt(store, PkDuration);
            }
            else
            {
                m.Width = (int)GetUInt(store, PkWidth);
                m.Height = (int)GetUInt(store, PkHeight);
                long ft = (long)GetUInt(store, PkDateTaken);
                if (ft > 0) try { m.Taken = DateTime.FromFileTimeUtc(ft).Ticks; } catch { }
                if (media == MediaKinds.Image)
                {
                    m.CameraMake = Clean(GetString(store, PkCameraMake));
                    m.CameraModel = Clean(GetString(store, PkCameraModel));
                    if (PkLens is { } lens) m.Lens = Clean(GetString(store, lens));
                    FinishImage(path, m);
                }
            }
            return m;
        }
        catch { return null; }
        finally
        {
            if (store != null) Marshal.ReleaseComObject(store);
        }
    }

    /// <summary>
    /// 画像の仕上げ：Windows が読めなかった RAW は中の EXIF を直接読む。撮影日時が無ければ代わりの日時を入れる。
    /// </summary>
    static void FinishImage(string path, MediaMeta m)
    {
        m.V = MediaMeta.ImageVersion;
        if (MediaKinds.IsRaw(path) && (m.Taken == 0 || m.CameraModel == null))
            try { RawExif.Fill(path, m); } catch { }
        if (m.Taken == 0)
        {
            // 撮影日時が無い（スクリーンショット・加工した画像など）：ファイル名の日付、無ければ作成・更新日時の古い方
            if (MediaMeta.DateFromFileName(path) is { } named)
            {
                m.AltDate = named.ToUniversalTime().Ticks;
                m.AltSource = "name";
            }
            else
            {
                // コピーすると作成日時はコピーした日になるが、更新日時は元のまま残ることが多いので古い方。
                // 1980/01/01 ごろ（日時が設定されていない・復元したファイルなど）は使わない
                var created = File.GetCreationTimeUtc(path);
                var written = File.GetLastWriteTimeUtc(path);
                static bool Valid(DateTime d) => d > new DateTime(1980, 1, 3, 0, 0, 0, DateTimeKind.Utc) && d < DateTime.UtcNow.AddDays(2);
                DateTime? oldest = Valid(created) && Valid(written) ? (created < written ? created : written)
                                 : Valid(written) ? written : Valid(created) ? created : null;
                if (oldest is { } o) { m.AltDate = o.Ticks; m.AltSource = "file"; }
            }
        }
    }

    static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>文字列（複数値なら「; 」でつなぐ）。</summary>
    static string? GetString(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out var pv) != 0) return null;
        try
        {
            if (pv.VarType is VT_LPWSTR or VT_BSTR)
                return pv.Pointer != IntPtr.Zero ? Marshal.PtrToStringUni(pv.Pointer) : null;
            if (pv.VarType == (VT_VECTOR | VT_LPWSTR) && pv.Pointer2 != IntPtr.Zero)
            {
                int count = (int)(pv.Pointer.ToInt64() & 0xFFFFFFFF);
                var parts = new List<string>();
                for (int i = 0; i < count; i++)
                {
                    var p = Marshal.ReadIntPtr(pv.Pointer2, i * IntPtr.Size);
                    if (p != IntPtr.Zero && Marshal.PtrToStringUni(p) is { Length: > 0 } s) parts.Add(s);
                }
                return parts.Count > 0 ? string.Join("; ", parts) : null;
            }
            return null;
        }
        finally { PropVariantClear(ref pv); }
    }

    static ulong GetUInt(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out var pv) != 0) return 0;
        try
        {
            return pv.VarType switch
            {
                VT_UI4 => (ulong)(pv.Pointer.ToInt64() & 0xFFFFFFFF),
                VT_UI8 or VT_FILETIME => (ulong)pv.Pointer.ToInt64(),
                _ => 0,
            };
        }
        finally { PropVariantClear(ref pv); }
    }
}
