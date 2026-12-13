using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace VideoShelf;

/// <summary>
/// タグの編集（選んだものをまとめて）。
/// 自分用のタグはアプリの中だけに保存し、ファイルのタグ（タイトル・アーティストなど）はファイル自体に書き込む。
/// この画面は何を変えるかを決めるだけで、実際に変えるのは呼び出し側。
/// </summary>
public partial class TagEditWindow : Window
{
    sealed class TagState(string name, int count)
    {
        public string Name { get; } = name;
        /// <summary>もともと付いていた数。</summary>
        public int Count { get; } = count;
        /// <summary>null = そのまま、true = 全部に付ける、false = 全部から外す。</summary>
        public bool? Target { get; set; }
    }

    sealed class FieldRow
    {
        public TagField Field { get; init; }
        public Control Editor { get; set; } = null!;
        public TextBlock Placeholder { get; init; } = null!;
        public string Original { get; set; } = "";
        public bool Mixed { get; set; }
        public bool Dirty { get; set; }
    }

    readonly IReadOnlyList<VideoItem> _items;
    readonly List<TagState> _tags = [];
    readonly List<FieldRow> _rows = [];
    readonly List<string> _writable;
    readonly CancellationTokenSource _cts = new();
    bool _loading = true;

    /// <summary>付ける自分用のタグ（選んだ全部に）。</summary>
    public List<string> AddTags { get; } = [];
    /// <summary>外す自分用のタグ（選んだ全部から）。</summary>
    public List<string> RemoveTags { get; } = [];
    /// <summary>ファイルに書き込む項目（変えたものだけ。空文字は消す）。</summary>
    public Dictionary<TagField, string> FileValues { get; } = new();
    public bool KeepModified => KeepModifiedBox.IsChecked == true;
    /// <summary>アートワークの変更（null = 変えない）。</summary>
    public ArtworkEdit? ArtworkChange => _artChanged ? new ArtworkEdit(_artNew) : null;

    readonly List<string> _artPaths = [];
    byte[]? _artOriginal;
    bool _artMixed, _artLoading, _artChanged;
    byte[]? _artNew;

    /// <param name="knownTags">これまでに使った自分用のタグ（候補に出す。よく使う順）。</param>
    public TagEditWindow(IReadOnlyList<VideoItem> items, IReadOnlyList<string> knownTags, bool keepModified, string media)
    {
        InitializeComponent();
        _items = items;
        HeaderText.Text = items.Count == 1 ? Loc.F("「{0}」のタグ", items[0].Name) : Loc.F("{0:N0} {1}のタグをまとめて編集", items.Count, MediaKinds.Unit(media));
        KeepModifiedBox.IsChecked = keepModified;

        // 自分用のタグ：付いている数の多い順
        foreach (var g in items.SelectMany(i => i.UserTags).GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                               .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.CurrentCulture))
            _tags.Add(new TagState(g.First(), g.Count()));
        NewTagBox.ItemsSource = knownTags;
        NewTagBox.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdatePlaceholder()));
        RenderChips();

        // ファイルのタグ：書き込める形式のファイルだけ（同じ内容の別の場所のコピーは代表の1つを読む）
        _writable = items.Select(i => i.Locations.FirstOrDefault(FileTags.CanWrite)).OfType<string>().ToList();
        BuildFields(FileTags.FieldsFor(media));
        int other = items.Count - _writable.Count;
        if (_writable.Count == 0)
        {
            FileStatusText.Text = Loc.F("選んだものはタグを書き込めない形式です（書き込めるのは {0}）。自分用のタグは付けられます。", FileTags.WritableText(media));
            FieldGrid.IsEnabled = KeepModifiedBox.IsEnabled = false;
            _loading = false;
        }
        else
        {
            FileStatusText.Text = Loc.T("今のタグを読んでいます…");
            FieldGrid.IsEnabled = false;
            Loaded += async (_, _) => await LoadFileTagsAsync(media, other);
        }
        Closed += (_, _) => _cts.Cancel();
        SetupArtwork(items, media);
        UpdateSummary();
    }

    // ================= アートワーク =================

    void SetupArtwork(IReadOnlyList<VideoItem> items, string media)
    {
        if (MediaKinds.Normalize(media) != MediaKinds.Music) return;
        ArtCard.Visibility = Visibility.Visible;
        _artPaths.AddRange(items.Select(i => i.Locations.FirstOrDefault(Artwork.CanWrite)).OfType<string>());
        if (_artPaths.Count == 0)
        {
            ArtButtons.IsEnabled = false;
            ArtCard.AllowDrop = false;
            ArtPlaceholder.Text = Loc.T("アートワークなし");
            ArtStatusText.Text = Loc.F("選んだ曲はアートワークを書き込めない形式です（書き込めるのは {0}）。", Artwork.WritableText);
            return;
        }
        _artLoading = true;
        ArtPlaceholder.Text = Loc.T("読んでいます…");
        ArtRemoveButton.IsEnabled = false;
        Loaded += async (_, _) => await LoadArtworkAsync();
    }

    async Task LoadArtworkAsync()
    {
        var paths = _artPaths.ToList();
        var token = _cts.Token;
        (byte[]? First, bool Mixed) result;
        try
        {
            result = await Task.Run(() =>
            {
                byte[]? first = null;
                bool any = false;
                foreach (var p in paths)
                {
                    token.ThrowIfCancellationRequested();
                    var art = Artwork.Read(p);
                    if (!any) { first = art; any = true; continue; }
                    bool same = art == null ? first == null : first != null && art.AsSpan().SequenceEqual(first);
                    if (!same) return (first, true);
                }
                return (first, false);
            }, token);
        }
        catch (OperationCanceledException) { return; }
        if (!IsLoaded) return;
        _artLoading = false;
        _artMixed = result.Mixed;
        _artOriginal = result.Mixed ? null : result.First;
        if (!_artChanged) ShowArt();
        UpdateArtStatus();
    }

    void ShowArt()
    {
        var data = _artChanged ? _artNew : _artOriginal;
        var bmp = Artwork.ToBitmap(data, 264);
        ArtImage.Source = bmp;
        ArtPlaceholder.Text = bmp != null ? ""
            : !_artChanged && _artLoading ? Loc.T("読んでいます…")
            : !_artChanged && _artMixed ? Loc.T("（複数の画像）")
            : data != null ? Loc.T("（表示できない画像）")
            : Loc.T("アートワークなし");
        ArtRemoveButton.IsEnabled = _artChanged ? _artNew != null : _artLoading || _artMixed || _artOriginal != null;
        ArtUndoButton.IsEnabled = _artChanged;
    }

    void UpdateArtStatus(string? error = null)
    {
        int other = _items.Count - _artPaths.Count;
        string text;
        if (error != null) text = error;
        else if (!_artChanged) text = "";
        else if (_artNew != null)
        {
            var bmp = Artwork.ToBitmap(_artNew);
            text = Loc.F("新しい画像（{0}×{1}、{2:N0} KB）を {3:N0} 曲に埋め込みます。", bmp?.PixelWidth ?? 0, bmp?.PixelHeight ?? 0,
                         (_artNew.Length + 1023) / 1024, _artPaths.Count);
        }
        else text = Loc.F("{0:N0} 曲から埋め込み画像を消します。", _artPaths.Count);
        if (other > 0 && (_artChanged || error == null && _artPaths.Count > 0 && !_artLoading))
            text += (text.Length > 0 ? " " : "") + Loc.F("ほかの {0:N0} 曲は書き込めない形式です（書き込めるのは {1}）。", other, Artwork.WritableText);
        ArtStatusText.Text = text;
    }

    void SetArt(byte[]? jpeg, string? error)
    {
        if (error != null)
        {
            UpdateArtStatus(error);
            return;
        }
        _artNew = jpeg;
        _artChanged = true;
        ShowArt();
        UpdateArtStatus();
        UpdateSummary();
    }

    void ArtChoose_Click(object sender, RoutedEventArgs e)
    {
        var patterns = string.Join(";", Artwork.ImageExtensions.Select(x => "*" + x));
        var dlg = new OpenFileDialog
        {
            Title = Loc.T("アートワークにする画像を選ぶ"),
            Filter = Loc.T("画像") + $" ({patterns})|{patterns}",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dlg.ShowDialog(this) != true) return;
        LoadArtFile(dlg.FileName);
    }

    void LoadArtFile(string file)
    {
        Cursor = Cursors.Wait;
        try
        {
            var jpeg = Artwork.PrepareFromFile(file, out var error);
            SetArt(jpeg, jpeg == null ? error ?? Loc.T("画像として読めませんでした") : null);
        }
        finally { Cursor = null; }
    }

    void ArtPaste_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                if (files.Count == 1 && files[0] is { } f) { LoadArtFile(f); return; }
            }
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } img)
            {
                var jpeg = Artwork.PrepareFromBitmap(img, out var error);
                SetArt(jpeg, jpeg == null ? error : null);
                return;
            }
        }
        catch { }
        UpdateArtStatus(Loc.T("クリップボードに画像がありません（画像をコピーしてから押してください）"));
    }

    void ArtRemove_Click(object sender, RoutedEventArgs e) => SetArt(null, null);

    void ArtUndo_Click(object sender, RoutedEventArgs e)
    {
        _artChanged = false;
        _artNew = null;
        ShowArt();
        UpdateArtStatus();
        UpdateSummary();
    }

    static string? DroppedImage(DragEventArgs e)
        => e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files
           && Artwork.ImageExtensions.Contains(System.IO.Path.GetExtension(files[0]), StringComparer.OrdinalIgnoreCase) ? files[0] : null;

    void Art_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = ArtButtons.IsEnabled && DroppedImage(e) != null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Art_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (ArtButtons.IsEnabled && DroppedImage(e) is { } f) LoadArtFile(f);
    }

    // ================= 自分用のタグ =================

    void RenderChips()
    {
        ChipPanel.Children.Clear();
        int n = _items.Count;
        foreach (var t in _tags.Where(t => t.Target != false))
        {
            bool all = t.Target == true || t.Count >= n;
            var text = new TextBlock { Text = t.Name, VerticalAlignment = VerticalAlignment.Center };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(text);
            if (!all)
                row.Children.Add(new TextBlock
                {
                    Text = $" {t.Count}/{n}", FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (Brush)FindResource("TextFillColorTertiaryBrush"),
                });
            var remove = new Button
            {
                Content = new TextBlock { Style = (Style)FindResource("IconText"), Text = "", FontSize = 9 },
                Width = 20, Height = 20, Padding = new Thickness(0), Margin = new Thickness(6, 0, -4, 0),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                ToolTip = n > 1 ? Loc.F("「{0}」を選んだ全部から外す", t.Name) : Loc.F("「{0}」を外す", t.Name),
                Cursor = Cursors.Hand,
            };
            remove.Click += (_, e) => { t.Target = false; RenderChips(); UpdateSummary(); e.Handled = true; };
            row.Children.Add(remove);
            var chip = new Border
            {
                Child = row,
                CornerRadius = new CornerRadius(13),
                Padding = new Thickness(10, 3, 8, 3),
                Margin = new Thickness(0, 0, 6, 6),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)FindResource(all ? "AccentFillColorDefaultBrush" : "CardStrokeColorDefaultBrush"),
                Background = (Brush)FindResource(all ? "SubtleFillColorSecondaryBrush" : "SubtleFillColorTertiaryBrush"),
                ToolTip = all ? (t.Count == 0 || t.Target == true && t.Count < n ? Loc.T("保存すると付きます") : null)
                              : Loc.F("{0} 件のうち {1} 件に付いています。押すと全部に付けます", n, t.Count),
                Cursor = all ? null : Cursors.Hand,
            };
            if (!all) chip.MouseLeftButtonUp += (_, _) => { t.Target = true; RenderChips(); UpdateSummary(); };
            ChipPanel.Children.Add(chip);
        }
        NoChipsText.Visibility = ChipPanel.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void AddTag_Click(object sender, RoutedEventArgs e) => AddTypedTags();

    void NewTagBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        // 入力中は Enter で付ける（保存はしない）。空なら Enter で保存
        if (NewTagBox.Text.Trim().Length == 0) return;
        AddTypedTags();
        e.Handled = true;
    }

    void NewTagBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 候補から選んだらすぐ付ける
        if (NewTagBox.IsDropDownOpen && NewTagBox.SelectedItem is string s)
        {
            Dispatcher.BeginInvoke(() => { NewTagBox.Text = s; AddTypedTags(); });
        }
    }

    void AddTypedTags()
    {
        var names = NewTagBox.Text.Split([',', '、', '，', ';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var name in names.Select(s => s.Length > 60 ? s[..60] : s))
        {
            var t = _tags.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (t == null) _tags.Add(t = new TagState(name, 0));
            t.Target = true;
        }
        NewTagBox.SelectedItem = null;
        NewTagBox.Text = "";
        RenderChips();
        UpdateSummary();
        NewTagBox.Focus();
    }

    void UpdatePlaceholder()
        => NewTagPlaceholder.Visibility = NewTagBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    // ================= ファイルのタグ =================

    void BuildFields(TagField[] fields)
    {
        foreach (var f in fields)
        {
            int r = FieldGrid.RowDefinitions.Count;
            FieldGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock
            {
                Text = FileTags.Label(f) + (FileTags.IsMulti(f) ? Loc.T("（;で区切る）") : ""),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 6),
            };
            Grid.SetRow(label, r);
            FieldGrid.Children.Add(label);

            var host = new Grid { Height = 32, Margin = new Thickness(0, 0, 0, 6) };
            Control editor;
            var placeholder = new TextBlock
            {
                Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
                Foreground = (Brush)FindResource("TextFillColorTertiaryBrush"), Visibility = Visibility.Collapsed,
            };
            var row = new FieldRow { Field = f, Placeholder = placeholder, Editor = null! };
            if (f == TagField.Rating)
            {
                var combo = new ComboBox { Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
                foreach (var s in new[] { Loc.T("なし"), "★", "★★", "★★★", "★★★★", "★★★★★" }) combo.Items.Add(s);
                combo.SelectionChanged += (_, _) =>
                {
                    if (_loading) return;
                    row.Dirty = combo.SelectedIndex >= 0 && combo.SelectedIndex.ToString() != row.Original;
                    placeholder.Visibility = combo.SelectedIndex < 0 ? Visibility.Visible : Visibility.Collapsed;
                    UpdateSummary();
                };
                editor = combo;
            }
            else
            {
                var box = new TextBox { VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0) };
                if (f is TagField.Year or TagField.Track)
                {
                    box.Width = 120;
                    box.HorizontalAlignment = HorizontalAlignment.Left;
                    box.MaxLength = 4;
                    box.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsAsciiDigit);
                    DataObject.AddPastingHandler(box, (_, e) =>
                    {
                        if (e.DataObject.GetData(typeof(string)) is not string s || !s.Trim().All(char.IsAsciiDigit)) e.CancelCommand();
                    });
                }
                box.TextChanged += (_, _) =>
                {
                    placeholder.Visibility = row.Mixed && box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                    if (_loading) return;
                    // 「複数の値」の項目は、何か入れたときだけ変える（空のままなら そのまま）
                    row.Dirty = row.Mixed ? box.Text.Trim().Length > 0 : box.Text.Trim() != row.Original;
                    UpdateSummary();
                };
                editor = box;
            }
            host.Children.Add(editor);
            host.Children.Add(placeholder);
            Grid.SetRow(host, r);
            Grid.SetColumn(host, 1);
            FieldGrid.Children.Add(host);
            row.Editor = editor;
            _rows.Add(row);
        }
    }

    async Task LoadFileTagsAsync(string media, int notWritable)
    {
        var fields = _rows.Select(r => r.Field).ToArray();
        var paths = _writable;
        var token = _cts.Token;
        var progress = new Progress<int>(n => FileStatusText.Text = Loc.F("今のタグを読んでいます… {0:N0} / {1:N0}", n, paths.Count));
        List<Dictionary<TagField, string>> values;
        try
        {
            values = await Task.Run(() =>
            {
                var list = new List<Dictionary<TagField, string>>(paths.Count);
                for (int i = 0; i < paths.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    list.Add(FileTags.Read(paths[i], fields));
                    if (i % 20 == 19) ((IProgress<int>)progress).Report(i + 1);
                }
                return list;
            }, token);
        }
        catch (OperationCanceledException) { return; }
        if (!IsLoaded) return;

        foreach (var row in _rows)
        {
            var distinct = values.Select(v => v.TryGetValue(row.Field, out var s) ? s : "").Distinct(StringComparer.Ordinal).ToList();
            row.Mixed = distinct.Count > 1;
            row.Original = row.Mixed ? "" : distinct.FirstOrDefault() ?? "";
            if (row.Editor is ComboBox combo)
            {
                combo.SelectedIndex = row.Mixed ? -1 : int.TryParse(row.Original, out var stars) ? Math.Clamp(stars, 0, 5) : 0;
                if (!row.Mixed) row.Original = combo.SelectedIndex.ToString();
            }
            else if (row.Editor is TextBox box) box.Text = row.Original;
            row.Placeholder.Text = Loc.T("（複数の値）");
            row.Placeholder.Visibility = row.Mixed ? Visibility.Visible : Visibility.Collapsed;
        }
        _loading = false;
        FieldGrid.IsEnabled = true;
        FileStatusText.Text = (paths.Count == 1 && notWritable == 0 ? Loc.T("このファイルに書き込みます。")
                                  : Loc.F("書き込めるのは {0:N0} 件です（{1}）。", paths.Count, FileTags.WritableText(media)))
                              + (notWritable > 0 ? Loc.F(" ほかの {0:N0} 件は書き込めない形式なので、自分用のタグだけ変えます。", notWritable) : "");
        UpdateSummary();
    }

    // ================= 保存 =================

    void UpdateSummary()
    {
        int add = _tags.Count(t => t.Target == true && t.Count < _items.Count);
        int remove = _tags.Count(t => t.Target == false && t.Count > 0);
        int fields = _rows.Count(r => r.Dirty);
        var parts = new List<string>();
        if (add > 0) parts.Add(Loc.F("付けるタグ {0}", add));
        if (remove > 0) parts.Add(Loc.F("外すタグ {0}", remove));
        if (fields > 0) parts.Add(Loc.F("書き込む項目 {0}（{1:N0} 件のファイル）", fields, _writable.Count));
        if (_artChanged) parts.Add(_artNew != null ? Loc.T("アートワークを変更") : Loc.T("アートワークを削除"));
        SummaryText.Text = parts.Count == 0 ? "" : string.Join(Loc.T(" ・ "), parts);
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (NewTagBox.Text.Trim().Length > 0) AddTypedTags(); // 入れたまま保存したものも付ける
        AddTags.AddRange(_tags.Where(t => t.Target == true && t.Count < _items.Count).Select(t => t.Name));
        RemoveTags.AddRange(_tags.Where(t => t.Target == false && t.Count > 0).Select(t => t.Name));
        if (!_loading)
        {
            foreach (var row in _rows.Where(r => r.Dirty))
                FileValues[row.Field] = row.Editor switch
                {
                    ComboBox c => c.SelectedIndex.ToString(),
                    TextBox b => b.Text.Trim(),
                    _ => "",
                };
        }
        DialogResult = true;
    }
}
