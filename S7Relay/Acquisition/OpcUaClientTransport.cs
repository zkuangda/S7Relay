using System.IO;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using S7Relay.Core;
using S7Relay.Core.Models;

namespace S7Relay.Acquisition;

/// <summary>
/// 南向 OPC UA Client 传输实现（批量 ReadAsync 轮询模式）：
/// - 支持西门子 S7-1200 / S7-1500 内置 OPC UA Server 及任意第三方标准 OPC UA Server
/// - 自动初始化客户端 PKI 证书并支持 Auto / None / Sign / SignAndEncrypt 安全策略
/// - 自动保留用户配置的 IP/端口，避免 PLC 返回不可解析主机名导致建连失败
/// - 支持匿名与用户名/密码认证，支持 KeepAlive 断线快速感知
/// </summary>
internal sealed class OpcUaClientTransport : IPlcTransport
{
    private const int ReadBatchSize = 80;
    private static readonly SemaphoreSlim CertInitLock = new(1, 1);

    private readonly PlcConfig _config;
    private readonly IReadOnlyList<TagConfig> _tags;
    private readonly List<BoundOpcUaTag> _boundTags = new();
    private readonly List<(TagConfig Tag, string Reason)> _unresolvedTags = new();

    private Session? _session;
    private volatile bool _keepAliveFailed;
    private string _protocolLabel = "OPC UA";

    public string ProtocolLabel => _protocolLabel;
    public bool IsConnected => _session is { Connected: true } && !_keepAliveFailed;

    public OpcUaClientTransport(PlcConfig config, IReadOnlyList<TagConfig> tags)
    {
        _config = config;
        _tags = tags;
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        await DisposeSessionAsync();
        _boundTags.Clear();
        _unresolvedTags.Clear();
        _keepAliveFailed = false;

        var session = await CreateSessionAsync(_config, ct);
        session.KeepAlive += OnSessionKeepAlive;
        _session = session;
        _protocolLabel = FormatNegotiatedLabel(session);

        BindTags();
    }

    public async Task<PollCycleOutcome> PollOnceAsync(TagHub tagHub, CancellationToken ct)
    {
        var session = _session ?? throw new InvalidOperationException("OPC UA 会话尚未建立。");
        if (!session.Connected || _keepAliveFailed)
        {
            throw new IOException("OPC UA 会话连接已断开。");
        }

        int succeeded = 0;
        int failed = 0;

        foreach (var (tag, reason) in _unresolvedTags)
        {
            failed++;
            tagHub.UpdateTag(tag.TagName, tag.PlcName, tag.S7Address, tag.DataType, null, TagQuality.Bad, reason);
        }

        if (_boundTags.Count == 0)
        {
            return new PollCycleOutcome(succeeded, failed, failed > 0 ? $"{failed} 个点位未配置有效的 OPC UA NodeId" : null);
        }

        for (int offset = 0; offset < _boundTags.Count; offset += ReadBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(ReadBatchSize, _boundTags.Count - offset);
            var batch = _boundTags.GetRange(offset, count);

            var nodesToRead = new ReadValueIdCollection(count);
            foreach (var b in batch)
            {
                nodesToRead.Add(new ReadValueId
                {
                    NodeId = b.NodeId,
                    AttributeId = Attributes.Value
                });
            }

            ReadResponse response;
            try
            {
                response = await session.ReadAsync(null, 0, TimestampsToReturn.Both, nodesToRead, ct);
            }
            catch (ServiceResultException srex) when (IsSessionFatalStatus(srex.StatusCode))
            {
                _keepAliveFailed = true;
                throw;
            }

            var results = response.Results;
            for (int i = 0; i < batch.Count; i++)
            {
                var bound = batch[i];
                if (results is null || i >= results.Count)
                {
                    failed++;
                    tagHub.UpdateTag(bound.Config.TagName, bound.Config.PlcName, bound.Config.S7Address, bound.Config.DataType, null, TagQuality.Bad, "OPC UA 返回结果数量不完整");
                    continue;
                }

                var dv = results[i];
                if (StatusCode.IsBad(dv.StatusCode))
                {
                    failed++;
                    var errMsg = $"OPC UA 读取失败（{StatusCodes.GetBrowseName(dv.StatusCode.Code) ?? dv.StatusCode.ToString()}）";
                    tagHub.UpdateTag(bound.Config.TagName, bound.Config.PlcName, bound.Config.S7Address, bound.Config.DataType, null, TagQuality.Bad, errMsg);
                    continue;
                }

                try
                {
                    var normalized = NormalizeValue(dv.Value, bound.Config.DataType);
                    var finalVal = S7Poller.ApplyScale(normalized, bound.Config.Scale);
                    tagHub.UpdateTag(bound.Config.TagName, bound.Config.PlcName, bound.Config.S7Address, bound.Config.DataType, finalVal, TagQuality.Good);
                    succeeded++;
                }
                catch (Exception ex)
                {
                    failed++;
                    tagHub.UpdateTag(bound.Config.TagName, bound.Config.PlcName, bound.Config.S7Address, bound.Config.DataType, null, TagQuality.Bad, $"值转换失败：{ex.Message}");
                }
            }
        }

        string? warning = failed > 0 ? $"{failed} 个 OPC UA 节点读取异常" : null;
        return new PollCycleOutcome(succeeded, failed, warning);
    }

    private void BindTags()
    {
        foreach (var tag in _tags)
        {
            if (!tag.IsSymbolic || string.IsNullOrWhiteSpace(tag.SymbolPath))
            {
                _unresolvedTags.Add((tag, "OPC UA 模式仅支持节点 ID（NodeId）寻址，请使用「在线浏览」导入或切换为符号路径并填写 NodeId"));
                continue;
            }

            if (TryParseNodeId(tag.SymbolPath, out var nodeId))
            {
                _boundTags.Add(new BoundOpcUaTag(tag, nodeId));
            }
            else
            {
                _unresolvedTags.Add((tag, $"无效的 OPC UA NodeId：“{tag.SymbolPath.Trim()}”（示例：ns=3;s=\"DB1\".\"Temp\"）"));
            }
        }
    }

    private void OnSessionKeepAlive(ISession session, KeepAliveEventArgs e)
    {
        if (e.Status is not null && ServiceResult.IsBad(e.Status))
        {
            _keepAliveFailed = true;
        }
    }

    internal static bool TryParseNodeId(string raw, out NodeId nodeId)
    {
        nodeId = NodeId.Null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        try
        {
            nodeId = NodeId.Parse(raw.Trim());
            return !NodeId.IsNull(nodeId);
        }
        catch
        {
            return false;
        }
    }

    internal static string FormatNegotiatedLabel(Session session)
    {
        var secMode = session.Endpoint?.SecurityMode ?? MessageSecurityMode.None;
        return secMode switch
        {
            MessageSecurityMode.SignAndEncrypt => "OPC UA (SignAndEncrypt)",
            MessageSecurityMode.Sign => "OPC UA (Sign)",
            _ => "OPC UA (None)"
        };
    }

    internal static async Task<Session> CreateSessionAsync(PlcConfig config, CancellationToken ct)
    {
        var endpointUrl = config.GetResolvedOpcUaEndpointUrl();
        int timeoutMs = Math.Clamp(config.ReadTimeoutMs, 2000, 30000);
        var appConfig = await BuildClientConfigurationAsync(timeoutMs, config.OpcUaSecurityMode != OpcUaSecurityMode.None);

        bool useUsernameAuth = !string.IsNullOrWhiteSpace(config.PlcUsername);
        var endpoints = await DiscoverEndpointsAsync(appConfig, endpointUrl, timeoutMs, ct);
        var candidates = SelectCandidateEndpoints(endpoints, config.OpcUaSecurityMode, endpointUrl, useUsernameAuth);

        if (candidates.Count == 0)
        {
            throw new ServiceResultException(StatusCodes.BadConfigurationError,
                $"目标 OPC UA Server（{endpointUrl}）未提供匹配安全策略「{config.OpcUaSecurityMode.ToDisplayName()}」的端点。");
        }

        IUserIdentity identity = !useUsernameAuth
            ? new UserIdentity(new AnonymousIdentityToken())
            : new UserIdentity(config.PlcUsername.Trim(), config.PlcPassword ?? string.Empty);

        Exception? lastException = null;
        foreach (var ep in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var endpointConfig = EndpointConfiguration.Create(appConfig);
                endpointConfig.OperationTimeout = timeoutMs;
                var configuredEndpoint = new ConfiguredEndpoint(null, ep, endpointConfig);

                var session = await Session.Create(
                    appConfig,
                    configuredEndpoint,
                    updateBeforeConnect: false,
                    sessionName: $"S7Relay_{config.Name}",
                    sessionTimeout: (uint)Math.Max(30000, timeoutMs * 4),
                    identity: identity,
                    preferredLocales: null,
                    ct: ct);

                session.KeepAliveInterval = 5000;
                return session;
            }
            catch (ServiceResultException srex) when (
                !ct.IsCancellationRequested &&
                config.OpcUaSecurityMode == OpcUaSecurityMode.Auto &&
                ep.SecurityMode != MessageSecurityMode.None &&
                IsSecurityNegotiationFailure(srex.StatusCode))
            {
                lastException = srex;
                // Only fall back to the next candidate endpoint (e.g. None) on certificate/security negotiation failures;
                // never downgrade on BadUserAccessDenied or user cancellation.
            }
        }

        throw lastException ?? new ServiceResultException(StatusCodes.BadNotConnected, $"无法连接到 OPC UA Server：{endpointUrl}");
    }

    private static async Task<EndpointDescriptionCollection> DiscoverEndpointsAsync(
        ApplicationConfiguration appConfig,
        string endpointUrl,
        int timeoutMs,
        CancellationToken ct)
    {
        var endpointConfig = EndpointConfiguration.Create(appConfig);
        endpointConfig.OperationTimeout = timeoutMs;
        var uri = new Uri(endpointUrl);

        using var discovery = DiscoveryClient.Create(uri, endpointConfig);
        try
        {
            var response = await discovery.GetEndpointsAsync(null, endpointUrl, null, null, ct);
            return response.Endpoints ?? new EndpointDescriptionCollection();
        }
        finally
        {
            try { discovery.Close(); } catch { }
        }
    }

    internal static List<EndpointDescription> SelectCandidateEndpoints(
        EndpointDescriptionCollection endpoints,
        OpcUaSecurityMode requestedMode,
        string userEndpointUrl,
        bool useUsernameAuth = false)
    {
        var tcpEndpoints = endpoints
            .Where(e => e.TransportProfileUri is null ||
                        e.TransportProfileUri.Contains("uatcp", StringComparison.OrdinalIgnoreCase) ||
                        (e.EndpointUrl?.StartsWith("opc.tcp://", StringComparison.OrdinalIgnoreCase) ?? false))
            .Select(e => CloneWithUserHost(e, userEndpointUrl))
            .ToList();

        if (tcpEndpoints.Count == 0) return new List<EndpointDescription>();

        var desiredTokenType = useUsernameAuth ? UserTokenType.UserName : UserTokenType.Anonymous;
        var result = new List<EndpointDescription>();

        static bool SupportsToken(EndpointDescription ep, UserTokenType tokenType) =>
            ep.UserIdentityTokens is null ||
            ep.UserIdentityTokens.Count == 0 ||
            ep.UserIdentityTokens.Any(t => t.TokenType == tokenType);

        EndpointDescription? PickBest(MessageSecurityMode mode) => tcpEndpoints
            .Where(e => e.SecurityMode == mode)
            .OrderByDescending(e => SupportsToken(e, desiredTokenType) ? 1 : 0)
            .ThenByDescending(e => e.SecurityLevel)
            .FirstOrDefault();

        switch (requestedMode)
        {
            case OpcUaSecurityMode.None:
                if (PickBest(MessageSecurityMode.None) is { } noneEp) result.Add(noneEp);
                break;

            case OpcUaSecurityMode.Sign:
                if (PickBest(MessageSecurityMode.Sign) is { } signEp) result.Add(signEp);
                break;

            case OpcUaSecurityMode.SignAndEncrypt:
                if (PickBest(MessageSecurityMode.SignAndEncrypt) is { } encEp) result.Add(encEp);
                break;

            case OpcUaSecurityMode.Auto:
            default:
                if (PickBest(MessageSecurityMode.SignAndEncrypt) is { } autoEnc) result.Add(autoEnc);
                if (PickBest(MessageSecurityMode.Sign) is { } autoSign) result.Add(autoSign);
                if (PickBest(MessageSecurityMode.None) is { } autoNone) result.Add(autoNone);
                break;
        }

        return result;
    }

    /// <summary>
    /// 保留用户配置的 IP/端口，避免西门子等 PLC 返回局域网无法解析的主机名（如 opc.tcp://PLC_1:4840）。
    /// </summary>
    internal static EndpointDescription CloneWithUserHost(EndpointDescription source, string userEndpointUrl)
    {
        var clone = (EndpointDescription)source.MemberwiseClone();
        clone.EndpointUrl = RewriteEndpointUrlHost(source.EndpointUrl, userEndpointUrl);
        return clone;
    }

    internal static string RewriteEndpointUrlHost(string? serverEndpointUrl, string userEndpointUrl)
    {
        if (!Uri.TryCreate(userEndpointUrl, UriKind.Absolute, out var userUri))
        {
            return serverEndpointUrl ?? userEndpointUrl;
        }

        if (string.IsNullOrWhiteSpace(serverEndpointUrl) ||
            !Uri.TryCreate(serverEndpointUrl, UriKind.Absolute, out var serverUri))
        {
            return userEndpointUrl;
        }

        // Preserve user-specified host & port; keep server path only when user did not specify one
        var path = !string.IsNullOrEmpty(userUri.AbsolutePath) && userUri.AbsolutePath != "/"
            ? userUri.AbsolutePath
            : (serverUri.AbsolutePath == "/" ? string.Empty : serverUri.AbsolutePath);

        int port = userUri.Port > 0 ? userUri.Port : (serverUri.Port > 0 ? serverUri.Port : 4840);
        return $"{userUri.Scheme}://{userUri.Host}:{port}{path}";
    }

    private static async Task<ApplicationConfiguration> BuildClientConfigurationAsync(int timeoutMs, bool ensureCertificate)
    {
        var pkiRoot = GetClientPkiRoot();
        var appConfig = new ApplicationConfiguration
        {
            ApplicationName = "S7Relay OPC UA Client",
            ApplicationUri = $"urn:{Utils.GetHostName()}:S7Relay:OpcUaClient",
            ProductUri = "urn:S7Relay:OpcUaClient",
            ApplicationType = ApplicationType.Client,
            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(pkiRoot, "own"),
                    SubjectName = "CN=S7Relay OPC UA Client, O=S7Relay"
                },
                TrustedIssuerCertificates = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(pkiRoot, "issuers")
                },
                TrustedPeerCertificates = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(pkiRoot, "trusted")
                },
                RejectedCertificateStore = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(pkiRoot, "rejected")
                },
                AutoAcceptUntrustedCertificates = true,
                AddAppCertToTrustedStore = true,
                RejectSHA1SignedCertificates = false
            },
            TransportQuotas = new TransportQuotas
            {
                OperationTimeout = Math.Max(5000, timeoutMs),
                MaxStringLength = 1048576,
                MaxByteStringLength = 1048576,
                MaxArrayLength = 65535,
                MaxMessageSize = 4194304,
                MaxBufferSize = 65535,
                ChannelLifetime = 300000,
                SecurityTokenLifetime = 3600000
            },
            ClientConfiguration = new ClientConfiguration
            {
                DefaultSessionTimeout = 60000,
                MinSubscriptionLifetime = 10000
            }
        };

        await appConfig.Validate(ApplicationType.Client);
        appConfig.CertificateValidator.CertificateValidation += (_, e) => e.Accept = true;

        if (ensureCertificate)
        {
            await CertInitLock.WaitAsync();
            try
            {
                var appInstance = new ApplicationInstance
                {
                    ApplicationName = appConfig.ApplicationName,
                    ApplicationType = ApplicationType.Client,
                    ApplicationConfiguration = appConfig
                };

                try
                {
                    await appInstance.CheckApplicationInstanceCertificate(silent: true, minimumKeySize: 2048);
                }
                catch
                {
                    var ownPath = appConfig.SecurityConfiguration.ApplicationCertificate.StorePath;
                    if (Directory.Exists(ownPath))
                    {
                        Directory.Delete(ownPath, recursive: true);
                    }
                    await appInstance.CheckApplicationInstanceCertificate(silent: true, minimumKeySize: 2048);
                }
            }
            finally
            {
                CertInitLock.Release();
            }
        }

        return appConfig;
    }

    internal static string GetClientPkiRoot()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.GetTempPath();
        }
        return Path.Combine(baseDir, "S7Relay", "pki-client");
    }

    private static bool IsSecurityNegotiationFailure(uint statusCode) =>
        statusCode == StatusCodes.BadSecurityChecksFailed ||
        statusCode == StatusCodes.BadCertificateUntrusted ||
        statusCode == StatusCodes.BadCertificateInvalid ||
        statusCode == StatusCodes.BadCertificateTimeInvalid ||
        statusCode == StatusCodes.BadCertificateHostNameInvalid ||
        statusCode == StatusCodes.BadCertificateUriInvalid ||
        statusCode == StatusCodes.BadSecurityPolicyRejected ||
        statusCode == StatusCodes.BadSecurityModeRejected;

    private static bool IsSessionFatalStatus(uint statusCode) =>
        statusCode == StatusCodes.BadSessionClosed ||
        statusCode == StatusCodes.BadSessionIdInvalid ||
        statusCode == StatusCodes.BadSessionNotActivated ||
        statusCode == StatusCodes.BadConnectionClosed ||
        statusCode == StatusCodes.BadCommunicationError ||
        statusCode == StatusCodes.BadNotConnected ||
        statusCode == StatusCodes.BadSecureChannelClosed ||
        statusCode == StatusCodes.BadTimeout ||
        statusCode == StatusCodes.BadRequestTimeout;

    internal static object NormalizeValue(object? raw, TagDataType targetType)
    {
        if (raw is null)
        {
            return targetType switch
            {
                TagDataType.Bool => false,
                TagDataType.Byte => (byte)0,
                TagDataType.Word => (ushort)0,
                TagDataType.Int => (short)0,
                TagDataType.DWord => (uint)0,
                TagDataType.DInt => 0,
                TagDataType.Real => 0f,
                TagDataType.String => string.Empty,
                _ => 0
            };
        }

        if (raw is LocalizedText lt) raw = lt.Text ?? string.Empty;
        else if (raw is QualifiedName qn) raw = qn.Name ?? string.Empty;

        if (raw is Array arr && targetType == TagDataType.String)
        {
            var preview = arr.Cast<object?>().Take(16).Select(x => x?.ToString() ?? string.Empty);
            return "[" + string.Join(", ", preview) + (arr.Length > 16 ? ", ..." : string.Empty) + "]";
        }

        try
        {
            return targetType switch
            {
                TagDataType.Bool => Convert.ToBoolean(raw),
                TagDataType.Byte => Convert.ToByte(raw),
                TagDataType.Word => Convert.ToUInt16(raw),
                TagDataType.Int => Convert.ToInt16(raw),
                TagDataType.DWord => Convert.ToUInt32(raw),
                TagDataType.DInt => Convert.ToInt32(raw),
                TagDataType.Real => raw is double d ? d : Convert.ToSingle(raw),
                TagDataType.String => raw.ToString() ?? string.Empty,
                _ => raw
            };
        }
        catch
        {
            return raw;
        }
    }

    private async Task DisposeSessionAsync()
    {
        var s = _session;
        _session = null;
        if (s is not null)
        {
            try { s.KeepAlive -= OnSessionKeepAlive; } catch { }
            try { await s.CloseAsync(); } catch { }
            try { s.Dispose(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeSessionAsync();
    }

    private sealed record BoundOpcUaTag(TagConfig Config, NodeId NodeId);
}
