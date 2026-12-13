using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace VideoShelf;

/// <summary>
/// 動画・フォルダのタイルや行に出すファイル情報のポップアップの、出す／出さないと位置。
/// </summary>
public interface IItemToolTipHost
{
    /// <summary>ポップアップを出すか（設定）。</summary>
    bool ItemToolTipsEnabled { get; }
    /// <summary>一覧が入っている領域（上下どちらが空いているかを測る基準）。</summary>
    FrameworkElement ItemToolTipArea { get; }
}

public static class ToolTipPlacer
{
    static bool _registered;

    /// <summary>
    /// 全ての一覧の項目（ListBoxItem・ListViewItem）に効くようにする。ToolTipOpening は持ち主にしか届かず
    /// ウィンドウまで上がってこないので、項目の種類ごとに受ける。項目が入っているウィンドウが IItemToolTipHost なら働く。
    /// </summary>
    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        EventManager.RegisterClassHandler(typeof(ListBoxItem), ToolTipService.ToolTipOpeningEvent,
            new ToolTipEventHandler((sender, e) =>
            {
                if (sender is DependencyObject d && Window.GetWindow(d) is IItemToolTipHost host)
                    OnOpening(e, host.ItemToolTipsEnabled, host.ItemToolTipArea);
            }));
    }

    /// <summary>
    /// ポップアップを出す直前（項目の ToolTipOpening）。
    /// 設定で出さないならやめる。タイルは、サムネイルの左端に合わせて、一覧の中で広く空いている側（上か下）に出す。
    /// </summary>
    /// <param name="area">一覧が入っている領域（上下どちらが空いているかを測る基準）。</param>
    public static void OnOpening(ToolTipEventArgs e, bool enabled, FrameworkElement area)
    {
        if (e.Source is not (ListBoxItem or ListViewItem) || e.Source is not FrameworkElement owner
            || owner.DataContext is not (VideoItem or FolderNode)) return; // ボタンなどのポップアップはそのまま
        if (!enabled) { e.Handled = true; return; }
        if (owner is ListViewItem || owner is not ListBoxItem item) return; // 詳細リストの行はいつもの位置
        if (VisualTreeHelper.GetChildrenCount(item) == 0) return;
        // 余白を除いたタイル本体（サムネイルのみ表示ではサムネイルそのもの）
        var body = VisualTreeHelper.GetChild(item, 0) as FrameworkElement ?? item;
        double top, bottom;
        try
        {
            top = body.TransformToAncestor(area).Transform(new Point(0, 0)).Y;
            bottom = top + body.ActualHeight;
        }
        catch (InvalidOperationException) { return; } // 一覧の外（別のウィンドウなど）
        bool below = area.ActualHeight - bottom >= top; // 下のほうが空いていれば下に
        ToolTipService.SetPlacementTarget(item, body);
        ToolTipService.SetPlacement(item, below ? PlacementMode.Bottom : PlacementMode.Top);
        ToolTipService.SetHorizontalOffset(item, 0);
        ToolTipService.SetVerticalOffset(item, below ? 4 : -4);
    }
}
