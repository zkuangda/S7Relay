using System.IO;
using System.Net;
using System.Net.Sockets;
using Opc.Ua;
using S7Relay.Acquisition;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Core.Services;
using S7Relay.Forwarding;
using Xunit;

namespace S7Relay.Tests;

public class OpcUaClientTests
{
    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public void PlcModel_GenericOpcUa_NormalizesToOpcUaAndResolvesEndpoint()
    {
        Assert.Equal(PlcProtocolMode.OpcUa, PlcModel.GenericOpcUa.NormalizeProtocol(PlcProtocolMode.S7Classic));
        Assert.Equal(PlcProtocolMode.OpcUa, PlcModel.GenericOpcUa.NormalizeProtocol(PlcProtocolMode.Auto));
        Assert.Equal(PlcProtocolMode.OpcUa, PlcModel.S71500.NormalizeProtocol(PlcProtocolMode.OpcUa));
        Assert.Equal(PlcProtocolMode.S7Classic, PlcModel.S7300.NormalizeProtocol(PlcProtocolMode.OpcUa));

        Assert.True(PlcModel.GenericOpcUa.SupportsOpcUa());
        Assert.True(PlcModel.GenericOpcUa.SupportsOnlineBrowse());
        Assert.True(PlcModel.S71200.SupportsOpcUa());
        Assert.False(PlcModel.S7200Smart.SupportsOpcUa());

        var plc = new PlcConfig
        {
            Name = "UA_1",
            Model = PlcModel.GenericOpcUa,
            IpAddress = "192.168.10.20",
            OpcUaPort = 4840
        };
        Assert.Equal(PlcProtocolMode.OpcUa, plc.EffectiveProtocol);
        Assert.Equal("opc.tcp://192.168.10.20:4840", plc.GetResolvedOpcUaEndpointUrl());

        plc.OpcUaEndpointUrl = "opc.tcp://192.168.10.20:4841/CustomPath";
        Assert.Equal("opc.tcp://192.168.10.20:4841/CustomPath", plc.GetResolvedOpcUaEndpointUrl());
    }

    [Fact]
    public void OpcUaClientTransport_RewriteEndpointUrlHost_PreservesUserHostAndPort()
    {
        // Siemens PLC often returns unresolvable hostname in GetEndpoints
        Assert.Equal(
            "opc.tcp://192.168.0.10:4840",
            OpcUaClientTransport.RewriteEndpointUrlHost("opc.tcp://PLC_1:4840", "opc.tcp://192.168.0.10:4840"));

        // Preserves server path when user only provided host:port
        Assert.Equal(
            "opc.tcp://127.0.0.1:4841/S7Relay",
            OpcUaClientTransport.RewriteEndpointUrlHost("opc.tcp://WIN-SERVER:4841/S7Relay", "opc.tcp://127.0.0.1:4841"));

        // Keeps explicit user path when user provided full URL
        Assert.Equal(
            "opc.tcp://10.0.0.5:4845/MyApp",
            OpcUaClientTransport.RewriteEndpointUrlHost("opc.tcp://HOST:4845/Other", "opc.tcp://10.0.0.5:4845/MyApp"));
    }

    [Fact]
    public void OpcUaClientTransport_SelectCandidateEndpoints_RespectsSecurityMode()
    {
        var endpoints = new EndpointDescriptionCollection
        {
            new() { EndpointUrl = "opc.tcp://PLC_1:4840", SecurityMode = MessageSecurityMode.None, SecurityLevel = 0 },
            new() { EndpointUrl = "opc.tcp://PLC_1:4840", SecurityMode = MessageSecurityMode.Sign, SecurityLevel = 2 },
            new() { EndpointUrl = "opc.tcp://PLC_1:4840", SecurityMode = MessageSecurityMode.SignAndEncrypt, SecurityLevel = 3 }
        };

        var auto = OpcUaClientTransport.SelectCandidateEndpoints(endpoints, OpcUaSecurityMode.Auto, "opc.tcp://192.168.1.5:4840");
        Assert.Equal(3, auto.Count);
        Assert.Equal(MessageSecurityMode.SignAndEncrypt, auto[0].SecurityMode);
        Assert.Equal(MessageSecurityMode.Sign, auto[1].SecurityMode);
        Assert.Equal(MessageSecurityMode.None, auto[2].SecurityMode);
        Assert.All(auto, e => Assert.Equal("opc.tcp://192.168.1.5:4840", e.EndpointUrl));

        var noneOnly = OpcUaClientTransport.SelectCandidateEndpoints(endpoints, OpcUaSecurityMode.None, "opc.tcp://192.168.1.5:4840");
        Assert.Single(noneOnly);
        Assert.Equal(MessageSecurityMode.None, noneOnly[0].SecurityMode);

        var signOnly = OpcUaClientTransport.SelectCandidateEndpoints(endpoints, OpcUaSecurityMode.Sign, "opc.tcp://192.168.1.5:4840");
        Assert.Single(signOnly);
        Assert.Equal(MessageSecurityMode.Sign, signOnly[0].SecurityMode);
    }

    [Fact]
    public void OpcUaClientTransport_TryParseNodeId_And_NormalizeValue()
    {
        Assert.True(OpcUaClientTransport.TryParseNodeId("ns=3;s=\"DB1\".\"Temp\"", out var n1));
        Assert.Equal((ushort)3, n1.NamespaceIndex);

        Assert.True(OpcUaClientTransport.TryParseNodeId("ns=2;i=1001", out var n2));
        Assert.Equal((ushort)2, n2.NamespaceIndex);

        Assert.False(OpcUaClientTransport.TryParseNodeId("", out _));
        Assert.False(OpcUaClientTransport.TryParseNodeId("not_a_node_id", out _));

        Assert.Equal(true, OpcUaClientTransport.NormalizeValue(1, TagDataType.Bool));
        Assert.Equal((short)-42, OpcUaClientTransport.NormalizeValue(-42, TagDataType.Int));
        Assert.Equal(12.5d, OpcUaClientTransport.NormalizeValue(12.5d, TagDataType.Real));
        Assert.Equal("hello", OpcUaClientTransport.NormalizeValue(new LocalizedText("en", "hello"), TagDataType.String));
    }

    [Fact]
    public void OpcUaBrowserService_TryMapBuiltInType_MapsCommonTypes()
    {
        Assert.True(OpcUaBrowserService.TryMapBuiltInType(BuiltInType.Boolean, out var dtBool, out _));
        Assert.Equal(TagDataType.Bool, dtBool);

        Assert.True(OpcUaBrowserService.TryMapBuiltInType(BuiltInType.UInt16, out var dtWord, out _));
        Assert.Equal(TagDataType.Word, dtWord);

        Assert.True(OpcUaBrowserService.TryMapBuiltInType(BuiltInType.Int32, out var dtDInt, out _));
        Assert.Equal(TagDataType.DInt, dtDInt);

        Assert.True(OpcUaBrowserService.TryMapBuiltInType(BuiltInType.Float, out var dtReal, out _));
        Assert.Equal(TagDataType.Real, dtReal);

        Assert.True(OpcUaBrowserService.TryMapBuiltInType(BuiltInType.String, out var dtStr, out _));
        Assert.Equal(TagDataType.String, dtStr);

        Assert.False(OpcUaBrowserService.TryMapBuiltInType(BuiltInType.ExtensionObject, out _, out _));
    }

    [Fact]
    public void ConfigManager_RoundTripsOpcUaClientSettings()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"s7relay_ua_cfg_{Guid.NewGuid():N}.json");
        try
        {
            var mgr = new ConfigManager(tempPath);
            var cfg = ConfigManager.CreateDefaultConfig();
            cfg.Plcs.Add(new PlcConfig
            {
                Name = "UA_Device",
                Model = PlcModel.GenericOpcUa,
                Protocol = PlcProtocolMode.OpcUa,
                IpAddress = "10.0.0.12",
                OpcUaPort = 4845,
                OpcUaEndpointUrl = "opc.tcp://10.0.0.12:4845/PLC",
                OpcUaSecurityMode = OpcUaSecurityMode.SignAndEncrypt,
                PlcUsername = "reader",
                PlcPassword = "UaPassword!99"
            });

            mgr.Save(cfg);
            var loaded = mgr.Load();

            var ua = loaded.Plcs.Single(p => p.Name == "UA_Device");
            Assert.Equal(PlcModel.GenericOpcUa, ua.Model);
            Assert.Equal(PlcProtocolMode.OpcUa, ua.EffectiveProtocol);
            Assert.Equal(4845, ua.OpcUaPort);
            Assert.Equal("opc.tcp://10.0.0.12:4845/PLC", ua.OpcUaEndpointUrl);
            Assert.Equal(OpcUaSecurityMode.SignAndEncrypt, ua.OpcUaSecurityMode);
            Assert.Equal("reader", ua.PlcUsername);
            Assert.Equal("UaPassword!99", ua.PlcPassword);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void ErrorTranslator_TranslatesOpcUaExceptions()
    {
        var authMsg = ErrorTranslator.TranslatePlcError(new ServiceResultException(StatusCodes.BadUserAccessDenied));
        Assert.Contains("用户名", authMsg);

        var certMsg = ErrorTranslator.TranslatePlcError(new ServiceResultException(StatusCodes.BadCertificateUntrusted));
        Assert.Contains("证书", certMsg);

        var connMsg = ErrorTranslator.TranslatePlcError(new ServiceResultException(StatusCodes.BadConnectionClosed));
        Assert.Contains("4840", connMsg);
    }

    [Fact]
    public async Task OpcUaClientTransport_And_BrowserService_LoopbackAgainstOpcUaForwarder()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_ua_loop_{Guid.NewGuid():N}");
        using var logger = new AppLogger(logDir);

        // 1. Start built-in OpcUaForwarder as a live OPC UA Server
        var serverHub = new TagHub();
        serverHub.SyncTags(
        [
            new TagConfig { TagName = "Boiler_Temp", PlcName = "SRC", DbNumber = 1, ByteOffset = 0, DataType = TagDataType.Real },
            new TagConfig { TagName = "Pump_Run", PlcName = "SRC", DbNumber = 1, ByteOffset = 4, DataType = TagDataType.Bool }
        ]);
        serverHub.UpdateTag("Boiler_Temp", "SRC", "DB1.DBD0", TagDataType.Real, 72.5f, TagQuality.Good);
        serverHub.UpdateTag("Pump_Run", "SRC", "DB1.DBX4.0", TagDataType.Bool, true, TagQuality.Good);

        int port = GetFreeTcpPort();
        var serverCfg = new OpcUaConfig { IsEnabled = true, Port = port, EndpointPath = "S7Relay", AllowAnonymous = true, RefreshIntervalMs = 100 };
        var forwarder = new OpcUaForwarder(serverHub, () => serverCfg, logger);

        await forwarder.StartAsync();
        try
        {
            Assert.Equal(ForwarderStatus.Running, forwarder.Status);
            await Task.Delay(200);

            var clientPlc = new PlcConfig
            {
                Name = "Loopback_UA",
                Model = PlcModel.GenericOpcUa,
                Protocol = PlcProtocolMode.OpcUa,
                IpAddress = "127.0.0.1",
                OpcUaPort = port,
                OpcUaEndpointUrl = $"opc.tcp://127.0.0.1:{port}/S7Relay",
                OpcUaSecurityMode = OpcUaSecurityMode.None,
                ReadTimeoutMs = 5000
            };

            // 2. Online browse via OpcUaBrowserService
            var snapshot = await OpcUaBrowserService.BrowseAsync(clientPlc);
            Assert.Contains(snapshot.Symbols, s => s.SymbolPath == "ns=2;s=Boiler_Temp" && s.MappedDataType == TagDataType.Real);
            Assert.Contains(snapshot.Symbols, s => s.SymbolPath == "ns=2;s=Pump_Run" && s.MappedDataType == TagDataType.Bool);

            // 3. Batch ReadAsync polling via OpcUaClientTransport
            var clientTags = new List<TagConfig>
            {
                new() { TagName = "UA_Temp", PlcName = "Loopback_UA", AddressingMode = TagAddressingMode.Symbolic, SymbolPath = "ns=2;s=Boiler_Temp", DataType = TagDataType.Real, Scale = 2.0 },
                new() { TagName = "UA_Pump", PlcName = "Loopback_UA", AddressingMode = TagAddressingMode.Symbolic, SymbolPath = "ns=2;s=Pump_Run", DataType = TagDataType.Bool }
            };

            var clientHub = new TagHub();
            clientHub.SyncTags(clientTags);

            await using var transport = new OpcUaClientTransport(clientPlc, clientTags);
            await transport.ConnectAsync(CancellationToken.None);
            Assert.True(transport.IsConnected);
            Assert.Contains("OPC UA", transport.ProtocolLabel);

            var outcome = await transport.PollOnceAsync(clientHub, CancellationToken.None);
            Assert.Equal(2, outcome.SucceededCount);
            Assert.Equal(0, outcome.FailedCount);

            Assert.True(clientHub.TryGet("UA_Temp", out var temp) && temp is not null);
            Assert.Equal(TagQuality.Good, temp!.Quality);
            Assert.Equal(145.0, Convert.ToDouble(temp.Value), 2);

            Assert.True(clientHub.TryGet("UA_Pump", out var pump) && pump is not null);
            Assert.Equal(TagQuality.Good, pump!.Quality);
            Assert.Equal(true, pump.Value);
        }
        finally
        {
            await forwarder.StopAsync();
            logger.Dispose();
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }

    [Fact]
    public void OpcUaClientTransport_SelectCandidateEndpoints_PrefersMatchingUserTokenType()
    {
        var epAnonOnly = new EndpointDescription
        {
            EndpointUrl = "opc.tcp://PLC_1:4840",
            SecurityMode = MessageSecurityMode.SignAndEncrypt,
            SecurityLevel = 10,
            UserIdentityTokens = [new UserTokenPolicy(UserTokenType.Anonymous)]
        };
        var epUserName = new EndpointDescription
        {
            EndpointUrl = "opc.tcp://PLC_1:4840",
            SecurityMode = MessageSecurityMode.SignAndEncrypt,
            SecurityLevel = 5,
            UserIdentityTokens = [new UserTokenPolicy(UserTokenType.UserName)]
        };

        var endpoints = new EndpointDescriptionCollection { epAnonOnly, epUserName };

        var forUser = OpcUaClientTransport.SelectCandidateEndpoints(
            endpoints, OpcUaSecurityMode.SignAndEncrypt, "opc.tcp://192.168.1.10:4840", useUsernameAuth: true);
        Assert.Single(forUser);
        Assert.Equal((byte)5, forUser[0].SecurityLevel);

        var forAnon = OpcUaClientTransport.SelectCandidateEndpoints(
            endpoints, OpcUaSecurityMode.SignAndEncrypt, "opc.tcp://192.168.1.10:4840", useUsernameAuth: false);
        Assert.Single(forAnon);
        Assert.Equal((byte)10, forAnon[0].SecurityLevel);
    }

    [Fact]
    public void OpcUaBrowserService_TryMapDataType_ResolvesSubtypesViaTypeTree()
    {
        var customTempType = new NodeId(5001, 2);
        var typeTree = new TypeTable(new NamespaceTable());
        typeTree.AddSubtype(DataTypeIds.BaseDataType, NodeId.Null);
        typeTree.AddSubtype(DataTypeIds.Double, DataTypeIds.BaseDataType);
        typeTree.AddSubtype(DataTypeIds.DateTime, DataTypeIds.BaseDataType);
        typeTree.AddSubtype(customTempType, DataTypeIds.Double);
        typeTree.AddSubtype(DataTypeIds.UtcTime, DataTypeIds.DateTime);

        // Without TypeTree, custom PLC scalar subtypes cannot be resolved
        Assert.False(OpcUaBrowserService.TryMapDataType(customTempType, out _, out _));

        // With TypeTree, custom subtypes resolve cleanly to their built-in base types
        Assert.True(OpcUaBrowserService.TryMapDataType(customTempType, typeTree, out var customType, out var customName));
        Assert.Equal(TagDataType.Real, customType);
        Assert.Equal("Double", customName);

        Assert.True(OpcUaBrowserService.TryMapDataType(DataTypeIds.UtcTime, typeTree, out var utcType, out var utcName));
        Assert.Equal(TagDataType.String, utcType);
        Assert.Equal("DateTime", utcName);
    }

    [Fact]
    public void SecretProtector_And_ConfigManager_SurfaceWarningsOnCorruptedDpapi()
    {
        Assert.False(SecretProtector.TryUnprotect("dpapi:not_valid_base64!!!", out var plain));
        Assert.Equal(string.Empty, plain);

        var tempPath = Path.Combine(Path.GetTempPath(), $"s7relay_dpapi_warn_{Guid.NewGuid():N}.json");
        try
        {
            var mgr = new ConfigManager(tempPath);
            var cfg = ConfigManager.CreateDefaultConfig();
            mgr.Save(cfg);

            // Inject a cross-machine undecryptable DPAPI token on disk
            var json = File.ReadAllText(tempPath).Replace("\"Password\": \"\"", "\"Password\": \"dpapi:invalid_cipher\"");
            json = json.Replace("\"PlcPassword\": \"\"", "\"PlcPassword\": \"dpapi:invalid_cipher\"");
            File.WriteAllText(tempPath, json);

            var loaded = mgr.Load();
            Assert.Equal(string.Empty, loaded.MySql.Password);
            Assert.Equal(string.Empty, loaded.Plcs[0].PlcPassword);
            Assert.Equal(2, mgr.LastLoadWarnings.Count);
            Assert.Contains(mgr.LastLoadWarnings, w => w.Contains("MySQL"));
            Assert.Contains(mgr.LastLoadWarnings, w => w.Contains("PLC_1"));
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task GatewayHost_ConcurrentStartAllAsync_SerializesCleanly()
    {
        var tempCfg = Path.Combine(Path.GetTempPath(), $"s7relay_host_cfg_{Guid.NewGuid():N}.json");
        var tempLogs = Path.Combine(Path.GetTempPath(), $"s7relay_host_logs_{Guid.NewGuid():N}");
        try
        {
            var mgr = new ConfigManager(tempCfg);
            var cfg = ConfigManager.CreateDefaultConfig();
            cfg.Plcs.Clear();
            cfg.Plcs.Add(new PlcConfig { Name = "Sim_1", Model = PlcModel.Simulator, IsEnabled = true });
            cfg.HttpApi.IsEnabled = false;
            cfg.ModbusTcp.IsEnabled = false;
            cfg.MySql.IsEnabled = false;
            cfg.OpcUa.IsEnabled = false;
            mgr.Save(cfg);

            await using var host = new GatewayHost(tempCfg, tempLogs);
            await Task.WhenAll(host.StartAllAsync(), host.StartAllAsync(), host.StartAllAsync());
            Assert.True(host.IsRunning);
            Assert.True(host.Acquisition.IsRunning);

            await Task.WhenAll(host.StopAllAsync(), host.StopAllAsync());
            Assert.False(host.IsRunning);
            Assert.False(host.Acquisition.IsRunning);
        }
        finally
        {
            if (File.Exists(tempCfg)) File.Delete(tempCfg);
            if (Directory.Exists(tempLogs)) Directory.Delete(tempLogs, true);
        }
    }
}
