using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;

namespace SkyAISync;

public partial class App : Application
{
    // 每个登录会话只运行一个托盘实例，重复打开时唤回原窗口。
    private EventWaitHandle? activate;
    private RegisteredWaitHandle? listener;

    protected override void OnStartup(StartupEventArgs e)
    {
        bool trayOnly = StartupRegistration.TrayOnly(e.Args);
        activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SkyAISync.Activate", out bool first);
        if (!first)
        {
            if (!trayOnly) activate.Set();
            Shutdown();
            return;
        }

        base.OnStartup(e);
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(DarkenTitleBar));

        // 登录启动时不显示窗口，避免抢占焦点，也不触发主窗口的首次扫描。
        var window = new MainWindow();
        MainWindow = window;
        if (trayOnly) window.HideToTray();
        else window.Show();
        listener = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) =>
            Dispatcher.InvokeAsync(window.Restore), null, Timeout.Infinite, false);
    }

    private static void DarkenTitleBar(object sender, RoutedEventArgs e)
    {
        // 仅调整系统标题栏，系统不支持时仍保留原生窗口按钮和缩放行为。
        const int immersiveDarkMode = 20;
        int enabled = 1;
        _ = DwmSetWindowAttribute(new WindowInteropHelper((Window)sender).Handle,
            immersiveDarkMode, ref enabled, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    protected override void OnExit(ExitEventArgs e)
    {
        listener?.Unregister(null);
        activate?.Dispose();
        base.OnExit(e);
    }
}
