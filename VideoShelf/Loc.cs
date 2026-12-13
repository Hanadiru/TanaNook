using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Markup;

namespace VideoShelf;

/// <summary>
/// 画面の言葉の切り替え（日本語 / 英語）。ソースの日本語をそのままキーにし、英語は埋め込みの en.json から引く。
/// 訳が無い言葉は日本語のまま出す。言語は起動時に一度だけ決める（切り替えは再起動で反映）。
/// </summary>
public static class Loc
{
    /// <summary>設定の値。"auto"（Windows の表示言語に合わせる）/ "ja" / "en"。</summary>
    public static readonly string[] Choices = { "auto", "ja", "en" };

    /// <summary>今の言語（"ja" か "en"）。</summary>
    public static string Lang { get; private set; } = "ja";
    public static bool IsEnglish => Lang == "en";

    static Dictionary<string, string>? _dict;

    /// <summary>設定の値から言語を決める。"auto" や不明な値は Windows の表示言語（日本語なら日本語、それ以外は英語）。</summary>
    public static string Resolve(string? setting) => setting switch
    {
        "ja" => "ja",
        "en" => "en",
        _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja" ? "ja" : "en",
    };

    public static void Init(string? setting)
    {
        Lang = Resolve(setting);
        _dict = Lang == "en" ? LoadDictionary("en.json") : null;
        // WPF 標準の言葉（入力欄の右クリックの「切り取り・コピー・貼り付け」など）も合わせる。
        // 数字や日付の書き方（CurrentCulture）は Windows の設定のまま。
        var ui = CultureInfo.GetCultureInfo(Lang == "en" ? "en-US" : "ja-JP");
        if (CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != Lang)
        {
            CultureInfo.DefaultThreadCurrentUICulture = ui;
            CultureInfo.CurrentUICulture = ui;
        }
    }

    /// <summary>起動時、画面を作る前に呼ぶ。settings.json の Language だけを読む（壊れていても既定で続ける）。</summary>
    public static void InitFromSettingsFile()
    {
        string? lang = null;
        try
        {
            var path = DataStore.PathOf(DataStore.SettingsFileName);
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("Language", out var v) && v.ValueKind == JsonValueKind.String)
                    lang = v.GetString();
            }
        }
        catch { }
        Init(lang);
    }

    internal static Dictionary<string, string> LoadDictionary(string name)
    {
        using var s = typeof(Loc).Assembly.GetManifestResourceStream(name);
        if (s == null) return new();
        return JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? new();
    }

    /// <summary>言葉を今の言語にする。</summary>
    public static string T(string ja) => _dict != null && _dict.TryGetValue(ja, out var s) ? s : ja;

    /// <summary>"{0}" などを含む言葉を今の言語にしてから埋め込む（語順は訳ごとに変えられる）。</summary>
    public static string F(string ja, params object?[] args) => string.Format(CultureInfo.CurrentCulture, T(ja), args);
}

/// <summary>XAML 用: {l:T '日本語'} で、その言葉を今の言語にして入れる。</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public TExtension() { }
    public TExtension(string key) { Key = key; }

    [ConstructorArgument("key")]
    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.T(Key);
}
