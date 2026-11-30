using System.Drawing;
using System.Windows;
using System.Windows.Forms;

namespace S7Relay.UI.Services;

/// <summary>
/// 系统托盘服务：使用自定义 S7Relay 图标，支持防误关最小化、双击恢复、右键菜单二次确认退出。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon? _ownedIcon;
    private bool _hasShownMinimizeTip;

    public event Action? ShowMainWindowRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("显示主界面", null, (_, _) => ShowMainWindowRequested?.Invoke());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出 S7Relay", null, (_, _) => ExitRequested?.Invoke());

        _ownedIcon = LoadAppIcon();

        _notifyIcon = new NotifyIcon
        {
            Icon = _ownedIcon ?? SystemIcons.Application,
            Text = "S7Relay - 西门子 PLC 数据采集网关",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => ShowMainWindowRequested?.Invoke();
    }

    private static Icon? LoadAppIcon()
    {
        try
        {
            var resourceInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (resourceInfo?.Stream is not null)
            {
                using var stream = resourceInfo.Stream;
                return new Icon(stream, SystemInformation.SmallIconSize);
            }
        }
        catch
        {
            // fallback below
        }

        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                return Icon.ExtractAssociatedIcon(exePath);
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    public void ShowMinimizedNoticeOnce()
    {
        if (_hasShownMinimizeTip) return;
        _hasShownMinimizeTip = true;
        _notifyIcon.ShowBalloonTip(
            2500,
            "S7Relay 已在后台运行",
            "程序已最小化到系统托盘，采集与转发服务不受影响。右键托盘图标可彻底退出。",
            ToolTipIcon.Info);
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _ownedIcon?.Dispose();
    }
}
