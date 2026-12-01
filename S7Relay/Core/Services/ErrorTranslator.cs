using System.Net.Sockets;
using MySqlConnector;
using Opc.Ua;
using S7.Net;
using S7CommPlusDriver;

namespace S7Relay.Core.Services;

/// <summary>
/// 将底层技术异常翻译为一线运维人员易懂的中文提示。
/// </summary>
public static class ErrorTranslator
{
    public static string TranslatePlcError(Exception ex)
    {
        if (ex is ServiceResultException uaEx)
        {
            uint code = uaEx.StatusCode;
            if (code == StatusCodes.BadUserAccessDenied ||
                code == StatusCodes.BadIdentityTokenRejected ||
                code == StatusCodes.BadIdentityTokenInvalid)
            {
                return "OPC UA 身份验证失败：请在「编辑设备」中填写正确的用户名和密码（或确认服务端允许匿名连接）";
            }

            if (code == StatusCodes.BadCertificateUntrusted ||
                code == StatusCodes.BadSecurityChecksFailed ||
                code == StatusCodes.BadCertificateInvalid ||
                code == StatusCodes.BadCertificateTimeInvalid ||
                code == StatusCodes.BadCertificateHostNameInvalid ||
                code == StatusCodes.BadSecurityPolicyRejected ||
                code == StatusCodes.BadSecurityModeRejected)
            {
                return $"OPC UA 安全策略或证书校验未通过（{StatusCodes.GetBrowseName(code) ?? uaEx.Message}）：请在 PLC/服务端信任客户端证书，或将 OPC UA 安全策略切换为 None";
            }

            if (code == StatusCodes.BadConnectionClosed ||
                code == StatusCodes.BadCommunicationError ||
                code == StatusCodes.BadNotConnected ||
                code == StatusCodes.BadSecureChannelClosed)
            {
                return "无法连接 OPC UA Server：请检查 IP 地址、端口（默认 4840）、网络连通性及服务端是否已启用 OPC UA";
            }

            if (code == StatusCodes.BadTimeout || code == StatusCodes.BadRequestTimeout)
            {
                return "OPC UA 通信超时，请检查网络延迟或适当增大读取超时时间";
            }

            if (code == StatusCodes.BadNodeIdUnknown || code == StatusCodes.BadNodeIdInvalid)
            {
                return $"OPC UA 节点 ID 无效或不存在（{uaEx.Message}）：请使用「在线浏览」重新导入节点";
            }

            return $"OPC UA 通信异常（{StatusCodes.GetBrowseName(code) ?? $"0x{code:X}"}）：{uaEx.Message}";
        }

        if (ex is S7CommPlusException plusEx)
        {
            var msg = plusEx.Message ?? string.Empty;
            if (msg.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("legitimat", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("access", StringComparison.OrdinalIgnoreCase) && msg.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("unauthoriz", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("protection", StringComparison.OrdinalIgnoreCase))
            {
                return "PLC 访问权限或密码校验失败：请在「编辑 PLC」中填写博途配置的 PLC 访问密码（TIA V17+ 开启用户管理时还需填写用户名）";
            }

            if (msg.Contains("tls", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("ssl", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("certificate", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("handshake", StringComparison.OrdinalIgnoreCase))
            {
                return $"S7CommPlus 安全握手失败（{msg}）：请确认 PLC 固件支持 S7CommPlus，或在高级设置中切换安全握手策略（Auto / TLS / 旧版 Challenge / 明文）";
            }

            if (msg.Contains("symbol", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return $"PLC 中未找到对应变量符号（{msg}）：请使用「在线浏览 PLC」重新核对符号路径";
            }

            if (msg.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            {
                return "S7CommPlus 通信超时，请检查网线、PLC IP 或适当增大读取超时时间";
            }

            return $"S7CommPlus 通信异常：{msg}";
        }

        if (ex is PlcException plcEx)
        {
            if (plcEx.Message.Contains("81-04", StringComparison.OrdinalIgnoreCase))
            {
                return "PLC 拒绝读取（错误码 81-04）：传统协议需要勾选 PUT/GET；建议直接将设备协议切换为「S7CommPlus」或「智能自动选择」即可免改 PLC 组态采集";
            }

            return plcEx.ErrorCode switch
            {
                ErrorCode.ConnectionError => "无法连接 PLC，请检查网线、IP 地址或机架/槽号配置",
                ErrorCode.IPAddressNotAvailable => "PLC IP 地址不可达，请检查网络连通性",
                ErrorCode.ReadData => "读取 PLC 数据失败，请确认 DB 块存在且已关闭“优化的块访问”（或切换为 S7CommPlus 协议直采优化块）",
                ErrorCode.WriteData => "写入 PLC 数据失败，请检查地址与权限",
                ErrorCode.WrongCPU_Type => "PLC 型号不匹配，请检查所选型号及 Rack/Slot",
                ErrorCode.SendData => "发送通信请求失败，请检查 PLC 网络连接或改用 S7CommPlus 协议",
                _ => $"PLC 通信异常：{plcEx.Message}"
            };
        }

        if (ex is SocketException socketEx)
        {
            return socketEx.SocketErrorCode switch
            {
                SocketError.TimedOut => "连接 PLC 超时，请检查网线、IP 地址或防火墙设置",
                SocketError.ConnectionRefused => "PLC 拒绝连接（102 端口未开放），请检查 IP 地址或防火墙",
                SocketError.HostUnreachable or SocketError.NetworkUnreachable => "网络不可达，请检查工控机与 PLC 是否在同一网段",
                SocketError.ConnectionReset => "PLC 主动断开连接，正在准备重连",
                _ => "无法连接 PLC，请检查网线或 IP"
            };
        }

        if (ex is TimeoutException or OperationCanceledException)
        {
            return "PLC 响应超时，请检查网络延迟或适当增大超时时间";
        }

        if (ex.InnerException is not null && ex is not InvalidOperationException)
        {
            return TranslatePlcError(ex.InnerException);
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
