using System.IO;

namespace VideoShelf;

/// <summary>
/// これまでに見つけたファイルの内容キーの控え（keys.json、全タブ共通）。
/// タブのフォルダを変えた・タブを閉じて作り直した・ドライブ文字や NAS の名前が変わった、などで
/// そのタブの一覧キャッシュに無いファイルが出てきても、ここにあればファイルを読まずに内容キーが分かる
/// （＝作成済みのサムネイル・再生回数・お気に入りがそのまま使われる）。
/// 照合は「パス＋サイズ＋更新日時」か、場所が変わっていれば「ファイル名＋サイズ＋更新日時」。
/// </summary>
public static class KnownKeys
{
    const string FileName = "keys.json";
    const int MaxEntries = 500_000;

    static readonly object Lock = new();
    static Dictionary<string, IndexEntry>? _byPath;   // lock(Lock)
    static bool _dirty;
    static Task? _loading;

    /// <summary>起動時に読み込みを始めておく（バックグラウンド）。</summary>
    public static void BeginLoad() => _loading ??= Task.Run(EnsureLoaded);

    static void EnsureLoaded()
    {
        lock (Lock)
        {
            if (_byPath != null) return;
            _byPath = new Dictionary<string, IndexEntry>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var e in DataStore.Load<IndexFile>(FileName).Entries)
                    if (e.Key.Length > 0) _byPath[e.Path] = e;
            }
            catch { }
        }
    }

    /// <summary>スキャンで使う控えの一覧（コピー）。</summary>
    public static List<IndexEntry> Snapshot()
    {
        EnsureLoaded();
        lock (Lock) return _byPath!.Values.ToList();
    }

    /// <summary>見つけたファイルを控えに加える（同じパスは新しい情報で上書き）。</summary>
    public static void Add(IEnumerable<IndexEntry> entries)
    {
        EnsureLoaded();
        lock (Lock)
        {
            foreach (var e in entries)
            {
                if (e.Key.Length == 0) continue;
                if (_byPath!.TryGetValue(e.Path, out var old) && old.Key == e.Key && old.Size == e.Size && old.MtimeUtcTicks == e.MtimeUtcTicks)
                    continue;
                _byPath[e.Path] = new IndexEntry { Path = e.Path, Size = e.Size, MtimeUtcTicks = e.MtimeUtcTicks, Key = e.Key };
                _dirty = true;
            }
        }
    }

    /// <summary>削除されたファイルを控えから外す。</summary>
    public static void Remove(IEnumerable<string> paths)
    {
        EnsureLoaded();
        lock (Lock)
            foreach (var p in paths)
                if (_byPath!.Remove(p)) _dirty = true;
    }

    /// <summary>変更があれば保存する。多すぎるときは、今どのタブにも無いものから減らす。</summary>
    public static void Save(ICollection<string> inUseKeys)
    {
        List<IndexEntry> list;
        lock (Lock)
        {
            if (_byPath == null || !_dirty) return;
            list = _byPath.Values.ToList();
            _dirty = false;
        }
        if (list.Count > MaxEntries)
        {
            list = list.OrderByDescending(e => inUseKeys.Contains(e.Key)).Take(MaxEntries).ToList();
            lock (Lock) _byPath = list.ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase);
        }
        try { DataStore.Save(FileName, new IndexFile { Entries = list }, compact: true); } catch { }
    }
}
