using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VideoShelf;

/// <summary>
/// サムネイルの取得とキャッシュ。
///  1) メモリ（直近 MaxInMemory 件、LRU）
///  2) ディスク（thumbs\xx\{内容キー}.jpg）… 内容キー名なので、ファイルを移動しても再生成不要
///  3) 生成（Windows シェルのサムネイル → ダメなら ffmpeg）
/// 要求は「後から来たものを先に処理（LIFO）」するので、今見えている行が優先される。
/// 見えている分の生成が済んで手が空いたら、まだ作っていない動画のサムネイルを一覧順にまとめて作る（先読み）。
/// </summary>
public sealed class ThumbnailService
{
    const int ThumbWidth = 480;   // ディスクに保存する幅（「特大」表示でも粗くならない幅）
    const int MinInMemory = 150;  // 上限が小さくても、画面に見えている分は捨てない

    /// <summary>表示用にメモリへ置くサムネイルの上限（バイト）。件数ではなく大きさで数える（特大表示でも膨らまない）。</summary>
    long _memoryBudget = 256L * 1024 * 1024;
    long _memoryUsed;
    readonly Dictionary<VideoItem, long> _lruBytes = new();

    /// <summary>画面表示用にデコードする幅（表示サイズ × DPI）。メモリ節約のため必要な分だけ。</summary>
    static volatile int _decodeWidth = 320;

    static ThumbnailService? _instance;
    public static ThumbnailService Instance => _instance ??= new ThumbnailService(Application.Current.Dispatcher);

    readonly Dispatcher _ui;
    // 依頼番号つき。取り消された（番号が変わった）依頼は読み込まない
    readonly WorkStack<(VideoItem Item, int Ticket)> _loadQueue = new();
    readonly WorkStack<(VideoItem Item, int Ticket)> _generateQueue = new();
    readonly LinkedList<VideoItem> _lru = new();
    readonly Dictionary<VideoItem, LinkedListNode<VideoItem>> _lruNodes = new();

    // ---- 先読み（まとめて作成） ----
    readonly Queue<VideoItem> _prefetch = new();      // lock(_prefetch)
    int _prefetchVersion;
    int _prefetchTotal, _prefetchDone;
    int _progressPosted;
    /// <summary>先読みの進み具合（作成済み, 作成する数）。UI スレッドで通知。両方 0 なら完了・停止。</summary>
    public event Action<int, int>? PrefetchProgress;

    // 生成中の内容キー → 出来上がったら表示に渡す項目（同じ動画を2つのスレッドで作らない）
    readonly Dictionary<string, List<VideoItem>> _generating = new(); // lock(_generating)

    ThumbnailService(Dispatcher ui)
    {
        _ui = ui;
        for (int i = 0; i < 2; i++) StartWorker(LoadLoop, ApartmentState.MTA, "thumb-load");
        for (int i = 0; i < 3; i++) StartWorker(GenerateLoop, ApartmentState.STA, "thumb-gen"); // シェルのサムネイルは STA 推奨
    }

    /// <summary>
    /// 先読みする動画を差し替える（UI スレッドから。並べた順に作る）。空なら停止。
    /// キャッシュ済みのものはバックグラウンドで除外してから数える。
    /// </summary>
    public void Prefetch(IReadOnlyList<VideoItem> items)
    {
        int version = Interlocked.Increment(ref _prefetchVersion);
        lock (_prefetch) _prefetch.Clear();
        if (items.Count == 0) { PostProgress(force: true, 0, 0); return; }

        Task.Run(() =>
        {
            var seen = new HashSet<string>();
            var todo = new List<VideoItem>();
            foreach (var item in items)
            {
                if (version != _prefetchVersion) return;
                if (!seen.Add(item.Key)) continue;
                var file = CachePath(item.Key);
                if (File.Exists(file) || FailedBefore(file, item.Path)) continue;
                todo.Add(item);
            }
            lock (_prefetch)
            {
                if (version != _prefetchVersion) return;
                foreach (var item in todo) _prefetch.Enqueue(item);
                _prefetchTotal = todo.Count;
                _prefetchDone = 0;
            }
            PostProgress(force: true);
            for (int i = 0; i < Math.Min(todo.Count, 3); i++) _generateQueue.Wake();
        });
    }

    void PostProgress(bool force, int? done = null, int? total = null)
    {
        // 頻繁に UI を更新しない（前回の通知が処理されるまで次を送らない）
        if (!force && Interlocked.Exchange(ref _progressPosted, 1) == 1) return;
        _ui.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _progressPosted, 0);
            int d, t;
            lock (_prefetch)
            {
                d = done ?? _prefetchDone;
                t = total ?? _prefetchTotal;
            }
            PrefetchProgress?.Invoke(d, t);
        });
    }

    bool TryTakePrefetch(out VideoItem item, out int version)
    {
        lock (_prefetch)
        {
            version = _prefetchVersion;
            return _prefetch.TryDequeue(out item!);
        }
    }

    void PrefetchCompleted(int version)
    {
        bool finished;
        lock (_prefetch)
        {
            if (version != _prefetchVersion) return;
            _prefetchDone++;
            finished = _prefetchDone >= _prefetchTotal;
        }
        PostProgress(force: finished);
    }

    public bool HasFfmpeg => Ffmpeg.Path != null;
    public string? FfmpegPath => Ffmpeg.Path;

    static void StartWorker(Action loop, ApartmentState apartment, string name)
    {
        var t = new Thread(() => loop()) { IsBackground = true, Name = name, Priority = ThreadPriority.BelowNormal };
        t.SetApartmentState(apartment);
        t.Start();
    }

    public static string CachePath(string key)
    {
        // 内容キーは16進の文字だけ。それ以外（壊れた・書き換えられたデータ）はファイル名に使わない
        // （「..\」などでサムネイルのフォルダの外に書いたり消したりしないため）
        if (!DataStore.IsHexKey(key)) key = DataStore.HashName(key);
        return System.IO.Path.Combine(DataStore.ThumbDir, key[..2], key + ".jpg");
    }

    /// <summary>UI スレッドから呼ばれる。</summary>
    public void Request(VideoItem item) => _loadQueue.Push((item, item.ThumbTicket));

    /// <summary>表示サイズが変わったとき（UI スレッド）。メモリ上の画像を捨てて新しい解像度で読み直す。</summary>
    public void SetDecodeWidth(int pixels)
    {
        pixels = Math.Clamp(pixels, 64, ThumbWidth);
        if (pixels == _decodeWidth) return;
        _decodeWidth = pixels;
        ReleaseAll();
    }

    /// <summary>メモリの上限を変える（UI スレッド）。0 以下は無制限。</summary>
    public void SetMemoryBudget(int megabytes)
    {
        _memoryBudget = megabytes <= 0 ? long.MaxValue : Math.Clamp(megabytes, 64, 4096) * 1024L * 1024;
        Trim();
    }

    /// <summary>今メモリに置いているサムネイル（枚数, バイト）。</summary>
    public (int Count, long Bytes) MemoryUsage => (_lru.Count, _memoryUsed);

    void ReleaseAll()
    {
        foreach (var item in _lru.ToList()) item.ReleaseThumbnail();
        _lru.Clear();
        _lruNodes.Clear();
        _lruBytes.Clear();
        _memoryUsed = 0;
    }

    void Trim()
    {
        while (_lru.Count > MinInMemory && _memoryUsed > _memoryBudget)
        {
            var oldest = _lru.First!.Value;
            _lru.RemoveFirst();
            _lruNodes.Remove(oldest);
            if (_lruBytes.Remove(oldest, out var b)) _memoryUsed -= b;
            oldest.ReleaseThumbnail();
        }
    }

    /// <summary>作成失敗の印の版。1 = RAW の中の JPEG プレビューも試した（それより前の印の RAW は作り直す）。</summary>
    const byte FailVersion = 1;

    /// <summary>
    /// 作れなかった印をすべて消す（ffmpeg を使えるようになったときなど。次に表示したときに作り直す）。
    /// </summary>
    public static int ForgetFailures()
    {
        int n = 0;
        try
        {
            if (!Directory.Exists(DataStore.ThumbDir)) return 0;
            foreach (var f in Directory.EnumerateFiles(DataStore.ThumbDir, "*.fail", SearchOption.AllDirectories))
                try { File.Delete(f); n++; } catch { }
        }
        catch { }
        return n;
    }

    /// <summary>以前サムネイルを作れなかった（もう挑戦しない）もの。</summary>
    static bool FailedBefore(string file, string path)
    {
        var f = new FileInfo(file + ".fail");
        return f.Exists && (f.Length >= 1 || !MediaKinds.IsRaw(path));
    }

    /// <summary>内容が変わった（内容キーが変わった）ファイルに、今のサムネイルを使い回す（タグだけ変えたときなど）。</summary>
    public static void CopyOnDisk(string oldKey, string newKey)
    {
        try
        {
            var src = CachePath(oldKey);
            var dst = CachePath(newKey);
            if (!File.Exists(src) || File.Exists(dst)) return;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dst)!);
            File.Copy(src, dst);
        }
        catch { }
    }

    /// <summary>画像（曲のアートワークなど）から、その内容キーのサムネイルを作って保存する。</summary>
    public static void StoreFromImage(string key, byte[] image)
    {
        try
        {
            if (Artwork.ToBitmap(image, ThumbWidth) is not { } bmp) return;
            var dest = CachePath(key);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
            if (SaveJpeg(bmp, dest)) File.Delete(dest + ".fail");
        }
        catch { }
    }

    /// <summary>指定した動画のサムネイル（と作成失敗の印）をディスクから消す。消した数を返す。</summary>
    public static int DeleteFromDisk(IEnumerable<string> keys)
    {
        int n = 0;
        foreach (var key in keys)
        {
            if (key.Length < 2) continue;
            var file = CachePath(key);
            try { if (File.Exists(file)) { File.Delete(file); n++; } } catch { }
            try { File.Delete(file + ".fail"); } catch { }
        }
        return n;
    }

    /// <summary>どのタブからも使われていないサムネイル（used に無い内容キー）を数える。バックグラウンドで呼ぶ。</summary>
    public static (List<string> Files, long Bytes) FindUnused(HashSet<string> used)
    {
        var files = new List<string>();
        long bytes = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(DataStore.ThumbDir, "*", SearchOption.AllDirectories))
            {
                var name = System.IO.Path.GetFileName(f);
                var dot = name.IndexOf('.');
                var key = dot > 0 ? name[..dot] : name;
                if (used.Contains(key)) continue;
                files.Add(f);
                try { bytes += new FileInfo(f).Length; } catch { }
            }
        }
        catch { }
        return (files, bytes);
    }

    /// <summary>ディスクのサムネイル（枚数, バイト）。バックグラウンドで呼ぶ。</summary>
    public static (int Count, long Bytes) DiskUsage()
    {
        int n = 0;
        long bytes = 0;
        try
        {
            foreach (var f in new DirectoryInfo(DataStore.ThumbDir).EnumerateFiles("*.jpg", SearchOption.AllDirectories))
            {
                n++;
                bytes += f.Length;
            }
        }
        catch { }
        return (n, bytes);
    }

    /// <summary>メモリ上の画像を手放す（ファイルを消す前など）。UI スレッドから呼ぶ。</summary>
    public void ReleaseKeys(HashSet<string> keys)
    {
        foreach (var item in _lru.Where(i => keys.Contains(i.Key)).ToList())
        {
            _lru.Remove(_lruNodes[item]);
            _lruNodes.Remove(item);
            if (_lruBytes.Remove(item, out var b)) _memoryUsed -= b;
            item.ReleaseThumbnail();
        }
    }

    /// <summary>ディスクキャッシュを削除し、表示中のものは作り直す。UI スレッドから呼ぶ。</summary>
    public void ClearCache()
    {
        ReleaseAll();
        try { Directory.Delete(DataStore.ThumbDir, recursive: true); } catch { }
        Directory.CreateDirectory(DataStore.ThumbDir);
    }

    void LoadLoop()
    {
        while (true)
        {
            var (item, ticket) = _loadQueue.Pop();
            if (item.ThumbTicket != ticket) continue; // 画面から外れて取り消された
            try
            {
                var file = CachePath(item.Key);
                if (File.Exists(file))
                {
                    var img = Decode(file);
                    if (img != null) { Deliver(item, img); continue; }
                }
                if (FailedBefore(file, item.Path)) continue; // 以前生成に失敗したもの
                _generateQueue.Push((item, ticket));
            }
            catch { }
        }
    }

    void GenerateLoop()
    {
        while (true)
        {
            // 画面に見えている分が最優先。なければ先読みを1つ
            if (_generateQueue.TryPop(out var request))
            {
                if (request.Item.ThumbTicket == request.Ticket) MakeThumbnail(request.Item, show: true);
            }
            else if (TryTakePrefetch(out var item, out int version))
            {
                MakeThumbnail(item, show: false);
                PrefetchCompleted(version);
            }
            else
            {
                _generateQueue.WaitForWork(TimeSpan.FromSeconds(1));
            }
        }
    }

    /// <summary>サムネイルをディスクに用意する（似ている写真を探す用。呼んだスレッドで作る）。</summary>
    public void EnsureOnDisk(VideoItem item) => MakeThumbnail(item, show: false);

    /// <summary>以前サムネイルを作れなかった画像か。</summary>
    public static bool HasFailed(VideoItem item) => FailedBefore(CachePath(item.Key), item.Path);

    /// <summary>サムネイルをディスクに作る。show なら出来たものを表示に渡す。</summary>
    void MakeThumbnail(VideoItem item, bool show)
    {
        var key = item.Key;
        lock (_generating)
        {
            if (_generating.TryGetValue(key, out var waiting))
            {
                // 他のスレッドが作成中 → 出来上がったら一緒に渡してもらう
                if (show) waiting.Add(item);
                return;
            }
            _generating[key] = show ? [item] : [];
        }

        var file = CachePath(key);
        bool ok = false;
        try
        {
            ok = File.Exists(file);
            if (!ok && !FailedBefore(file, item.Path))
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
                var source = item.Locations.FirstOrDefault(File.Exists);
                if (source != null) // null はオフライン。次回表示時に再挑戦
                {
                    ok = Generate(source, file);
                    if (!ok) File.WriteAllBytes(file + ".fail", [FailVersion]); // ファイルはあるが作れない → 毎回挑戦しない
                }
            }
        }
        catch { }

        List<VideoItem> deliverTo;
        lock (_generating)
        {
            deliverTo = _generating[key];
            _generating.Remove(key);
        }
        if (!ok || deliverTo.Count == 0) return;
        var img = Decode(file);
        if (img != null)
            foreach (var target in deliverTo) Deliver(target, img);
    }

    // 画面に渡すのを待っているサムネイル（lock）。1枚ずつ渡すと1枚ごとに画面の並べ直しが起きるので、まとめて渡す
    readonly List<(VideoItem Item, BitmapSource Image)> _toDeliver = [];
    bool _deliverPosted;

    void Deliver(VideoItem item, BitmapSource img)
    {
        lock (_toDeliver)
        {
            _toDeliver.Add((item, img));
            if (_deliverPosted) return;
            _deliverPosted = true;
        }
        _ui.BeginInvoke(DispatcherPriority.Background, DeliverPending);
    }

    void DeliverPending()
    {
        (VideoItem Item, BitmapSource Image)[] batch;
        lock (_toDeliver)
        {
            batch = [.. _toDeliver];
            _toDeliver.Clear();
            _deliverPosted = false;
        }
        foreach (var (item, img) in batch)
        {
            item.SetThumbnail(img);
            if (_lruNodes.TryGetValue(item, out var node)) _lru.Remove(node);
            _lruNodes[item] = _lru.AddLast(item);
            // 同じ画像を複数の項目で共有していても、数え方は1枚ずつ（多めに見積もる＝安全側）
            long bytes = (long)img.PixelWidth * img.PixelHeight * 4;
            if (_lruBytes.TryGetValue(item, out var old)) _memoryUsed -= old;
            _lruBytes[item] = bytes;
            _memoryUsed += bytes;
        }
        Trim();
    }

    static BitmapSource? Decode(string file)
    {
        try
        {
            var bytes = File.ReadAllBytes(file);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = _decodeWidth;
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    bool Generate(string source, string dest)
    {
        var shell = ShellThumbnail.Get(source, ThumbWidth);
        if (shell != null && SaveJpeg(shell, dest)) return true;
        // Windows が読めない RAW（新しいカメラの ARW など）は、中に入っている JPEG のプレビューから作る
        if (MediaKinds.IsRaw(source) && RawExif.PreviewImage(source, ThumbWidth * 2) is { } preview && SaveJpeg(preview, dest)) return true;
        return Ffmpeg.Path is { } ffmpeg && FfmpegThumbnail(ffmpeg, source, dest);
    }

    static bool SaveJpeg(BitmapSource src, string dest)
    {
        try
        {
            BitmapSource b = src;
            if (b.PixelWidth > ThumbWidth)
            {
                double s = (double)ThumbWidth / b.PixelWidth;
                b = new TransformedBitmap(b, new ScaleTransform(s, s));
            }
            if (b.Format != PixelFormats.Bgr24)
                b = new FormatConvertedBitmap(b, PixelFormats.Bgr24, null, 0);

            var enc = new JpegBitmapEncoder { QualityLevel = 85 };
            enc.Frames.Add(BitmapFrame.Create(b));
            var tmp = dest + ".tmp";
            using (var fs = File.Create(tmp)) enc.Save(fs);
            File.Move(tmp, dest, overwrite: true);
            return true;
        }
        catch { return false; }
    }

    static bool FfmpegThumbnail(string ffmpeg, string source, string dest)
    {
        var tmp = dest + ".part.jpg";
        // 冒頭の黒画面を避けるため 30秒地点 → 短い動画なら 3秒 → 0秒 の順で試す
        foreach (var seek in new[] { "30", "3", "0" })
        {
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
                var psi = new ProcessStartInfo(ffmpeg)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                };
                // -protocol_whitelist file: 動画の中に仕込まれた再生リストなどから、ネットや別のファイルを読みに行かせない
                foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file", "-ss", seek, "-i", source,
                                          "-frames:v", "1", "-vf", $"scale={ThumbWidth}:-2", "-q:v", "4",
                                          "-update", "1", "-y", tmp })
                    psi.ArgumentList.Add(a);

                using var p = Process.Start(psi)!;
                _ = p.StandardOutput.ReadToEndAsync();
                _ = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(60_000))
                {
                    try { p.Kill(true); } catch { }
                    continue;
                }
                if (p.ExitCode == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 0)
                {
                    File.Move(tmp, dest, overwrite: true);
                    return true;
                }
            }
            catch { }
        }
        try { File.Delete(tmp); } catch { }
        return false;
    }

}

/// <summary>Push したものを後入れ先出しで取り出すブロッキングキュー。</summary>
sealed class WorkStack<T>
{
    readonly Stack<T> _stack = new();
    readonly SemaphoreSlim _available = new(0);

    public void Push(T item)
    {
        lock (_stack) _stack.Push(item);
        _available.Release();
    }

    public T Pop()
    {
        _available.Wait();
        lock (_stack) return _stack.Pop();
    }

    /// <summary>待たずに取り出す（なければ false）。</summary>
    public bool TryPop(out T item)
    {
        if (!_available.Wait(0)) { item = default!; return false; }
        lock (_stack) { item = _stack.Pop(); return true; }
    }

    /// <summary>Push されるか、<see cref="Wake"/> されるか、時間切れまで待つ（取り出さない）。</summary>
    public void WaitForWork(TimeSpan timeout)
        => WaitHandle.WaitAny([_available.AvailableWaitHandle, _wake], timeout);

    readonly Semaphore _wake = new(0, int.MaxValue);

    /// <summary>待っているスレッドを1つ起こす（Push 以外の仕事ができたとき）。</summary>
    public void Wake() => _wake.Release();
}

/// <summary>Windows エクスプローラーと同じサムネイル（IShellItemImageFactory）。</summary>
static class ShellThumbnail
{
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx; public int cy; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? ppv);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr hObject);

    const int SIIGBF_THUMBNAILONLY = 0x08; // アイコンで代用しない

    public static BitmapSource? Get(string path, int size)
    {
        IShellItemImageFactory? factory = null;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory) != 0 || factory == null)
                return null;
            if (factory.GetImage(new SIZE { cx = size, cy = size }, SIIGBF_THUMBNAILONLY, out var hbm) != 0 || hbm == IntPtr.Zero)
                return null;
            try
            {
                var src = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally { DeleteObject(hbm); }
        }
        catch { return null; }
        finally
        {
            if (factory != null) Marshal.ReleaseComObject(factory);
        }
    }
}

static class Natural
{
    /// <summary>エクスプローラーと同じ「自然順」比較（2.mp4 &lt; 10.mp4）。</summary>
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int StrCmpLogicalW(string a, string b);
}
