using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Core.Services;
using S7Relay.Forwarding;
using Xunit;

namespace S7Relay.Tests;

public class ForwarderTests
{
    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public void ModbusTcpForwarder_PackToRegisters_RespectsByteOrder()
    {
        Assert.Equal(0, ModbusTcpForwarder.NormalizeHoldingRegisterIndex(40001));
        Assert.Equal(10, ModbusTcpForwarder.NormalizeHoldingRegisterIndex(40011));
        Assert.Equal(5, ModbusTcpForwarder.NormalizeHoldingRegisterIndex(5));

        // 0x12345678 in DWord
        uint val = 0x12345678;
        var abcd = ModbusTcpForwarder.PackToRegisters(val, TagDataType.DWord, ModbusByteOrder.ABCD);
        var cdab = ModbusTcpForwarder.PackToRegisters(val, TagDataType.DWord, ModbusByteOrder.CDAB);
        var badc = ModbusTcpForwarder.PackToRegisters(val, TagDataType.DWord, ModbusByteOrder.BADC);
        var dcba = ModbusTcpForwarder.PackToRegisters(val, TagDataType.DWord, ModbusByteOrder.DCBA);

        Assert.Equal(new ushort[] { 0x1234, 0x5678 }, abcd);
        Assert.Equal(new ushort[] { 0x5678, 0x1234 }, cdab);
        Assert.Equal(new ushort[] { 0x3412, 0x7856 }, badc);
        Assert.Equal(new ushort[] { 0x7856, 0x3412 }, dcba);
    }

    [Fact]
    public async Task HttpApiForwarder_ServesTagsAndHealthEndpoints()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_logs_{Guid.NewGuid():N}");
        using var logger = new AppLogger(logDir);
        var hub = new TagHub();
        hub.UpdateTag("Temp1", "PLC_1", "DB1.DBD0", TagDataType.Real, 42.5f, TagQuality.Good);

        int port = GetFreeTcpPort();
        var cfg = new HttpApiConfig { IsEnabled = true, ListenAddress = "127.0.0.1", Port = port };
        var forwarder = new HttpApiForwarder(hub, () => cfg, logger);

        await forwarder.StartAsync();
        try
        {
            Assert.True(forwarder.Status == ForwarderStatus.Running, $"Expected Running, got {forwarder.Status}: {forwarder.StatusMessage}");

            using var http = new HttpClient();
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/tags");
            req.Headers.Add("Origin", "http://dashboard.local");
            var allResp = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, allResp.StatusCode);
            Assert.True(allResp.Headers.TryGetValues("Access-Control-Allow-Origin", out var corsValues));
            Assert.Contains("*", corsValues);

            var json = await allResp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(1, doc.RootElement.GetArrayLength());
            Assert.Equal("Temp1", doc.RootElement[0].GetProperty("tagName").GetString());
            Assert.Equal(42.5, doc.RootElement[0].GetProperty("value").GetDouble(), 2);

            var singleResp = await http.GetAsync($"http://127.0.0.1:{port}/api/tags/Temp1");
            Assert.Equal(HttpStatusCode.OK, singleResp.StatusCode);

            var missingResp = await http.GetAsync($"http://127.0.0.1:{port}/api/tags/NoSuchTag");
            Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);
        }
        finally
        {
            await forwarder.StopAsync();
            logger.Dispose();
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }

    [Fact]
    public async Task ModbusTcpForwarder_StartsAndStopsCleanly()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_logs_{Guid.NewGuid():N}");
        using var logger = new AppLogger(logDir);
        var hub = new TagHub();
        var tags = new List<TagConfig>
        {
            new() { TagName = "Press1", PlcName = "PLC_1", DbNumber = 1, ByteOffset = 0, DataType = TagDataType.Real, ModbusAddress = 40001 }
        };
        hub.UpdateTag("Press1", "PLC_1", "DB1.DBD0", TagDataType.Real, 1.25f, TagQuality.Good);

        int port = GetFreeTcpPort();
        var cfg = new ModbusTcpConfig { IsEnabled = true, Port = port, ByteOrder = ModbusByteOrder.ABCD };
        var forwarder = new ModbusTcpForwarder(hub, () => cfg, () => tags, logger);

        await forwarder.StartAsync();
        try
        {
            Assert.True(forwarder.Status == ForwarderStatus.Running, $"Expected Running, got {forwarder.Status}: {forwarder.StatusMessage}");
            await Task.Delay(250);
        }
        finally
        {
            await forwarder.StopAsync();
            Assert.Equal(ForwarderStatus.Stopped, forwarder.Status);
            logger.Dispose();
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }

    [Fact]
    public async Task OpcUaForwarder_ServesTagsReadableByOpcUaClient()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_logs_{Guid.NewGuid():N}");
        using var logger = new AppLogger(logDir);
        var hub = new TagHub();
        hub.UpdateTag("Tank_Temp", "PLC_1", "DB1.DBD0", TagDataType.Real, 68.5f, TagQuality.Good);

        int port = GetFreeTcpPort();
        var cfg = new OpcUaConfig { IsEnabled = true, Port = port, EndpointPath = "S7Relay", AllowAnonymous = true, RefreshIntervalMs = 100 };
        var forwarder = new OpcUaForwarder(hub, () => cfg, logger);

        await forwarder.StartAsync();
        try
        {
            Assert.True(forwarder.Status == ForwarderStatus.Running, $"Expected Running, got {forwarder.Status}: {forwarder.StatusMessage}");
            await Task.Delay(250);

            var endpointUrl = $"opc.tcp://localhost:{port}/S7Relay";
            var clientConfig = new ApplicationConfiguration
            {
                ApplicationName = "S7RelayTestClient",
                ApplicationType = ApplicationType.Client,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier(),
                    AutoAcceptUntrustedCertificates = true
                },
                TransportQuotas = new TransportQuotas { OperationTimeout = 10000 },
                ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = 30000 }
            };
            await clientConfig.Validate(ApplicationType.Client);
            clientConfig.CertificateValidator.CertificateValidation += (_, e) => e.Accept = true;

            var endpointDesc = CoreClientUtils.SelectEndpoint(clientConfig, endpointUrl, useSecurity: false);
            var configuredEndpoint = new ConfiguredEndpoint(null, endpointDesc, EndpointConfiguration.Create(clientConfig));

            using var session = await Session.Create(
                clientConfig,
                configuredEndpoint,
                false,
                "S7RelayTestSession",
                30000,
                new UserIdentity(new AnonymousIdentityToken()),
                null);

            var readVal = await session.ReadValueAsync(new NodeId("Tank_Temp", 2));
            Assert.Equal(StatusCodes.Good, readVal.StatusCode);
            Assert.Equal(68.5f, Convert.ToSingle(readVal.Value), 2);
        }
        finally
        {
            await forwarder.StopAsync();
            Assert.Equal(ForwarderStatus.Stopped, forwarder.Status);
            logger.Dispose();
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }

    [Fact]
    public async Task HttpApiForwarder_SanitizesNonFiniteFloatsWithout500()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_logs_{Guid.NewGuid():N}");
        using var logger = new AppLogger(logDir);
        var hub = new TagHub();
        hub.UpdateTag("BadNaN", "PLC_1", "DB1.DBD0", TagDataType.Real, float.NaN, TagQuality.Good);
        hub.UpdateTag("BadInf", "PLC_1", "DB1.DBD4", TagDataType.Real, double.PositiveInfinity, TagQuality.Good);
        hub.UpdateTag("GoodVal", "PLC_1", "DB1.DBD8", TagDataType.Real, 12.5f, TagQuality.Good);

        int port = GetFreeTcpPort();
        var cfg = new HttpApiConfig { IsEnabled = true, ListenAddress = "127.0.0.1", Port = port };
        var forwarder = new HttpApiForwarder(hub, () => cfg, logger);

        await forwarder.StartAsync();
        try
        {
            Assert.Equal(ForwarderStatus.Running, forwarder.Status);
            using var http = new HttpClient();
            var resp = await http.GetAsync($"http://127.0.0.1:{port}/api/tags");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var map = doc.RootElement.EnumerateArray().ToDictionary(e => e.GetProperty("tagName").GetString()!);
            Assert.Equal(JsonValueKind.Null, map["BadNaN"].GetProperty("value").ValueKind);
            Assert.Equal(JsonValueKind.Null, map["BadInf"].GetProperty("value").ValueKind);
            Assert.Equal(12.5, map["GoodVal"].GetProperty("value").GetDouble(), 2);
        }
        finally
        {
            await forwarder.StopAsync();
            logger.Dispose();
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }

    [Fact]
    public void ModbusTcpForwarder_PackToRegisters_HandlesNonFiniteAndMalformedValuesSafely()
    {
        Assert.Equal(new ushort[] { 0 }, ModbusTcpForwarder.PackToRegisters(double.NaN, TagDataType.Int, ModbusByteOrder.ABCD));
        Assert.Equal(new ushort[] { 0 }, ModbusTcpForwarder.PackToRegisters(double.PositiveInfinity, TagDataType.Word, ModbusByteOrder.ABCD));
        Assert.Equal(new ushort[] { 0, 0 }, ModbusTcpForwarder.PackToRegisters(double.NaN, TagDataType.DInt, ModbusByteOrder.ABCD));
        Assert.Equal(new ushort[] { 0, 0 }, ModbusTcpForwarder.PackToRegisters(double.NegativeInfinity, TagDataType.DWord, ModbusByteOrder.ABCD));
        Assert.Equal(new ushort[] { 0 }, ModbusTcpForwarder.PackToRegisters("not-a-number", TagDataType.Byte, ModbusByteOrder.ABCD));
        Assert.Equal(2, ModbusTcpForwarder.PackToRegisters(float.NaN, TagDataType.Real, ModbusByteOrder.ABCD).Length);
    }

    [Fact]
    public async Task OpcUaForwarder_UpdatesScaledDataTypeAndRemovesDeletedTags()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_logs_{Guid.NewGuid():N}");
        using var logger = new AppLogger(logDir);
        var hub = new TagHub();
        hub.SyncTags([new TagConfig { TagName = "Scaled_Int", PlcName = "PLC_1", DbNumber = 1, ByteOffset = 0, DataType = TagDataType.Int, Scale = 0.1 }]);

        int port = GetFreeTcpPort();
        var cfg = new OpcUaConfig { IsEnabled = true, Port = port, EndpointPath = "S7Relay", AllowAnonymous = true, RefreshIntervalMs = 100 };
        var forwarder = new OpcUaForwarder(hub, () => cfg, logger);

        await forwarder.StartAsync();
        try
        {
            Assert.Equal(ForwarderStatus.Running, forwarder.Status);
            // Simulate first poll writing a scaled double value after node was initially created with Value == null
            hub.UpdateTag("Scaled_Int", "PLC_1", "DB1.DBW0", TagDataType.Int, 12.5d, TagQuality.Good);
            await Task.Delay(300);

            var endpointUrl = $"opc.tcp://localhost:{port}/S7Relay";
            var clientConfig = new ApplicationConfiguration
            {
                ApplicationName = "S7RelayTestClient2",
                ApplicationType = ApplicationType.Client,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier(),
                    AutoAcceptUntrustedCertificates = true
                },
                TransportQuotas = new TransportQuotas { OperationTimeout = 10000 },
                ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = 30000 }
            };
            await clientConfig.Validate(ApplicationType.Client);
            clientConfig.CertificateValidator.CertificateValidation += (_, e) => e.Accept = true;

            var endpointDesc = CoreClientUtils.SelectEndpoint(clientConfig, endpointUrl, useSecurity: false);
            var configuredEndpoint = new ConfiguredEndpoint(null, endpointDesc, EndpointConfiguration.Create(clientConfig));

            using var session = await Session.Create(
                clientConfig,
                configuredEndpoint,
                false,
                "S7RelayTestSession2",
                30000,
                new UserIdentity(new AnonymousIdentityToken()),
                null);

            var nodeId = new NodeId("Scaled_Int", 2);
            var readVal = await session.ReadValueAsync(nodeId);
            Assert.Equal(StatusCodes.Good, readVal.StatusCode);
            Assert.IsType<double>(readVal.Value);
            Assert.Equal(12.5, (double)readVal.Value, 3);

            // Delete tag from TagHub and verify OPC UA removes the stale node
            hub.SyncTags(Array.Empty<TagConfig>());
            await Task.Delay(300);

            var ex = await Assert.ThrowsAsync<ServiceResultException>(() => session.ReadValueAsync(nodeId));
            Assert.Equal(StatusCodes.BadNodeIdUnknown, ex.StatusCode);
        }
        finally
        {
            await forwarder.StopAsync();
            logger.Dispose();
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }

    [Fact]
    public async Task OpcUaForwarder_NonAnonymousConfig_StartsCleanly()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_logs_{Guid.NewGuid():N}");
        using var logger = new AppLogger(logDir);
        var hub = new TagHub();

        int port = GetFreeTcpPort();
        var cfg = new OpcUaConfig { IsEnabled = true, Port = port, EndpointPath = "S7Relay", AllowAnonymous = false, RefreshIntervalMs = 200 };
        var forwarder = new OpcUaForwarder(hub, () => cfg, logger);

        await forwarder.StartAsync();
        try
        {
            Assert.True(forwarder.Status == ForwarderStatus.Running, $"Expected Running, got {forwarder.Status}: {forwarder.StatusMessage}");
        }
        finally
        {
            await forwarder.StopAsync();
            logger.Dispose();
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }

    [Fact]
    public async Task HttpApiForwarder_SupportsSlashTagNamesAndBlankListenAddress()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_logs_{Guid.NewGuid():N}");
        using var logger = new AppLogger(logDir);
        var hub = new TagHub();
        hub.UpdateTag("Line1/Pump/Speed", "PLC_1", "DB1.DBW0", TagDataType.Int, (short)1450, TagQuality.Good);

        int port = GetFreeTcpPort();
        var cfg = new HttpApiConfig { IsEnabled = true, ListenAddress = "   ", Port = port };
        var forwarder = new HttpApiForwarder(hub, () => cfg, logger);

        await forwarder.StartAsync();
        try
        {
            Assert.Equal(ForwarderStatus.Running, forwarder.Status);
            using var http = new HttpClient();
            var resp = await http.GetAsync($"http://127.0.0.1:{port}/api/tags/Line1/Pump/Speed");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            Assert.Equal("Line1/Pump/Speed", doc.RootElement.GetProperty("tagName").GetString());
            Assert.Equal(1450, doc.RootElement.GetProperty("value").GetInt32());
        }
        finally
        {
            await forwarder.StopAsync();
            logger.Dispose();
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }

    [Fact]
    public async Task OpcUaForwarder_AllowsTagsNamedLikeInternalFoldersWithoutCollision()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_logs_{Guid.NewGuid():N}");
        using var logger = new AppLogger(logDir);
        var hub = new TagHub();
        hub.UpdateTag("S7Relay", "PLC_1", "DB1.DBW0", TagDataType.Int, (short)77, TagQuality.Good);
        hub.UpdateTag("PLC.PLC_1", "PLC_1", "DB1.DBW2", TagDataType.Int, (short)88, TagQuality.Good);

        int port = GetFreeTcpPort();
        var cfg = new OpcUaConfig { IsEnabled = true, Port = port, EndpointPath = "S7Relay", AllowAnonymous = true, RefreshIntervalMs = 100 };
        var forwarder = new OpcUaForwarder(hub, () => cfg, logger);

        await forwarder.StartAsync();
        try
        {
            Assert.Equal(ForwarderStatus.Running, forwarder.Status);
            await Task.Delay(250);

            var endpointUrl = $"opc.tcp://localhost:{port}/S7Relay";
            var clientConfig = new ApplicationConfiguration
            {
                ApplicationName = "S7RelayTestClient3",
                ApplicationType = ApplicationType.Client,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier(),
                    AutoAcceptUntrustedCertificates = true
                },
                TransportQuotas = new TransportQuotas { OperationTimeout = 10000 },
                ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = 30000 }
            };
            await clientConfig.Validate(ApplicationType.Client);
            clientConfig.CertificateValidator.CertificateValidation += (_, e) => e.Accept = true;

            var endpointDesc = CoreClientUtils.SelectEndpoint(clientConfig, endpointUrl, useSecurity: false);
            var configuredEndpoint = new ConfiguredEndpoint(null, endpointDesc, EndpointConfiguration.Create(clientConfig));

            using var session = await Session.Create(
                clientConfig,
                configuredEndpoint,
                false,
                "S7RelayTestSession3",
                30000,
                new UserIdentity(new AnonymousIdentityToken()),
                null);

            var v1 = await session.ReadValueAsync(new NodeId("S7Relay", 2));
            var v2 = await session.ReadValueAsync(new NodeId("PLC.PLC_1", 2));
            Assert.Equal(StatusCodes.Good, v1.StatusCode);
            Assert.Equal(StatusCodes.Good, v2.StatusCode);
            Assert.Equal((short)77, Convert.ToInt16(v1.Value));
            Assert.Equal((short)88, Convert.ToInt16(v2.Value));
        }
        finally
        {
            await forwarder.StopAsync();
            logger.Dispose();
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }

    [Fact]
    public async Task ModbusTcpForwarder_ClearsStaleRegisterWhenTagIsUnmapped()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_logs_{Guid.NewGuid():N}");
        using var logger = new AppLogger(logDir);
        var hub = new TagHub();
        IReadOnlyList<TagConfig> currentTags =
        [
            new TagConfig { TagName = "Speed1", PlcName = "PLC_1", DbNumber = 1, ByteOffset = 0, DataType = TagDataType.Int, ModbusAddress = 40001 }
        ];
        hub.UpdateTag("Speed1", "PLC_1", "DB1.DBW0", TagDataType.Int, (short)1234, TagQuality.Good);

        int port = GetFreeTcpPort();
        var cfg = new ModbusTcpConfig { IsEnabled = true, Port = port, ByteOrder = ModbusByteOrder.ABCD, RefreshIntervalMs = 80 };
        var forwarder = new ModbusTcpForwarder(hub, () => cfg, () => currentTags, logger);

        await forwarder.StartAsync();
        try
        {
            Assert.Equal(ForwarderStatus.Running, forwarder.Status);
            await Task.Delay(200);

            // Probe raw Modbus TCP wire bytes using standard UnitId=1 (FC03: Read 1 holding register at address 0)
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            var stream = tcp.GetStream();
            byte[] fc03ReqUnit1 = [0x00, 0x01, 0x00, 0x00, 0x00, 0x06, 0x01, 0x03, 0x00, 0x00, 0x00, 0x01];
            await stream.WriteAsync(fc03ReqUnit1);
            byte[] resp = new byte[11];
            await stream.ReadExactlyAsync(resp);
            Assert.True(resp[9] == 0x04 && resp[10] == 0xD2, $"Expected wire bytes 04 D2 for 1234, got {resp[9]:X2} {resp[10]:X2}");

            // Also verify FluentModbus BigEndian client reads exact value 1234 on UnitId=1
            using var client = new FluentModbus.ModbusTcpClient();
            client.Connect(new IPEndPoint(IPAddress.Loopback, port), FluentModbus.ModbusEndianness.BigEndian);
            Assert.Equal((short)1234, client.ReadHoldingRegisters<short>(1, 0, 1)[0]);

            // Remove tag from mapped list and verify holding register 40001 is cleared to 0
            currentTags = Array.Empty<TagConfig>();
            await Task.Delay(250);

            await stream.WriteAsync(fc03ReqUnit1);
            await stream.ReadExactlyAsync(resp);
            Assert.True(resp[9] == 0x00 && resp[10] == 0x00, $"Expected cleared wire bytes 00 00, got {resp[9]:X2} {resp[10]:X2}");
            Assert.Equal((short)0, client.ReadHoldingRegisters<short>(1, 0, 1)[0]);
            client.Disconnect();
        }
        finally
        {
            await forwarder.StopAsync();
            logger.Dispose();
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }

    [Fact]
    public async Task ModbusTcpForwarder_UnitIdZero_RespondsInBigEndianWireOrder()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_logs_{Guid.NewGuid():N}");
        using var logger = new AppLogger(logDir);
        var hub = new TagHub();
        var tags = new List<TagConfig>
        {
            new() { TagName = "Val0", PlcName = "PLC_1", DbNumber = 1, ByteOffset = 0, DataType = TagDataType.Int, ModbusAddress = 40001 }
        };
        hub.UpdateTag("Val0", "PLC_1", "DB1.DBW0", TagDataType.Int, (short)1234, TagQuality.Good);

        int port = GetFreeTcpPort();
        var cfg = new ModbusTcpConfig { IsEnabled = true, Port = port, UnitId = 0, ByteOrder = ModbusByteOrder.ABCD, RefreshIntervalMs = 80 };
        var forwarder = new ModbusTcpForwarder(hub, () => cfg, () => tags, logger);

        await forwarder.StartAsync();
        try
        {
            Assert.Equal(ForwarderStatus.Running, forwarder.Status);
            await Task.Delay(200);

            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            var stream = tcp.GetStream();
            byte[] fc03Unit0 = [0x00, 0x01, 0x00, 0x00, 0x00, 0x06, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01];
            await stream.WriteAsync(fc03Unit0);
            byte[] resp = new byte[11];
            await stream.ReadExactlyAsync(resp);
            Assert.True(resp[9] == 0x04 && resp[10] == 0xD2, $"Expected wire bytes 04 D2 for UnitId=0, got {resp[9]:X2} {resp[10]:X2}");
        }
        finally
        {
            await forwarder.StopAsync();
            logger.Dispose();
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }
}
