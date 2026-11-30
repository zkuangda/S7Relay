using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Opc.Ua;
using Opc.Ua.Configuration;
using Opc.Ua.Server;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Core.Services;

namespace S7Relay.Forwarding;

/// <summary>
/// 模块 4：基于 OPC Foundation 官方 SDK 的 OPC UA Server。
/// 将 TagHub 中的点位暴露在 Objects/S7Relay/{PlcName}/{TagName}（节点 ID：ns=2;s={TagName}），
/// 支持主流 OPC UA 客户端（UaExpert、Kepware、WinCC、Ignition、Python asyncua）直接浏览与订阅。
/// </summary>
public sealed class OpcUaForwarder : IForwarder
{
    public const string NamespaceUri = "urn:S7Relay:OPCUA";

    private readonly TagHub _tagHub;
    private readonly Func<OpcUaConfig> _configProvider;
    private readonly AppLogger _logger;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private S7RelayOpcUaServer? _server;
    private CancellationTokenSource? _cts;
    private Task? _syncTask;

    public string Name => "OPC UA Server";

    public bool IsEnabled
    {
        get => _configProvider().IsEnabled;
        set => _configProvider().IsEnabled = value;
    }

    public ForwarderStatus Status { get; private set; } = ForwarderStatus.Stopped;
    public string StatusMessage { get; private set; } = "已停止";

    public OpcUaForwarder(TagHub tagHub, Func<OpcUaConfig> configProvider, AppLogger logger)
    {
        _tagHub = tagHub;
        _configProvider = configProvider;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (Status is ForwarderStatus.Running or ForwarderStatus.Starting) return;

            var cfg = _configProvider();
            Status = ForwarderStatus.Starting;
            StatusMessage = "正在初始化证书并启动 OPC UA 服务...";

            try
            {
                var endpointPath = string.IsNullOrWhiteSpace(cfg.EndpointPath) ? "S7Relay" : cfg.EndpointPath.Trim().Trim('/');
                var appConfig = BuildApplicationConfiguration(cfg.Port, endpointPath, cfg.AllowAnonymous);
                await appConfig.Validate(ApplicationType.Server);

                var appInstance = new ApplicationInstance
                {
                    ApplicationName = "S7Relay OPC UA Server",
                    ApplicationType = ApplicationType.Server,
                    ApplicationConfiguration = appConfig
                };

                try
                {
                    await appInstance.CheckApplicationInstanceCertificate(silent: true, minimumKeySize: 2048);
                }
                catch
                {
                    // Hostname or LAN IP changed so old certificate SAN no longer matches — regenerate cleanly
                    var ownPath = appConfig.SecurityConfiguration.ApplicationCertificate.StorePath;
                    if (Directory.Exists(ownPath))
                    {
                        Directory.Delete(ownPath, recursive: true);
                    }
                    await appInstance.CheckApplicationInstanceCertificate(silent: true, minimumKeySize: 2048);
                }

                var server = new S7RelayOpcUaServer(_tagHub);
                await appInstance.Start(server);

                _server = server;
                _cts = new CancellationTokenSource();
                _syncTask = Task.Run(() => SyncLoopAsync(_cts.Token));

                Status = ForwarderStatus.Running;
                var hostName = Utils.GetHostName();
                StatusMessage = $"监听中 (opc.tcp://{hostName}:{cfg.Port}/{endpointPath}，支持局域网与本机连接)";
                _logger.Info(Name, $"OPC UA Server 已启动，地址：opc.tcp://{hostName}:{cfg.Port}/{endpointPath}");
            }
            catch (Exception ex)
            {
                Status = ForwarderStatus.Error;
                StatusMessage = ErrorTranslator.TranslatePortError(cfg.Port, ex);
                _logger.Error(Name, StatusMessage, ex);
                CleanupServer();
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            if (_cts is not null)
            {
                try
                {
                    await _cts.CancelAsync();
                    if (_syncTask is not null)
                    {
                        await _syncTask.WaitAsync(TimeSpan.FromSeconds(3));
                    }
                }
                catch
                {
                    // ignore
                }
                _cts.Dispose();
                _cts = null;
                _syncTask = null;
            }

            if (_server is not null)
            {
                CleanupServer();
                _logger.Info(Name, "OPC UA Server 已停止");
            }

            Status = ForwarderStatus.Stopped;
            StatusMessage = "已停止";
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void CleanupServer()
    {
        try
        {
            _server?.Stop();
            _server?.Dispose();
        }
        catch
        {
            // ignore
        }
        _server = null;
    }

    private async Task SyncLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _server?.NodeManager?.SyncFromTagHub(_tagHub.GetSnapshot());
            }
            catch (Exception ex)
            {
                _logger.Warn(Name, $"刷新 OPC UA 节点值时出现异常：{ex.Message}");
            }

            var interval = Math.Clamp(_configProvider().RefreshIntervalMs, 100, 10000);
            try
            {
                await Task.Delay(interval, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static ApplicationConfiguration BuildApplicationConfiguration(int port, string endpointPath, bool allowAnonymous)
    {
        var pkiRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "S7Relay",
            "pki");

        Directory.CreateDirectory(pkiRoot);

        var tokenPolicies = new UserTokenPolicyCollection();
        if (allowAnonymous)
        {
            tokenPolicies.Add(new UserTokenPolicy(UserTokenType.Anonymous));
        }
        else
        {
            tokenPolicies.Add(new UserTokenPolicy(UserTokenType.Certificate));
        }

        var config = new ApplicationConfiguration
        {
            ApplicationName = "S7Relay OPC UA Server",
            ApplicationUri = $"urn:{Utils.GetHostName()}:S7Relay:OPCUA",
            ProductUri = NamespaceUri,
            ApplicationType = ApplicationType.Server,
            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(pkiRoot, "own"),
                    SubjectName = "CN=S7Relay OPC UA Server, O=S7Relay"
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
                AddAppCertToTrustedStore = true
            },
            TransportConfigurations = new TransportConfigurationCollection(),
            TransportQuotas = new TransportQuotas { OperationTimeout = 15000 },
            ServerConfiguration = new ServerConfiguration
            {
                BaseAddresses = { $"opc.tcp://{Utils.GetHostName()}:{port}/{endpointPath}" },
                AlternateBaseAddresses = BuildAlternateAddresses(port, endpointPath),
                SecurityPolicies = new ServerSecurityPolicyCollection
                {
                    new ServerSecurityPolicy
                    {
                        SecurityMode = MessageSecurityMode.None,
                        SecurityPolicyUri = SecurityPolicies.None
                    },
                    new ServerSecurityPolicy
                    {
                        SecurityMode = MessageSecurityMode.SignAndEncrypt,
                        SecurityPolicyUri = SecurityPolicies.Basic256Sha256
                    }
                },
                UserTokenPolicies = tokenPolicies,
                DiagnosticsEnabled = false,
                MaxSessionCount = 50,
                MinSessionTimeout = 10000,
                MaxSessionTimeout = 3600000,
                MaxBrowseContinuationPoints = 10,
                MaxQueryContinuationPoints = 10,
                MaxHistoryContinuationPoints = 10,
                MaxRequestAge = 600000,
                MinPublishingInterval = 100,
                MaxPublishingInterval = 3600000,
                PublishingResolution = 50,
                MaxSubscriptionLifetime = 3600000,
                MaxMessageQueueSize = 100,
                MaxNotificationQueueSize = 100,
                MaxNotificationsPerPublish = 1000,
                MinMetadataSamplingInterval = 1000,
                MaxRegistrationInterval = 0
            },
            DisableHiResClock = false
        };

        config.CertificateValidator = new CertificateValidator();
        config.CertificateValidator.CertificateValidation += (_, e) =>
        {
            e.Accept = true;
        };

        return config;
    }

    private static StringCollection BuildAlternateAddresses(int port, string endpointPath)
    {
        var list = new StringCollection
        {
            $"opc.tcp://localhost:{port}/{endpointPath}",
            $"opc.tcp://127.0.0.1:{port}/{endpointPath}"
        };

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    {
                        var addr = $"opc.tcp://{ua.Address}:{port}/{endpointPath}";
                        if (!list.Contains(addr)) list.Add(addr);
                    }
                }
            }
        }
        catch
        {
            // ignore network enumeration error
        }

        return list;
    }

    private sealed class S7RelayOpcUaServer : StandardServer
    {
        private readonly TagHub _tagHub;
        public S7RelayNodeManager? NodeManager { get; private set; }

        public S7RelayOpcUaServer(TagHub tagHub)
        {
            _tagHub = tagHub;
        }

        protected override MasterNodeManager CreateMasterNodeManager(IServerInternal server, ApplicationConfiguration configuration)
        {
            NodeManager = new S7RelayNodeManager(server, configuration, _tagHub);
            return new MasterNodeManager(server, configuration, null, NodeManager);
        }

        protected override ServerProperties LoadServerProperties()
        {
            var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            var verStr = ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "2.1.0";
            return new ServerProperties
            {
                ManufacturerName = "S7Relay",
                ProductName = "S7Relay OPC UA Server",
                ProductUri = NamespaceUri,
                SoftwareVersion = verStr,
                BuildNumber = ver?.Major.ToString() ?? "2",
                BuildDate = DateTime.UtcNow
            };
        }
    }

    private sealed class S7RelayNodeManager : CustomNodeManager2
    {
        private readonly TagHub _tagHub;
        private readonly ConcurrentDictionary<string, FolderState> _plcFolders = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, BaseDataVariableState> _tagNodes = new(StringComparer.OrdinalIgnoreCase);
        private FolderState? _rootFolder;

        public S7RelayNodeManager(IServerInternal server, ApplicationConfiguration configuration, TagHub tagHub)
            : base(server, configuration, NamespaceUri)
        {
            _tagHub = tagHub;
            SystemContext.NodeIdFactory = this;
        }

        public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            lock (Lock)
            {
                if (!externalReferences.TryGetValue(ObjectIds.ObjectsFolder, out var references))
                {
                    references = new List<IReference>();
                    externalReferences[ObjectIds.ObjectsFolder] = references;
                }

                _rootFolder = CreateFolder(null, "__Root.S7Relay", "S7Relay");
                _rootFolder.AddReference(ReferenceTypes.Organizes, true, ObjectIds.ObjectsFolder);
                references.Add(new NodeStateReference(ReferenceTypes.Organizes, false, _rootFolder.NodeId));
                _rootFolder.EventNotifier = EventNotifiers.SubscribeToEvents;
                AddRootNotifier(_rootFolder);
                AddPredefinedNode(SystemContext, _rootFolder);

                SyncFromTagHub(_tagHub.GetSnapshot());
            }
        }

        public void SyncFromTagHub(IReadOnlyList<TagRuntimeData> snapshot)
        {
            if (_rootFolder is null) return;

            lock (Lock)
            {
                var activeNames = new HashSet<string>(snapshot.Select(s => s.TagName), StringComparer.OrdinalIgnoreCase);

                // Remove stale nodes that were deleted or renamed via hot reload
                foreach (var staleKey in _tagNodes.Keys.Where(k => !activeNames.Contains(k)).ToList())
                {
                    if (_tagNodes.TryRemove(staleKey, out var staleNode))
                    {
                        RemoveTagNodeLocked(staleNode);
                    }
                }

                foreach (var item in snapshot)
                {
                    var node = GetOrCreateTagNode(item);
                    var expectedDataType = MapOpcDataType(item.DataType, item.Value);
                    if (node.DataType != expectedDataType)
                    {
                        node.DataType = expectedDataType;
                        node.Description = new LocalizedText("zh-CN", $"{item.PlcName} · {item.S7Address} ({item.DataType})");
                    }

                    var opcValue = ConvertToOpcValue(item.Value, item.DataType, expectedDataType);
                    var opcStatus = item.Quality switch
                    {
                        TagQuality.Good => StatusCodes.Good,
                        TagQuality.Bad => StatusCodes.BadDataUnavailable,
                        TagQuality.Disconnected => StatusCodes.BadCommunicationError,
                        _ => StatusCodes.UncertainInitialValue
                    };

                    node.Value = opcValue;
                    node.StatusCode = opcStatus;
                    node.Timestamp = item.UpdateTime.ToUniversalTime();
                    node.ClearChangeMasks(SystemContext, false);
                }

                // Clean up empty PLC folders left behind after deleting or renaming a PLC
                var activeFolders = new HashSet<FolderState>(
                    _tagNodes.Values.Select(n => n.Parent).OfType<FolderState>());
                foreach (var kvp in _plcFolders.ToList())
                {
                    if (!activeFolders.Contains(kvp.Value) && _plcFolders.TryRemove(kvp.Key, out var emptyFolder))
                    {
                        _rootFolder.RemoveChild(emptyFolder);
                        _rootFolder.ClearChangeMasks(SystemContext, false);
                        PredefinedNodes.Remove(emptyFolder.NodeId);
                        emptyFolder.Dispose();
                    }
                }
            }
        }

        private void RemoveTagNodeLocked(BaseDataVariableState node)
        {
            if (node.Parent is FolderState parentFolder)
            {
                parentFolder.RemoveChild(node);
                parentFolder.ClearChangeMasks(SystemContext, false);
            }
            PredefinedNodes.Remove(node.NodeId);
            node.Dispose();
        }

        private BaseDataVariableState GetOrCreateTagNode(TagRuntimeData item)
        {
            var plcName = string.IsNullOrWhiteSpace(item.PlcName) ? "DefaultPLC" : item.PlcName;
            if (_tagNodes.TryGetValue(item.TagName, out var existing))
            {
                if (string.Equals(existing.Parent?.BrowseName?.Name, plcName, StringComparison.OrdinalIgnoreCase))
                {
                    return existing;
                }

                // Tag was reassigned to a different PLC — relocate under the new PLC folder
                if (_tagNodes.TryRemove(item.TagName, out var moved))
                {
                    RemoveTagNodeLocked(moved);
                }
            }

            var plcFolder = _plcFolders.GetOrAdd(plcName, name =>
            {
                var folder = CreateFolder(_rootFolder, $"__PLC.{name}", name);
                AddPredefinedNode(SystemContext, folder);
                _rootFolder?.ClearChangeMasks(SystemContext, false);
                return folder;
            });

            var expectedDataType = MapOpcDataType(item.DataType, item.Value);
            var variable = new BaseDataVariableState(plcFolder)
            {
                SymbolicName = item.TagName,
                ReferenceTypeId = ReferenceTypes.Organizes,
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                NodeId = new NodeId(item.TagName, NamespaceIndex),
                BrowseName = new QualifiedName(item.TagName, NamespaceIndex),
                DisplayName = new LocalizedText("zh-CN", item.TagName),
                Description = new LocalizedText("zh-CN", $"{item.PlcName} · {item.S7Address} ({item.DataType})"),
                WriteMask = AttributeWriteMask.None,
                UserWriteMask = AttributeWriteMask.None,
                DataType = expectedDataType,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Historizing = false,
                Value = ConvertToOpcValue(item.Value, item.DataType, expectedDataType),
                StatusCode = StatusCodes.UncertainInitialValue,
                Timestamp = DateTime.UtcNow
            };

            plcFolder.AddChild(variable);
            AddPredefinedNode(SystemContext, variable);
            plcFolder.ClearChangeMasks(SystemContext, false);
            _tagNodes[item.TagName] = variable;
            return variable;
        }

        private FolderState CreateFolder(NodeState? parent, string nodeIdStr, string name)
        {
            var folder = new FolderState(parent)
            {
                SymbolicName = name,
                ReferenceTypeId = ReferenceTypes.Organizes,
                TypeDefinitionId = ObjectTypeIds.FolderType,
                NodeId = new NodeId(nodeIdStr, NamespaceIndex),
                BrowseName = new QualifiedName(name, NamespaceIndex),
                DisplayName = new LocalizedText("zh-CN", name),
                WriteMask = AttributeWriteMask.None,
                UserWriteMask = AttributeWriteMask.None,
                EventNotifier = EventNotifiers.None
            };

            parent?.AddChild(folder);
            return folder;
        }

        private static NodeId MapOpcDataType(TagDataType dataType, object? sampleValue)
        {
            if (sampleValue is double) return DataTypeIds.Double;

            return dataType switch
            {
                TagDataType.Bool => DataTypeIds.Boolean,
                TagDataType.Byte => DataTypeIds.Byte,
                TagDataType.Word => DataTypeIds.UInt16,
                TagDataType.Int => DataTypeIds.Int16,
                TagDataType.DWord => DataTypeIds.UInt32,
                TagDataType.DInt => DataTypeIds.Int32,
                TagDataType.Real => DataTypeIds.Float,
                TagDataType.String => DataTypeIds.String,
                _ => DataTypeIds.Double
            };
        }

        private static object? ConvertToOpcValue(object? value, TagDataType dataType, NodeId expectedDataType)
        {
            if (value is null)
            {
                if (expectedDataType == DataTypeIds.Double) return 0.0;
                return dataType switch
                {
                    TagDataType.Bool => false,
                    TagDataType.Byte => (byte)0,
                    TagDataType.Word => (ushort)0,
                    TagDataType.Int => (short)0,
                    TagDataType.DWord => (uint)0,
                    TagDataType.DInt => 0,
                    TagDataType.Real => 0f,
                    TagDataType.String => string.Empty,
                    _ => 0.0
                };
            }

            if (expectedDataType == DataTypeIds.Double && value is not double)
            {
                try { return Convert.ToDouble(value); } catch { return 0.0; }
            }

            return value;
        }
    }
}
