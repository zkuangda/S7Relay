using System.Net.Sockets;
using MySqlConnector;
using S7.Net;

namespace S7Relay.Core.Services;

/// <summary>
/// 将底层技术异常翻译为一线运维人员易懂的中文提示。
/// </summary>
public static class ErrorTranslator
{
    public static string TranslatePlcError(Exception ex)
    {
        if (ex is PlcException plcEx)
        {
            if (plcEx.Message.Contains("81-04", StringComparison.OrdinalIgnoreCase))
            {
                return "PLC 拒绝读取（错误码 81-04）：请在博途 CPU 属性 → 保护与安全 → 连接机制中勾选「允许来自远程对象的 PUT/GET 通信访问」，并重新下载硬件组态";
            }

            return plcEx.ErrorCode switch
            {
                ErrorCode.ConnectionError => "无法连接 PLC，请检查网线、IP 地址或机架/槽号配置",
                ErrorCode.IPAddressNotAvailable => "PLC IP 地址不可达，请检查网络连通性",
                ErrorCode.ReadData => "读取 PLC 数据失败，请确认 DB 块存在且已关闭“优化的块访问”",
                ErrorCode.WriteData => "写入 PLC 数据失败，请检查地址与权限",
                ErrorCode.WrongCPU_Type => "PLC 型号不匹配，请检查所选型号及 Rack/Slot",
                ErrorCode.SendData => "发送通信请求失败，请检查 PLC 是否允许 PUT/GET 通信",
                _ => $"PLC 通信异常：{plcEx.Message}"
            };
        }

        if (ex is SocketException socketEx)
        {
            return socketEx.SocketErrorCode switch
            {
                SocketError.TimedOut => "连接 PLC 超时，请检查网线、IP 地址或防火墙设置",
                SocketError.ConnectionRefused => "PLC 拒绝连接（102 端口未开放），请检查 IP 或 PUT/GET 权限",
                SocketError.HostUnreachable or SocketError.NetworkUnreachable => "网络不可达，请检查工控机与 PLC 是否在同一网段",
                SocketError.ConnectionReset => "PLC 主动断开连接，正在准备重连",
                _ => "无法连接 PLC，请检查网线或 IP"
            };
        }

        if (ex is TimeoutException or OperationCanceledException)
        {
            return "PLC 响应超时，请检查网络延迟或适当增大超时时间";
        }

        return $"通信异常：{ex.Message}";
    }

    public static string TranslateMySqlError(Exception ex)
    {
        if (ex is MySqlException mysqlEx)
        {
            return mysqlEx.ErrorCode switch
            {
                MySqlErrorCode.UnableToConnectToHost => "无法连接 MySQL 服务器，请检查主机地址、端口和网络",
                MySqlErrorCode.AccessDenied => "MySQL 用户名或密码错误，或无远程访问权限",
                MySqlErrorCode.UnknownDatabase => "指定的 MySQL 数据库不存在，请先创建数据库",
                _ => $"MySQL 异常（{mysqlEx.Number}）：{mysqlEx.Message}"
            };
        }

        return $"MySQL 连接失败：{ex.Message}";
    }

    public static string TranslatePortError(int port, Exception ex)
    {
        if (ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } ||
            ex.InnerException is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } ||
            ex.Message.Contains("Failed to establish tcp listener sockets", StringComparison.OrdinalIgnoreCase))
        {
            return $"端口 {port} 已被其他程序占用（如系统 OPC UA 发现服务 opcualds 常占用 4840），请更换端口（如 4841）后重试";
        }

        if (ex is SocketException { SocketErrorCode: SocketError.AccessDenied } ||
            ex.InnerException is SocketException { SocketErrorCode: SocketError.AccessDenied })
        {
            return $"无权限监听端口 {port}（502 等低端口可能需要以管理员身份运行）";
        }

        return $"监听端口 {port} 失败：{ex.Message}";
    }
}
