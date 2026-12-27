using System.Threading;
using System.Windows;

namespace SkyAISync;

public partial class App : Application
{
    // 每个登录会话只运行一个托盘实例，重复打开时唤回原窗口。
    private EventWaitHandle? activate;
    private RegisteredWaitHandle? listener;

    protected override void OnStartup(StartupEventArgs e)
    {
        activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SkyAISync.Activate", out bool first);
        if (!first)
        {
            activate.Set();
            Shutdown();
            return;
        }

        base.OnStartup(e);
        listener = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) =>
            Dispatcher.InvokeAsync(() => (MainWindow as MainWindow)?.Restore()), null, Timeout.Infinite, false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        listener?.Unregister(null);
        activate?.Dispose();
        base.OnExit(e);
    }
}
