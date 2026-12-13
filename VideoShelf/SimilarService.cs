using System.IO;
using System.Numerics;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VideoShelf;

/// <summary>画像の「見た目の指紋」（サムネイルから作る。内容キーごとに similar.json に保存）。</summary>
public sealed class SimilarEntry
{
    /// <summary>横方向の明るさの変化（64 ビット）。</summary>
    [JsonPropertyName("h")] public ulong H { get; set; }
    /// <summary>縦方向の明るさの変化（64 ビット）。</summary>
    [JsonPropertyName("v")] public ulong V { get; set; }
    /// <summary>縦横比 × 100。</summary>
    [JsonPropertyName("a")] public int Aspect { get; set; }
    /// <summary>比べられない（真っ黒・真っ白など模様が無い、サムネイルを作れない）。</summary>
    [JsonPropertyName("x"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Skip { get; set; }
}

public sealed class SimilarCache
{
    public int Version { get; set; } = 1;
    public Dictionary<string, SimilarEntry> Items { get; set; } = new();
}

/// <summary>
/// 似ている写真を探す。サムネイル（ディスクのキャッシュ）を小さく縮めて、明るさの変化の向きを 128 ビットの指紋にし、
/// 指紋の違うビット数が少ないものどうしを同じグループにする（連写・同じ構図・サイズ違いで保存したものなど）。
/// 指紋は裏のスレッドで作り、出来るたびに <see cref="Generation"/> を増やす。
/// </summary>
public sealed class SimilarService
{
    static SimilarService? _instance;
    public static SimilarService Instance => _instance ??= new SimilarService(Application.Current.Dispatcher);
    public static void FlushIfCreated() => _instance?.Flush();

    const string FileName = "similar.json";

    readonly Dispatcher _ui;
    readonly Dictionary<string, SimilarEntry> _items;   // lock(_items)
    readonly HashSet<string> _pending = new();           // lock(_items)
    readonly Queue<(VideoItem Item, int Tries)> _queue = new(); // lock(_items)
    readonly SemaphoreSlim _available = new(0);
    readonly DispatcherTimer _updated;
    DateTime _lastUpdated;
    int _dirty;
    Timer? _saveTimer;
    int _done, _total;

    /// <summary>指紋が増えるたびに増える番号（UI スレッド。まとめ表示の作り直しの目印）。</summary>
    public int Generation { get; private set; }
    /// <summary>しばらく指紋が増えたあと（作り直し用。調べている間も数秒おきに。UI スレッド）。</summary>
    public event Action? Updated;
    /// <summary>調べている途中の数（済んだ数・全体。UI スレッド）。全部済むと (n, n)。</summary>
    public event Action<int, int>? Progress;

    public bool Busy { get { lock (_items) return _pending.Count > 0; } }

    SimilarService(Dispatcher ui)
    {
        _ui = ui;
        _items = DataStore.Load<SimilarCache>(FileName).Items;
        _updated = new DispatcherTimer(TimeSpan.FromSeconds(1.2), DispatcherPriority.Background, (_, _) => RaiseUpdated(), ui);
        _updated.Stop();
        var t = new Thread(Loop) { IsBackground = true, Name = "similar", Priority = ThreadPriority.BelowNormal };
        t.Start();
    }

    void RaiseUpdated()
    {
        _updated.Stop();
        _lastUpdated = DateTime.UtcNow;
        Updated?.Invoke();
    }

    /// <summary>見た目が変わらないまま内容キーが変わったもの（タグだけ変えた画像）に、指紋を引き継ぐ。</summary>
    public void CopyEntry(string oldKey, string newKey)
    {
        lock (_items)
        {
            if (!_items.TryGetValue(oldKey, out var e) || _items.ContainsKey(newKey)) return;
            _items[newKey] = e;
        }
        ScheduleSave();
    }

    public bool TryGet(string key, out SimilarEntry entry)
    {
        lock (_items) return _items.TryGetValue(key, out entry!);
    }

    /// <summary>まだ指紋の無い画像を調べに行く（一覧の順に）。</summary>
    public void RequestAll(IReadOnlyList<VideoItem> items)
    {
        int added = 0;
        lock (_items)
        {
            if (_pending.Count == 0) { _done = 0; _total = 0; }
            foreach (var item in items)
            {
                if (!item.IsImage || _items.ContainsKey(item.Key) || !_pending.Add(item.Key)) continue;
                _queue.Enqueue((item, 0));
                added++;
            }
            _total += added;
        }
        if (added > 0)
        {
            _available.Release(added);
            Progress?.Invoke(_done, _total);
        }
    }

    void Loop()
    {
        while (true)
        {
            _available.Wait();
            (VideoItem Item, int Tries) work;
            lock (_items) work = _queue.Dequeue();
            var item = work.Item;
            SimilarEntry? entry = null;
            bool retry = false;
            try
            {
                var file = ThumbnailService.CachePath(item.Key);
                if (!File.Exists(file)) ThumbnailService.Instance.EnsureOnDisk(item);
                if (File.Exists(file)) entry = Compute(file);
                else if (ThumbnailService.HasFailed(item))
                    entry = new SimilarEntry { Skip = true }; // サムネイルを作れない画像は比べない
                else retry = work.Tries < 3 && item.Locations.Any(File.Exists); // ほかのスレッドが作成中など。オフラインなら次回
            }
            catch { }

            if (retry)
            {
                Thread.Sleep(200);
                lock (_items) _queue.Enqueue((item, work.Tries + 1));
                _available.Release();
                continue;
            }
            lock (_items)
            {
                _pending.Remove(item.Key);
                if (entry != null) _items[item.Key] = entry;
                _done++;
            }
            if (entry != null) ScheduleSave();
            _ui.BeginInvoke(DispatcherPriority.Background, () =>
            {
                int done, total; bool busy;
                lock (_items) { done = _done; total = _total; busy = _pending.Count > 0; }
                if (entry != null) Generation++;
                Progress?.Invoke(done, total);
                // 調べている間も数秒おきに並べ直す（最後は少し待ってから）
                if (!busy || DateTime.UtcNow - _lastUpdated > TimeSpan.FromSeconds(4)) { if (busy) RaiseUpdated(); else { _updated.Stop(); _updated.Start(); } }
                else if (!_updated.IsEnabled) _updated.Start();
            });
        }
    }

    /// <summary>サムネイルから指紋を作る。</summary>
    static SimilarEntry? Compute(string file)
    {
        var bytes = File.ReadAllBytes(file);
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.DecodePixelWidth = 72;
        bi.StreamSource = new MemoryStream(bytes);
        bi.EndInit();
        bi.Freeze();
        var gray = new FormatConvertedBitmap(bi, PixelFormats.Gray8, null, 0);
        int w = gray.PixelWidth, h = gray.PixelHeight;
        if (w < 9 || h < 9) return new SimilarEntry { Skip = true };
        var px = new byte[w * h];
        gray.CopyPixels(px, w, 0);

        // 9×9 のマスに平均して縮める
        const int N = 9;
        var cell = new double[N, N];
        for (int cy = 0; cy < N; cy++)
        {
            int y0 = cy * h / N, y1 = Math.Max(y0 + 1, (cy + 1) * h / N);
            for (int cx = 0; cx < N; cx++)
            {
                int x0 = cx * w / N, x1 = Math.Max(x0 + 1, (cx + 1) * w / N);
                long sum = 0;
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++) sum += px[y * w + x];
                cell[cy, cx] = (double)sum / ((y1 - y0) * (x1 - x0));
            }
        }

        // 模様の無い画像（真っ黒・真っ白・単色）はどれも同じ指紋になるので比べない
        double mean = 0, var = 0;
        foreach (var c in cell) mean += c;
        mean /= N * N;
        foreach (var c in cell) var += (c - mean) * (c - mean);
        if (Math.Sqrt(var / (N * N)) < 6) return new SimilarEntry { Skip = true };

        ulong hh = 0, vv = 0;
        int bit = 0;
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++, bit++)
            {
                if (cell[y, x] < cell[y, x + 1]) hh |= 1UL << bit;
                if (cell[y, x] < cell[y + 1, x]) vv |= 1UL << bit;
            }
        return new SimilarEntry { H = hh, V = vv, Aspect = (int)Math.Round(bi.PixelWidth * 100.0 / bi.PixelHeight) };
    }

    /// <summary>似ている度合いの段階 → 違ってよいビット数（128 ビット中）。</summary>
    public static int Threshold(int level) => level switch { 0 => 8, 2 => 22, _ => 14 };

    public static string LevelLabel(int level) => level switch { 0 => Loc.T("厳しめ"), 2 => Loc.T("ゆるめ"), _ => Loc.T("ふつう") };

    /// <summary>
    /// 1回の撮影の目印。同じフォルダの同じ名前の RAW と JPEG は同じ撮影として扱う
    /// （その違いは「RAW+JPEG」の表示切り替えで扱うので、似ている写真には数えない）。
    /// </summary>
    public static string ShotKey(VideoItem item)
        => MediaKinds.IsRaw(item.Path) || MediaKinds.IsJpeg(item.Path)
            ? "shot:" + Path.Combine(item.Folder, item.NameWithoutExtension).ToLowerInvariant()
            : item.Key;

    /// <summary>
    /// 似ているものどうしをグループにする（違う撮影が2つ以上あるグループだけ）。A と B、B と C が似ていれば A・B・C を1つに。
    /// 縦横比が大きく違うもの（横長と縦長など）は比べない。同じ名前の RAW と JPEG はいつも同じグループに入れ、
    /// その2つだけのグループは出さない（RAW と JPEG を両方表示しているとき）。
    /// </summary>
    public List<List<VideoItem>> Group(IReadOnlyList<VideoItem> items, int level)
    {
        var list = new List<VideoItem>(items.Count);
        var hs = new List<ulong>(items.Count);
        var vs = new List<ulong>(items.Count);
        var aspects = new List<int>(items.Count);
        lock (_items)
        {
            foreach (var item in items)
            {
                if (!item.IsImage || !_items.TryGetValue(item.Key, out var e) || e.Skip) continue;
                list.Add(item);
                hs.Add(e.H);
                vs.Add(e.V);
                aspects.Add(e.Aspect);
            }
        }
        int n = list.Count, limit = Threshold(level);
        var parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }

        // 総当たり（数千枚なら一瞬。数万枚でも裏で数秒以内）。見つけた組だけ集めてからつなぐ
        var H = hs.ToArray(); var V = vs.ToArray(); var A = aspects.ToArray();
        var pairs = new System.Collections.Concurrent.ConcurrentBag<(int, int)>();
        Parallel.For(0, n, i =>
        {
            ulong hi = H[i], vi = V[i];
            int ai = A[i];
            for (int j = i + 1; j < n; j++)
            {
                int aj = A[j];
                if (Math.Abs(ai - aj) * 100 > Math.Max(ai, aj) * 12) continue; // 縦横比が 12% 以上違う
                if (BitOperations.PopCount(hi ^ H[j]) + BitOperations.PopCount(vi ^ V[j]) <= limit) pairs.Add((i, j));
            }
        });
        void Union(int i, int j)
        {
            int a = Find(i), b = Find(j);
            if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b);
        }
        foreach (var (i, j) in pairs) Union(i, j);
        // 同じ撮影の RAW と JPEG は、見た目の指紋が多少違ってもつなぐ
        var shots = new Dictionary<string, int>();
        for (int i = 0; i < n; i++)
        {
            var shot = ShotKey(list[i]);
            if (shots.TryGetValue(shot, out var first)) Union(first, i);
            else shots[shot] = i;
        }
        var groups = new Dictionary<int, List<VideoItem>>();
        for (int i = 0; i < n; i++)
        {
            int r = Find(i);
            if (!groups.TryGetValue(r, out var g)) groups[r] = g = new List<VideoItem>();
            g.Add(list[i]);
        }
        return groups.Values.Where(g => g.Select(ShotKey).Distinct().Skip(1).Any()).ToList();
    }

    void ScheduleSave()
    {
        Interlocked.Exchange(ref _dirty, 1);
        var timer = _saveTimer ??= new Timer(_ => Flush());
        timer.Change(3000, Timeout.Infinite);
    }

    public void Flush()
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0) return;
        SimilarCache snapshot;
        lock (_items) snapshot = new SimilarCache { Items = new Dictionary<string, SimilarEntry>(_items) };
        try { DataStore.Save(FileName, snapshot, compact: true); } catch { }
    }
}
