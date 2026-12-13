using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace VideoShelf;

/// <summary>
/// 設定・再生回数・一覧キャッシュ・サムネイルの保存先。
/// 実行ファイルと同じ場所に「TanaNookData」フォルダがあればそこを使う（ポータブルモード）。
/// 無ければ %LOCALAPPDATA%\TanaNook を使う。
/// 旧名（MediaNook・VideoShelf）のときのフォルダしか無ければ、新しい名前に変えて引き継ぐ。
/// </summary>
public static class DataStore
{
    public const string SettingsFileName = "settings.json";
    public const string LibraryFileName = "library.json";
    public const string IndexFileName = "index.json";

    /// <summary>今と昔のアプリ名（新しい順）。データ・バックアップのフォルダ名に使う。Dir より前に置く（静的な初期化は上から順）。</summary>
    public static readonly string[] Names = ["TanaNook", "MediaNook", "VideoShelf"];

    public static string Dir { get; } = ResolveDir();
    // 480px 版。旧 320px 版（thumbs）は起動時に削除
    public static string ThumbDir { get; } = System.IO.Path.Combine(Dir, "thumbs480");

    static readonly object SaveLock = new();

    /// <summary>読めなかった（壊れていた）データファイルの名前。</summary>
    public static List<string> LoadFailures { get; } = new();

    /// <summary>復元の予約後は、終了までデータフォルダに書かない（復元する内容を上書きしないため）。</summary>
    public static volatile bool Frozen;

    static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    static readonly JsonSerializerOptions Compact = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    static string ResolveDir()
    {
        var dir = ResolveIn(AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(System.IO.Path.Combine(dir, "thumbs480"));
        var legacy = System.IO.Path.Combine(dir, "thumbs");
        if (Directory.Exists(legacy))
            Task.Run(() => { try { Directory.Delete(legacy, true); } catch { } });
        return dir;
    }

    /// <summary>
    /// データフォルダを決める（exeDir = 実行ファイルの場所、local = %LOCALAPPDATA%）。
    /// ポータブル用の「〇〇Data」が（旧名でも）あればそれ、無ければ %LOCALAPPDATA%\TanaNook。旧名のフォルダは今の名前に変えて引き継ぐ。
    /// </summary>
    public static string ResolveIn(string exeDir, string local)
    {
        var portable = Adopt(Names.Select(n => System.IO.Path.Combine(exeDir, n + "Data")).ToArray());
        return Directory.Exists(portable) ? portable : Adopt(Names.Select(n => System.IO.Path.Combine(local, n)).ToArray());
    }

    /// <summary>
    /// paths[0] が今の名前のフォルダ、残りが旧名のフォルダ（新しい旧名から順に）。
    /// 今の名前のフォルダが無く旧名のフォルダがあれば、最初に見つかったものを今の名前に変えて引き継ぐ。
    /// 旧版のアプリが動いていて変えられなければ、今回は旧名のフォルダをそのまま使う（次の起動でまた試す）。
    /// </summary>
    public static string Adopt(params string[] paths)
    {
        var current = paths[0];
        if (Directory.Exists(current)) return current;
        foreach (var legacy in paths.Skip(1))
        {
            if (!Directory.Exists(legacy)) continue;
            try { Directory.Move(legacy, current); return current; }
            catch { return legacy; }
        }
        return current;
    }

    public static string PathOf(string fileName) => System.IO.Path.Combine(Dir, fileName);

    /// <summary>内容キー（16進の文字だけ・2～64文字）か。</summary>
    public static bool IsHexKey(string? s) => s is { Length: >= 2 and <= 64 } && s.All(char.IsAsciiHexDigit);

    /// <summary>ファイル名に使ってよい ID か（英数字・-・_ だけ、1～64文字）。</summary>
    public static bool IsSafeId(string? s) => s is { Length: >= 1 and <= 64 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>ファイル名に使えない文字列を、16進32文字の名前に置き換える。</summary>
    public static string HashName(string s)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s ?? "")), 0, 16);

    /// <summary>アプリのデータを読む。壊れていたら退避してから空で始める（再生回数を上書きで失わないため）。</summary>
    public static T Load<T>(string fileName) where T : new()
    {
        var path = PathOf(fileName);
        try
        {
            return LoadFrom<T>(path);
        }
        catch (Exception)
        {
            try { File.Copy(path, path + $".broken-{DateTime.Now:yyyyMMddHHmmss}", true); } catch { }
            lock (LoadFailures) LoadFailures.Add(fileName);
            return new T();
        }
    }

    /// <summary>任意のファイルから読む（失敗時は例外）。</summary>
    public static T LoadFrom<T>(string path) where T : new()
    {
        if (!File.Exists(path)) return new T();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return JsonSerializer.Deserialize<T>(fs, Indented) ?? new T();
    }

    public static void Save<T>(string fileName, T value, bool compact = false)
        => SaveTo(PathOf(fileName), value, compact);

    /// <summary>一時ファイルに書いてから置き換える（途中で落ちても元ファイルが壊れない）。</summary>
    public static void SaveTo<T>(string path, T value, bool compact = false)
    {
        lock (SaveLock)
        {
            if (Frozen && path.StartsWith(Dir, StringComparison.OrdinalIgnoreCase)) return;
            var tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                JsonSerializer.Serialize(fs, value, compact ? Compact : Indented);
            }
            File.Move(tmp, path, overwrite: true);
        }
    }
}
