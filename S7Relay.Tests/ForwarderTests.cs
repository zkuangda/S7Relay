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
}
