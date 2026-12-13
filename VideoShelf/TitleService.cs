using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace VideoShelf;

/// <summary>titles.json の中身。内容キー → タイトル（"" はタイトルタグなし）。</summary>
public sealed class TitleCache
{
    public int Version { get; set; } = 1;
    public Dictionary<string, string> Items { get; set; } = new();
}

/// <summary>
/// 動画のタイトルタグ（メタデータの Title）を読む。
///  - 画面に出た動画の分だけ、必要になったとき（ファイル名表示モード）に読む。
///  - 結果は内容キーごとに titles.json に保存するので、2回目以降・移動後・別タブでもファイルを開かない。
///  - Windows のプロパティ（エクスプローラーの「タイトル」と同じ）→ 取れなければ ffprobe（あれば）。
/// </summary>
public sealed class TitleService
{
    const string FileName = "titles.json";

    static TitleService? _instance;
    public static TitleService Instance => _instance ??= new TitleService(Application.Current.Dispatcher);

    readonly Dispatcher _ui;
    readonly Dictionary<string, string> _titles;              // lock(_titles)
    readonly HashSet<string> _pending = new();                // lock(_titles)
    readonly WorkStack<VideoItem> _queue = new();
    int _dirty;
    Timer? _saveTimer;

    TitleService(Dispatcher ui)
    {
        _ui = ui;
        _titles = DataStore.Load<TitleCache>(FileName).Items;
        for (int i = 0; i < 2; i++)
        {
            var t = new Thread(Loop) { IsBackground = true, Name = "title", Priority = ThreadPriority.BelowNormal };
            t.SetApartmentState(ApartmentState.STA); // シェルのプロパティハンドラは STA 推奨
            t.Start();
        }
    }

    /// <summary>キャッシュ済みならタイトルを返す（"" はタグなし）。UI スレッドから呼ぶ。</summary>
    public bool TryGet(string key, out string title)
    {
        lock (_titles) return _titles.TryGetValue(key, out title!);
    }

    /// <summary>まだ読んでいない動画のタイトルを読みに行く（後から来たものを先に＝見えている分が優先）。</summary>
    public void Request(VideoItem item)
    {
        lock (_titles)
        {
            if (_titles.ContainsKey(item.Key) || !_pending.Add(item.Key)) return;
        }
        _queue.Push(item);
    }

    void Loop()
    {
        while (true)
        {
            var item = _queue.Pop();
            string? title = null;
            bool reachable = false;
            try
            {
                var source = item.Locations.FirstOrDefault(File.Exists);
                if (source != null)
                {
                    reachable = true;
                    title = ReadShellTitle(source);
                    if (string.IsNullOrWhiteSpace(title) && Ffmpeg.ProbePath is { } ffprobe) title = ReadFfprobeTitle(ffprobe, source);
                }
            }
            catch { }

            title = title?.Trim() ?? "";
            lock (_titles)
            {
                _pending.Remove(item.Key);
                if (reachable) _titles[item.Key] = title;   // オフラインのときは覚えない（次に表示したとき再挑戦）
            }
            if (!reachable) continue;
            _ui.BeginInvoke(DispatcherPriority.Background, () => item.SetTitle(title));
            ScheduleSave();
        }
    }

    void ScheduleSave()
    {
        Interlocked.Exchange(ref _dirty, 1);
        // 読み終わりが続く間はまとめて、2秒静かになったら保存
        var timer = _saveTimer ??= new Timer(_ => Flush());
        timer.Change(2000, Timeout.Infinite);
    }

    /// <summary>未保存のタイトルを書き出す（終了時にも呼ぶ）。</summary>
    public void Flush()
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0) return;
        TitleCache snapshot;
        lock (_titles) snapshot = new TitleCache { Items = new Dictionary<string, string>(_titles) };
        try { DataStore.Save(FileName, snapshot, compact: true); } catch { }
    }

    /// <summary>終了時：作っていればまとめて保存。</summary>
    public static void FlushIfCreated() => _instance?.Flush();

    // ---------- Windows のプロパティ（System.Title） ----------

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropVariant
    {
        public ushort VarType;
        public ushort Reserved1, Reserved2, Reserved3;
        public IntPtr Pointer;
        public IntPtr Pointer2;
    }

    const ushort VT_LPWSTR = 31;
    const ushort VT_BSTR = 8;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bindCtx, int flags, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);

    [DllImport("ole32.dll")]
    static extern int PropVariantClear(ref PropVariant pv);

    static string? ReadShellTitle(string path)
    {
        IPropertyStore? store = null;
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, 0 /* GPS_DEFAULT */, ref iid, out store) != 0 || store == null)
                return null;
            // PKEY_Title = {F29F85E0-4FF9-1068-AB91-08002B27B3D9}, 2
            var key = new PropertyKey { FormatId = new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), PropertyId = 2 };
            if (store.GetValue(ref key, out var pv) != 0) return null;
            try
            {
                return pv.VarType is VT_LPWSTR or VT_BSTR && pv.Pointer != IntPtr.Zero
                    ? Marshal.PtrToStringUni(pv.Pointer)
                    : null;
            }
            finally { PropVariantClear(ref pv); }
        }
        catch { return null; }
        finally
        {
            if (store != null) Marshal.ReleaseComObject(store);
        }
    }

    // ---------- ffprobe（Windows が読めない形式用） ----------

    static string? ReadFfprobeTitle(string ffprobe, string path)
    {
        try
        {
            var psi = new ProcessStartInfo(ffprobe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            foreach (var a in new[] { "-v", "error", "-protocol_whitelist", "file", "-show_entries", "format_tags=title",
                                      "-of", "default=noprint_wrappers=1:nokey=1", path })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(15_000))
            {
                try { p.Kill(true); } catch { }
                return null;
            }
            var text = output.Result.Trim();
            return text.Length > 0 ? text.Split('\n')[0].Trim() : null;
        }
        catch { return null; }
    }
}
