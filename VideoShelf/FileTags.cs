using System.IO;
using System.Runtime.InteropServices;

namespace VideoShelf;

/// <summary>ファイルに書き込むタグの項目。</summary>
public enum TagField { Title, Artist, AlbumArtist, Album, Genre, Year, Track, Keywords, Rating, Author, Comment }

/// <summary>
/// ファイル自体のタグ（メタデータ）を Windows のプロパティとして読み書きする（エクスプローラーの「詳細」タブと同じ仕組み）。
/// 書き込むとファイルの中身が変わるので、内容キーも変わる（引き継ぎは呼び出し側で行う）。
/// </summary>
public static class FileTags
{
    static readonly HashSet<string> MusicExt = new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".m4a", ".wma", ".flac" };
    static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".jpe", ".jfif" }; // TIFF などは画像全体を書き直すので対象外
    static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".m4v", ".mov", ".wmv", ".asf" };

    /// <summary>種類ごとに編集できる項目（画面に並べる順）。</summary>
    public static TagField[] FieldsFor(string media) => MediaKinds.Normalize(media) switch
    {
        MediaKinds.Music => [TagField.Title, TagField.Artist, TagField.AlbumArtist, TagField.Album, TagField.Genre, TagField.Year, TagField.Track, TagField.Comment],
        MediaKinds.Image => [TagField.Title, TagField.Keywords, TagField.Rating, TagField.Author, TagField.Comment],
        _ => [TagField.Title, TagField.Genre, TagField.Year, TagField.Keywords, TagField.Rating, TagField.Comment],
    };

    /// <summary>Windows でタグを書き込める形式か（拡張子で判断。書けない場合も書き込み時にわかる）。</summary>
    public static bool CanWrite(string path)
    {
        var ext = Path.GetExtension(path);
        return MusicExt.Contains(ext) || ImageExt.Contains(ext) || VideoExt.Contains(ext);
    }

    /// <summary>書き込める形式の拡張子（説明用）。</summary>
    public static string WritableText(string media) => MediaKinds.Normalize(media) switch
    {
        MediaKinds.Music => Loc.T("MP3・M4A・WMA・FLAC"),
        MediaKinds.Image => "JPEG",
        _ => Loc.T("MP4・M4V・MOV・WMV"),
    };

    public static string Label(TagField f) => f switch
    {
        TagField.Title => Loc.T("タイトル"),
        TagField.Artist => Loc.T("アーティスト"),
        TagField.AlbumArtist => Loc.T("アルバムアーティスト"),
        TagField.Album => Loc.T("アルバム"),
        TagField.Genre => Loc.T("ジャンル"),
        TagField.Year => Loc.T("年"),
        TagField.Track => Loc.T("トラック番号"),
        TagField.Keywords => Loc.T("タグ（キーワード）"),
        TagField.Rating => Loc.T("評価"),
        TagField.Author => Loc.T("作成者"),
        _ => Loc.T("コメント"),
    };

    /// <summary>「;」で区切って複数の値を入れられる項目（ジャンルは MP4 などで複数を書けないので1つの値として書く）。</summary>
    public static bool IsMulti(TagField f) => f is TagField.Artist or TagField.Keywords or TagField.Author;

    /// <summary>Windows では文字の並び（ベクター）として持つ項目。</summary>
    static bool IsVector(TagField f) => IsMulti(f) || f == TagField.Genre;

    static PropertyKey KeyOf(TagField f) => f switch
    {
        TagField.Title => new("F29F85E0-4FF9-1068-AB91-08002B27B3D9", 2),
        TagField.Artist => new("56A3372E-CE9C-11D2-9F0E-006097C686F6", 2),
        TagField.AlbumArtist => new("56A3372E-CE9C-11D2-9F0E-006097C686F6", 13),
        TagField.Album => new("56A3372E-CE9C-11D2-9F0E-006097C686F6", 4),
        TagField.Genre => new("56A3372E-CE9C-11D2-9F0E-006097C686F6", 11),
        TagField.Year => new("56A3372E-CE9C-11D2-9F0E-006097C686F6", 5),
        TagField.Track => new("56A3372E-CE9C-11D2-9F0E-006097C686F6", 7),
        TagField.Keywords => new("F29F85E0-4FF9-1068-AB91-08002B27B3D9", 5),
        TagField.Rating => new("64440492-4C8B-11D1-8B70-080036B11A03", 9),
        TagField.Author => new("F29F85E0-4FF9-1068-AB91-08002B27B3D9", 4),
        _ => new("F29F85E0-4FF9-1068-AB91-08002B27B3D9", 6),
    };

    /// <summary>評価（Windows は 1〜99）を星の数（0〜5）に。</summary>
    public static int Stars(uint rating) => rating == 0 ? 0 : rating < 13 ? 1 : rating < 38 ? 2 : rating < 63 ? 3 : rating < 88 ? 4 : 5;
    static uint RatingOf(int stars) => stars switch { 1 => 1, 2 => 25, 3 => 50, 4 => 75, _ => 99 };

    /// <summary>今の値を読む（文字にして。複数の値は「; 」でつなぐ、評価は星の数）。読めなければ空。</summary>
    public static Dictionary<TagField, string> Read(string path, IEnumerable<TagField> fields)
    {
        var result = new Dictionary<TagField, string>();
        IPropertyStore? store = null;
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreFromParsingName(Path.GetFullPath(path), IntPtr.Zero, 0, ref iid, out store) != 0 || store == null) return result;
            foreach (var f in fields)
            {
                var key = KeyOf(f);
                if (store.GetValue(ref key, out var pv) != 0) continue;
                try
                {
                    if (pv.VarType == 0) { result[f] = ""; continue; }
                    if (f == TagField.Rating)
                    {
                        result[f] = pv.VarType == VT_UI4 ? Stars((uint)(pv.Pointer.ToInt64() & 0xFFFFFFFF)).ToString() : "0";
                        continue;
                    }
                    if (PropVariantToStringAlloc(ref pv, out var p) == 0 && p != IntPtr.Zero)
                    {
                        var s = Marshal.PtrToStringUni(p) ?? "";
                        Marshal.FreeCoTaskMem(p);
                        // 年・トラック番号の 0 は「無し」
                        result[f] = f is TagField.Year or TagField.Track && s == "0" ? "" : s.Trim();
                    }
                }
                finally { PropVariantClear(ref pv); }
            }
        }
        catch { }
        finally
        {
            if (store != null) Marshal.ReleaseComObject(store);
        }
        return result;
    }

    /// <summary>
    /// タグを書き込む。空の値はその項目を消す。成功なら null、だめなら理由。
    /// keepModified なら書き込んだ後に更新日時を元に戻す（スキャンで変更に気づけるよう 100ns だけずらす）。
    /// </summary>
    public static string? Write(string path, IReadOnlyDictionary<TagField, string> values, bool keepModified)
        => Write(path, values, keepModified, out _);

    /// <param name="notCleared">消そうとしたが、この形式では消せなかった項目（MP3 の年・FLAC の文字の項目など）。</param>
    public static string? Write(string path, IReadOnlyDictionary<TagField, string> values, bool keepModified, out List<TagField> notCleared)
    {
        notCleared = [];
        if (!CanWrite(path)) return Loc.T("この形式のファイルにはタグを書き込めません");
        DateTime modified;
        try { modified = File.GetLastWriteTimeUtc(path); }
        catch (Exception ex) { return ex.Message; }
        var error = Commit(path, values, false);
        if (error == null)
        {
            // 消した項目が本当に消えたか確かめる（形式によっては消せない）。数字の項目は 0 を書いてもう一度
            var cleared = values.Where(kv => kv.Value.Trim().Length == 0).Select(kv => kv.Key).ToList();
            if (cleared.Count > 0)
            {
                bool Left(Dictionary<TagField, string> now, TagField f) => now.TryGetValue(f, out var v) && v.Length > 0 && v != "0";
                var now = Read(path, cleared);
                var retry = cleared.Where(f => Left(now, f) && f is TagField.Year or TagField.Track or TagField.Rating).ToList();
                if (retry.Count > 0 && Commit(path, retry.ToDictionary(f => f, _ => ""), true) == null) now = Read(path, cleared);
                notCleared = cleared.Where(f => Left(now, f)).ToList();
            }
        }
        if (keepModified && error == null)
        {
            try { File.SetLastWriteTimeUtc(path, modified.AddTicks(1)); } catch { }
        }
        return error;
    }

    static string? Commit(string path, IReadOnlyDictionary<TagField, string> values, bool zeroForEmpty)
    {
        IPropertyStore? store = null;
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            int hr = SHGetPropertyStoreFromParsingName(Path.GetFullPath(path), IntPtr.Zero, GPS_READWRITE, ref iid, out store);
            if (hr < 0 || store == null) return Describe(hr);
            foreach (var (field, value) in values)
            {
                var key = KeyOf(field);
                var pv = Make(field, value, zeroForEmpty);
                try { hr = store.SetValue(ref key, ref pv); }
                finally { PropVariantClear(ref pv); }
                if (hr < 0) return Loc.F("「{0}」を書き込めませんでした（{1}）", Label(field), Describe(hr));
            }
            hr = store.Commit();
            if (hr < 0) return Describe(hr);
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        finally
        {
            if (store != null) Marshal.ReleaseComObject(store); // ファイルを閉じてから（日時を戻すのは呼び出し側）
        }
        return null;
    }

    static PropVariant Make(TagField f, string value, bool zeroForEmpty = false)
    {
        value = value.Trim();
        var pv = new PropVariant();
        if (value.Length == 0)
        {
            // 消す：ふつうは VT_EMPTY。消えなかった数字の項目は 0 を書く（FLAC の年など）
            if (zeroForEmpty && f is TagField.Year or TagField.Track or TagField.Rating) pv.VarType = VT_UI4;
            return pv;
        }
        switch (f)
        {
            case TagField.Year:
            case TagField.Track:
                if (!uint.TryParse(value, out var n) || n == 0) return pv;
                pv.VarType = VT_UI4;
                pv.Pointer = (IntPtr)(long)n;
                return pv;
            case TagField.Rating:
                if (!int.TryParse(value, out var stars) || stars <= 0) return pv;
                pv.VarType = VT_UI4;
                pv.Pointer = (IntPtr)(long)RatingOf(Math.Min(stars, 5));
                return pv;
        }
        if (IsVector(f))
        {
            var parts = IsMulti(f) ? SplitMulti(value) : [value];
            if (parts.Length == 0) return pv;
            Marshal.ThrowExceptionForHR(InitPropVariantFromStringVector(parts, (uint)parts.Length, out pv));
            return pv;
        }
        pv.VarType = VT_LPWSTR;
        pv.Pointer = Marshal.StringToCoTaskMemUni(value);
        return pv;
    }

    /// <summary>「A; B；C」を値ごとに分ける（同じ値は1つに）。</summary>
    public static string[] SplitMulti(string value)
        => value.Split([';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static string Describe(int hr) => (uint)hr switch
    {
        0x80070020 or 0x80030020 or 0x80070021 or 0x80030021 => Loc.T("ほかのアプリが使用中です（再生中・表示中など）"),
        0x80070005 or 0x80030005 => Loc.T("書き込みの権限がありません（読み取り専用・アクセス権など）"),
        0x80070002 or 0x80070003 or 0x80030002 or 0x80030003 => Loc.T("ファイルが見つかりません"),
        0x80070035 or 0x80070043 or 0x80070040 => Loc.T("接続できません"),
        0x80070070 => Loc.T("ディスクの空きが足りません"),
        _ => Loc.F("この形式・この項目は書き込めません（0x{0:X8}）", hr),
    };

    // ---------- Windows のプロパティ ----------

    const int GPS_READWRITE = 0x2;
    const ushort VT_LPWSTR = 31, VT_UI4 = 19;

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
    struct PropertyKey(string guid, uint id)
    {
        public Guid FormatId = new(guid);
        public uint PropertyId = id;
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

    [DllImport("ole32.dll")]
    static extern int PropVariantClear(ref PropVariant pv);

    [DllImport("propsys.dll", CharSet = CharSet.Unicode)]
    static extern int PropVariantToStringAlloc(ref PropVariant pv, out IntPtr psz);

    [DllImport("propsys.dll", CharSet = CharSet.Unicode)]
    static extern int InitPropVariantFromStringVector([In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] strings,
        uint count, out PropVariant pv);
}
