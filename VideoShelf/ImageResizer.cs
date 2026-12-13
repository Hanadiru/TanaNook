using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VideoShelf;

/// <summary>画像ファイルそのものの大きさ（ピクセル数）を変える。アプリの表示には関係しない。</summary>
public static class ImageResizer
{
    public enum SizeMode { LongEdge, Percent }
    public enum SaveMode { Subfolder, Folder, Overwrite }

    public sealed class Options
    {
        public SizeMode Mode { get; init; } = SizeMode.LongEdge;
        /// <summary>長い辺のピクセル数（LongEdge）。</summary>
        public int LongEdge { get; init; } = 1920;
        /// <summary>割合（Percent。1～100）。</summary>
        public int Percent { get; init; } = 50;
        /// <summary>元より大きくしない（大きくなるものはそのまま・コピーしない）。</summary>
        public bool NoUpscale { get; init; } = true;
        /// <summary>すべて JPEG で保存する（false なら元の形式。保存できない形式は JPEG）。</summary>
        public bool ToJpeg { get; init; }
        public int JpegQuality { get; init; } = 90;
        public SaveMode Save { get; init; } = SaveMode.Subfolder;
        /// <summary>Subfolder のときのフォルダ名 / Folder のときの保存先。</summary>
        public string SubfolderName { get; init; } = "resized";
        public string Folder { get; init; } = "";
    }

    public enum Outcome { Resized, Skipped, Failed }

    public sealed record Result(string Source, string? Output, Outcome Outcome, string Message, int OldW = 0, int OldH = 0, int NewW = 0, int NewH = 0);

    /// <summary>元の大きさから新しい大きさを決める（変えないなら null）。</summary>
    public static (int W, int H)? TargetSize(int w, int h, Options o)
    {
        if (w <= 0 || h <= 0) return null;
        double scale = o.Mode == SizeMode.Percent
            ? Math.Clamp(o.Percent, 1, 1000) / 100.0
            : (double)Math.Max(1, o.LongEdge) / Math.Max(w, h);
        if (o.NoUpscale && scale >= 1) return null;
        int nw = Math.Max(1, (int)Math.Round(w * scale));
        int nh = Math.Max(1, (int)Math.Round(h * scale));
        return nw == w && nh == h ? null : (nw, nh);
    }

    public static Result Resize(string source, Options o)
    {
        try
        {
            if (!File.Exists(source)) return new(source, null, Outcome.Failed, Loc.T("ファイルが見つかりません"));
            var bytes = File.ReadAllBytes(source);

            BitmapFrame frame;
            try
            {
                // 大きさ・情報だけ読む（画素は縮小するときに縮めながら読む。巨大な画像でメモリを使い切らないため）
                var decoder = BitmapDecoder.Create(new MemoryStream(bytes),
                    BitmapCreateOptions.DelayCreation | BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
                frame = decoder.Frames[0];
                _ = frame.PixelWidth;
            }
            catch
            {
                return new(source, null, Outcome.Failed, Loc.T("この形式は読み込めません（Windows に対応するコーデックがありません）"));
            }

            int w = frame.PixelWidth, h = frame.PixelHeight;
            if (TargetSize(w, h, o) is not { } size)
                return new(source, null, Outcome.Skipped, Loc.T("すでに指定より小さいので変更しません"), w, h, w, h);
            if ((long)size.W * size.H > 250_000_000)
                return new(source, null, Outcome.Failed, Loc.T("仕上がりが大きすぎます（2億5千万画素まで）"), w, h);

            // 縮小は WIC の高品質な縮小（デコード時に大きさを指定）で行う
            var scaled = new BitmapImage();
            scaled.BeginInit();
            scaled.CacheOption = BitmapCacheOption.OnLoad;
            scaled.CreateOptions = BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile;
            scaled.StreamSource = new MemoryStream(bytes);
            scaled.DecodePixelWidth = size.W;
            scaled.DecodePixelHeight = size.H;
            scaled.EndInit();
            scaled.Freeze();

            var ext = Path.GetExtension(source).ToLowerInvariant();
            var (encoder, outExt) = CreateEncoder(o.ToJpeg && o.Save != SaveMode.Overwrite ? ".jpg" : ext, o.JpegQuality);
            // 上書きは同じ形式で保存できるものだけ（RAW・HEIC・WebP などを JPEG に置き換えて元を消すことはしない）
            if (o.Save == SaveMode.Overwrite && outExt != ext)
                return new(source, null, Outcome.Skipped, Loc.T("この形式は上書きできません（別の場所に保存してください）"), w, h, w, h);
            BitmapSource pixels = scaled;
            if (encoder is JpegBitmapEncoder or BmpBitmapEncoder && pixels.Format != PixelFormats.Bgr24 && pixels.Format != PixelFormats.Gray8)
            {
                // 透明部分は白で塗ってから JPEG・BMP にする
                pixels = FlattenOnWhite(pixels);
            }

            // 撮影日時・向きなどの情報はできるだけ残す（JPEG → JPEG など同じ仕組みのときだけ）
            BitmapMetadata? meta = null;
            try
            {
                if (frame.Metadata is BitmapMetadata m && (encoder is JpegBitmapEncoder && ext is ".jpg" or ".jpeg" or ".jpe" or ".jfif"
                                                           || encoder is TiffBitmapEncoder && ext is ".tif" or ".tiff"))
                {
                    meta = m.Clone();
                    try { meta.SetQuery("/app1/ifd/exif/{ushort=40962}", (uint)size.W); } catch { }
                    try { meta.SetQuery("/app1/ifd/exif/{ushort=40963}", (uint)size.H); } catch { }
                }
            }
            catch { meta = null; }

            var dest = Destination(source, outExt, o);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            var tmp = dest + ".vstmp";
            try
            {
                Save(encoder, pixels, meta, tmp);
            }
            catch when (meta != null)
            {
                // 情報を付けたまま保存できなければ、情報なしで保存し直す
                (encoder, _) = CreateEncoder(outExt, o.JpegQuality);
                Save(encoder, pixels, null, tmp);
            }
            File.Move(tmp, dest, overwrite: true);
            // 形式を変えて上書きしたときは、元のファイルを消す（例: .png → .jpg）
            if (o.Save == SaveMode.Overwrite && !string.Equals(dest, source, StringComparison.OrdinalIgnoreCase))
                File.Delete(source);
            return new(source, dest, Outcome.Resized, "", w, h, size.W, size.H);
        }
        catch (Exception ex)
        {
            return new(source, null, Outcome.Failed, ex.Message);
        }
    }

    static void Save(BitmapEncoder encoder, BitmapSource pixels, BitmapMetadata? meta, string path)
    {
        encoder.Frames.Add(BitmapFrame.Create(pixels, null, meta, null));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    static (BitmapEncoder Encoder, string Ext) CreateEncoder(string ext, int quality) => ext switch
    {
        ".png" => (new PngBitmapEncoder(), ".png"),
        ".bmp" or ".dib" => (new BmpBitmapEncoder(), ext),
        ".tif" or ".tiff" => (new TiffBitmapEncoder(), ext),
        ".gif" => (new GifBitmapEncoder(), ".gif"),
        ".jxr" or ".wdp" => (new WmpBitmapEncoder(), ext),
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => (new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 1, 100) }, ext),
        // WebP・HEIC・RAW などは保存できないので JPEG にする
        _ => (new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 1, 100) }, ".jpg"),
    };

    static BitmapSource FlattenOnWhite(BitmapSource src)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var rect = new System.Windows.Rect(0, 0, src.PixelWidth, src.PixelHeight);
            dc.DrawRectangle(Brushes.White, null, rect);
            dc.DrawImage(src, rect);
        }
        var rtb = new RenderTargetBitmap(src.PixelWidth, src.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var bgr = new FormatConvertedBitmap(rtb, PixelFormats.Bgr24, null, 0);
        bgr.Freeze();
        return bgr;
    }

    /// <summary>保存先のパス。上書き以外は同じ名前があれば「名前 (2)」のようにする。</summary>
    static string Destination(string source, string outExt, Options o)
    {
        var stem = Path.GetFileNameWithoutExtension(source);
        var dir = o.Save switch
        {
            SaveMode.Folder => o.Folder,
            SaveMode.Overwrite => Path.GetDirectoryName(source)!,
            _ => Path.Combine(Path.GetDirectoryName(source)!, o.SubfolderName),
        };
        var path = Path.Combine(dir, stem + outExt);
        if (o.Save == SaveMode.Overwrite)
        {
            // 形式が変わる上書きで、別のファイルと同じ名前になってしまうときは番号を付ける
            if (string.Equals(path, source, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return path;
        }
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(dir, $"{stem} ({n}){outExt}");
        return path;
    }

    /// <summary>ファイルの大きさ（ピクセル）を、中身を全部読まずに調べる。読めなければ null。</summary>
    public static (int W, int H)? ReadSize(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var d = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var f = d.Frames[0];
            return (f.PixelWidth, f.PixelHeight);
        }
        catch { return null; }
    }
}
