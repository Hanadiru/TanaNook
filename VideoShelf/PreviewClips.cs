using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace VideoShelf;

/// <summary>
/// Windows（MediaElement）で開けない動画のプレビュー用に、ffmpeg で短い動画（音なし・480p・H.264）を作って保存する。
/// 保存先はデータフォルダの previews（内容キー名なので、ファイルを移動しても作り直さない）。
/// 合計が LimitBytes（設定）を超えたら、使っていない順に消す。0 のときは保存せず、再生が終わったら消す（Discard）。
/// </summary>
public static class PreviewClips
{
    const int ClipSeconds = 12;
    const int ClipHeight = 480;

    /// <summary>保存しておく上限（バイト）。0 = 保存しない。設定から（ApplyLimit）。</summary>
    public static long LimitBytes { get; private set; } = 500L * 1024 * 1024;

    /// <summary>設定の上限を反映し、超えている分を裏で消す（起動時・設定変更時）。</summary>
    public static void ApplyLimit(int megabytes)
    {
        LimitBytes = Math.Max(0, megabytes) * 1024L * 1024;
        Task.Run(() => Prune(keep: null));
    }

    /// <summary>MediaElement では開けないと分かっている拡張子（最初から ffmpeg で作る）。</summary>
    static readonly HashSet<string> NotPlayable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flv", ".f4v", ".divx", ".webm", ".ogv", ".vob", ".m2v", ".rm", ".rmvb",
    };

    /// <summary>同時に動かす ffmpeg は1つ（NAS やCPUを占有しない）。</summary>
    static readonly SemaphoreSlim Gate = new(1, 1);

    public static string Dir { get; } = Path.Combine(DataStore.Dir, "previews");

    public static bool Available => ThumbnailService.Instance.FfmpegPath != null;

    public static bool IsKnownUnplayable(string path) => NotPlayable.Contains(Path.GetExtension(path));

    /// <summary>
    /// Windows で直接再生せず、作ったプレビュー用の映像（音なし）を使うべきか。裏のスレッドで呼ぶ（ファイルの先頭を読む）。
    /// ・拡張子から開けないと分かっている形式
    /// ・ASF / WMV で、映像が Windows Media 系（WMV・MPEG-4 v3 など）以外のもの。
    ///   Xvid・DivX の ASF は Windows が古い部品で再生しようとし、WMA 音声のデコーダーが
    ///   .NET の CET（シャドウスタック）保護に引っかかってアプリごと強制終了されるため、直接は開かない。
    /// </summary>
    public static bool NeedsClip(string path)
    {
        if (IsKnownUnplayable(path)) return true;
        var ext = Path.GetExtension(path);
        if (!ext.Equals(".asf", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".wmv", StringComparison.OrdinalIgnoreCase)) return false;
        var fourcc = AsfVideoFourCC(path);
        return fourcc == null || !SafeAsfVideo.Contains(fourcc);
    }

    /// <summary>ASF の中で Windows が自前で（新しい部品で）再生できる映像の種類。</summary>
    static readonly HashSet<string> SafeAsfVideo = new(StringComparer.OrdinalIgnoreCase)
    {
        "WMV1", "WMV2", "WMV3", "WMVA", "WVC1", "WVP2", "MSS1", "MSS2", "MP43", "MP42", "MPG4",
    };

    static readonly Guid AsfHeader = new("75B22630-668E-11CF-A6D9-00AA0062CE6C");
    static readonly Guid AsfStreamProperties = new("B7DC0791-A9B7-11CF-8EE6-00C00C205365");
    static readonly Guid AsfVideoMedia = new("BC19EFC0-5B4D-11CF-A8FD-00805F5C442B");

    /// <summary>ASF のヘッダーから最初の映像ストリームの FourCC を読む。読めなければ null。</summary>
    internal static string? AsfVideoFourCC(string path)
    {
        try
        {
            var buf = new byte[256 * 1024];
            int len;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                len = 0;
                int n;
                while (len < buf.Length && (n = fs.Read(buf, len, buf.Length - len)) > 0) len += n;
            }
            if (len < 30 || new Guid(buf.AsSpan(0, 16)) != AsfHeader) return null;
            long headerSize = BitConverter.ToInt64(buf, 16);
            long end = Math.Min(len, headerSize);
            long pos = 30; // GUID + サイズ + 子の数 + 予約
            while (pos + 24 <= end)
            {
                var id = new Guid(buf.AsSpan((int)pos, 16));
                long size = BitConverter.ToInt64(buf, (int)pos + 16);
                if (size < 24 || pos + size > end) break;
                if (id == AsfStreamProperties && size >= 24 + 54)
                {
                    int d = (int)pos + 24;
                    if (new Guid(buf.AsSpan(d, 16)) == AsfVideoMedia)
                    {
                        // 種類ごとのデータ（d+54〜）: 幅(4) 高さ(4) 予約(1) 長さ(2) BITMAPINFOHEADER（biCompression は 16 バイト目から）
                        int tsd = d + 54, tsdLen = BitConverter.ToInt32(buf, d + 40);
                        if (tsdLen >= 31 && tsd + 31 <= pos + size)
                        {
                            var cc = System.Text.Encoding.ASCII.GetString(buf, tsd + 27, 4);
                            return cc.All(c => c >= ' ' && c <= '~') ? cc : null;
                        }
                    }
                }
                pos += size;
            }
        }
        catch { }
        return null;
    }

    /// <summary>音ありは別のファイル（_a）。音なし設定のときは小さい音なしの映像を使う。</summary>
    static string ClipPath(string key, double startRatio, bool audio)
        => Path.Combine(Dir, $"{key}_{(int)Math.Round(startRatio * 100)}{(audio ? "_a" : "")}.mp4");

    /// <summary>作成済みならそのパス（UI スレッドから呼んでよい）。</summary>
    public static string? TryGetCached(string key, double startRatio, bool audio)
    {
        if (LimitBytes <= 0) return null; // 保存しない設定（残っていても使わない）
        var file = ClipPath(key, startRatio, audio);
        if (!File.Exists(file)) return null;
        try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); } catch { } // 最近使った印（古い順に消すため）
        return file;
    }

    /// <summary>
    /// プレビュー用の動画を用意する（作成済みならすぐ返す）。作れなければ null。
    /// 順番待ちの間に ct が取り消されたら作らない（作り始めたものは最後まで作って保存する）。
    /// </summary>
    public static async Task<string?> GetAsync(string source, string key, TimeSpan duration, double startRatio, bool audio, CancellationToken ct)
    {
        var ffmpeg = ThumbnailService.Instance.FfmpegPath;
        if (ffmpeg == null) return null;
        var dest = ClipPath(key, startRatio, audio);
        if (TryGetCached(key, startRatio, audio) is { } cached) return cached;

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(dest)) return dest; // 待っている間に別の要求が作った
            return await Task.Run(() => Create(ffmpeg, source, dest, duration, startRatio, audio)).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    static string? Create(string ffmpeg, string source, string dest, TimeSpan duration, double startRatio, bool audio)
    {
        Directory.CreateDirectory(Dir);
        if (duration <= TimeSpan.Zero) duration = ProbeDuration(ffmpeg, source);
        double start = duration > TimeSpan.Zero
            ? Math.Max(0, Math.Min(duration.TotalSeconds * startRatio, duration.TotalSeconds - ClipSeconds))
            : 0;

        var tmp = dest + ".part.mp4";
        // 頭出しできない動画（目次のない ASF など）は先頭から作り直す。エンコーダーは入っているものを順に
        foreach (var seek in start > 0 ? new[] { start, 0 } : new[] { 0.0 })
            foreach (var codec in new[] { new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "27" },
                                          new[] { "-c:v", "h264_mf" },
                                          new[] { "-c:v", "mpeg4", "-q:v", "6" } })
            // 音ありで作れなければ（音声が読めないなど）音なしで
            foreach (var withAudio in audio ? new[] { true, false } : new[] { false })
            {
                var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin",
                    // 動画の中に仕込まれた再生リストなどから、ネットや別のファイルを読みに行かせない
                    "-protocol_whitelist", "file" };
                if (seek > 0) args.AddRange(new[] { "-ss", seek.ToString("0.###", CultureInfo.InvariantCulture) });
                args.AddRange(new[] { "-i", source, "-t", ClipSeconds.ToString(CultureInfo.InvariantCulture),
                    "-map", "0:v:0", "-sn", "-dn" });
                // 音声は AAC（Windows の新しい部品で再生される。古い WMA デコーダーは通らない）。音声が無い動画でも失敗しないよう「?」付き
                args.AddRange(withAudio ? new[] { "-map", "0:a:0?", "-c:a", "aac", "-b:a", "128k", "-ac", "2" } : new[] { "-an" });
                args.AddRange(new[] { "-vf", $"scale=-2:'min({ClipHeight},trunc(ih/2)*2)'", "-pix_fmt", "yuv420p" });
                args.AddRange(codec);
                args.AddRange(new[] { "-movflags", "+faststart", "-f", "mp4", "-y", tmp });

                if (Run(ffmpeg, args, 90_000, out _) && File.Exists(tmp) && new FileInfo(tmp).Length > 1024)
                {
                    try
                    {
                        File.Move(tmp, dest, overwrite: true);
                        Prune(keep: dest);
                        return dest;
                    }
                    catch { break; }
                }
            }
        try { File.Delete(tmp); } catch { }
        return null;
    }

    /// <summary>ffmpeg の出力（Duration: 00:01:23.45）から長さを読む。分からなければ 0。</summary>
    static TimeSpan ProbeDuration(string ffmpeg, string source)
    {
        Run(ffmpeg, new[] { "-hide_banner", "-nostdin", "-protocol_whitelist", "file", "-i", source }, 30_000, out var err);
        var m = Regex.Match(err, @"Duration:\s*(\d+):(\d\d):(\d\d(?:\.\d+)?)");
        if (!m.Success) return TimeSpan.Zero;
        return TimeSpan.FromHours(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
             + TimeSpan.FromMinutes(int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))
             + TimeSpan.FromSeconds(double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
    }

    static bool Run(string exe, IEnumerable<string> args, int timeoutMs, out string stderr)
    {
        stderr = "";
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            _ = p.StandardOutput.ReadToEndAsync();
            var err = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch { }
                return false;
            }
            p.WaitForExit();
            stderr = err.Wait(2000) ? err.Result : "";
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>合計が上限を超えたら、使っていない順に消す（keep はこれから再生するので消さない）。</summary>
    static void Prune(string? keep)
    {
        try
        {
            if (!Directory.Exists(Dir)) return;
            var files = new DirectoryInfo(Dir).GetFiles("*.mp4").Where(f => !f.Name.EndsWith(".part.mp4")).ToList();
            long total = files.Sum(f => f.Length);
            foreach (var f in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (total <= LimitBytes) break;
                if (keep != null && string.Equals(f.FullName, keep, StringComparison.OrdinalIgnoreCase)) continue;
                try { f.Delete(); total -= f.Length; } catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// 再生が終わった映像。保存しない設定なら消す（MediaElement が閉じきるまで少し待って、何度か試す）。
    /// </summary>
    public static void Discard(string? file)
    {
        if (LimitBytes > 0 || file == null || !file.StartsWith(Dir, StringComparison.OrdinalIgnoreCase)) return;
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 5; i++)
            {
                try { File.Delete(file); return; } catch { }
                await Task.Delay(400 * (i + 1));
            }
        });
    }

    /// <summary>保存しているプレビュー用の映像の数と合計（設定画面の表示用。裏で呼ぶ）。</summary>
    public static (int Count, long Bytes) Usage()
    {
        try
        {
            if (!Directory.Exists(Dir)) return (0, 0);
            var files = new DirectoryInfo(Dir).GetFiles("*.mp4").Where(f => !f.Name.EndsWith(".part.mp4")).ToList();
            return (files.Count, files.Sum(f => f.Length));
        }
        catch { return (0, 0); }
    }

    /// <summary>保存したプレビュー用動画をすべて消す（サムネイルキャッシュのクリアと一緒に）。</summary>
    public static void Clear()
    {
        try { if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true); } catch { }
    }
}
