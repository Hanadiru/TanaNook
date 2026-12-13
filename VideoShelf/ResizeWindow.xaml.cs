using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace VideoShelf;

/// <summary>選んだ画像ファイルの大きさ（ピクセル数）を変える画面。実行もここで行い、結果を返す。</summary>
public partial class ResizeWindow : Window
{
    readonly IReadOnlyList<VideoItem> _items;
    readonly AppSettings _settings;
    readonly Dictionary<VideoItem, (int W, int H)> _sizes = new();
    bool _ready;
    bool _running;
    volatile bool _cancel;

    /// <summary>処理した結果（画像ごと）と、元の項目。</summary>
    public List<(VideoItem Item, ImageResizer.Result Result)> Results { get; } = new();
    public ImageResizer.Options? UsedOptions { get; private set; }

    public ResizeWindow(IReadOnlyList<VideoItem> items, AppSettings settings)
    {
        InitializeComponent();
        _items = items;
        _settings = settings;
        HeaderText.Text = items.Count == 1 ? Loc.F("「{0}」のサイズを変更", items[0].Name) : Loc.F("{0:N0} 枚の画像のサイズを変更", items.Count);

        // 前回の選び方を使う
        LongEdgeBox.Text = settings.ResizeLongEdge.ToString();
        foreach (ComboBoxItem i in PercentCombo.Items) if ((string)i.Tag == settings.ResizePercent.ToString()) PercentCombo.SelectedItem = i;
        (settings.ResizeMode == "Percent" ? PercentRadio : LongEdgeRadio).IsChecked = true;
        NoUpscaleBox.IsChecked = settings.ResizeNoUpscale;
        FormatCombo.SelectedIndex = settings.ResizeToJpeg ? 1 : 0;
        QualitySlider.Value = Math.Clamp(settings.ResizeQuality, 50, 100);
        FolderBox.Text = settings.ResizeFolder;
        (settings.ResizeSave switch { "Folder" => FolderRadio, "Overwrite" => OverwriteRadio, _ => SubfolderRadio }).IsChecked = true;

        // 例の表示用に大きさを調べる（読み込み済みの情報、なければファイルの頭だけ読む）
        foreach (var item in items)
            if (item.MetaIfLoaded is { Width: > 0, Height: > 0 } m) _sizes[item] = (m.Width, m.Height);
        _ready = true;
        UpdateUi();
        Closing += (_, e) =>
        {
            if (!_running) return;
            _cancel = true; // 実行中に閉じようとしたら、今の1枚が終わったところで止める
            e.Cancel = true;
        };
        Loaded += async (_, _) =>
        {
            var missing = items.Where(i => !_sizes.ContainsKey(i)).Take(500).ToList();
            if (missing.Count == 0) return;
            var found = await Task.Run(() => missing
                .Select(i => (i, s: i.Locations.FirstOrDefault(File.Exists) is { } p ? ImageResizer.ReadSize(p) : null))
                .Where(x => x.s != null).ToList());
            foreach (var (i, s) in found) _sizes[i] = s!.Value;
            UpdateUi();
        };
    }

    ImageResizer.Options? ReadOptions(out string? error)
    {
        error = null;
        int longEdge = 0;
        if (LongEdgeRadio.IsChecked == true && (!int.TryParse(LongEdgeBox.Text.Trim(), out longEdge) || longEdge < 16 || longEdge > 30000))
        {
            error = Loc.T("長い辺は 16～30000 ピクセルの数で指定してください。");
            return null;
        }
        if (FolderRadio.IsChecked == true && FolderBox.Text.Trim().Length == 0)
        {
            error = Loc.T("保存先のフォルダを指定してください。");
            return null;
        }
        return new ImageResizer.Options
        {
            Mode = PercentRadio.IsChecked == true ? ImageResizer.SizeMode.Percent : ImageResizer.SizeMode.LongEdge,
            LongEdge = longEdge > 0 ? longEdge : 1920,
            Percent = int.Parse((string)((ComboBoxItem)PercentCombo.SelectedItem).Tag),
            NoUpscale = NoUpscaleBox.IsChecked == true,
            ToJpeg = FormatCombo.SelectedIndex == 1,
            JpegQuality = (int)QualitySlider.Value,
            Save = OverwriteRadio.IsChecked == true ? ImageResizer.SaveMode.Overwrite
                 : FolderRadio.IsChecked == true ? ImageResizer.SaveMode.Folder
                 : ImageResizer.SaveMode.Subfolder,
            Folder = FolderBox.Text.Trim(),
        };
    }

    void UpdateUi()
    {
        if (!_ready || _running) return;
        bool overwrite = OverwriteRadio.IsChecked == true;
        FolderRow.IsEnabled = FolderRadio.IsChecked == true;
        OverwriteNote.Visibility = overwrite ? Visibility.Visible : Visibility.Collapsed;
        // 上書きでは形式を変えない
        FormatCombo.IsEnabled = !overwrite;
        if (overwrite && FormatCombo.SelectedIndex != 0) FormatCombo.SelectedIndex = 0;
        LongEdgeBox.IsEnabled = LongEdgeRadio.IsChecked == true;
        PercentCombo.IsEnabled = PercentRadio.IsChecked == true;

        var o = ReadOptions(out var error);
        if (o == null)
        {
            ExampleText.Text = error;
            OkButton.IsEnabled = false;
            return;
        }
        OkButton.IsEnabled = true;
        OkText.Text = overwrite ? Loc.T("上書きして変更") : Loc.T("サイズを変更");

        int change = 0, keep = 0;
        string? example = null;
        foreach (var item in _items)
        {
            if (!_sizes.TryGetValue(item, out var s)) continue;
            if (ImageResizer.TargetSize(s.W, s.H, o) is { } t)
            {
                change++;
                example ??= Loc.F("例: {0}  {1} × {2} → {3} × {4}", item.Name, s.W, s.H, t.W, t.H);
            }
            else keep++;
        }
        var lines = new List<string>();
        if (example != null) lines.Add(example);
        if (_sizes.Count > 0)
            lines.Add(keep > 0 ? Loc.F("変更する {0:N0} 枚・そのままの {1:N0} 枚（すでに指定より小さい）", change, keep) + (_sizes.Count < _items.Count ? Loc.T("（大きさが分かった分）") : "")
                               : Loc.F("{0:N0} 枚を変更します", change) + (_sizes.Count < _items.Count ? Loc.T("（大きさが分かった分）") : ""));
        lines.Add(o.Save switch
        {
            ImageResizer.SaveMode.Overwrite => Loc.T("保存先: 元のファイルを上書き"),
            ImageResizer.SaveMode.Folder => Loc.F("保存先: {0}", o.Folder),
            _ => Loc.T("保存先: 各画像と同じ場所の resized フォルダ（同じ名前があれば「名前 (2)」）"),
        });
        ExampleText.Text = string.Join("\n", lines);
    }

    void Option_Changed(object sender, RoutedEventArgs e) => UpdateUi();

    void Quality_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (QualityText != null) QualityText.Text = ((int)e.NewValue).ToString();
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = Loc.T("保存先のフォルダを選択") };
        if (Directory.Exists(FolderBox.Text)) dlg.InitialDirectory = FolderBox.Text;
        if (dlg.ShowDialog(this) == true)
        {
            FolderBox.Text = dlg.FolderName;
            FolderRadio.IsChecked = true;
        }
    }

    void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            _cancel = true; // 今の1枚が終わったら止める
            CancelButton.IsEnabled = false;
            e.Handled = true;
            return;
        }
        DialogResult = false;
    }

    async void Ok_Click(object sender, RoutedEventArgs e)
    {
        var o = ReadOptions(out var error);
        if (o == null) { MessageBox.Show(this, error, "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (o.Save == ImageResizer.SaveMode.Overwrite && MessageBox.Show(this,
                Loc.F("{0:N0} 枚の元の画像を、縮小した画像で上書きします。\n元に戻せません。よろしいですか？", _items.Count),
                "TanaNook", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;

        // 次回のために覚える
        _settings.ResizeMode = o.Mode == ImageResizer.SizeMode.Percent ? "Percent" : "LongEdge";
        _settings.ResizeLongEdge = o.LongEdge;
        _settings.ResizePercent = o.Percent;
        _settings.ResizeNoUpscale = o.NoUpscale;
        _settings.ResizeToJpeg = o.ToJpeg;
        _settings.ResizeQuality = o.JpegQuality;
        _settings.ResizeSave = o.Save.ToString();
        if (o.Folder.Length > 0) _settings.ResizeFolder = o.Folder;
        UsedOptions = o;

        _running = true;
        foreach (var c in new FrameworkElement[] { OkButton, LongEdgeRadio, PercentRadio, LongEdgeBox, PercentCombo, NoUpscaleBox,
                                                    FormatCombo, QualitySlider, SubfolderRadio, FolderRadio, FolderRow, OverwriteRadio })
            c.IsEnabled = false;
        CancelButton.Content = Loc.T("中止");
        CancelButton.IsCancel = false; // 実行中は閉じずに「中止」として扱う
        Progress.Visibility = Visibility.Visible;
        Progress.Maximum = _items.Count;

        var items = _items.ToList();
        var progress = new Progress<(int Done, string Name)>(p =>
        {
            Progress.Value = p.Done;
            ExampleText.Text = $"{p.Done:N0} / {items.Count:N0}  {p.Name}";
        });
        // WPF の画像処理（透明部分の塗りつぶしなど）は STA のスレッドで行う
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            int n = 0;
            foreach (var item in items)
            {
                if (_cancel) break;
                ((IProgress<(int, string)>)progress).Report((n, item.Name));
                var source = item.Locations.FirstOrDefault(File.Exists);
                var r = source == null
                    ? new ImageResizer.Result(item.Path, null, ImageResizer.Outcome.Failed, Loc.T("ファイルが見つかりません"))
                    : ImageResizer.Resize(source, o);
                lock (Results) Results.Add((item, r));
                n++;
            }
            done.SetResult();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task;
        _running = false;
        DialogResult = true;
    }
}
