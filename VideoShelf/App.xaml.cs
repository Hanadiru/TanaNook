using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace VideoShelf;

public partial class App : Application
{
    public App()
    {
        // 再起動で開いたときは、前のアプリが終了時の保存を終えるまで待つ
        Backup.WaitForPrevious(Environment.GetCommandLineArgs());
        // 画面（XAML）を読み込む前に言語を決める
        Loc.InitFromSettingsFile();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        UseWideVerticalScrollBar();
        base.OnStartup(e);
    }

    /// <summary>
    /// 縦のスクロールバーを太くする（App.xaml の WideVerticalScrollBar）。横のものと色・動きは Fluent テーマのまま。
    /// テーマ（ライト・ダーク）を切り替えると Fluent のスタイルが入れ替わるので、そのたびに呼び直す。
    /// </summary>
    internal static void UseWideVerticalScrollBar()
    {
        var app = Current;
        if (app == null || app.TryFindResource("WideVerticalScrollBar") is not ControlTemplate wide) return;
        app.Resources.Remove(typeof(ScrollBar)); // 前に入れた自分のものを外してから、今のテーマのものを探す
        var fluent = app.TryFindResource(typeof(ScrollBar)) as Style;
        var style = new Style(typeof(ScrollBar), fluent);
        var vertical = new Trigger { Property = ScrollBar.OrientationProperty, Value = Orientation.Vertical };
        vertical.Setters.Add(new Setter(FrameworkElement.WidthProperty, 18.0));
        vertical.Setters.Add(new Setter(Control.TemplateProperty, wide));
        style.Triggers.Add(vertical);
        app.Resources[typeof(ScrollBar)] = style;
    }

    void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, Loc.T("TanaNook - エラー"), MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
