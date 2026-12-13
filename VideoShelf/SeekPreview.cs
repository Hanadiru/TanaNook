using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VideoShelf;

/// <summary>
/// シークバーをドラッグしている間や、カーソルを乗せている間に出す、その位置の小さな画像を作る。
/// 目次のある形式（MP4・MKV・AVI・WMV など）で Windows が再生できるものは、Windows の再生機能で作る（音は出さない）。
/// ffmpeg は開くたびにファイル全体の区切りを読むことがあり、NAS の大きな MP4 では1枚に数秒〜十数秒かかるため。
/// 目次の無い形式（TS・MPG など）は Windows だとずれたり真っ黒になったりするので、ffmpeg で1枚だけ切り出す。
/// Windows で再生できない形式や、Windows で作れなかったときも ffmpeg で。
/// 同じ位置は覚えておき、ドラッグが速くても作るのは一度に1枚だけ（最後に求められた位置を次に作る）。
/// </summary>
public sealed class SeekPreview : IDisposable
{
    public const int FrameWidth = 320;
    const int MaxCached = 400;
    // 320×320 の JPEG はふつう 10 KB ほど。おかしな動画でも大きなものは受け取らない
    const int MaxFrameBytes = 2 * 1024 * 1024;
    // 覚えておく合計の上限（カーソルを乗せるだけで作るので、たまりやすい）
    const long MaxCacheBytes = 32L * 1024 * 1024;

    readonly string _path;
    readonly string? _ffmpeg;
    readonly bool _allowWindows;
    readonly bool _preferWindows;
    readonly double _step;
    // 覚えておくのは JPEG のまま（1枚 10 KB ほど）。表示するときだけ画素に戻す（画素のままだと 1枚 230 KB ほど）
    readonly Dictionary<int, byte[]?> _cache = [];
    long _cacheBytes;
    readonly CancellationTokenSource _cts = new();
    int? _wanted;
    bool _busy, _disposed;
    MediaPlayer? _mp;
    bool _mpFailed;

    /// <summary>画像ができた（または覚えていた）とき。時刻（秒）と画像。</summary>
    public event Action<double, BitmapSource>? FrameReady;

    /// <param name="allowWindows">ffmpeg が無いとき、Windows の再生機能で作ってよいか（Windows で再生できる形式だけ）。</param>
    public SeekPreview(string path, TimeSpan duration, string? ffmpeg, bool allowWindows)
    {
        _path = path;
        _ffmpeg = ffmpeg;
        _allowWindows = allowWindows;
        // ffmpeg が無ければ Windows しかない（目次の無い形式はずれることがあるが、時刻だけよりはよい）
        _preferWindows = allowWindows && (ffmpeg == null || !IsNoIndexFormat(path));
        // 長い動画でも作る枚数がふくらまないよう、だいたい 600 か所に分ける（短い動画は 1 秒ごと）
        _step = Math.Max(1, duration.TotalSeconds / 600);
    }

    public bool Available => _ffmpeg != null || _allowWindows && !_mpFailed;

    /// <summary>その位置の画像を求める（UI スレッドから）。できたら FrameReady で知らせる。</summary>
    public void Request(double seconds)
    {
        if (_disposed || !Available) return;
        int bucket = (int)Math.Round(Math.Max(0, seconds) / _step);
        if (_cache.TryGetValue(bucket, out var cached))
        {
            if (ToBitmap(cached) is { } bmp) FrameReady?.Invoke(bucket * _step, bmp);
            return;
        }
        _wanted = bucket;
        Pump();
    }

    async void Pump()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            while (!_disposed && _wanted is int bucket)
            {
                _wanted = null;
                if (_cache.ContainsKey(bucket)) continue;
                double at = bucket * _step;
                byte[]? frame = null;
                try
                {
                    if (_preferWindows && !_mpFailed) frame = await WindowsFrame(at);
                    // Windows を使わない形式、または Windows で開けなかった（映像が無い・時間切れ）ときは ffmpeg で
                    if (frame == null && (!_preferWindows || _mpFailed) && _ffmpeg != null && !_disposed)
                        frame = await Task.Run(() => FfmpegFrame(_ffmpeg, _path, at, _cts.Token));
                }
                catch { }
                if (_disposed) return;
                if (_cache.Count >= MaxCached || _cacheBytes + (frame?.Length ?? 0) > MaxCacheBytes) { _cache.Clear(); _cacheBytes = 0; }
                _cache[bucket] = frame;
                _cacheBytes += frame?.Length ?? 0;
                if (ToBitmap(frame) is { } bmp) FrameReady?.Invoke(at, bmp);
            }
        }
        finally { _busy = false; }
    }

    /// <summary>ffmpeg で1枚だけ切り出す（JPEG を標準出力で受け取る。ファイルは作らない）。</summary>
    static BitmapSource? ToBitmap(byte[]? jpeg)
    {
        if (jpeg == null) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(jpeg, false);
            bmp.EndInit();
            bmp.Freeze();
            return bmp.PixelWidth <= FrameWidth * 2 && bmp.PixelHeight <= FrameWidth * 2 ? bmp : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 目次（どこに何秒の映像があるか）が無い形式。ffmpeg でそのまま飛ぶと、目的の位置より後の区切り（キーフレーム）の
    /// 画像になることがあるので、少し手前に飛んでから目的の位置まで読み進める。
    /// </summary>
    static readonly HashSet<string> NoIndexFormats = new(StringComparer.OrdinalIgnoreCase) { ".ts", ".m2ts", ".mts", ".mpg", ".mpeg", ".vob", ".m2v" };

    internal static bool IsNoIndexFormat(string path) => NoIndexFormats.Contains(System.IO.Path.GetExtension(path));

    /// <summary>手前に飛ぶ秒数。区切りの間隔がこれより短ければ正しい位置になる（ふつうは 0.5〜数秒）。</summary>
    internal const double NoIndexLeadSeconds = 10;

    /// <summary>ffmpeg に渡す「飛ぶ位置」と「そこから読み進める秒数」（読み進めない形式は 0）。</summary>
    internal static (double Seek, double Skip) SeekPlan(string path, double at)
    {
        at = Math.Max(0, at);
        if (!IsNoIndexFormat(path)) return (at, 0);
        double seek = Math.Max(0, at - NoIndexLeadSeconds);
        return (seek, at - seek);
    }

    static byte[]? FfmpegFrame(string ffmpeg, string path, double at, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (seek, skip) = SeekPlan(path, at);
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
        };
        // -protocol_whitelist file: 動画の中に仕込まれた再生リストなどから、ネットや別のファイルを読みに行かせない
        foreach (var a in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-protocol_whitelist", "file",
                                  "-ss", seek.ToString("0.###", CultureInfo.InvariantCulture), "-i", path,
                                  // 手前に飛んだ分は、読み進めて捨てる（目次の無い形式だけ。ほかは 0）
                                  "-ss", skip.ToString("0.###", CultureInfo.InvariantCulture),
                                  "-map", "0:v:0", "-frames:v", "1", "-an", "-sn", "-dn",
                                  // 縦長・横長が極端でも 320×320 に収める（大きすぎる画像を作らない）
                                  "-vf", $"scale={FrameWidth}:{FrameWidth}:force_original_aspect_ratio=decrease", "-f", "image2pipe", "-c:v", "mjpeg", "-q:v", "5", "pipe:1" })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        if (p == null) return null;
        try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        p.StandardInput.Close();
        _ = p.StandardError.ReadToEndAsync(CancellationToken.None);
        using var reg = token.Register(() => { try { p.Kill(true); } catch { } });
        var ms = new MemoryStream();
        var read = Task.Run(() =>
        {
            var buf = new byte[81920];
            int n;
            while ((n = p.StandardOutput.BaseStream.Read(buf, 0, buf.Length)) > 0)
            {
                if (ms.Length + n > MaxFrameBytes) { try { p.Kill(true); } catch { } return; }
                ms.Write(buf, 0, n);
            }
        });
        if (!p.WaitForExit(10_000))
        {
            try { p.Kill(true); } catch { }
            return null;
        }
        if (!read.Wait(2000)) return null; // 読み終わっていないものは使わない
        token.ThrowIfCancellationRequested();
        if (p.ExitCode != 0 || ms.Length == 0 || ms.Length > MaxFrameBytes) return null;
        return ms.ToArray();
    }

    /// <summary>Windows の再生機能で（再生はせず、音も出さずに）その位置の絵を描く。</summary>
    async Task<byte[]?> WindowsFrame(double at)
    {
        if (_mpFailed) return null;
        if (_mp == null)
        {
            var mp = new MediaPlayer { ScrubbingEnabled = true, IsMuted = true, Volume = 0 };
            var opened = new TaskCompletionSource<bool>();
            mp.MediaOpened += (_, _) => opened.TrySetResult(true);
            mp.MediaFailed += (_, _) => opened.TrySetResult(false);
            mp.Open(new Uri(_path));
            mp.Pause();
            _mp = mp;
            var done = await Task.WhenAny(opened.Task, Task.Delay(8000));
            if (_disposed) return null;
            if (done != opened.Task || !opened.Task.Result || mp.NaturalVideoWidth <= 0 || mp.NaturalVideoHeight <= 0)
            {
                _mpFailed = true;
                mp.Close();
                _mp = null;
                return null;
            }
        }
        _mp.Position = TimeSpan.FromSeconds(at);
        await Task.Delay(180); // 止めたまま位置を変えると、少し後にその位置の絵になる
        if (_disposed || _mp == null) return null;
        // 320×320 に収める
        double aspect = (double)_mp.NaturalVideoWidth / _mp.NaturalVideoHeight;
        int w = aspect >= 1 ? FrameWidth : Math.Max(2, (int)Math.Round(FrameWidth * aspect));
        int h = aspect >= 1 ? Math.Max(2, (int)Math.Round(FrameWidth / aspect)) : FrameWidth;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, w, h));
            dc.DrawVideo(_mp, new Rect(0, 0, w, h));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new JpegBitmapEncoder { QualityLevel = 80 };
        enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(rtb, PixelFormats.Bgr24, null, 0)));
        using var jpg = new MemoryStream();
        enc.Save(jpg);
        return jpg.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _mp?.Close();
        _mp = null;
        _cache.Clear();
        _cacheBytes = 0;
    }
}
