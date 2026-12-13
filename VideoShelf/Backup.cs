using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace VideoShelf;

/// <summary>
/// アプリの状態をまるごと1つの zip にバックアップし、そこから元の状態に戻す。
/// 中身はデータフォルダの JSON 全部（設定・タブ・再生回数・お気に入り・削除候補・タイトル・内容キー・一覧キャッシュ）。
/// サムネイルは含めない（内容キー名で残っていて、無くても自動で作り直せるため）。
/// </summary>
public static class Backup
{
    public static readonly string Prefix = DataStore.Names[0] + "-backup-";
    /// <summary>今と旧名（MediaNook・VideoShelf）のバックアップのファイル名。復元・7つ残す数え方では同じに扱う。</summary>
    static readonly string[] Prefixes = DataStore.Names.Select(n => n + "-backup-").ToArray();

    /// <summary>フォルダの中のバックアップ（旧名のものも含む）。</summary>
    static IEnumerable<FileInfo> BackupFiles(string dir) =>
        Prefixes.SelectMany(p => new DirectoryInfo(dir).GetFiles(p + "*.zip"));
    const string ManifestName = "manifest.json";
    const string PendingName = "restore-pending.zip";

    public sealed class Manifest
    {
        public int Version { get; set; } = 1;
        public DateTime CreatedLocal { get; set; }
        public string Machine { get; set; } = "";
        public int Tabs { get; set; }
        public int LibraryItems { get; set; }
        /// <summary>動画の再生位置・再生済みの記録の数。</summary>
        public int PlaybackItems { get; set; }
        public List<string> Files { get; set; } = new();
    }

    /// <summary>バックアップに入れるデータファイル（一時ファイル・壊れたファイルの退避は除く）。</summary>
    static IEnumerable<string> DataFiles() =>
        Directory.EnumerateFiles(DataStore.Dir, "*.json")
                 .Where(p => !Path.GetFileName(p).Contains(".broken", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 今のデータを zip に書く。一時ファイルに書いて中身を読み直して確かめてから置き換えるので、
    /// 途中で失敗しても前のバックアップは壊れない。
    /// </summary>
    /// <param name="verify">false にすると中身が壊れていてもそのまま控える（復元前の控え用）。</param>
    public static string Create(string dir, string fileName, bool verify = true)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        var tmp = path + ".tmp";
        var files = DataFiles().ToList();
        AppSettings settings;
        LibraryFile library;
        try
        {
            settings = DataStore.LoadFrom<AppSettings>(DataStore.PathOf(DataStore.SettingsFileName));
            library = DataStore.LoadFrom<LibraryFile>(DataStore.PathOf(DataStore.LibraryFileName));
        }
        catch when (!verify)
        {
            settings = new AppSettings();
            library = new LibraryFile();
        }
        var manifest = new Manifest
        {
            CreatedLocal = DateTime.Now,
            Machine = Environment.MachineName,
            Tabs = settings.Tabs.Count,
            LibraryItems = library.Items.Count,
            PlaybackItems = library.Items.Values.Count(e => e.ResumeSeconds > 0 || e.Watched),
            Files = files.Select(Path.GetFileName).ToList()!,
        };

        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            foreach (var f in files)
            {
                var entry = zip.CreateEntry(Path.GetFileName(f), CompressionLevel.Optimal);
                using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var dst = entry.Open();
                src.CopyTo(dst);
            }
            using var m = zip.CreateEntry(ManifestName).Open();
            JsonSerializer.Serialize(m, manifest, new JsonSerializerOptions { WriteIndented = true });
        }

        try
        {
            if (verify) Inspect(tmp); // 読み直して設定と再生回数が読めることを確かめる
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
        File.Move(tmp, path, overwrite: true);
        return path;
    }

    /// <summary>毎日の自動バックアップを残す数（使った日ごとに1つ。8つ目ができたら一番古い日のものを消す）。</summary>
    public const int KeepDays = 7;

    /// <summary>毎日の自動バックアップのファイル名か（TanaNook-backup-年月日.zip。旧名 MediaNook-backup-・VideoShelf-backup- も）。手動・復元前の控えは含まない。</summary>
    public static bool IsDaily(string fileName) => DailyDate(fileName) != null;

    /// <summary>毎日の自動バックアップなら、その日付（年月日の8桁）。違えば null。</summary>
    static string? DailyDate(string fileName)
    {
        foreach (var prefix in Prefixes)
        {
            if (fileName.Length == prefix.Length + 8 + 4
                && fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                && fileName.AsSpan(prefix.Length, 8).IndexOfAnyExceptInRange('0', '9') < 0)
                return fileName.Substring(prefix.Length, 8);
        }
        return null;
    }

    /// <summary>
    /// 毎日の自動バックアップを新しい日付から KeepDays 個だけ残し、それより古い日のものを消す。
    /// 日数ではなく個数で数えるので、何日も使わなかった後でも必ず KeepDays 個（作った数がそれ未満ならその全部）残る。
    /// 日付はファイル名で比べる（コピーなどで更新日時が変わっても順番が狂わない）。
    /// 手動のバックアップ・復元前の控えは数えず、消さない。
    /// </summary>
    public static void PruneDaily(string dir)
    {
        if (!Directory.Exists(dir)) return;
        // 旧名のものも合わせて日付で並べる（同じ日なら新しい名前の方を残す）
        var old = BackupFiles(dir)
            .Where(f => IsDaily(f.Name))
            .OrderByDescending(f => DailyDate(f.Name), StringComparer.Ordinal)
            .ThenBy(f => Array.FindIndex(Prefixes, p => f.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .Skip(KeepDays);
        foreach (var f in old) try { f.Delete(); } catch { }
    }

    /// <summary>フォルダの中で一番新しいバックアップ。</summary>
    public static FileInfo? Latest(string dir) =>
        Directory.Exists(dir)
            ? BackupFiles(dir).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()
            : null;

    /// <summary>バックアップの中身を確かめる。設定か再生回数が読めなければ例外。</summary>
    public static Manifest Inspect(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var settings = Read<AppSettings>(zip, DataStore.SettingsFileName)
                       ?? throw new InvalidDataException(Loc.T("設定（settings.json）が入っていません。"));
        var library = Read<LibraryFile>(zip, DataStore.LibraryFileName) ?? new LibraryFile();
        var manifest = Read<Manifest>(zip, ManifestName) ?? new Manifest
        {
            CreatedLocal = File.GetLastWriteTime(zipPath),
            Files = zip.Entries.Select(e => e.FullName).ToList(),
        };
        manifest.Tabs = settings.Tabs.Count;
        manifest.LibraryItems = library.Items.Count;
        manifest.PlaybackItems = library.Items.Values.Count(e => e.ResumeSeconds > 0 || e.Watched);
        return manifest;
    }

    /// <summary>バックアップから再生回数などだけを読む（統合インポート用）。</summary>
    public static LibraryFile ReadLibrary(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        return Read<LibraryFile>(zip, DataStore.LibraryFileName)
               ?? throw new InvalidDataException(Loc.T("再生回数（library.json）が入っていません。"));
    }

    /// <summary>1つのファイルの大きさの上限（展開後）。中身を極端に大きくした zip でメモリやディスクを使い切らないため。</summary>
    const long MaxEntryBytes = 1L << 30; // 1 GB

    static T? Read<T>(ZipArchive zip, string name) where T : class
    {
        var e = zip.GetEntry(name);
        if (e == null) return null;
        if (e.Length > MaxEntryBytes) throw new InvalidDataException(Loc.F("「{0}」が大きすぎます。", name));
        using var s = e.Open();
        return JsonSerializer.Deserialize<T>(s);
    }

    /// <summary>
    /// バックアップから戻してよいファイル名か。データフォルダの直下の「英数字・-・_・. の .json」だけ。
    /// 「..」・ドライブ指定（C:x.json）・代替データストリーム（a.json:b）などでデータフォルダの外に書かせない。
    /// </summary>
    static bool IsRestorableName(string name)
    {
        if (name.Length is 0 or > 128 || name == ManifestName) return false;
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.') || name.Contains("..")) return false;
        if (!name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return false;
        var full = Path.GetFullPath(Path.Combine(DataStore.Dir, name));
        return string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(DataStore.Dir).TrimEnd(Path.DirectorySeparatorChar),
                             StringComparison.OrdinalIgnoreCase);
    }

    // ---------- 復元（次の起動の最初に行う） ----------

    /// <summary>
    /// 復元を予約する。動いているアプリが終了時に書くデータで上書きしないよう、
    /// 実際の置き換えは次に起動したアプリが、今のアプリの終了を待ってから行う。
    /// </summary>
    public static void Schedule(string zipPath)
    {
        Inspect(zipPath);
        File.Copy(zipPath, DataStore.PathOf(PendingName), overwrite: true);
    }

    /// <summary>--wait-pid で渡された前のアプリが終わるまで待つ（最大 30 秒）。</summary>
    public static void WaitForPrevious(string[] args)
    {
        int i = Array.IndexOf(args, "--wait-pid");
        if (i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out var pid) && pid != Environment.ProcessId)
        {
            try
            {
                // 待つのは前の TanaNook だけ（ほかのプログラムの番号を渡されても待たない）
                using var p = Process.GetProcessById(pid);
                using var me = Process.GetCurrentProcess();
                if (string.Equals(p.ProcessName, me.ProcessName, StringComparison.OrdinalIgnoreCase)) p.WaitForExit(30_000);
            }
            catch { }
        }
    }

    /// <summary>新しいアプリを起動する（今のアプリの終了を待ってから復元させる）。</summary>
    public static void Relaunch()
    {
        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "TanaNook.exe");
        Process.Start(new ProcessStartInfo(exe, $"--wait-pid {Environment.ProcessId}") { UseShellExecute = false });
    }

    /// <summary>
    /// 起動直後に呼ぶ。予約された復元があれば、今のデータを「復元前」の控えに取ってから置き換える。
    /// 戻り値は結果の説明（復元しなかったら null）。
    /// </summary>
    public static string? ApplyPending(string[] args, string safetyDir)
    {
        var pending = DataStore.PathOf(PendingName);
        if (!File.Exists(pending)) return null;

        // 前のアプリが終わるまで待つ（終了時の保存と重ならないように）
        WaitForPrevious(args);

        try
        {
            var manifest = Inspect(pending);
            using (var check = ZipFile.OpenRead(pending))
            {
                // 戻せない名前・大きすぎるファイルが入っていたら、今のデータを消す前にやめる
                foreach (var e in check.Entries)
                {
                    if (e.FullName == ManifestName) continue;
                    if (!IsRestorableName(e.FullName)) throw new InvalidDataException(Loc.F("バックアップに戻せないファイル名が入っています（{0}）。", e.FullName));
                    if (e.Length > MaxEntryBytes) throw new InvalidDataException(Loc.F("「{0}」が大きすぎます。", e.FullName));
                }
            }
            string? safety = null;
            try { safety = Create(safetyDir, Loc.F("{0}{1:yyyyMMdd-HHmmss}-復元前.zip", Prefix, DateTime.Now), verify: false); } catch { }

            foreach (var f in DataFiles().Where(f => !f.EndsWith(PendingName, StringComparison.OrdinalIgnoreCase)))
                File.Delete(f);
            using (var zip = ZipFile.OpenRead(pending))
            {
                foreach (var e in zip.Entries)
                {
                    if (!IsRestorableName(e.FullName)) continue;
                    e.ExtractToFile(DataStore.PathOf(e.FullName), overwrite: true);
                }
            }
            File.Delete(pending);
            return Loc.F("バックアップ（{0:yyyy/MM/dd HH:mm}）の状態に戻しました。タブ {1} 個・記録 {2:N0} 件。", manifest.CreatedLocal, manifest.Tabs, manifest.LibraryItems)
                   + (safety != null ? Loc.F("\n復元前の状態は「{0}」に保存してあります。", Path.GetFileName(safety)) : "");
        }
        catch (Exception ex)
        {
            try { File.Move(pending, pending + $".failed-{DateTime.Now:yyyyMMddHHmmss}", true); } catch { }
            return Loc.T("復元できませんでした: ") + ex.Message;
        }
    }
}
