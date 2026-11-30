using System.ComponentModel;
using System.Windows;
using S7Relay.Core;
using S7Relay.UI.Services;
using S7Relay.UI.ViewModels;

namespace S7Relay;

public partial class MainWindow
{
    private readonly GatewayHost _host;
    private readonly MainViewModel _viewModel;
    private readonly TrayIconService _tray;
    private bool _allowRealExit;
    private bool _isShuttingDown;
    private bool _autoStartTriggered;

    public MainWindow(GatewayHost host, bool startMinimized)
    {
        InitializeComponent();
        AdaptWindowToScreenWorkArea();

        _host = host;
        _viewModel = new MainViewModel(host);
        DataContext = _viewModel;

        _viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.SelectedNavIndex))
            {
                SwitchPage(_viewModel.SelectedNavIndex);
            }
        };

        _tray = new TrayIconService();
        _tray.ShowMainWindowRequested += () => Dispatcher.Invoke(RestoreFromTray);
        _tray.ExitRequested += () => Dispatcher.Invoke(ConfirmAndExit);

        if (startMinimized)
        {
            _viewModel.SetUiRefreshActive(false);
        }

        Loaded += async (_, _) =>
        {
            await EnsureAutoStartOnceAsync();
        };
    }

    public async Task StartMinimizedAsync()
    {
        _viewModel.SetUiRefreshActive(false);
        await EnsureAutoStartOnceAsync();
    }

    private async Task EnsureAutoStartOnceAsync()
    {
        if (_autoStartTriggered) return;
        _autoStartTriggered = true;
        await _viewModel.AutoStartIfConfiguredAsync();
    }

    private void AdaptWindowToScreenWorkArea()
    {
        var workArea = SystemParameters.WorkArea;
        if (workArea.Width <= 0 || workArea.Height <= 0) return;

        MinWidth = Math.Min(960, Math.Floor(workArea.Width * 0.88));
        MinHeight = Math.Min(600, Math.Floor(workArea.Height * 0.85));

        Width = Math.Min(1360, Math.Floor(workArea.Width * 0.94));
        Height = Math.Min(820, Math.Floor(workArea.Height * 0.92));
    }

    private void SwitchPage(int index)
    {
        MonitorPage.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        DevicesPage.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        ForwardingPage.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        LogsPage.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        _viewModel.SetUiRefreshActive(true);
        Activate();
    }

    private void ExitApp_Click(object sender, RoutedEventArgs e)
    {
        ConfirmAndExit();
    }

    private async void ConfirmAndExit()
    {
        if (_isShuttingDown) return;

        var result = System.Windows.MessageBox.Show(
            "确定要彻底退出 S7Relay 吗？\n退出后将停止所有 PLC 数据采集与转发服务。",
            "确认退出",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes) return;

        await ShutdownAppAsync();
    }

    private async Task ShutdownAppAsync()
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;
        _allowRealExit = true;
        try
        {
            _viewModel.Dispose();
            _tray.Dispose();
            await _host.DisposeAsync();
        }
        finally
        {
            System.Windows.Application.Current.Shutdown();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_allowRealExit)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;

        if (_host.Config.MinimizeToTrayOnClose)
        {
            Hide();
            _viewModel.SetUiRefreshActive(false);
            _tray.ShowMinimizedNoticeOnce();
            return;
        }

        _ = ShutdownAppAsync();
    }
}
