using System.Diagnostics;
using System.IO;

namespace VideoShelf;

/// <summary>
/// ffmpeg / ffprobe の場所。設定で指定した場所 → 見つからなければ自動で探す。
/// 自動で探すのは、exe と同じフォルダ・PATH（絶対パスのフォルダだけ）・よくあるインストール先
/// （winget・Program Files・Scoop・Chocolatey）。誰でも書き込めるドライブ直下のフォルダなどは探さない。
/// </summary>
public static class Ffmpeg
{
    public const string DownloadUrl = "https://ffmpeg.org/download.html";
    public const string WingetCommand = "winget install --id Gyan.FFmpeg -e";

    static readonly object Lock = new();
    static string _configured = "";
    static string? _ffmpeg, _ffprobe;
    static bool _resolved;

    /// <summary>使える ffmpeg.exe（無ければ null）。</summary>
    public static string? Path { get { EnsureResolved(); return _ffmpeg; } }

    /// <summary>使える ffprobe.exe（無ければ null）。ffmpeg と同じフォルダを優先する。</summary>
    public static string? ProbePath { get { EnsureResolved(); return _ffprobe; } }

    /// <summary>ffmpeg が使えるようになった・使えなくなった・場所が変わったとき（どのスレッドからでも）。</summary>
    public static event Action? Changed;

    /// <summary>設定の場所（空なら自動）を使って探し直す。</summary>
    public static void Configure(string? configured)
    {
        lock (Lock) _configured = configured?.Trim().Trim('"') ?? "";
        Resolve();
    }

    /// <summary>今の設定のまま探し直す（インストールした後など）。</summary>
    public static void Refresh() => Resolve();

    static void EnsureResolved()
    {
        if (!_resolved) Resolve();
    }

    static void Resolve()
    {
        string configured;
        lock (Lock) configured = _configured;
        var ffmpeg = Locate(configured, out _);
        var ffprobe = ffmpeg != null && File.Exists(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe"))
            ? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe")
            : AutoFind("ffprobe.exe");
        bool changed;
        lock (Lock)
        {
            changed = _resolved && !string.Equals(_ffmpeg, ffmpeg, StringComparison.OrdinalIgnoreCase);
            _ffmpeg = ffmpeg;
            _ffprobe = ffprobe;
            _resolved = true;
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>
    /// 指定の場所（空なら自動）から ffmpeg.exe を探す。configuredFound は、指定があってそこに見つかったか。
    /// 指定の場所に無いとき（ドライブが外れているなど）は自動で探したものを返す。
    /// </summary>
    public static string? Locate(string? configured, out bool configuredFound)
    {
        configuredFound = false;
        var c = configured?.Trim().Trim('"') ?? "";
        if (c.Length > 0 && IsUsableFile(c))
        {
            configuredFound = true;
            return System.IO.Path.GetFullPath(c);
        }
        return AutoFind("ffmpeg.exe");
    }

    /// <summary>ユーザーが指定する ffmpeg として受け付けるか（ドライブから始まるパスで、ffmpeg.exe という名前の実在するファイル）。</summary>
    public static bool IsUsableFile(string path)
    {
        try
        {
            return System.IO.Path.IsPathFullyQualified(path)
                && string.Equals(System.IO.Path.GetFileName(path), "ffmpeg.exe", StringComparison.OrdinalIgnoreCase)
                && File.Exists(path);
        }
        catch { return false; }
    }

    /// <summary>自動で探す場所（順番どおり）。</summary>
    public static IEnumerable<string> SearchFolders()
    {
        yield return AppContext.BaseDirectory;
        // 今のプロセスの PATH に加えて、ユーザー・PC の PATH も読む（起動した後にインストールしても見つかるように）
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            string path;
            try { path = Environment.GetEnvironmentVariable("PATH", target) ?? ""; } catch { continue; }
            foreach (var raw in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string d;
                try { d = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"')); } catch { continue; }
                if (!System.IO.Path.IsPathFullyQualified(d)) continue; // 「.」など今のフォルダからは探さない
                if (seen.Add(d)) yield return d;
            }
        }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (local.Length > 0) yield return System.IO.Path.Combine(local, "Microsoft", "WinGet", "Links");
        if (programFiles.Length > 0) yield return System.IO.Path.Combine(programFiles, "ffmpeg", "bin");
        if (profile.Length > 0) yield return System.IO.Path.Combine(profile, "scoop", "shims");
        if (programData.Length > 0) yield return System.IO.Path.Combine(programData, "chocolatey", "bin");
        // winget でインストールした場合の本体（Links が無いときのため）
        if (local.Length > 0)
        {
            var packages = System.IO.Path.Combine(local, "Microsoft", "WinGet", "Packages");
            List<string> found = [];
            try
            {
                if (Directory.Exists(packages))
                    foreach (var pkg in Directory.EnumerateDirectories(packages, "*FFmpeg*"))
                        foreach (var sub in Directory.EnumerateDirectories(pkg))
                            found.Add(System.IO.Path.Combine(sub, "bin"));
            }
            catch { }
            foreach (var f in found.OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)) yield return f;
        }
    }

    static string? AutoFind(string exe)
    {
        foreach (var dir in SearchFolders())
        {
            try
            {
                var p = System.IO.Path.Combine(dir, exe);
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    /// <summary>「ffmpeg version 7.1 …」の版の部分。ffmpeg として動かなければ null。</summary>
    public static string? Version(string exe)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-version");
            using var p = Process.Start(psi);
            if (p == null) return null;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return null; }
            if (!output.Wait(1000)) return null;
            var first = output.Result.Split('\n')[0].Trim();
            if (!first.StartsWith("ffmpeg version ", StringComparison.Ordinal)) return null;
            var v = first["ffmpeg version ".Length..];
            int sp = v.IndexOf(' ');
            return sp > 0 ? v[..sp] : v;
        }
        catch { return null; }
    }

    /// <summary>ffmpeg の入手ページをブラウザで開く。</summary>
    public static void OpenDownloadPage()
    {
        try { Process.Start(new ProcessStartInfo(DownloadUrl) { UseShellExecute = true }); } catch { }
    }
}
