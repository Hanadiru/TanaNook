using System.IO;
using System.IO.Enumeration;

namespace VideoShelf;

public sealed class ScanResult
{
    public List<IndexEntry> Entries { get; } = new();
    public List<string> OfflineRoots { get; } = new();
    public int Hashed { get; set; }
    public int Failed { get; set; }
}

/// <summary>
/// 登録フォルダを走査して一覧キャッシュを更新する。
/// ・FileSystemEnumerable でディレクトリ列挙時にサイズ・更新日時も取得（ファイルごとの問い合わせなし＝NASでも速い）
/// ・パス／サイズ／更新日時が前回と同じなら内容キーを再利用（読み込みゼロ）
/// ・パスが変わっていても「ファイル名＋サイズ＋更新日時」が同じなら再利用（ドライブ引越し後もハッシュ不要）
/// ・それ以外（新規・変更）だけ部分ハッシュを計算
/// ・接続できないフォルダ（NASオフライン等）は前回のキャッシュをそのまま残す
/// </summary>
/// <summary>
/// 除外フォルダの判定。
/// ・「\」や「:」を含むもの → フルパス。そのフォルダとその中をすべて除く
/// ・フォルダ名だけ → どの階層でも、その名前のフォルダを除く（* と ? が使える）
/// </summary>
public sealed class ExcludeRules
{
    readonly List<string> _paths = new();   // 末尾の「\」なし
    readonly List<string> _names = new();

    public ExcludeRules(IEnumerable<string>? excludes)
    {
        foreach (var raw in excludes ?? [])
        {
            var x = raw?.Trim() ?? "";
            if (x.Length == 0) continue;
            if (IsPathRule(x))
            {
                var p = x.TrimEnd('\\', '/');
                // 「\」だけなど、空になる指定は無視（全部の NAS パスに当たってしまうため）。「D:」はドライブ全体
                if (p.Length >= 2) _paths.Add(p);
            }
            else _names.Add(x);
        }
    }

    public static bool IsPathRule(string x) => x.Contains('\\') || x.Contains('/') || x.Contains(':');

    public bool IsEmpty => _paths.Count == 0 && _names.Count == 0;

    /// <summary>フォルダ（フルパスとフォルダ名）を除くか。</summary>
    public bool ExcludesDirectory(string fullPath, ReadOnlySpan<char> name)
    {
        foreach (var n in _names)
            if (FileSystemName.MatchesSimpleExpression(n, name, ignoreCase: true)) return true;
        return ExcludesPath(fullPath);
    }

    /// <summary>このパス（フォルダ）がフルパスの除外に入るか。</summary>
    public bool ExcludesPath(string path)
    {
        foreach (var p in _paths)
            if (path.Equals(p, StringComparison.OrdinalIgnoreCase)
                || (path.Length > p.Length && path.StartsWith(p, StringComparison.OrdinalIgnoreCase)
                    && path[p.Length] == '\\'))
                return true;
        return false;
    }

    /// <summary>ファイルが除外フォルダの中にあるか（接続できないときに前回の情報から除くのに使う）。</summary>
    public bool ExcludesFile(string filePath)
    {
        if (IsEmpty) return false;
        var dir = System.IO.Path.GetDirectoryName(filePath);
        if (string.IsNullOrEmpty(dir)) return false;
        if (ExcludesPath(dir)) return true;
        if (_names.Count == 0) return false;
        foreach (var part in dir.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            foreach (var n in _names)
                if (FileSystemName.MatchesSimpleExpression(n, part, ignoreCase: true)) return true;
        return false;
    }
}

public static class Scanner
{
    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".avi", ".mov", ".wmv", ".asf", ".flv", ".f4v", ".webm",
        ".mpg", ".mpeg", ".m2v", ".ts", ".m2ts", ".mts", ".3gp", ".3g2", ".vob", ".ogv",
        ".rm", ".rmvb", ".divx",
    };

    readonly record struct FoundFile(string Path, long Size, long MtimeTicks);

    public static async Task<ScanResult> ScanAsync(
        IReadOnlyList<string> roots, IndexFile old, IProgress<string>? progress, CancellationToken ct,
        HashSet<string>? extensions = null, IReadOnlyList<string>? excludes = null)
    {
        var rules = new ExcludeRules(excludes);
        var byPath = new Dictionary<string, IndexEntry>(StringComparer.OrdinalIgnoreCase);
        var bySignature = new Dictionary<(string Name, long Size, long Mtime), string>();
        foreach (var e in old.Entries)
        {
            byPath.TryAdd(e.Path, e);
            bySignature.TryAdd(Signature(e.Path, e.Size, e.MtimeUtcTicks), e.Key);
        }

        progress?.Report(Loc.T("フォルダを列挙中..."));
        // フォルダごとに並列で列挙（NAS とローカルが混在しても遅い方に引きずられない）
        var exts = extensions ?? VideoExtensions;
        var found = await Task.WhenAll(roots.Select(r => Task.Run(() => Enumerate(r, exts, rules, ct), ct)));

        var result = new ScanResult();
        var toHash = new List<IndexEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // フォルダ登録が入れ子でも二重に数えない

        for (int i = 0; i < roots.Count; i++)
        {
            var files = found[i];
            if (files == null)
            {
                // 接続できない → 前回の情報を残す
                result.OfflineRoots.Add(roots[i]);
                var prefix = AsPrefix(roots[i]);
                foreach (var e in old.Entries)
                    if (e.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !rules.ExcludesFile(e.Path) && seen.Add(e.Path))
                        result.Entries.Add(e);
                continue;
            }

            foreach (var f in files)
            {
                if (!seen.Add(f.Path)) continue;
                var entry = new IndexEntry { Path = f.Path, Size = f.Size, MtimeUtcTicks = f.MtimeTicks };

                if (byPath.TryGetValue(f.Path, out var prev) && prev.Size == f.Size && prev.MtimeUtcTicks == f.MtimeTicks)
                    entry.Key = prev.Key;
                else if (bySignature.TryGetValue(Signature(f.Path, f.Size, f.MtimeTicks), out var key))
                    entry.Key = key;
                else
                    toHash.Add(entry);

                result.Entries.Add(entry);
            }
        }

        if (toHash.Count > 0)
        {
            int done = 0, failed = 0;
            progress?.Report(Loc.F("新規・変更ファイルを識別中 0/{0}", toHash.Count));
            await Parallel.ForEachAsync(toHash,
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                (e, _) =>
                {
                    try { e.Key = ContentHasher.Compute(e.Path); }
                    catch { Interlocked.Increment(ref failed); }
                    int n = Interlocked.Increment(ref done);
                    if (n % 10 == 0 || n == toHash.Count)
                        progress?.Report(Loc.F("新規・変更ファイルを識別中 {0}/{1}", n, toHash.Count));
                    return ValueTask.CompletedTask;
                });
            result.Entries.RemoveAll(e => e.Key.Length == 0);
            result.Hashed = toHash.Count - failed;
            result.Failed = failed;
        }

        return result;
    }

    static (string, long, long) Signature(string path, long size, long mtime)
        => (System.IO.Path.GetFileName(path).ToUpperInvariant(), size, mtime);

    static string AsPrefix(string root) => root.EndsWith('\\') ? root : root + "\\";

    /// <summary>フォルダ以下の対象ファイル（動画・画像・音楽）を列挙。接続できなければ null。</summary>
    static List<FoundFile>? Enumerate(string root, HashSet<string> extensions, ExcludeRules rules, CancellationToken ct)
    {
        try
        {
            if (!Directory.Exists(root)) return null;
            if (rules.ExcludesPath(root)) return new List<FoundFile>(); // フォルダごと除外

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
                BufferSize = 64 * 1024, // 1回の問い合わせで多くのエントリを取る（SMB の往復を減らす）
            };

            var enumerable = new FileSystemEnumerable<FoundFile>(root,
                (ref FileSystemEntry e) => new FoundFile(e.ToFullPath(), e.Length, e.LastWriteTimeUtc.UtcTicks),
                options)
            {
                ShouldIncludePredicate = (ref FileSystemEntry e) =>
                    !e.IsDirectory && extensions.Contains(System.IO.Path.GetExtension(e.FileName).ToString()),
            };
            // 除外フォルダの中には入らない（NAS でも中を列挙しないので速い）
            if (!rules.IsEmpty)
                enumerable.ShouldRecursePredicate = (ref FileSystemEntry e) => !rules.ExcludesDirectory(e.ToFullPath(), e.FileName);

            var list = new List<FoundFile>();
            foreach (var f in enumerable)
            {
                ct.ThrowIfCancellationRequested();
                list.Add(f);
            }
            // 「最初に見つかった場所」を毎回同じにするため、フォルダ内はパス順に固定
            list.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
            return list;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            return null; // 列挙中に切断された等
        }
    }
}
