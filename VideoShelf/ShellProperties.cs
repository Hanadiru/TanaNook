using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace VideoShelf;

/// <summary>エクスプローラーと同じ「プロパティ」画面を開く（ファイル・フォルダ。複数ならまとめて1つの画面）。</summary>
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
        if (list.Count == 1) return SHObjectProperties(hwnd, SHOP_FILEPATH, list[0], null);
        return ShowMany(list);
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
