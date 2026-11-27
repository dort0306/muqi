using System.IO;
using System.Threading;
using System.Windows;
using Muqi.Infrastructure;

namespace Muqi.Desktop;

public partial class App : System.Windows.Application
{
    private Mutex? single;
    private bool owns;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        single = new Mutex(false, @"Local\Muqi-" + System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value);
        try { owns = single.WaitOne(0); }
        catch (AbandonedMutexException) { owns = true; }
        if (!owns)
        {
            MessageBox.Show("Muqi 已在运行。", "栖幕 Muqi");
            Shutdown();
            return;
        }
        try
        {
            var store = new LibraryStore(Path.Combine(LibraryStore.DataDirectory, "library.db"));
            MainWindow = new MainWindow(store);
            MainWindow.Show();
        }
        catch (IOException)
        {
            MessageBox.Show("无法打开媒体库。请检查本地磁盘空间、目录权限或数据库版本。媒体库位置为 %LOCALAPPDATA%\\Muqi。", "栖幕 Muqi");
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (owns) single?.ReleaseMutex();
        single?.Dispose();
        base.OnExit(e);
    }
}

