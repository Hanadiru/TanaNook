using System.Windows;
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

    void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, Loc.T("TanaNook - エラー"), MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
