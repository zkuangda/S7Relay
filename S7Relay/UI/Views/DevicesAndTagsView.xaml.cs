using System.IO;
using System.Windows;
using Microsoft.Win32;
using S7Relay.Core.Models;
using S7Relay.UI.Controls;
using S7Relay.UI.ViewModels;

namespace S7Relay.UI.Views;

public partial class DevicesAndTagsView : System.Windows.Controls.UserControl
{
    private DevicesAndTagsViewModel? Vm => DataContext as DevicesAndTagsViewModel;

    public DevicesAndTagsView()
    {
        InitializeComponent();
    }

    private void AddPlc_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var dlg = new PlcEditDialog(null, Vm.GetPlcConfigs().Select(p => p.Name)) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
        {
            Vm.AddOrUpdatePlc(dlg.Result, isNew: true);
        }
    }

    private void EditPlc_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null || sender is not FrameworkElement { Tag: PlcCardItem card }) return;
        var dlg = new PlcEditDialog(card.Model, Vm.GetPlcConfigs().Select(p => p.Name)) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
        {
            Vm.AddOrUpdatePlc(dlg.Result, isNew: false, dlg.OriginalPlcName);
        }
    }

    private void PlcToggle_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null || sender is not FrameworkElement { Tag: PlcCardItem card }) return;
        Vm.TogglePlcEnabled(card);
    }

    private void DeletePlc_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null || sender is not FrameworkElement { Tag: PlcCardItem card }) return;
        int tagCount = Vm.CountTagsForPlc(card.Name);
        if (tagCount == 0)
        {
            var confirm = System.Windows.MessageBox.Show(
                $"确定要删除设备「{card.Name}」吗？",
                "确认删除设备",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm == MessageBoxResult.Yes)
            {
                Vm.DeletePlcWithOptions(card, removeAssociatedTags: false);
            }
            return;
        }

        var choice = System.Windows.MessageBox.Show(
            $"确定要删除设备「{card.Name}」吗？\n\n该设备下共有 {tagCount} 个关联点位：\n• 点击「是」：删除设备并同时删除这 {tagCount} 个关联点位\n• 点击「否」：仅删除设备（保留点位）\n• 点击「取消」：放弃操作",
            "确认删除设备",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning);

        if (choice == MessageBoxResult.Yes)
        {
            Vm.DeletePlcWithOptions(card, removeAssociatedTags: true);
        }
        else if (choice == MessageBoxResult.No)
        {
            Vm.DeletePlcWithOptions(card, removeAssociatedTags: false);
        }
    }

    private void BrowsePlcSymbols_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var preferredPlc = Vm.SelectedPlcFilter == "全部 PLC" ? null : Vm.SelectedPlcFilter;
        var dlg = new PlcSymbolBrowserDialog(Vm.GetPlcConfigs(), preferredPlc) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && dlg.SelectedTags.Count > 0)
        {
            Vm.ImportBrowsedTags(dlg.SelectedTags, dlg.SelectedPlcName);
        }
    }

    private void AddTag_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var dlg = new TagEditDialog(Vm.GetPlcNames(), null, Vm.GetPlcConfigs(), Vm.GetTagNames()) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
        {
            Vm.AddOrUpdateTag(dlg.Result);
        }
    }

    private void EditTag_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null || sender is not FrameworkElement { Tag: TagConfig tag }) return;
        var dlg = new TagEditDialog(Vm.GetPlcNames(), tag, Vm.GetPlcConfigs(), Vm.GetTagNames()) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
        {
            Vm.AddOrUpdateTag(dlg.Result, dlg.OriginalTagName);
        }
    }

    private void ImportDb_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var ofd = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择博途 / STEP 7 导出的 .db 源文件",
            Filter = "西门子 DB 源文件 (*.db;*.awl;*.scl;*.txt)|*.db;*.awl;*.scl;*.txt|所有文件 (*.*)|*.*"
        };

        if (ofd.ShowDialog() == true)
        {
            RunDbImport(ofd.FileName);
        }
    }

    private void RunDbImport(string filePath)
    {
        if (Vm is null) return;
        var dlg = new DbImportDialog(filePath, Vm.GetPlcNames()) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                var (count, warnings) = Vm.ImportDbFile(filePath, dlg.SelectedPlcName, dlg.DefaultDbNumber);
                if (warnings.Count > 0)
                {
                    var preview = string.Join("\n", warnings.Take(8));
                    System.Windows.MessageBox.Show(
                        $"成功导入 {count} 个点位。\n\n以下内容已跳过或给出提示：\n{preview}",
                        "导入完成",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"解析 .db 文件失败：{ex.Message}", "导入失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void ImportExcel_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var ofd = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择点表 Excel 文件",
            Filter = "Excel 文件 (*.xlsx)|*.xlsx"
        };

        if (ofd.ShowDialog() == true)
        {
            try
            {
                var (count, warnings) = Vm.ImportExcelFile(ofd.FileName);
                if (warnings.Count > 0)
                {
                    var preview = string.Join("\n", warnings.Take(8));
                    System.Windows.MessageBox.Show(
                        $"成功导入 {count} 个点位。\n\n部分行存在警告：\n{preview}",
                        "导入完成",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"导入 Excel 失败：{ex.Message}", "导入失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void ExportTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var sfd = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存 S7Relay 点表模板",
            Filter = "Excel 文件 (*.xlsx)|*.xlsx",
            FileName = "S7Relay_点表模板.xlsx"
        };

        if (sfd.ShowDialog() == true)
        {
            try
            {
                Vm.ExportExcelTemplate(sfd.FileName);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"导出模板失败：{ex.Message}", "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void BatchDelete_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var selected = TagDataGrid.SelectedItems.OfType<TagConfig>().ToList();
        if (selected.Count == 0)
        {
            System.Windows.MessageBox.Show("请先按住 Ctrl 或 Shift 选中需要删除的点位行。", "批量删除", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = System.Windows.MessageBox.Show(
            $"确定要删除选中的 {selected.Count} 个点位吗？",
            "确认批量删除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm == MessageBoxResult.Yes)
        {
            Vm.DeleteSelectedTags(selected);
        }
    }

    private void ClearAllTags_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null || Vm.Tags.Count == 0) return;

        string prompt = Vm.IsFilteredToSinglePlc
            ? $"确定要清空设备「{Vm.SelectedPlcFilter}」下的 {Vm.Tags.Count} 个采集点位吗？此操作不可撤销（建议先通过「下载模板」备份当前点表）。"
            : $"确定要清空全部 {Vm.Tags.Count} 个采集点位吗？此操作不可撤销（建议先通过「下载模板」备份当前点表）。";

        var confirm = System.Windows.MessageBox.Show(
            prompt,
            "确认清空点表",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm == MessageBoxResult.Yes)
        {
            Vm.ClearVisibleTags();
        }
    }

    private void UserControl_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void UserControl_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (Vm is null || !e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        var file = files[0];
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext is ".db" or ".awl" or ".scl" or ".txt")
        {
            RunDbImport(file);
        }
        else if (ext == ".xlsx")
        {
            try
            {
                var (count, warnings) = Vm.ImportExcelFile(file);
                if (warnings.Count > 0)
                {
                    var preview = string.Join("\n", warnings.Take(8));
                    System.Windows.MessageBox.Show(
                        $"成功导入 {count} 个点位。\n\n部分行存在警告：\n{preview}",
                        "导入完成",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"导入 Excel 失败：{ex.Message}", "导入失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
