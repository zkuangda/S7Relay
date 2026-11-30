using System.Windows;
using S7Relay.Core;
using S7Relay.Core.Services;
using Wpf.Ui.Appearance;

namespace S7Relay;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private GatewayHost? _host;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "Global\\S7Relay_SingleInstance_Mutex", out bool createdNew);
        _ownsSingleInstanceMutex = createdNew;
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "S7Relay 已在运行中，请检查右下角系统托盘图标。",
                "提示",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _host = new GatewayHost();
        AutoStartService.SyncPathIfEnabled(_host.Config.LaunchOnWindowsStartup);

        ApplicationThemeManager.Apply(_host.Config.IsDarkTheme ? ApplicationTheme.Dark : ApplicationTheme.Light);

        DispatcherUnhandledException += (_, args) =>
        {
            _host.Logger.Error("未捕获异常", args.Exception.Message, args.Exception);
            args.Handled = true;
        };

        try
        {
            bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
            var mainWindow = new MainWindow(_host, startMinimized);
            MainWindow = mainWindow;
            if (startMinimized)
            {
                _ = mainWindow.StartMinimizedAsync();
            }
            else
            {
                mainWindow.Show();
            }
        }
        catch (Exception ex)
        {
            _host.Logger.Error("启动失败", ex.Message, ex);
            System.Windows.MessageBox.Show(
                $"S7Relay 启动失败：\n{ex.Message}\n\n详细日志位于 logs 目录。",
                "启动错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            try { _host.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            _host = null;
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsSingleInstanceMutex)
        {
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
            _ownsSingleInstanceMutex = false;
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        base.OnExit(e);
    }
}
