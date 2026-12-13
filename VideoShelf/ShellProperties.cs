using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace VideoShelf;

/// <summary>
/// エクスプローラーと同じ「プロパティ」画面を開く（ファイル・フォルダ。複数ならまとめて1つの画面）。
/// 開いたら「デジタル署名」タブを取り除く。Windows は MP4 などにもこのタブを付けるが、開くとファイル全体を読んで
/// 署名を確かめるため、NAS の大きな動画では数十秒固まる（その間は閉じることもできない）。動画・画像・音楽では使わないので出さない。
/// </summary>
static class ShellProperties
{
    const uint SHOP_FILEPATH = 0x2;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern bool SHObjectProperties(IntPtr hwnd, uint shopObjectType, string pszObjectName, string? pszPropertyPage);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr ILCreateFromPathW(string pszPath);

    [DllImport("shell32.dll")]
    static extern void ILFree(IntPtr pidl);

    [DllImport("shell32.dll")]
    static extern int SHGetSpecialFolderLocation(IntPtr hwnd, int csidl, out IntPtr ppidl);

    [DllImport("shell32.dll")]
    static extern int SHCreateDataObject(IntPtr pidlFolder, uint cidl, IntPtr[] apidl, IntPtr pdtInner, ref Guid riid, out IntPtr ppv);

    [DllImport("shell32.dll")]
    static extern int SHMultiFileProperties(IntPtr pdtobj, uint dwFlags);

    /// <summary>プロパティ画面を開く。存在しないパスは除く。開けなければ false。</summary>
    public static bool Show(Window owner, IReadOnlyList<string> paths)
    {
        var list = paths.Where(p => File.Exists(p) || Directory.Exists(p))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) return false;
        var hwnd = new WindowInteropHelper(owner).Handle;
        bool shown = list.Count == 1 ? SHObjectProperties(hwnd, SHOP_FILEPATH, list[0], null) : ShowMany(list);
        // プロパティ画面は Windows が別のスレッドで作る。出てきたら（すぐ）タブを取り除く
        if (shown) _ = Task.Run(RemoveSignatureTabs);
        return shown;
    }

    // ---------------- 「デジタル署名」タブを取り除く ----------------

    const uint PSM_REMOVEPAGE = 0x0400 + 102, PSM_GETTABCONTROL = 0x0400 + 116, TCM_GETITEMCOUNT = 0x1300 + 4, TCM_GETITEMW = 0x1300 + 60;
    const uint SMTO_ABORTIFHUNG = 0x2;

    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll")] static extern IntPtr FindResource(IntPtr module, IntPtr name, IntPtr type);
    [DllImport("kernel32.dll")] static extern IntPtr LoadResource(IntPtr module, IntPtr res);
    [DllImport("kernel32.dll")] static extern IntPtr LockResource(IntPtr data);
    [DllImport("kernel32.dll")] static extern uint SizeofResource(IntPtr module, IntPtr res);

    static string[]? s_signatureTitles;

    /// <summary>
    /// タブを読んでから取り除くまでを、1 つずつ行う（続けて開くと見張りが重なる。同時に「2 番目」を取り除くと、
    /// 片方は「デジタル署名」が消えた後の別のタブを取り除いてしまう）。
    /// </summary>
    static readonly object s_removeLock = new();

    /// <summary>「デジタル署名」タブの名前（Windows の表示言語のもの。cryptui.dll のダイアログ 145 の見出し）。</summary>
    static string[] SignatureTitles()
    {
        if (s_signatureTitles != null) return s_signatureTitles;
        var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "デジタル署名", "Digital Signatures" };
        try
        {
            // System32 のものを、データとしてだけ読む（実行しない。表示言語の見出しは Windows が言語ファイルから読む）
            var module = LoadLibraryEx(Path.Combine(Environment.SystemDirectory, "cryptui.dll"), IntPtr.Zero, 0x2 | 0x20);
            if (module != IntPtr.Zero)
            {
                try
                {
                    var res = FindResource(module, 145, 5 /* RT_DIALOG */);
                    if (res != IntPtr.Zero && DialogCaption(LockResource(LoadResource(module, res)), (int)SizeofResource(module, res)) is { Length: > 0 } caption)
                        titles.Add(caption);
                }
                finally { FreeLibrary(module); }
            }
        }
        catch { }
        return s_signatureTitles = [.. titles];
    }

    /// <summary>ダイアログの見出し（DLGTEMPLATE / DLGTEMPLATEEX）。読めなければ null。</summary>
    static string? DialogCaption(IntPtr data, int size)
    {
        if (data == IntPtr.Zero || size < 30 || size > 1 << 20) return null;
        var b = new byte[size];
        Marshal.Copy(data, b, 0, size);
        bool ex = BitConverter.ToUInt16(b, 0) == 1 && BitConverter.ToUInt16(b, 2) == 0xFFFF;
        int o = ex ? 26 : 18;
        for (int k = 0; k < 2; k++) // メニュー・クラス
        {
            if (o + 2 > size) return null;
            ushort w = BitConverter.ToUInt16(b, o);
            if (w == 0) o += 2;
            else if (w == 0xFFFF) o += 4;
            else { while (o + 2 <= size && BitConverter.ToUInt16(b, o) != 0) o += 2; o += 2; }
        }
        int start = o;
        while (o + 2 <= size && BitConverter.ToUInt16(b, o) != 0) o += 2;
        return o > start && o + 2 <= size ? Encoding.Unicode.GetString(b, start, o - start) : null;
    }

    /// <summary>このアプリの中のプロパティ画面から「デジタル署名」タブを取り除く（出てくるのを少しの間待つ）。</summary>
    static void RemoveSignatureTabs()
    {
        try
        {
            var titles = SignatureTitles();
            var sw = Stopwatch.StartNew();
            bool found = false;
            // 画面が出るまで待つ（ふつうは 1 秒以内。NAS でも数秒）。出てから少しの間は、タブが揃うのを待って見直す
            while (sw.ElapsedMilliseconds < 8000)
            {
                foreach (var sheet in PropertySheets())
                    if (RemoveTab(sheet, titles)) found = true;
                if (found && sw.ElapsedMilliseconds > 1000) break;
                Thread.Sleep(25);
            }
        }
        catch { }
    }

    /// <summary>このプロセスのプロパティ画面（Windows が作る、見えないスタブが持ち主のダイアログ）。</summary>
    internal static List<IntPtr> PropertySheets()
    {
        var list = new List<IntPtr>();
        uint me = (uint)Environment.ProcessId;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pid != me || !IsWindowVisible(h)) return true;
            var cls = new StringBuilder(64);
            GetClassName(h, cls, cls.Capacity);
            if (cls.ToString() != "#32770") return true;
            var owner = GetWindow(h, 4 /* GW_OWNER */);
            var ownerCls = new StringBuilder(64);
            if (owner != IntPtr.Zero) GetClassName(owner, ownerCls, ownerCls.Capacity);
            if (ownerCls.ToString() == "StubWindow32") list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>タブの名前の一覧（読めなければ空）。</summary>
    internal static List<string> TabTitles(IntPtr sheet)
    {
        var result = new List<string>();
        if (SendMessageTimeout(sheet, PSM_GETTABCONTROL, 0, 0, SMTO_ABORTIFHUNG, 1000, out var tab) == IntPtr.Zero || tab == IntPtr.Zero) return result;
        if (SendMessageTimeout(tab, TCM_GETITEMCOUNT, 0, 0, SMTO_ABORTIFHUNG, 1000, out var count) == IntPtr.Zero) return result;
        const int max = 256;
        var text = Marshal.AllocHGlobal(max * 2);
        var item = Marshal.AllocHGlobal(64);
        try
        {
            for (int i = 0; i < (int)count && i < 64; i++)
            {
                for (int k = 0; k < 64; k++) Marshal.WriteByte(item, k, 0);
                Marshal.WriteInt16(text, 0, 0);
                Marshal.WriteInt32(item, 0, 1 /* TCIF_TEXT */);
                Marshal.WriteIntPtr(item, IntPtr.Size == 8 ? 16 : 12, text);
                Marshal.WriteInt32(item, IntPtr.Size == 8 ? 24 : 16, max - 1);
                if (SendMessageTimeout(tab, TCM_GETITEMW, i, item, SMTO_ABORTIFHUNG, 1000, out _) == IntPtr.Zero) break;
                // コントロールが別の場所の文字列を返すこともある
                var p = Marshal.ReadIntPtr(item, IntPtr.Size == 8 ? 16 : 12);
                result.Add(Marshal.PtrToStringUni(p == IntPtr.Zero ? text : p) ?? "");
            }
        }
        finally { Marshal.FreeHGlobal(text); Marshal.FreeHGlobal(item); }
        return result;
    }

    /// <summary>「デジタル署名」タブがあれば取り除く。取り除いたら true。今選ばれているタブは取り除かない。</summary>
    static bool RemoveTab(IntPtr sheet, string[] titles)
    {
        lock (s_removeLock) return RemoveTabLocked(sheet, titles);
    }

    static bool RemoveTabLocked(IntPtr sheet, string[] titles)
    {
        var names = TabTitles(sheet);
        for (int i = names.Count - 1; i > 0; i--) // 0 は「全般」（最初に選ばれているタブ）
        {
            if (!titles.Contains(names[i].Trim(), StringComparer.OrdinalIgnoreCase)) continue;
            SendMessageTimeout(sheet, PSM_REMOVEPAGE, i, 0, SMTO_ABORTIFHUNG, 2000, out _);
            return true;
        }
        return false;
    }

    /// <summary>別々のフォルダにあるファイルもまとめて1つのプロパティ画面に（デスクトップ基準の絶対 PIDL で渡す）。</summary>
    static bool ShowMany(List<string> paths)
    {
        var pidls = new List<IntPtr>();
        IntPtr desktop = IntPtr.Zero, dataObject = IntPtr.Zero;
        try
        {
            foreach (var p in paths)
            {
                var pidl = ILCreateFromPathW(p);
                if (pidl != IntPtr.Zero) pidls.Add(pidl);
            }
            if (pidls.Count == 0) return false;
            if (SHGetSpecialFolderLocation(IntPtr.Zero, 0 /* CSIDL_DESKTOP */, out desktop) != 0) return false;
            var iid = new Guid("0000010e-0000-0000-C000-000000000046"); // IDataObject
            if (SHCreateDataObject(desktop, (uint)pidls.Count, pidls.ToArray(), IntPtr.Zero, ref iid, out dataObject) != 0) return false;
            return SHMultiFileProperties(dataObject, 0) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (dataObject != IntPtr.Zero) Marshal.Release(dataObject);
            if (desktop != IntPtr.Zero) ILFree(desktop);
            foreach (var p in pidls) ILFree(p);
        }
    }
}
