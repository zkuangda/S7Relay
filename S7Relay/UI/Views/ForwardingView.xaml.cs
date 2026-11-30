using System.Diagnostics;
using System.Windows;
using S7Relay.UI.ViewModels;

namespace S7Relay.UI.Views;

public partial class ForwardingView : System.Windows.Controls.UserControl
{
    public ForwardingView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (DataContext is ForwardingViewModel vm && MysqlPwdBox.Password != vm.MysqlPassword)
            {
                MysqlPwdBox.Password = vm.MysqlPassword;
            }
        };
    }

    private void MysqlPwdBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is ForwardingViewModel vm)
        {
            vm.MysqlPassword = MysqlPwdBox.Password;
        }
    }

    private void OpenHttpUrl_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ForwardingViewModel vm) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = vm.HttpEndpointPreview,
                UseShellExecute = true
            });
        }
        catch
        {
            // ignore
        }
    }

    private void CopyOpcUaUrl_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ForwardingViewModel vm) return;
        try
        {
            System.Windows.Clipboard.SetText(vm.OpcUaEndpointPreview);
            vm.FeedbackMessage = $"已复制 OPC UA 端点地址：{vm.OpcUaEndpointPreview}";
        }
        catch
        {
            // ignore
        }
    }
}
