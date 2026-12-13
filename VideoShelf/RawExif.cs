using System.Globalization;
using System.IO;
using System.Text;

namespace VideoShelf;

/// <summary>
/// TIFF 形式の RAW（ARW・NEF・DNG・CR2・PEF・SRW・ORF・RW2 など）の EXIF を直接読む。
/// Windows が読めない RAW（新しいカメラの ARW など。RAW 拡張機能が対応していない）用。
/// 読むのはメーカー・機種・撮影日時・レンズ・大きさだけ。足りない項目だけ埋める。
/// </summary>
static class RawExif
{
    const ushort TagMake = 0x010F, TagModel = 0x0110, TagDateTime = 0x0132, TagExifIfd = 0x8769,
                 TagDateOriginal = 0x9003, TagLensModel = 0xA434, TagWidth = 0xA002, TagHeight = 0xA003;

    public static void Fill(string path, MediaMeta m)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
        var r = new Reader(fs);
        var head = r.Bytes(0, 8);
        if (head.Length < 8) return;
        if (head[0] == 'I' && head[1] == 'I') r.Little = true;
        else if (head[0] == 'M' && head[1] == 'M') r.Little = false;
        else return;
        ushort magic = r.U16(head, 2);
        // 42 = TIFF、0x4F52 / 0x5352 = オリンパス ORF、0x55 = パナソニック RW2
        if (magic is not (42 or 0x4F52 or 0x5352 or 0x55)) return;

        string? make = null, model = null, date = null, dateOriginal = null, lens = null;
        long exif = 0; int width = 0, height = 0;
        foreach (var (tag, type, count, value) in r.Ifd(r.U32(head, 4)))
        {
            switch (tag)
            {
                case TagMake: make = r.Ascii(type, count, value); break;
                case TagModel: model = r.Ascii(type, count, value); break;
                case TagDateTime: date = r.Ascii(type, count, value); break;
                case TagExifIfd: exif = r.Number(type, value); break;
            }
        }
        if (exif > 0)
        {
            foreach (var (tag, type, count, value) in r.Ifd(exif))
            {
                switch (tag)
                {
                    case TagDateOriginal: dateOriginal = r.Ascii(type, count, value); break;
                    case TagLensModel: lens = r.Ascii(type, count, value); break;
                    case TagWidth: width = (int)r.Number(type, value); break;
                    case TagHeight: height = (int)r.Number(type, value); break;
                }
            }
        }

        m.CameraMake ??= Clean(make);
        m.CameraModel ??= Clean(model);
        m.Lens ??= Clean(lens);
        if (m.Width == 0 && m.Height == 0 && width > 0 && height > 0) { m.Width = width; m.Height = height; }
        // EXIF の日時は撮ったカメラの時刻（Windows と同じく、この PC の時刻として読む）
        if (m.Taken == 0 && ParseDate(dateOriginal ?? date) is { } taken) m.Taken = taken.ToUniversalTime().Ticks;
    }

    /// <summary>
    /// RAW に入っている一番大きい JPEG のプレビューと EXIF の向き（1〜8）。
    /// Windows が読めない RAW のサムネイル・ビューアー用。見つからなければ null。
    /// </summary>
    public static (byte[] Jpeg, int Orientation)? Preview(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
            var r = new Reader(fs);
            var head = r.Bytes(0, 8);
            if (head.Length < 8) return null;
            if (head[0] == 'I' && head[1] == 'I') r.Little = true;
            else if (head[0] == 'M' && head[1] == 'M') r.Little = false;
            else return null;
            if (r.U16(head, 2) is not (42 or 0x4F52 or 0x5352 or 0x55)) return null;

            int orientation = 1;
            long bestOffset = 0, bestLength = 0;
            var visited = new HashSet<long>();
            var queue = new Queue<long>();
            queue.Enqueue(r.U32(head, 4));
            bool first = true;
            while (queue.Count > 0 && visited.Count < 32)
            {
                long ifd = queue.Dequeue();
                if (ifd <= 0 || !visited.Add(ifd)) continue;
                long jpegOffset = 0, jpegLength = 0, stripOffset = 0, stripLength = 0;
                int compression = 0;
                foreach (var (tag, type, count, value) in r.Ifd(ifd))
                {
                    switch (tag)
                    {
                        case 0x0112 when first: orientation = (int)r.Number(type, value); break;
                        case 0x0201: jpegOffset = r.Number(type, value); break;
                        case 0x0202: jpegLength = r.Number(type, value); break;
                        case 0x0103: compression = (int)r.Number(type, value); break;
                        case 0x0111 when count == 1: stripOffset = r.Number(type, value); break;
                        case 0x0117 when count == 1: stripLength = r.Number(type, value); break;
                        case 0x014A: // SubIFDs
                            if (count == 1) queue.Enqueue(r.Number(type, value));
                            else if (count <= 16)
                            {
                                var offs = r.Bytes(r.U32(value, 0), (int)count * 4);
                                for (int i = 0; i + 4 <= offs.Length; i += 4) queue.Enqueue(r.U32(offs, i));
                            }
                            break;
                    }
                }
                // 古い JPEG 形式（6）・JPEG（7）で1つのかたまりなら、それもプレビュー
                if (jpegLength == 0 && compression is 6 or 7 && stripLength > 0) { jpegOffset = stripOffset; jpegLength = stripLength; }
                if (jpegOffset > 0 && jpegLength > bestLength && jpegLength < 64 * 1024 * 1024)
                {
                    var magic = r.Bytes(jpegOffset, 2);
                    if (magic.Length == 2 && magic[0] == 0xFF && magic[1] == 0xD8) { bestOffset = jpegOffset; bestLength = jpegLength; }
                }
                queue.Enqueue(r.NextIfd(ifd));
                first = false;
            }
            if (bestLength == 0) return null;
            var jpeg = r.Bytes(bestOffset, (int)bestLength);
            return jpeg.Length == bestLength ? (jpeg, orientation is >= 1 and <= 8 ? orientation : 1) : null;
        }
        catch { return null; }
    }

    /// <summary>プレビューを画像にする（向きを直し、長い辺を maxSide 以下に）。</summary>
    public static System.Windows.Media.Imaging.BitmapSource? PreviewImage(string path, int maxSide)
    {
        if (Preview(path) is not { } p) return null;
        try
        {
            var bi = new System.Windows.Media.Imaging.BitmapImage();
            bi.BeginInit();
            bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bi.StreamSource = new MemoryStream(p.Jpeg);
            bi.EndInit();
            System.Windows.Media.Imaging.BitmapSource src = bi;
            double s = Math.Min(1.0, (double)maxSide / Math.Max(src.PixelWidth, src.PixelHeight));
            var tg = new System.Windows.Media.TransformGroup();
            if (s < 1) tg.Children.Add(new System.Windows.Media.ScaleTransform(s, s));
            switch (p.Orientation)
            {
                case 2: tg.Children.Add(new System.Windows.Media.ScaleTransform(-1, 1)); break;
                case 3: tg.Children.Add(new System.Windows.Media.RotateTransform(180)); break;
                case 4: tg.Children.Add(new System.Windows.Media.ScaleTransform(1, -1)); break;
                case 5: tg.Children.Add(new System.Windows.Media.ScaleTransform(-1, 1)); tg.Children.Add(new System.Windows.Media.RotateTransform(270)); break;
                case 6: tg.Children.Add(new System.Windows.Media.RotateTransform(90)); break;
                case 7: tg.Children.Add(new System.Windows.Media.ScaleTransform(-1, 1)); tg.Children.Add(new System.Windows.Media.RotateTransform(90)); break;
                case 8: tg.Children.Add(new System.Windows.Media.RotateTransform(270)); break;
            }
            if (tg.Children.Count > 0) src = new System.Windows.Media.Imaging.TransformedBitmap(src, tg);
            src.Freeze();
            return src;
        }
        catch { return null; }
    }

    static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    static DateTime? ParseDate(string? s)
    {
        if (s == null || s.Length < 19) return null;
        if (!DateTime.TryParseExact(s[..19], "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d)) return null;
        return d.Year is >= 1990 and < 2100 ? d : null;
    }

    sealed class Reader(FileStream fs)
    {
        public bool Little;

        public byte[] Bytes(long offset, int count)
        {
            if (offset < 0 || offset >= fs.Length || count <= 0) return [];
            count = (int)Math.Min(count, fs.Length - offset);
            var buf = new byte[count];
            fs.Position = offset;
            int read = 0;
            while (read < count)
            {
                int n = fs.Read(buf, read, count - read);
                if (n <= 0) break;
                read += n;
            }
            return read == count ? buf : buf[..read];
        }

        public ushort U16(byte[] b, int i) => Little ? (ushort)(b[i] | b[i + 1] << 8) : (ushort)(b[i] << 8 | b[i + 1]);
        public uint U32(byte[] b, int i) => Little
            ? (uint)(b[i] | b[i + 1] << 8 | b[i + 2] << 16 | b[i + 3] << 24)
            : (uint)(b[i] << 24 | b[i + 1] << 16 | b[i + 2] << 8 | b[i + 3]);

        /// <summary>IFD の項目（タグ・型・個数・値の4バイト）。壊れたファイルでも読みすぎない。</summary>
        public IEnumerable<(ushort Tag, ushort Type, uint Count, byte[] Value)> Ifd(long offset)
        {
            var countBytes = Bytes(offset, 2);
            if (countBytes.Length < 2) yield break;
            int n = U16(countBytes, 0);
            if (n is 0 or > 1000) yield break;
            var b = Bytes(offset + 2, n * 12);
            for (int i = 0; i + 12 <= b.Length; i += 12)
                yield return (U16(b, i), U16(b, i + 2), U32(b, i + 4), b[(i + 8)..(i + 12)]);
        }

        /// <summary>次の IFD の位置（無ければ 0）。</summary>
        public long NextIfd(long offset)
        {
            var c = Bytes(offset, 2);
            if (c.Length < 2) return 0;
            var b = Bytes(offset + 2 + U16(c, 0) * 12L, 4);
            return b.Length == 4 ? U32(b, 0) : 0;
        }

        /// <summary>SHORT / LONG の値。</summary>
        public long Number(ushort type, byte[] v) => type switch
        {
            3 => U16(v, 0),
            4 or 13 => U32(v, 0),
            _ => 0,
        };

        /// <summary>ASCII の値（4バイトを超えるものは別の場所にある）。</summary>
        public string? Ascii(ushort type, uint count, byte[] v)
        {
            if (type != 2 || count == 0 || count > 256) return null;
            var b = count <= 4 ? v[..(int)count] : Bytes(U32(v, 0), (int)count);
            int end = Array.IndexOf(b, (byte)0);
            return Encoding.ASCII.GetString(b, 0, end >= 0 ? end : b.Length);
        }
    }
}
