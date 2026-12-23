using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

// Windows の部品（winmm.dll など）は System32 からだけ読む。exe と同じフォルダに置かれた同名の偽の DLL を読まないように
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace VideoShelf;

/// <summary>
/// エクスプローラーを開く。名前だけで起動すると、exe と同じフォルダや今のフォルダにある同名のファイルが先に使われるので、
/// 必ず Windows フォルダのものをフルパスで起動する。
/// </summary>
static class Explorer
{
    static string Exe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    /// <summary>フォルダを開く。</summary>
    public static void Open(string folder) => Start($"\"{folder}\"");

    /// <summary>ファイルのあるフォルダを開いて、そのファイルを選んだ状態にする。</summary>
    public static void Select(string file) => Start($"/select,\"{file}\"");

    static void Start(string arguments)
    {
        using var p = Process.Start(new ProcessStartInfo(Exe, arguments) { UseShellExecute = false });
    }
}
