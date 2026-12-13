using System.Windows;
using System.Windows.Controls;

namespace VideoShelf;

/// <summary>サムネイル一覧で、フォルダと動画の見た目を切り替える。</summary>
public sealed class TileTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Video { get; set; }
    public DataTemplate? Folder { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
        => item is FolderNode ? Folder : Video;
}

/// <summary>フォルダと動画で右クリックメニュー等を切り替える。</summary>
public sealed class TileStyleSelector : StyleSelector
{
    public Style? Video { get; set; }
    public Style? Folder { get; set; }

    public override Style? SelectStyle(object item, DependencyObject container)
        => item is FolderNode ? Folder : Video;
}
