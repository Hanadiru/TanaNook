namespace VideoShelf;

/// <summary>
/// タブで扱うメディアの種類（動画・画像・音楽）と、それぞれの拡張子・呼び方・既定の表示。
/// タブごとに <see cref="TabSettings.Media"/> に保存する。
/// </summary>
public static class MediaKinds
{
    public const string Video = "Video";
    public const string Image = "Image";
    public const string Music = "Music";

    public static readonly string[] All = [Video, Image, Music];

    /// <summary>選択中のタブの種類（画面の文言を合わせるのに使う）。</summary>
    public static string Current { get; set; } = Video;

    public static string Normalize(string? media) => media is Image or Music ? media : Video;

    static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".gif", ".bmp", ".dib", ".tif", ".tiff", ".webp",
        ".heic", ".heif", ".avif", ".jxr", ".wdp", ".ico",
        ".dng", ".cr2", ".cr3", ".nef", ".arw", ".orf", ".rw2", ".raf", ".srw", ".pef",
    };

    static readonly HashSet<string> MusicExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".aac", ".flac", ".wav", ".wma", ".ogg", ".oga", ".opus", ".aif", ".aiff",
        ".ape", ".mka", ".alac", ".ac3", ".mid", ".midi", ".amr",
    };

    static readonly HashSet<string> RawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dng", ".cr2", ".cr3", ".nef", ".arw", ".orf", ".rw2", ".raf", ".srw", ".pef",
    };

    static readonly HashSet<string> JpegExtensions = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".jpe", ".jfif" };

    /// <summary>動画・画像・音楽のどれかの拡張子か（既定のアプリで開いてよいファイルか）。</summary>
    public static bool IsKnownMediaFile(string path)
    {
        var ext = System.IO.Path.GetExtension(path);
        return ext.Length > 1 && (Extensions(Video).Contains(ext) || Extensions(Image).Contains(ext) || Extensions(Music).Contains(ext));
    }

    public static bool IsRaw(string path) => RawExtensions.Contains(System.IO.Path.GetExtension(path));
    public static bool IsJpeg(string path) => JpegExtensions.Contains(System.IO.Path.GetExtension(path));

    public static HashSet<string> Extensions(string media) => Normalize(media) switch
    {
        Image => ImageExtensions,
        Music => MusicExtensions,
        _ => Scanner.VideoExtensions,
    };

    /// <summary>タブの種類の名前（「動画」「画像」「音楽」）。</summary>
    public static string Label(string media) => Loc.IsEnglish
        ? Normalize(media) switch { Image => "image", Music => "music", _ => "video" }
        : Normalize(media) switch { Image => "画像", Music => "音楽", _ => "動画" };

    // 英語の文の中で使う言い方（日本語の「動画」「本」などは英語では同じ語を使い分けるため、ここで直接決める）

    /// <summary>1件を指す言葉（「動画」「画像」「曲」）。</summary>
    public static string Noun(string media) => Loc.IsEnglish
        ? Normalize(media) switch { Image => "images", Music => "songs", _ => "videos" }
        : Normalize(media) switch { Image => "画像", Music => "曲", _ => "動画" };

    /// <summary>数える単位（「本」「枚」「曲」）。</summary>
    public static string Unit(string media) => Loc.IsEnglish
        ? Noun(media)
        : Normalize(media) switch { Image => "枚", Music => "曲", _ => "本" };

    /// <summary>開いた回数の呼び方（画像は「表示回数」）。</summary>
    public static string CountLabel(string media) => Normalize(media) == Image ? Loc.T("表示回数") : Loc.T("再生回数");

    /// <summary>開くことの呼び方（画像は「表示」）。</summary>
    public static string Verb(string media) => Loc.IsEnglish
        ? (Normalize(media) == Image ? "viewed" : "played")
        : (Normalize(media) == Image ? "表示" : "再生");

    /// <summary>タブ・プレースホルダーのアイコン（Segoe Fluent Icons）。</summary>
    public static string Glyph(string media) => Normalize(media) switch { Image => "", Music => "", _ => "" };

    /// <summary>その種類に一番合う表示（画像は敷き詰め、音楽は詳細リスト）。</summary>
    public static string DefaultView(string media) => Normalize(media) switch { Image => "Thumbs", Music => "List", _ => "Grid" };

    // 選択中のタブ向けの短い書き方
    public static string N => Noun(Current);
    public static string U => Unit(Current);
}
