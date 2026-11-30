using System.IO;
using System.Windows;

namespace S7Relay.UI.Controls;

public partial class DbImportDialog
{
    public string SelectedPlcName => PlcCombo.SelectedItem?.ToString() ?? "PLC_1";
    public int DefaultDbNumber { get; private set; } = 1;

    public DbImportDialog(string filePath, IReadOnlyList<string> plcNames)
    {
        InitializeComponent();
        FileNameText.Text = $"已选择文件：{Path.GetFileName(filePath)}";
        foreach (var name in plcNames) PlcCombo.Items.Add(name);
        if (PlcCombo.Items.Count > 0) PlcCombo.SelectedIndex = 0;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(DbNumBox.Text.Trim(), out int db) || db <= 0)
        {
            System.Windows.MessageBox.Show("DB 号必须为大于 0 的整数。", "输入提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DefaultDbNumber = db;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
