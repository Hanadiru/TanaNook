using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VideoShelf;

/// <summary>アートワークの変更（Jpeg が null なら消す）。</summary>
public sealed record ArtworkEdit(byte[]? Jpeg);

/// <summary>
/// 曲のアートワーク（ジャケット画像）を読み書きする。Windows のプロパティでは書けないので、形式ごとに直接書く。
/// 対応：MP3（ID3v2.3/2.4 の APIC）・M4A（ilst の covr）・FLAC（PICTURE ブロック）。
///
/// 安全のために：
///  ・ファイルの構造はすべて範囲を確かめて読み、少しでもおかしければ書かない（壊さない）。
///  ・同じフォルダの一時ファイルに書き、読み直して確かめてから元のファイルと入れ替える（途中で失敗しても元のまま）。
///  ・埋め込む画像は、いったん画素に戻して JPEG に作り直したものだけ（位置情報などの付加情報や、画像以外のデータは入らない）。
/// </summary>
public static class Artwork
{
    /// <summary>埋め込む画像の長い辺の最大（ピクセル）。</summary>
    public const int MaxSide = 1200;
    /// <summary>選べる画像ファイルの大きさの上限。</summary>
    public const long MaxInputBytes = 40L * 1024 * 1024;
    /// <summary>画像として受け付ける縦横の上限（とても大きな画像でメモリを使い切らないように）。</summary>
    const int MaxInputSide = 20000;
    const long MaxInputPixels = 120_000_000;
    /// <summary>読み込むアートワークの上限（これより大きい埋め込み画像は表示しない）。</summary>
    const int MaxReadBytes = 32 * 1024 * 1024;
    /// <summary>M4A の moov（目次）として読み込む大きさの上限。</summary>
    const long MaxMoovBytes = 64L * 1024 * 1024;
    /// <summary>MP3 のタグとして読み込む大きさの上限（形式の上限は 256 MB）。</summary>
    const int MaxId3Bytes = 128 * 1024 * 1024;

    static readonly HashSet<string> Writable = new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".m4a", ".flac" };

    /// <summary>画像ファイルとして選べる拡張子。</summary>
    public static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".heif"];

    public static bool CanWrite(string path) => Writable.Contains(Path.GetExtension(path));

    public static string WritableText => Loc.T("MP3・M4A・FLAC");

    sealed class FormatException2(string message) : Exception(message);

    static Exception Bad() => new FormatException2(Loc.T("ファイルの構造を読めませんでした（壊れているか、対応していない形式です）"));

    // ================= 画像を用意する =================

    /// <summary>画像ファイルから、埋め込む JPEG を作る。だめなら null と理由。</summary>
    public static byte[]? PrepareFromFile(string file, out string? error)
    {
        error = null;
        try
        {
            if (!ImageExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            {
                error = Loc.T("画像ファイルを選んでください");
                return null;
            }
            var info = new FileInfo(file);
            if (!info.Exists) { error = Loc.T("ファイルが見つかりません"); return null; }
            if (info.Length > MaxInputBytes) { error = Loc.F("画像が大きすぎます（{0} MB まで）", MaxInputBytes / 1024 / 1024); return null; }
            var bytes = File.ReadAllBytes(file);

            // まず大きさだけを見る（画素はまだ読まない）
            var decoder = BitmapDecoder.Create(new MemoryStream(bytes, false),
                BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0) throw new NotSupportedException();
            var frame = decoder.Frames[0];
            int w = frame.PixelWidth, h = frame.PixelHeight;
            if (w <= 0 || h <= 0 || w > MaxInputSide || h > MaxInputSide || (long)w * h > MaxInputPixels)
            {
                error = Loc.T("画像の縦横が大きすぎます");
                return null;
            }
            // 縮めながら読む
            var (tw, th) = Fit(w, h);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (w >= h) bmp.DecodePixelWidth = tw; else bmp.DecodePixelHeight = th;
            bmp.StreamSource = new MemoryStream(bytes, false);
            bmp.EndInit();
            bmp.Freeze();
            return Encode(bmp, honorAlpha: true);
        }
        catch (Exception)
        {
            error ??= Loc.T("画像として読めませんでした");
            return null;
        }
    }

    /// <summary>画面に貼り付けられた画像（クリップボード）から JPEG を作る。</summary>
    public static byte[]? PrepareFromBitmap(BitmapSource src, out string? error)
    {
        error = null;
        try
        {
            if (src.PixelWidth <= 0 || src.PixelHeight <= 0 || src.PixelWidth > MaxInputSide || src.PixelHeight > MaxInputSide
                || (long)src.PixelWidth * src.PixelHeight > MaxInputPixels)
            {
                error = Loc.T("画像の縦横が大きすぎます");
                return null;
            }
            // クリップボードの画像は透明度が壊れていることが多いので、透明度は無視する
            return Encode(src, honorAlpha: false);
        }
        catch
        {
            error = Loc.T("画像として読めませんでした");
            return null;
        }
    }

    static (int W, int H) Fit(int w, int h)
    {
        if (w <= MaxSide && h <= MaxSide) return (w, h);
        double s = (double)MaxSide / Math.Max(w, h);
        return (Math.Max(1, (int)Math.Round(w * s)), Math.Max(1, (int)Math.Round(h * s)));
    }

    /// <summary>画素から JPEG を作り直す（透明な所は白に）。</summary>
    static byte[] Encode(BitmapSource src, bool honorAlpha)
    {
        var (w, h) = Fit(src.PixelWidth, src.PixelHeight);
        BitmapSource input = src;
        if (!honorAlpha && src.Format != PixelFormats.Bgr32 && src.Format != PixelFormats.Bgr24)
            input = new FormatConvertedBitmap(src, PixelFormats.Bgr32, null, 0);
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
            dc.DrawImage(input, new Rect(0, 0, w, h));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var enc = new JpegBitmapEncoder { QualityLevel = 90 };
        enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(rtb, PixelFormats.Bgr24, null, 0)));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// 表示用に画像を読む（読めなければ null）。曲に埋め込まれた画像は信用できないので、
    /// 先に縦横だけを見て、極端に大きいもの（小さなファイルで巨大な画像になるもの）は読まない。
    /// </summary>
    public static BitmapSource? ToBitmap(byte[]? data, int decodeWidth = 0)
    {
        if (data == null || data.Length == 0) return null;
        try
        {
            var (w, h) = SizeOf(data);
            if (w <= 0 || h <= 0 || w > MaxInputSide || h > MaxInputSide || (long)w * h > MaxInputPixels) return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            bmp.StreamSource = new MemoryStream(data, false);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    static (int W, int H) SizeOf(byte[] jpeg)
    {
        try
        {
            var d = BitmapDecoder.Create(new MemoryStream(jpeg, false), BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            return (d.Frames[0].PixelWidth, d.Frames[0].PixelHeight);
        }
        catch { return (0, 0); }
    }

    // ================= 読む =================

    /// <summary>埋め込まれているアートワーク（無い・読めないときは null）。</summary>
    public static byte[]? Read(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".mp3" => Mp3Read(fs),
                ".m4a" => M4aRead(fs),
                ".flac" => FlacRead(fs),
                _ => null,
            };
        }
        catch { return null; }
    }

    // ================= 書く =================

    /// <summary>
    /// アートワークを書き換える（jpeg が null なら埋め込まれている画像を消す）。成功なら null、だめなら理由。
    /// 元のファイルは、書き終えて確かめるまで変えない。
    /// </summary>
    public static string? Write(string path, byte[]? jpeg)
    {
        if (!CanWrite(path)) return Loc.T("この形式のファイルにはアートワークを書き込めません");
        if (jpeg != null && (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)) return Loc.T("画像として読めませんでした");
        string dir, tmp;
        try
        {
            path = Path.GetFullPath(path);
            dir = Path.GetDirectoryName(path)!;
            tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tananook-tmp");
        }
        catch (Exception ex) { return ex.Message; }

        var ext = Path.GetExtension(path).ToLowerInvariant();
        try
        {
            bool changed;
            Action<FileStream, FileStream>? verify;
            using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                File.SetAttributes(tmp, FileAttributes.Hidden);
                (changed, verify) = ext switch
                {
                    ".mp3" => Mp3Write(src, dst, jpeg),
                    ".m4a" => M4aWrite(src, dst, jpeg),
                    _ => FlacWrite(src, dst, jpeg),
                };
                if (changed)
                {
                    dst.Flush();
                    // 書いたものを読み直して確かめる
                    dst.Position = 0;
                    var back = ext switch { ".mp3" => Mp3Read(dst), ".m4a" => M4aRead(dst), _ => FlacRead(dst) };
                    bool ok = jpeg == null ? back == null : back != null && back.AsSpan().SequenceEqual(jpeg);
                    if (!ok) throw new FormatException2(Loc.T("書き込んだ内容を確かめられませんでした（元のファイルはそのままです）"));
                    verify?.Invoke(src, dst);
                }
            }
            if (!changed)
            {
                TryDelete(tmp);
                return null;
            }
            File.SetAttributes(tmp, FileAttributes.Normal);
            // 入れ替え（元のファイルの属性・アクセス権は引き継がれる）
            File.Replace(tmp, path, null, ignoreMetadataErrors: true);
            return null;
        }
        catch (FormatException2 ex) { TryDelete(tmp); return ex.Message; }
        catch (IOException ex) { TryDelete(tmp); return FileTags.Describe(ex.HResult); }
        catch (UnauthorizedAccessException) { TryDelete(tmp); return Loc.T("書き込みの権限がありません（読み取り専用・アクセス権など）"); }
        catch (Exception ex) { TryDelete(tmp); return ex.Message; }
    }

    static void TryDelete(string file)
    {
        try
        {
            if (!File.Exists(file)) return;
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }
        catch { }
    }

    static byte[] ReadExactly(Stream s, long offset, long count)
    {
        if (offset < 0 || count < 0 || count > int.MaxValue || offset + count > s.Length) throw Bad();
        var buf = new byte[count];
        s.Position = offset;
        s.ReadExactly(buf);
        return buf;
    }

    static void CopyRange(Stream src, long offset, long count, Stream dst)
    {
        if (offset < 0 || count < 0 || offset + count > src.Length) throw Bad();
        src.Position = offset;
        var buf = new byte[1 << 20];
        while (count > 0)
        {
            int n = src.Read(buf, 0, (int)Math.Min(buf.Length, count));
            if (n <= 0) throw Bad();
            dst.Write(buf, 0, n);
            count -= n;
        }
    }

    // ================= MP3（ID3v2） =================

    sealed record Id3Frame(string Id, long Offset, int Length, byte Flags2); // Offset/Length はヘッダーを含む

    sealed record Id3Tag(int Version, long TagEnd, List<Id3Frame> Frames);

    static int SyncSafe(ReadOnlySpan<byte> b)
    {
        if ((b[0] | b[1] | b[2] | b[3]) >= 0x80) return -1;
        return (b[0] << 21) | (b[1] << 14) | (b[2] << 7) | b[3];
    }

    static void PutSyncSafe(Span<byte> b, int v)
    {
        if (v < 0 || v >= 1 << 28) throw Bad();
        b[0] = (byte)((v >> 21) & 0x7F); b[1] = (byte)((v >> 14) & 0x7F); b[2] = (byte)((v >> 7) & 0x7F); b[3] = (byte)(v & 0x7F);
    }

    static bool IsFrameId(ReadOnlySpan<byte> b)
    {
        foreach (var c in b[..4]) if (!(c is >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9')) return false;
        return true;
    }

    /// <summary>ID3v2 タグを読む。タグが無ければ null。対応できない・壊れているときは例外。</summary>
    static Id3Tag? Id3Parse(Stream s)
    {
        if (s.Length < 10) return null;
        var h = ReadExactly(s, 0, 10);
        if (h[0] != 'I' || h[1] != 'D' || h[2] != '3') return null;
        int ver = h[3], flags = h[5];
        int size = SyncSafe(h.AsSpan(6, 4));
        if (size < 0 || ver is < 2 or > 4 || h[4] == 0xFF) throw Bad();
        if (ver == 2) throw new FormatException2(Loc.T("古い形式のタグ（ID3v2.2）には対応していません"));
        if ((flags & 0x80) != 0) throw new FormatException2(Loc.T("この形式のタグ（非同期化された ID3）には対応していません"));
        long end = 10L + size;
        if (end > s.Length) throw Bad();
        if (size > MaxId3Bytes) throw new FormatException2(Loc.T("タグが大きすぎて扱えません"));
        var body = ReadExactly(s, 10, size);
        int pos = 0;
        if ((flags & 0x40) != 0) // 拡張ヘッダー（捨てる）
        {
            if (body.Length < 4) throw Bad();
            long ext = ver == 3 ? BinaryPrimitives.ReadUInt32BigEndian(body) + 4L : SyncSafe(body.AsSpan(0, 4));
            if (ext < 4 || ext > body.Length) throw Bad();
            pos = (int)ext;
        }
        var frames = new List<Id3Frame>();
        bool ValidNext(long p) => p == body.Length || (p < body.Length && (body[p] == 0 || (p + 4 <= body.Length && IsFrameId(body.AsSpan((int)p)))));
        while (pos + 10 <= body.Length && body[pos] != 0)
        {
            if (!IsFrameId(body.AsSpan(pos))) throw Bad();
            var sz = body.AsSpan(pos + 4, 4);
            long len;
            if (ver == 4)
            {
                // 2.4 は 7 ビットずつの数。ただし普通の数で書いてしまうアプリもあるので、続きが正しく読める方を使う
                int ss = SyncSafe(sz);
                long be = BinaryPrimitives.ReadUInt32BigEndian(sz);
                if (ss >= 0 && ValidNext(pos + 10L + ss)) len = ss;
                else if (ValidNext(pos + 10L + be)) len = be;
                else throw Bad();
            }
            else len = BinaryPrimitives.ReadUInt32BigEndian(sz);
            if (len < 0 || pos + 10L + len > body.Length) throw Bad();
            frames.Add(new Id3Frame(Encoding.ASCII.GetString(body, pos, 4), 10 + pos, (int)(10 + len), body[pos + 9]));
            pos += (int)(10 + len);
        }
        if ((flags & 0x10) != 0 && ver == 4) end += 10; // フッター
        if (end > s.Length) throw Bad();
        return new Id3Tag(ver, end, frames);
    }

    static byte[]? Mp3Read(Stream s)
    {
        var tag = Id3Parse(s);
        if (tag == null) return null;
        byte[]? first = null;
        foreach (var f in tag.Frames.Where(f => f.Id == "APIC"))
        {
            // 圧縮・暗号化・非同期化などのフレームは読まない
            byte fmtMask = tag.Version == 3 ? (byte)0xE0 : (byte)0x4F;
            if ((f.Flags2 & fmtMask) != 0 || f.Length - 10 > MaxReadBytes) continue;
            var d = ReadExactly(s, f.Offset + 10, f.Length - 10);
            var pic = ApicData(d, out int type);
            if (pic == null) continue;
            if (type == 3) return pic; // 表紙
            first ??= pic;
        }
        return first;
    }

    static byte[]? ApicData(byte[] d, out int type)
    {
        type = -1;
        if (d.Length < 4) return null;
        int enc = d[0];
        int p = Array.IndexOf(d, (byte)0, 1); // MIME の終わり
        if (p < 0 || p + 2 > d.Length) return null;
        type = d[p + 1];
        p += 2;
        if (enc is 1 or 2) // UTF-16：2 バイトの 0 で終わる
        {
            while (p + 1 < d.Length && (d[p] != 0 || d[p + 1] != 0)) p += 2;
            p += 2;
        }
        else
        {
            while (p < d.Length && d[p] != 0) p++;
            p += 1;
        }
        if (p > d.Length) return null;
        return d.AsSpan(p).ToArray();
    }

    static (bool, Action<FileStream, FileStream>?) Mp3Write(FileStream src, FileStream dst, byte[]? jpeg)
    {
        var tag = Id3Parse(src);
        if (tag == null && jpeg == null) return (false, null);
        int ver = tag?.Version ?? 3;
        long audioStart = tag?.TagEnd ?? 0;
        if (tag != null && jpeg == null && !tag.Frames.Any(f => f.Id == "APIC")) return (false, null);
        if (tag == null)
        {
            // タグの無いファイルは、MP3 の音のデータ（フレームの印）で始まっているものだけ
            if (src.Length < 4) throw Bad();
            var sync = ReadExactly(src, 0, 2);
            if (sync[0] != 0xFF || (sync[1] & 0xE0) != 0xE0) throw Bad();
        }

        using var frames = new MemoryStream();
        if (jpeg != null) // 新しい表紙を先頭に
        {
            var mime = Encoding.ASCII.GetBytes("image/jpeg");
            int len = 1 + mime.Length + 1 + 1 + 1 + jpeg.Length;
            var hdr = new byte[10];
            Encoding.ASCII.GetBytes("APIC", hdr);
            if (ver == 4) PutSyncSafe(hdr.AsSpan(4), len); else BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(4), len);
            frames.Write(hdr);
            frames.WriteByte(0); // 文字コード：ISO-8859-1
            frames.Write(mime);
            frames.WriteByte(0);
            frames.WriteByte(3); // 種類：表紙
            frames.WriteByte(0); // 説明：なし
            frames.Write(jpeg);
        }
        if (tag != null)
            foreach (var f in tag.Frames.Where(f => f.Id != "APIC"))
                frames.Write(ReadExactly(src, f.Offset, f.Length));
        const int padding = 2048; // 後で Windows がタグを書き換えるときに、ファイル全体を書き直さなくて済むように
        long tagSize = frames.Length + padding;
        if (tagSize >= 1 << 28) throw Bad();
        var head = new byte[10];
        head[0] = (byte)'I'; head[1] = (byte)'D'; head[2] = (byte)'3';
        head[3] = (byte)ver; head[4] = 0; head[5] = 0; // 拡張ヘッダー・フッターなし
        PutSyncSafe(head.AsSpan(6), (int)tagSize);
        dst.Write(head);
        frames.Position = 0;
        frames.CopyTo(dst);
        dst.Write(new byte[padding]);
        long newAudio = dst.Position;
        CopyRange(src, audioStart, src.Length - audioStart, dst);

        // 音の部分がそのまま写っているか（最初と最後を比べる）
        return (true, (s, d) => CompareTail(s, audioStart, d, newAudio));
    }

    static void CompareTail(Stream a, long aStart, Stream b, long bStart)
    {
        long la = a.Length - aStart, lb = b.Length - bStart;
        if (la != lb) throw new FormatException2(Loc.T("書き込んだ内容を確かめられませんでした（元のファイルはそのままです）"));
        foreach (var off in new[] { 0L, la / 2, Math.Max(0, la - 4096) })
        {
            int n = (int)Math.Min(4096, la - off);
            if (n <= 0) continue;
            if (!ReadExactly(a, aStart + off, n).AsSpan().SequenceEqual(ReadExactly(b, bStart + off, n)))
                throw new FormatException2(Loc.T("書き込んだ内容を確かめられませんでした（元のファイルはそのままです）"));
        }
    }

    // ================= FLAC =================

    sealed record FlacBlock(int Type, long Offset, int Length); // Offset は中身の始まり

    static (long Start, List<FlacBlock> Blocks, long AudioStart) FlacParse(Stream s)
    {
        long start = 0;
        if (s.Length >= 10)
        {
            var h = ReadExactly(s, 0, 10);
            if (h[0] == 'I' && h[1] == 'D' && h[2] == '3') // 前に ID3 が付いているもの（そのまま残す）
            {
                int sz = SyncSafe(h.AsSpan(6, 4));
                if (sz < 0) throw Bad();
                start = 10L + sz + ((h[5] & 0x10) != 0 ? 10 : 0);
            }
        }
        var magic = ReadExactly(s, start, 4);
        if (magic[0] != 'f' || magic[1] != 'L' || magic[2] != 'a' || magic[3] != 'C') throw Bad();
        var blocks = new List<FlacBlock>();
        long pos = start + 4;
        while (true)
        {
            var bh = ReadExactly(s, pos, 4);
            int type = bh[0] & 0x7F;
            int len = (bh[1] << 16) | (bh[2] << 8) | bh[3];
            if (type == 127 || pos + 4 + len > s.Length) throw Bad();
            if (blocks.Count == 0 && type != 0) throw Bad(); // 最初は STREAMINFO
            blocks.Add(new FlacBlock(type, pos + 4, len));
            pos += 4 + len;
            if ((bh[0] & 0x80) != 0) break;
            if (blocks.Count > 10000) throw Bad();
        }
        return (start, blocks, pos);
    }

    static byte[]? FlacRead(Stream s)
    {
        var (_, blocks, _) = FlacParse(s);
        byte[]? first = null;
        foreach (var b in blocks.Where(b => b.Type == 6 && b.Length <= MaxReadBytes))
        {
            var d = ReadExactly(s, b.Offset, b.Length);
            if (d.Length < 32) continue;
            int type = (int)BinaryPrimitives.ReadUInt32BigEndian(d);
            long p = 4;
            long mimeLen = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan((int)p)); p += 4 + mimeLen;
            if (p + 4 > d.Length) continue;
            long descLen = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan((int)p)); p += 4 + descLen;
            p += 16; // 幅・高さ・色の深さ・色数
            if (p + 4 > d.Length) continue;
            long dataLen = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan((int)p)); p += 4;
            if (p + dataLen > d.Length) continue;
            var pic = d.AsSpan((int)p, (int)dataLen).ToArray();
            if (type == 3) return pic;
            first ??= pic;
        }
        return first;
    }

    static (bool, Action<FileStream, FileStream>?) FlacWrite(FileStream src, FileStream dst, byte[]? jpeg)
    {
        var (start, blocks, audio) = FlacParse(src);
        if (jpeg == null && !blocks.Any(b => b.Type == 6)) return (false, null);
        var keep = blocks.Where(b => b.Type != 6).ToList();
        var others = keep.Where(b => b.Type != 1).ToList(); // 1 = 余白（最後に置く）
        var paddings = keep.Where(b => b.Type == 1).ToList();

        byte[]? pic = null;
        if (jpeg != null)
        {
            var (w, h) = SizeOf(jpeg);
            var mime = Encoding.ASCII.GetBytes("image/jpeg");
            using var ms = new MemoryStream();
            void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); ms.Write(b); }
            U32(3); U32((uint)mime.Length); ms.Write(mime); U32(0);
            U32((uint)w); U32((uint)h); U32(24); U32(0); U32((uint)jpeg.Length); ms.Write(jpeg);
            pic = ms.ToArray();
            if (pic.Length >= 1 << 24) throw new FormatException2(Loc.T("画像が大きすぎます"));
        }

        CopyRange(src, 0, start + 4, dst); // 前の ID3 と「fLaC」
        var order = new List<(int Type, byte[]? Data, FlacBlock? From)>();
        foreach (var b in others) order.Add((b.Type, null, b));
        if (pic != null) order.Add((6, pic, null));
        foreach (var b in paddings) order.Add((1, null, b));
        for (int i = 0; i < order.Count; i++)
        {
            var (type, data, from) = order[i];
            int len = data?.Length ?? from!.Length;
            dst.WriteByte((byte)(type | (i == order.Count - 1 ? 0x80 : 0)));
            dst.WriteByte((byte)(len >> 16)); dst.WriteByte((byte)(len >> 8)); dst.WriteByte((byte)len);
            if (data != null) dst.Write(data); else CopyRange(src, from!.Offset, from.Length, dst);
        }
        long newAudio = dst.Position;
        CopyRange(src, audio, src.Length - audio, dst);
        return (true, (s, d) => CompareTail(s, audio, d, newAudio));
    }

    // ================= M4A（MP4） =================

    /// <summary>MP4 の箱（atom）。中身は子の箱か、そのままのバイト列。</summary>
    sealed class Box
    {
        public string Type = "";
        public byte[]? Raw;          // 子を持たない箱の中身
        public List<Box>? Children;  // 子を持つ箱
        public byte[] Prefix = [];   // meta の版・フラグなど、子の前に置くもの
        public long Size => Type == "\0pad" ? 4 : 8 + Prefix.Length + (Raw?.Length ?? Children!.Sum(c => c.Size));
        public Box? Child(string type) => Children?.FirstOrDefault(c => c.Type == type);
    }

    static readonly HashSet<string> Containers = ["moov", "trak", "mdia", "minf", "stbl", "udta", "meta", "ilst", "covr"];

    static List<Box> ParseBoxes(byte[] d, int start, int end, int depth, string parent)
    {
        if (depth > 12) throw Bad();
        var list = new List<Box>();
        int p = start;
        while (p < end)
        {
            if (end - p < 8)
            {
                // 終わりに 4 バイトの 0 を置くファイルがある（udta など）
                if (end - p == 4 && d[p] == 0 && d[p + 1] == 0 && d[p + 2] == 0 && d[p + 3] == 0) { list.Add(new Box { Type = "\0pad", Raw = [] }); break; }
                throw Bad();
            }
            long size = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p));
            var type = Encoding.Latin1.GetString(d, p + 4, 4);
            int hdr = 8;
            if (size == 1)
            {
                if (end - p < 16) throw Bad();
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(p + 8));
                hdr = 16;
            }
            else if (size == 0) size = end - p;
            if (size < hdr || size > end - p) throw Bad();
            int cs = p + hdr, ce = (int)(p + size);
            var box = new Box { Type = type };
            // ilst の中の項目は中身を見ない（covr だけ見る）
            bool container = Containers.Contains(type) && !(parent == "ilst" && type != "covr");
            if (container)
            {
                if (type == "meta")
                {
                    // ISO 形式は版・フラグの 4 バイトがある。QuickTime 形式は無い
                    bool full = ce - cs >= 12 && Encoding.Latin1.GetString(d, cs + 8, 4) == "hdlr"
                                || !(ce - cs >= 8 && Encoding.Latin1.GetString(d, cs + 4, 4) == "hdlr");
                    if (full)
                    {
                        if (ce - cs < 4) throw Bad();
                        box.Prefix = d.AsSpan(cs, 4).ToArray();
                        cs += 4;
                    }
                }
                box.Children = ParseBoxes(d, cs, ce, depth + 1, type);
            }
            else box.Raw = d.AsSpan(cs, ce - cs).ToArray();
            list.Add(box);
            p = ce;
        }
        return list;
    }

    static void WriteBox(Stream o, Box b)
    {
        if (b.Type == "\0pad") { o.Write(new byte[4]); return; }
        long size = b.Size;
        if (size > uint.MaxValue) throw Bad();
        Span<byte> h = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(h, (uint)size);
        Encoding.Latin1.GetBytes(b.Type, h[4..]);
        o.Write(h);
        o.Write(b.Prefix);
        if (b.Raw != null) o.Write(b.Raw);
        else foreach (var c in b.Children!) WriteBox(o, c);
    }

    sealed record TopBox(string Type, long Offset, long Size);

    static List<TopBox> TopLevel(Stream s)
    {
        var list = new List<TopBox>();
        long p = 0;
        var h = new byte[16];
        while (p < s.Length)
        {
            if (s.Length - p < 8) throw Bad();
            s.Position = p;
            s.ReadExactly(h, 0, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(h);
            var type = Encoding.Latin1.GetString(h, 4, 4);
            if (size == 1)
            {
                s.ReadExactly(h, 8, 8);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(8));
                if (size < 16) throw Bad();
            }
            else if (size == 0) size = s.Length - p;
            if (size < 8 || size > s.Length - p) throw Bad();
            list.Add(new TopBox(type, p, size));
            p += size;
            if (list.Count > 100000) throw Bad();
        }
        return list;
    }

    static (List<TopBox> Top, TopBox MoovAt, Box Moov) M4aParse(Stream s)
    {
        var top = TopLevel(s);
        if (top.Count == 0 || top[0].Type != "ftyp") throw Bad();
        var moovs = top.Where(t => t.Type == "moov").ToList();
        if (moovs.Count != 1) throw Bad();
        if (top.Any(t => t.Type == "moof")) throw new FormatException2(Loc.T("分割形式（fragmented）の MP4 には対応していません"));
        var at = moovs[0];
        if (at.Size > MaxMoovBytes) throw Bad();
        var data = ReadExactly(s, at.Offset, at.Size);
        var root = ParseBoxes(data, 0, data.Length, 0, "");
        if (root.Count != 1 || root[0].Type != "moov") throw Bad();
        var moov = root[0];
        if (moov.Child("mvex") != null) throw new FormatException2(Loc.T("分割形式（fragmented）の MP4 には対応していません"));
        return (top, at, moov);
    }

    static Box? Ilst(Box moov) => moov.Child("udta")?.Child("meta")?.Child("ilst");

    static byte[]? M4aRead(Stream s)
    {
        var (_, _, moov) = M4aParse(s);
        var covr = Ilst(moov)?.Children?.FirstOrDefault(c => c.Type == "covr");
        var data = covr?.Children?.FirstOrDefault(c => c.Type == "data")?.Raw;
        if (data == null || data.Length <= 8 || data.Length - 8 > MaxReadBytes) return null;
        return data.AsSpan(8).ToArray();
    }

    /// <summary>音のデータの場所（stco・co64）の箱をすべて。</summary>
    static IEnumerable<Box> ChunkTables(Box moov)
        => (moov.Children ?? []).Where(t => t.Type == "trak")
               .Select(t => t.Child("mdia")?.Child("minf")?.Child("stbl")).OfType<Box>()
               .SelectMany(st => st.Children!.Where(c => c.Type is "stco" or "co64"));

    static List<long> ChunkOffsets(Box moov)
    {
        var list = new List<long>();
        foreach (var t in ChunkTables(moov))
        {
            var r = t.Raw!;
            if (r.Length < 8) throw Bad();
            long n = BinaryPrimitives.ReadUInt32BigEndian(r.AsSpan(4));
            int w = t.Type == "stco" ? 4 : 8;
            if (8 + n * w > r.Length) throw Bad();
            for (int i = 0; i < n; i++)
                list.Add(w == 4 ? BinaryPrimitives.ReadUInt32BigEndian(r.AsSpan(8 + i * 4)) : (long)BinaryPrimitives.ReadUInt64BigEndian(r.AsSpan(8 + i * 8)));
        }
        return list;
    }

    static void ShiftChunks(Box moov, long after, long delta)
    {
        foreach (var t in ChunkTables(moov))
        {
            var r = t.Raw!;
            long n = BinaryPrimitives.ReadUInt32BigEndian(r.AsSpan(4));
            int w = t.Type == "stco" ? 4 : 8;
            if (8 + n * w > r.Length) throw Bad();
            for (int i = 0; i < n; i++)
            {
                var at = r.AsSpan(8 + i * w);
                long v = w == 4 ? BinaryPrimitives.ReadUInt32BigEndian(at) : (long)BinaryPrimitives.ReadUInt64BigEndian(at);
                if (v < after) continue;
                long nv = v + delta;
                if (nv < 0) throw Bad();
                if (w == 4)
                {
                    if (nv > uint.MaxValue) throw new FormatException2(Loc.T("ファイルが大きすぎて書き込めません"));
                    BinaryPrimitives.WriteUInt32BigEndian(at, (uint)nv);
                }
                else BinaryPrimitives.WriteUInt64BigEndian(at, (ulong)nv);
            }
        }
    }

    static (bool, Action<FileStream, FileStream>?) M4aWrite(FileStream src, FileStream dst, byte[]? jpeg)
    {
        var (top, at, moov) = M4aParse(src);
        var oldOffsets = ChunkOffsets(moov);
        var ilst = Ilst(moov);
        if (jpeg == null && (ilst?.Children == null || !ilst.Children.Any(c => c.Type == "covr"))) return (false, null);

        if (ilst == null)
        {
            var udta = moov.Child("udta");
            if (udta == null) { udta = new Box { Type = "udta", Children = [] }; moov.Children!.Add(udta); }
            var meta = udta.Child("meta");
            if (meta == null)
            {
                // iTunes と同じ形：版・フラグ ＋ hdlr(mdir/appl) ＋ ilst
                var hdlrRaw = new byte[25];
                Encoding.Latin1.GetBytes("mdir", hdlrRaw.AsSpan(8));
                Encoding.Latin1.GetBytes("appl", hdlrRaw.AsSpan(12));
                meta = new Box { Type = "meta", Prefix = new byte[4], Children = [new Box { Type = "hdlr", Raw = hdlrRaw }] };
                // 終わりの 4 バイトの 0 より前に入れる
                int idx = udta.Children!.FindIndex(c => c.Type == "\0pad");
                if (idx < 0) udta.Children.Add(meta); else udta.Children.Insert(idx, meta);
            }
            ilst = new Box { Type = "ilst", Children = [] };
            meta.Children!.Add(ilst);
        }
        int pos = ilst.Children!.FindIndex(c => c.Type == "covr");
        ilst.Children.RemoveAll(c => c.Type == "covr");
        if (jpeg != null)
        {
            var raw = new byte[8 + jpeg.Length];
            BinaryPrimitives.WriteUInt32BigEndian(raw, 13); // JPEG
            jpeg.CopyTo(raw, 8);
            var covr = new Box { Type = "covr", Children = [new Box { Type = "data", Raw = raw }] };
            if (pos >= 0 && pos <= ilst.Children.Count) ilst.Children.Insert(pos, covr); else ilst.Children.Add(covr);
        }

        long oldEnd = at.Offset + at.Size;
        long delta = moov.Size - at.Size;
        // moov より後ろにある音のデータは、moov の大きさが変わった分だけずれる
        if (delta != 0) ShiftChunks(moov, oldEnd, delta);
        var newOffsets = ChunkOffsets(moov);

        foreach (var t in top)
        {
            if (t == at) WriteBox(dst, moov);
            else CopyRange(src, t.Offset, t.Size, dst);
        }

        return (true, (s, d) =>
        {
            // 書いたファイルの目次が読めて、音のデータの場所が元と同じ中身を指しているか
            var (_, _, m2) = M4aParse(d);
            var check = ChunkOffsets(m2);
            if (check.Count != oldOffsets.Count || !check.SequenceEqual(newOffsets))
                throw new FormatException2(Loc.T("書き込んだ内容を確かめられませんでした（元のファイルはそのままです）"));
            var idxs = oldOffsets.Count == 0 ? [] : new[] { 0, oldOffsets.Count / 2, oldOffsets.Count - 1 }.Distinct();
            foreach (var i in idxs)
            {
                long a = oldOffsets[i], b = check[i];
                int n = (int)Math.Min(64, Math.Min(s.Length - a, d.Length - b));
                if (n <= 0 || !ReadExactly(s, a, n).AsSpan().SequenceEqual(ReadExactly(d, b, n)))
                    throw new FormatException2(Loc.T("書き込んだ内容を確かめられませんでした（元のファイルはそのままです）"));
            }
        });
    }
}
