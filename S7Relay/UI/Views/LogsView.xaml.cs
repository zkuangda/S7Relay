using System.Windows;
using S7Relay.UI.ViewModels;

namespace S7Relay.UI.Views;

public partial class LogsView : System.Windows.Controls.UserControl
{
    public LogsView()
    {
        InitializeComponent();
    }

    private void ExportLogs_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not LogsViewModel vm) return;

        var sfd = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出运行日志",
            Filter = "文本日志 (*.txt)|*.txt|CSV 表格 (*.csv)|*.csv",
            FileName = $"S7Relay_运行日志_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        };

        if (sfd.ShowDialog() == true)
        {
            try
            {
                vm.ExportLogsToFile(sfd.FileName);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"导出日志失败：{ex.Message}", "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
