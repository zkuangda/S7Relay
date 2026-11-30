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

        Loaded += async (_, _) =>
        {
            if (startMinimized)
            {
                Hide();
            }
            await _viewModel.AutoStartIfConfiguredAsync();
        };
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
        Activate();
    }

    private void ExitApp_Click(object sender, RoutedEventArgs e)
    {
        ConfirmAndExit();
    }

    private async void ConfirmAndExit()
    {
        var result = System.Windows.MessageBox.Show(
            "确定要彻底退出 S7Relay 吗？\n退出后将停止所有 PLC 数据采集与转发服务。",
            "确认退出",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes) return;

        _allowRealExit = true;
        _viewModel.Dispose();
        _tray.Dispose();
        await _host.DisposeAsync();
        System.Windows.Application.Current.Shutdown();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (!_allowRealExit && _host.Config.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            _tray.ShowMinimizedNoticeOnce();
            return;
        }

        if (!_allowRealExit)
        {
            _allowRealExit = true;
            _viewModel.Dispose();
            _tray.Dispose();
            await _host.DisposeAsync();
        }

        base.OnClosing(e);
    }
}
