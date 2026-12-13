using System.Runtime.InteropServices;

namespace VideoShelf;

/// <summary>
/// 画像の撮影情報（EXIF など）を Windows のプロパティとして読む。エクスプローラーの「詳細」と同じ仕組みなので、
/// JPEG・TIFF・PNG のほか、コーデックが入っていれば HEIC・RAW も読める。値は Windows の表示形式（「1/125 秒」など）。
/// STA のスレッドから呼ぶこと。
/// </summary>
public static class ExifReader
{
    public sealed record Row(string Section, string Label, string Value);

    public sealed class Info
    {
        public List<Row> Rows { get; } = new();
        /// <summary>緯度・経度（10進。どちらかが無ければ null）。</summary>
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public bool HasLocation => Latitude is not null && Longitude is not null;
        /// <summary>撮影情報（カメラ・露出など）が1つでもあるか。</summary>
        public bool HasCameraInfo => Rows.Any(r => r.Section == Loc.T("撮影"));
    }

    // 表示する項目（区分, 名前, Windows のプロパティ名）
    // 「画像」は英語ではタブの種類（Images）と区分名（Image）で言い分ける
    static string ImageSection => Loc.IsEnglish ? "Image" : "画像";

    static readonly (string Section, string Label, string Name)[] Fields =
    {
        (Loc.T("撮影"), Loc.T("撮影日時"), "System.Photo.DateTaken"),
        (Loc.T("撮影"), Loc.T("メーカー"), "System.Photo.CameraManufacturer"),
        (Loc.T("撮影"), Loc.T("カメラ"), "System.Photo.CameraModel"),
        (Loc.T("撮影"), Loc.T("レンズ"), "System.Photo.LensModel"),
        (Loc.T("撮影"), Loc.T("焦点距離"), "System.Photo.FocalLength"),
        (Loc.T("撮影"), Loc.T("35mm 換算"), "System.Photo.FocalLengthInFilm"),
        (Loc.T("撮影"), Loc.T("F 値"), "System.Photo.FNumber"),
        (Loc.T("撮影"), Loc.T("シャッター速度"), "System.Photo.ExposureTime"),
        (Loc.T("撮影"), Loc.T("ISO 感度"), "System.Photo.ISOSpeed"),
        (Loc.T("撮影"), Loc.T("露出補正"), "System.Photo.ExposureBias"),
        (Loc.T("撮影"), Loc.T("露出プログラム"), "System.Photo.ExposureProgram"),
        (Loc.T("撮影"), Loc.T("測光方式"), "System.Photo.MeteringMode"),
        (Loc.T("撮影"), Loc.T("フラッシュ"), "System.Photo.Flash"),
        (Loc.T("撮影"), Loc.T("ホワイトバランス"), "System.Photo.WhiteBalance"),
        (Loc.T("撮影"), Loc.T("最大絞り"), "System.Photo.MaxAperture"),
        (Loc.T("撮影"), Loc.T("被写体距離"), "System.Photo.SubjectDistance"),
        (ImageSection, Loc.T("大きさ"), "System.Image.Dimensions"),
        (ImageSection, Loc.T("解像度（横）"), "System.Image.HorizontalResolution"),
        (ImageSection, Loc.T("解像度（縦）"), "System.Image.VerticalResolution"),
        (ImageSection, Loc.T("ビットの深さ"), "System.Image.BitDepth"),
        (ImageSection, Loc.T("色空間"), "System.Image.ColorSpace"),
        (ImageSection, Loc.T("圧縮"), "System.Image.Compression"),
        (ImageSection, Loc.T("向き"), "System.Photo.Orientation"),
        (Loc.T("説明"), Loc.T("タイトル"), "System.Title"),
        (Loc.T("説明"), Loc.T("件名"), "System.Subject"),
        (Loc.T("説明"), Loc.T("評価"), "System.Rating"),
        (Loc.T("説明"), Loc.T("タグ"), "System.Keywords"),
        (Loc.T("説明"), Loc.T("コメント"), "System.Comment"),
        (Loc.T("説明"), Loc.T("作成者"), "System.Author"),
        (Loc.T("説明"), Loc.T("著作権"), "System.Copyright"),
        (Loc.T("説明"), Loc.T("ソフトウェア"), "System.ApplicationName"),
        (Loc.T("場所"), Loc.T("高度"), "System.GPS.Altitude"),
    };

    public static Info Read(string path)
    {
        var info = new Info();
        IPropertyStore? store = null;
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, 0, ref iid, out store) != 0 || store == null)
                return info;

            foreach (var (section, label, name) in Fields)
            {
                if (PSGetPropertyKeyFromName(name, out var key) != 0) continue; // この Windows に無い項目
                var text = Format(store, key);
                if (string.IsNullOrWhiteSpace(text)) continue;
                // 評価は「0」なら出さない
                if (name == "System.Rating" && GetDouble(store, key) is null or 0) continue;
                text = Clean(text);
                if (name == "System.Image.Dimensions") text = text.Replace(" x ", " × ");
                // 件名がタイトルと同じなら出さない（Windows ではよく同じ値になる）
                if (name == "System.Subject" && info.Rows.Any(r => r.Label == Loc.T("タイトル") && r.Value == text)) continue;
                if (text.Length == 0) continue;
                info.Rows.Add(new Row(section, label, text));
            }

            {
                var lat = ReadCoordinate(store, "System.GPS.Latitude", "System.GPS.LatitudeRef", "S");
                var lon = ReadCoordinate(store, "System.GPS.Longitude", "System.GPS.LongitudeRef", "W");
                if (lat is { } a && lon is { } o && double.IsFinite(a) && double.IsFinite(o) && Math.Abs(a) <= 90 && Math.Abs(o) <= 180
                    && !(a == 0 && o == 0))
                {
                    info.Latitude = a;
                    info.Longitude = o;
                    // 「場所」の先頭に緯度・経度
                    int at = info.Rows.FindIndex(r => r.Section == Loc.T("場所"));
                    var row = new Row(Loc.T("場所"), Loc.T("緯度・経度"), $"{a:0.000000}, {o:0.000000}");
                    if (at < 0) info.Rows.Add(row); else info.Rows.Insert(at, row);
                }
            }
        }
        catch { }
        finally
        {
            if (store != null) Marshal.ReleaseComObject(store);
        }
        return info;
    }

    /// <summary>1項目の文字数の上限（ファイルに極端に長いコメントなどが入っていても画面が固まらないように）。</summary>
    const int MaxValueLength = 1000;

    /// <summary>
    /// Windows の表示形式に入っている、見えない文字の向きの記号（LRM など）を取り除く。
    /// ファイルから読んだ値なので、制御文字は空白に、長すぎる値は切り詰める。
    /// </summary>
    static string Clean(string s)
    {
        if (s.Length > MaxValueLength * 2) s = s[..(MaxValueLength * 2)];
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in s)
            if (char.IsControl(c)) sb.Append(' ');
            else if (c is not ((>= '‎' and <= '‏') or (>= '‪' and <= '‮') or (>= '⁦' and <= '⁩')))
                sb.Append(c);
        var text = sb.ToString().Trim();
        return text.Length > MaxValueLength ? text[..MaxValueLength] + "…" : text;
    }

    /// <summary>度・分・秒（3つの数）と N/S・E/W から、10進の緯度・経度にする。</summary>
    static double? ReadCoordinate(IPropertyStore store, string name, string refName, string negative)
    {
        if (PSGetPropertyKeyFromName(name, out var key) != 0) return null;
        var dms = GetDoubles(store, key);
        if (dms is not { Length: >= 1 }) return null;
        double v = dms[0] + (dms.Length > 1 ? dms[1] / 60 : 0) + (dms.Length > 2 ? dms[2] / 3600 : 0);
        if (PSGetPropertyKeyFromName(refName, out var refKey) == 0
            && GetString(store, refKey) is { } r && r.Trim().StartsWith(negative, StringComparison.OrdinalIgnoreCase))
            v = -v;
        return v;
    }

    static double[]? GetDoubles(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out var pv) != 0) return null;
        try
        {
            if (pv.VarType != (VT_VECTOR | VT_R8)) return null;
            int count = (int)(pv.Pointer.ToInt64() & 0xFFFFFFFF);
            if (count <= 0 || count > 16 || pv.Pointer2 == IntPtr.Zero) return null;
            var values = new double[count];
            Marshal.Copy(pv.Pointer2, values, 0, count);
            return values;
        }
        finally { PropVariantClear(ref pv); }
    }

    static string? GetString(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out var pv) != 0) return null;
        try { return pv.VarType == VT_LPWSTR && pv.Pointer != IntPtr.Zero ? Marshal.PtrToStringUni(pv.Pointer) : null; }
        finally { PropVariantClear(ref pv); }
    }

    static string? Format(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out var pv) != 0) return null;
        try
        {
            if (pv.VarType == 0 /* VT_EMPTY */) return null;
            if (PSFormatForDisplayAlloc(ref key, ref pv, 0, out var p) != 0 || p == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(p); }
            finally { Marshal.FreeCoTaskMem(p); }
        }
        finally { PropVariantClear(ref pv); }
    }

    static double? GetDouble(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out var pv) != 0) return null;
        try
        {
            return pv.VarType switch
            {
                VT_R8 => BitConverter.Int64BitsToDouble(pv.Pointer.ToInt64()),
                VT_UI4 or VT_I4 => (double)unchecked((int)pv.Pointer.ToInt64()),
                _ => null,
            };
        }
        finally { PropVariantClear(ref pv); }
    }

    // ---------- Windows のプロパティ ----------

    const ushort VT_I4 = 3, VT_R8 = 5, VT_UI4 = 19, VT_LPWSTR = 31, VT_VECTOR = 0x1000;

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
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropVariant
    {
        public ushort VarType;
        public ushort Reserved1, Reserved2, Reserved3;
        public IntPtr Pointer;
        public IntPtr Pointer2;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bindCtx, int flags, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);

    [DllImport("propsys.dll", CharSet = CharSet.Unicode)]
    static extern int PSGetPropertyKeyFromName(string name, out PropertyKey key);

    [DllImport("propsys.dll")]
    static extern int PSFormatForDisplayAlloc(ref PropertyKey key, ref PropVariant propvar, int flags, out IntPtr display);

    [DllImport("ole32.dll")]
    static extern int PropVariantClear(ref PropVariant pv);
}
