using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace VideoShelf;

/// <summary>アプリ全体の設定（重ねたカードの大きさ・プレビュー・終了時の自動エクスポート・サムネイル）。</summary>
public partial class SettingsWindow : Window
{
    readonly AppSettings _settings;
    readonly double _originalStack;
    readonly Action<double> _previewStack;
    readonly Func<Task<string?>> _cleanThumbs;
    bool _ready;

    /// <summary>最後に開いていた項目（アプリを開いている間は、次に設定を開いたときも同じ項目から）。</summary>
    static int s_lastPage;

    public SettingsWindow(AppSettings settings, Action<double> previewStack, Func<Task<string?>> cleanThumbs)
    {
        InitializeComponent();
        InitAbout();
        _settings = settings;
        _previewStack = previewStack;
        _cleanThumbs = cleanThumbs;
        _originalStack = settings.StackScale;

        StackSlider.Value = Math.Round(settings.StackScale * 100);
        LanguageCombo.SelectedItem = LanguageCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == settings.Language)
                                     ?? LanguageCombo.Items[0];
        AutoExportBox.IsChecked = settings.AutoExport;
        ExportDirBox.Text = string.IsNullOrWhiteSpace(settings.AutoExportDir) ? MainWindow.DefaultExportDir : settings.AutoExportDir;
        DefaultExportText.Text = Loc.F("既定: {0}", MainWindow.DefaultExportDir);
        FfmpegPathBox.Text = settings.FfmpegPath;
        FfmpegWingetText.Text = Ffmpeg.WingetCommand;
        // 0 以下は無制限。それ以外は一番近い値を選ぶ
        var memItems = MemoryCombo.Items.OfType<ComboBoxItem>().ToList();
        MemoryCombo.SelectedItem = settings.ThumbMemoryMB <= 0
            ? memItems.First(i => (string)i.Tag == "0")
            : memItems.Where(i => (string)i.Tag != "0")
                      .OrderBy(i => Math.Abs(int.Parse((string)i.Tag) - settings.ThumbMemoryMB)).First();
        HoverPreviewBox.IsChecked = settings.HoverPreview;
        HoverSoundBox.IsChecked = settings.HoverPreviewSound;
        MusicPreviewBox.IsChecked = settings.MusicHoverPreview;
        PausesMusicBox.IsChecked = settings.PreviewPausesMusic;
        InternalPlayerBox.IsChecked = settings.InternalVideoPlayer;
        VideoResumeBox.IsChecked = settings.VideoResume;
        VideoResumeBox.IsEnabled = settings.InternalVideoPlayer;
        var musicStartItems = MusicStartCombo.Items.Cast<ComboBoxItem>().ToList();
        MusicStartCombo.SelectedItem = musicStartItems.OrderBy(i => Math.Abs(double.Parse((string)i.Tag, System.Globalization.CultureInfo.InvariantCulture) - settings.MusicPreviewStart)).First();
        MusicStartPanel.IsEnabled = settings.MusicHoverPreview;
        ItemToolTipBox.IsChecked = settings.ItemToolTips;
        SimilarCombo.SelectedIndex = Math.Clamp(settings.SimilarLevel, 0, 2);
        GpuBox.IsChecked = settings.GpuRendering;
        var speedItems = HoverSpeedCombo.Items.OfType<ComboBoxItem>().ToList();
        HoverSpeedCombo.SelectedItem = speedItems.OrderBy(i => Math.Abs(double.Parse((string)i.Tag, System.Globalization.CultureInfo.InvariantCulture) - settings.HoverPreviewSpeed)).First();
        var startItems = HoverStartCombo.Items.OfType<ComboBoxItem>().ToList();
        HoverStartCombo.SelectedItem = startItems.OrderBy(i => Math.Abs(double.Parse((string)i.Tag, System.Globalization.CultureInfo.InvariantCulture) - settings.HoverPreviewStart)).First();
        // 0 は「保存しない」。それ以外は一番近い値を選ぶ
        var cacheItems = PreviewCacheCombo.Items.OfType<ComboBoxItem>().ToList();
        PreviewCacheCombo.SelectedItem = settings.PreviewCacheMB <= 0
            ? cacheItems.First(i => (string)i.Tag == "0")
            : cacheItems.Where(i => (string)i.Tag != "0")
                        .OrderBy(i => Math.Abs(int.Parse((string)i.Tag) - settings.PreviewCacheMB)).First();
        var slideItems = SlideCombo.Items.OfType<ComboBoxItem>().ToList();
        SlideCombo.SelectedItem = slideItems.OrderBy(i => Math.Abs(double.Parse((string)i.Tag, System.Globalization.CultureInfo.InvariantCulture) - settings.SlideshowSeconds)).First();
        SlideFadeCombo.SelectedItem = SlideFadeCombo.Items.OfType<ComboBoxItem>()
            .OrderBy(i => Math.Abs(double.Parse((string)i.Tag, System.Globalization.CultureInfo.InvariantCulture) - settings.SlideshowFadeSeconds)).First();
        ExportNote.Text = Loc.T("設定・タブ・再生回数・お気に入りなどを保存します（サムネイルは含みません）。「⋯ → バックアップから復元...」で元に戻せます。手動で作ったバックアップは自動では削除されません。");

        _ready = true;
        NavList.SelectedIndex = Math.Clamp(s_lastPage, 0, NavList.Items.Count - 1);
        UpdateExportDefault();
        _ = UpdateFfmpegStatusAsync();
        UpdateStackLabel();
        UpdateExportPanel();
        UpdateHoverPanel();
        // 画面が小さいときも、ウィンドウが画面からはみ出さないように（中身はスクロールする）
        var work = SystemParameters.WorkArea;
        Height = Math.Min(Height, Math.Max(MinHeight, work.Height - 32));
        Width = Math.Min(Width, Math.Max(MinWidth, work.Width - 32));
        Loaded += async (_, _) => { await RefreshPreviewCacheAsync(); await RefreshDiskAsync(); };
        Closed += (_, _) =>
        {
            // キャンセルしたら試しに動かした大きさを戻す
            if (DialogResult != true) _previewStack(_originalStack);
        };
    }

    async Task RefreshDiskAsync()
    {
        var (count, bytes) = await Task.Run(ThumbnailService.DiskUsage);
        var (memCount, memBytes) = ThumbnailService.Instance.MemoryUsage;
        DiskText.Text = Loc.F("ディスク: {0:N0} 枚・{1:N0} MB（1枚平均 {2:N0} KB）\n", count, bytes / 1048576.0, (count > 0 ? bytes / count / 1024.0 : 0))
                        + Loc.F("メモリ: {0:N0} 枚・{1:N0} MB", memCount, memBytes / 1048576.0);
    }

    async Task RefreshPreviewCacheAsync()
    {
        var (count, bytes) = await Task.Run(PreviewClips.Usage);
        PreviewCacheText.Text = !PreviewClips.Available
            ? Loc.T("ffmpeg が見つからないため、一部の形式はプレビューできません（「全般」の ffmpeg で設定できます）。")
            : Loc.F("キャッシュ: {0:N0} 本・{1:N1} MB", count, bytes / 1048576.0);
    }

    async void ClearPreviewCache_Click(object sender, RoutedEventArgs e)
    {
        await Task.Run(PreviewClips.Clear);
        await RefreshPreviewCacheAsync();
    }

    void StackSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        UpdateStackLabel();
        _previewStack(StackSlider.Value / 100);
    }

    void UpdateStackLabel() => StackValue.Text = $"{StackSlider.Value:0}%";

    void AutoExport_Changed(object sender, RoutedEventArgs e) => UpdateExportPanel();

    void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NavList.SelectedItem is not ListBoxItem item) return;
        ShowPage((string)item.Tag);
    }

    void ShowPage(string tag)
    {
        foreach (var page in new[] { PageGeneral, PageList, PagePreview, PageMedia, PageBackup, PageAbout })
            page.Visibility = page.Name == "Page" + tag ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.ScrollToTop();
        s_lastPage = NavList.SelectedIndex;
    }

    /// <summary>項目を選ぶ。"Ffmpeg" は「全般」の ffmpeg の欄まで移動する。</summary>
    internal void SelectPage(string tag)
    {
        bool ffmpeg = tag == "Ffmpeg";
        NavList.SelectedItem = NavList.Items.OfType<ListBoxItem>().First(i => (string)i.Tag == (ffmpeg ? "General" : tag));
        if (!ffmpeg) return;
        if (IsLoaded) FfmpegCard.BringIntoView();
        else Loaded += (_, _) => Dispatcher.BeginInvoke(() => FfmpegCard.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    // ---------------- このアプリについて ----------------

    /// <summary>公開しているページ（ソース・リリース）。</summary>
    internal const string ProjectUrl = "https://github.com/Hanadiru/TanaNook";
    internal const string ReleasesUrl = ProjectUrl + "/releases";

    /// <summary>バージョン（"1.0.0"）と、作ったソースのコミット（"d8c9979"。分からなければ null）。</summary>
    internal static (string Version, string? Commit) AppVersion()
    {
        var asm = typeof(SettingsWindow).Assembly;
        var info = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                      .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(info)) return (asm.GetName().Version?.ToString(3) ?? "?", null);
        int plus = info.IndexOf('+');
        if (plus < 0) return (info, null);
        var commit = info[(plus + 1)..];
        return (info[..plus], commit.Length > 7 ? commit[..7] : commit.Length > 0 ? commit : null);
    }

    /// <summary>exe に入れた LICENSE の文（無ければ null）。</summary>
    internal static string? LicenseText()
    {
        try
        {
            using var stream = typeof(SettingsWindow).Assembly.GetManifestResourceStream("LICENSE.txt");
            if (stream == null) return null;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Replace("\r\n", "\n").Replace("\n", Environment.NewLine).Trim();
        }
        catch { return null; }
    }

    void InitAbout()
    {
        var (version, commit) = AppVersion();
        VersionText.Text = Loc.F("バージョン {0}", version);
        BuildText.Text = commit != null ? Loc.F("ビルド: {0}", commit) : "";
        BuildText.Visibility = commit != null ? Visibility.Visible : Visibility.Collapsed;
        var copyright = typeof(SettingsWindow).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyCopyrightAttribute), false)
            .OfType<System.Reflection.AssemblyCopyrightAttribute>().FirstOrDefault()?.Copyright ?? "";
        CopyrightText.Text = copyright.Replace("MIT License.", "").Trim().TrimEnd('.');
        LicenseBox.Text = LicenseText() ?? "MIT License";
        ProjectPageButton.ToolTip = ProjectUrl;
        ReleasesButton.ToolTip = ReleasesUrl;
    }

    static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    void ProjectPage_Click(object sender, RoutedEventArgs e) => OpenUrl(ProjectUrl);
    void Releases_Click(object sender, RoutedEventArgs e) => OpenUrl(ReleasesUrl);

    // ---------------- ffmpeg ----------------

    int _ffmpegCheck;

    /// <summary>入力された場所を ffmpeg.exe のパスにする（フォルダを入れたら、その中の ffmpeg.exe）。空なら空。</summary>
    static string NormalizeFfmpegInput(string text)
    {
        var t = text.Trim().Trim('"');
        if (t.Length == 0) return "";
        try
        {
            if (Path.IsPathFullyQualified(t) && Directory.Exists(t)) return Path.Combine(t, "ffmpeg.exe");
        }
        catch { }
        return t;
    }

    void FfmpegPath_TextChanged(object sender, TextChangedEventArgs e) => _ = UpdateFfmpegStatusAsync(400);

    /// <summary>今の入力で使われる ffmpeg と、その版を表示する（入力が止まってから調べる）。</summary>
    async Task UpdateFfmpegStatusAsync(int delay = 0)
    {
        int check = ++_ffmpegCheck;
        if (delay > 0) await Task.Delay(delay);
        if (check != _ffmpegCheck) return;
        var input = NormalizeFfmpegInput(FfmpegPathBox.Text);
        FfmpegStatus.Text = Loc.T("確認しています...");
        FfmpegIcon.Text = "\uE895";
        FfmpegIcon.Foreground = FfmpegStatus.Foreground;
        var (path, found, version) = await Task.Run(() =>
        {
            var p = Ffmpeg.Locate(input, out bool f);
            return (p, f, p != null ? Ffmpeg.Version(p) : null);
        });
        if (check != _ffmpegCheck) return;
        string text;
        bool ok = path != null && version != null;
        if (path == null)
            text = input.Length > 0
                ? Loc.T("指定した場所に ffmpeg.exe が見つかりません。ほかの場所にも見つかりませんでした。")
                : Loc.T("ffmpeg が見つかりません。Windows で再生できない形式の再生・プレビュー・サムネイル作成は使えません。");
        else if (version == null)
            text = Loc.F("{0} を ffmpeg として起動できませんでした。", path);
        else if (input.Length > 0 && !found)
            text = Loc.F("指定した場所に ffmpeg.exe が見つからないため、自動で見つかった {0}（バージョン {1}）を使います。", path, version);
        else if (found)
            text = Loc.F("使用できます: {0}（バージョン {1}）", path, version);
        else
            text = Loc.F("自動で見つかりました: {0}（バージョン {1}）", path, version);
        FfmpegStatus.Text = text;
        FfmpegIcon.Text = ok && !(input.Length > 0 && !found) ? "\uE73E" : "\uE7BA";
        FfmpegIcon.Foreground = ok && !(input.Length > 0 && !found)
            ? (Brush?)TryFindResource("SystemFillColorSuccessBrush") ?? Brushes.SeaGreen
            : (Brush?)TryFindResource("SystemFillColorCautionBrush") ?? Brushes.DarkOrange;
    }

    void BrowseFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.T("ffmpeg.exe を選ぶ"),
            Filter = "ffmpeg.exe|ffmpeg.exe",
        };
        try
        {
            var cur = NormalizeFfmpegInput(FfmpegPathBox.Text);
            var dir = cur.Length > 0 ? Path.GetDirectoryName(cur) : null;
            if (dir != null && Directory.Exists(dir)) dlg.InitialDirectory = dir;
        }
        catch { }
        if (dlg.ShowDialog(this) == true) FfmpegPathBox.Text = dlg.FileName;
    }

    void RefreshFfmpeg_Click(object sender, RoutedEventArgs e) => _ = UpdateFfmpegStatusAsync();

    void FfmpegDownload_Click(object sender, RoutedEventArgs e) => Ffmpeg.OpenDownloadPage();

    async void FfmpegCopyWinget_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Ffmpeg.WingetCommand); } catch { return; }
        FfmpegWingetText.Text = Loc.T("コピーしました");
        await Task.Delay(1500);
        FfmpegWingetText.Text = Ffmpeg.WingetCommand;
    }

    void ExportDir_TextChanged(object sender, TextChangedEventArgs e) => UpdateExportDefault();

    void UpdateExportDefault()
    {
        if (!_ready) return;
        DefaultExportButton.IsEnabled = !string.Equals(ExportDirBox.Text.Trim().Trim('"').TrimEnd('\\'),
            MainWindow.DefaultExportDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    void DefaultExport_Click(object sender, RoutedEventArgs e) => ExportDirBox.Text = MainWindow.DefaultExportDir;

    void HoverPreview_Changed(object sender, RoutedEventArgs e) => UpdateHoverPanel();

    void InternalPlayer_Changed(object sender, RoutedEventArgs e)
    {
        if (VideoResumeBox != null) VideoResumeBox.IsEnabled = InternalPlayerBox.IsChecked == true;
    }

    void MusicPreview_Changed(object sender, RoutedEventArgs e)
    {
        if (MusicStartPanel != null) MusicStartPanel.IsEnabled = MusicPreviewBox.IsChecked == true;
    }

    void UpdateHoverPanel()
    {
        if (!_ready) return;
        HoverSpeedPanel.IsEnabled = HoverPreviewBox.IsChecked == true;
        HoverSoundBox.IsEnabled = HoverPreviewBox.IsChecked == true;
    }

    void UpdateExportPanel()
    {
        if (!_ready) return;
        ExportPanel.IsEnabled = AutoExportBox.IsChecked == true;
    }

    void BrowseExport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = Loc.T("バックアップの保存先") };
        if (Directory.Exists(ExportDirBox.Text)) dlg.InitialDirectory = ExportDirBox.Text;
        if (dlg.ShowDialog(this) == true) ExportDirBox.Text = dlg.FolderName;
    }

    void OpenExport_Click(object sender, RoutedEventArgs e)
    {
        var dir = ExportDirBox.Text.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(dir))
        {
            MessageBox.Show(this, Loc.T("バックアップの保存先が正しくありません。「C:\\…」のような、ドライブから始まるフォルダを指定してください。"), "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start("explorer.exe", $"\"{dir}\"");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Loc.T("開けませんでした: ") + ex.Message, "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }


    async void CleanThumbs_Click(object sender, RoutedEventArgs e)
    {
        IsEnabled = false;
        try
        {
            var result = await _cleanThumbs();
            if (result != null) DiskText.Text = result;
            await RefreshDiskAsync();
        }
        finally { IsEnabled = true; }
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        // 保存先は「今すぐバックアップ」「復元」でも使うので、自動バックアップがオフでも確かめる。空なら既定の場所
        var dir = ExportDirBox.Text.Trim().Trim('"');
        if (dir.Length == 0) dir = MainWindow.DefaultExportDir;
        try
        {
            // 相対パス（「backup」など）は、どこを指すか分かりにくいので受け付けない
            if (!Path.IsPathFullyQualified(dir)) throw new ArgumentException();
            dir = Path.GetFullPath(dir);
            if (dir.Length > 3) dir = dir.TrimEnd('\\');
        }
        catch
        {
            SelectPage("Backup");
            ExportDirBox.Focus();
            ExportDirBox.SelectAll();
            MessageBox.Show(this, Loc.T("バックアップの保存先が正しくありません。「C:\\…」のような、ドライブから始まるフォルダを指定してください。"), "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // ffmpeg の場所：変えたときだけ確かめる（前に指定した場所が今つながっていないだけなら、そのまま残す）
        var ffmpegPath = NormalizeFfmpegInput(FfmpegPathBox.Text);
        if (!string.Equals(ffmpegPath, _settings.FfmpegPath, StringComparison.OrdinalIgnoreCase)
            && ffmpegPath.Length > 0 && !Ffmpeg.IsUsableFile(ffmpegPath))
        {
            SelectPage("Ffmpeg");
            FfmpegPathBox.Focus();
            FfmpegPathBox.SelectAll();
            MessageBox.Show(this, Loc.T("ffmpeg.exe の場所が正しくありません。「参照...」で ffmpeg.exe を選ぶか、空欄にして自動で探すようにしてください。"), "TanaNook", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _settings.FfmpegPath = ffmpegPath.Length > 0 && Ffmpeg.IsUsableFile(ffmpegPath) ? Path.GetFullPath(ffmpegPath) : ffmpegPath;
        _settings.StackScale = StackSlider.Value / 100;
        _settings.Language = (string)((ComboBoxItem)LanguageCombo.SelectedItem).Tag;
        _settings.AutoExport = AutoExportBox.IsChecked == true;
        _settings.AutoExportDir = string.Equals(dir, MainWindow.DefaultExportDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ? "" : dir;
        _settings.ThumbMemoryMB = int.Parse((string)((ComboBoxItem)MemoryCombo.SelectedItem).Tag);
        _settings.HoverPreview = HoverPreviewBox.IsChecked == true;
        _settings.HoverPreviewSound = HoverSoundBox.IsChecked == true;
        _settings.MusicHoverPreview = MusicPreviewBox.IsChecked == true;
        _settings.PreviewPausesMusic = PausesMusicBox.IsChecked == true;
        _settings.InternalVideoPlayer = InternalPlayerBox.IsChecked == true;
        _settings.VideoResume = VideoResumeBox.IsChecked == true;
        _settings.MusicPreviewStart = double.Parse((string)((ComboBoxItem)MusicStartCombo.SelectedItem).Tag, System.Globalization.CultureInfo.InvariantCulture);
        _settings.ItemToolTips = ItemToolTipBox.IsChecked == true;
        _settings.SimilarLevel = SimilarCombo.SelectedIndex is >= 0 and <= 2 ? SimilarCombo.SelectedIndex : 1;
        _settings.GpuRendering = GpuBox.IsChecked == true;
        _settings.HoverPreviewSpeed = double.Parse((string)((ComboBoxItem)HoverSpeedCombo.SelectedItem).Tag, System.Globalization.CultureInfo.InvariantCulture);
        _settings.HoverPreviewStart = double.Parse((string)((ComboBoxItem)HoverStartCombo.SelectedItem).Tag, System.Globalization.CultureInfo.InvariantCulture);
        _settings.PreviewCacheMB = int.Parse((string)((ComboBoxItem)PreviewCacheCombo.SelectedItem).Tag);
        _settings.SlideshowSeconds = double.Parse((string)((ComboBoxItem)SlideCombo.SelectedItem).Tag, System.Globalization.CultureInfo.InvariantCulture);
        _settings.SlideshowFadeSeconds = double.Parse((string)((ComboBoxItem)SlideFadeCombo.SelectedItem).Tag, System.Globalization.CultureInfo.InvariantCulture);
        DialogResult = true;
    }
}
