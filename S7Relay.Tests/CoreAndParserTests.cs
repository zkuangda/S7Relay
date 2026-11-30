using System.Buffers.Binary;
using System.IO;
using S7Relay.Acquisition;
using S7Relay.Acquisition.Parsers;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Core.Services;
using Xunit;

namespace S7Relay.Tests;

public class CoreAndParserTests
{
    [Fact]
    public void DbSourceParser_AlignsSiemensTypesAccurately()
    {
        const string dbSource = """
            DATA_BLOCK DB10
            { S7_Optimized_Access := 'FALSE' }
            VERSION : 0.1
            NON_RETAIN
               STRUCT
                  Run : Bool; // 电机运行
                  Fault : Bool; // 故障标志
                  Mode : Byte := 1; // 运行模式
                  Speed : Int := 1500; // 转速
                  Temp : Real := 25.5; // 温度
                  Motor : STRUCT
                     Start : Bool;
                     Current : Real;
                  END_STRUCT;
                  FlagAfterStruct : Bool;
                  Sensors : ARRAY[1..2] OF Word;
               END_STRUCT;
            BEGIN
               Speed := 1500;
            END_DATA_BLOCK
            """;

        var result = DbSourceParser.ParseContent(dbSource, "PLC_1", defaultDbNumber: 1);

        Assert.Equal(10, result.DetectedDbNumber);
        Assert.Empty(result.Warnings);

        var byName = result.Tags.ToDictionary(t => t.TagName);

        // Run: DB10.DBX0.0, Fault: DB10.DBX0.1
        Assert.Equal("DB10.DBX0.0", byName["Run"].S7Address);
        Assert.Equal("电机运行", byName["Run"].Description);
        Assert.Equal("DB10.DBX0.1", byName["Fault"].S7Address);

        // Mode (Byte): bitOffset > 0 -> advances to byte 1 -> DB10.DBB1
        Assert.Equal("DB10.DBB1", byName["Mode"].S7Address);

        // Speed (Int): byte 2 (even) -> DB10.DBW2, ends at byte 4
        Assert.Equal("DB10.DBW2", byName["Speed"].S7Address);

        // Temp (Real): byte 4 (even) -> DB10.DBD4, ends at byte 8
        Assert.Equal("DB10.DBD4", byName["Temp"].S7Address);

        // Motor STRUCT starts at byte 8 (even):
        // Motor.Start: DB10.DBX8.0
        // Motor.Current (Real): aligns to byte 10 -> DB10.DBD10, ends at 14
        Assert.Equal("DB10.DBX8.0", byName["Motor.Start"].S7Address);
        Assert.Equal("DB10.DBD10", byName["Motor.Current"].S7Address);

        // FlagAfterStruct: byte 14.0 -> DB10.DBX14.0
        Assert.Equal("DB10.DBX14.0", byName["FlagAfterStruct"].S7Address);

        // Sensors ARRAY[1..2] OF Word: aligns to even byte 16 -> DB10.DBW16, DB10.DBW18
        Assert.Equal("DB10.DBW16", byName["Sensors_1"].S7Address);
        Assert.Equal("DB10.DBW18", byName["Sensors_2"].S7Address);
    }

    [Fact]
    public void ExcelTagParser_ExportAndImportRoundTrip()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"s7relay_test_{Guid.NewGuid():N}.xlsx");
        try
        {
            var original = new List<TagConfig>
            {
                new() { TagName = "Pump_Run", PlcName = "PLC_A", DbNumber = 1, ByteOffset = 0, BitOffset = 3, DataType = TagDataType.Bool, Scale = 1, ModbusAddress = 40001, Description = "水泵运行" },
                new() { TagName = "Line_Temp", PlcName = "PLC_A", DbNumber = 2, ByteOffset = 4, BitOffset = 0, DataType = TagDataType.Real, Scale = 0.1, ModbusAddress = 40002, Description = "产线温度" }
            };

            ExcelTagParser.ExportTemplate(tempFile, original);
            var imported = ExcelTagParser.Import(tempFile);

            Assert.Empty(imported.Warnings);
            Assert.Equal(2, imported.Tags.Count);
            Assert.Equal("DB1.DBX0.3", imported.Tags[0].S7Address);
            Assert.Equal(40001, imported.Tags[0].ModbusAddress);
            Assert.Equal("DB2.DBD4", imported.Tags[1].S7Address);
            Assert.Equal(0.1, imported.Tags[1].Scale, 4);
            Assert.Equal("产线温度", imported.Tags[1].Description);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void S7Poller_BuildReadChunks_MergesNearbyAndSplitsFarTags()
    {
        var tags = new List<TagConfig>
        {
            new() { TagName = "T1", PlcName = "PLC_1", DbNumber = 1, ByteOffset = 0, DataType = TagDataType.Real },
            new() { TagName = "T2", PlcName = "PLC_1", DbNumber = 1, ByteOffset = 8, DataType = TagDataType.Int },
            new() { TagName = "T3", PlcName = "PLC_1", DbNumber = 1, ByteOffset = 100, DataType = TagDataType.DInt },
            new() { TagName = "T4", PlcName = "PLC_1", DbNumber = 2, ByteOffset = 0, DataType = TagDataType.Word }
        };

        var chunks = S7Poller.BuildReadChunks(tags);

        Assert.Equal(3, chunks.Count);
        Assert.Equal(1, chunks[0].DbNumber);
        Assert.Equal(0, chunks[0].StartByte);
        Assert.Equal(10, chunks[0].ByteLength); // 0..10 covers T1 (0..4) and T2 (8..10)
        Assert.Equal(2, chunks[0].Tags.Count);

        Assert.Equal(1, chunks[1].DbNumber);
        Assert.Equal(100, chunks[1].StartByte);
        Assert.Equal(4, chunks[1].ByteLength);

        Assert.Equal(2, chunks[2].DbNumber);
        Assert.Equal(0, chunks[2].StartByte);
        Assert.Equal(2, chunks[2].ByteLength);
    }

    [Fact]
    public void S7Poller_DecodeValue_HandlesAllTypes()
    {
        Assert.Equal(true, S7Poller.DecodeValue(new byte[] { 0b0000_0100 }, TagDataType.Bool, 2));
        Assert.Equal(false, S7Poller.DecodeValue(new byte[] { 0b0000_0100 }, TagDataType.Bool, 1));

        byte[] floatBytes = new byte[4];
        BinaryPrimitives.WriteSingleBigEndian(floatBytes, 36.75f);
        var decodedFloat = Assert.IsType<float>(S7Poller.DecodeValue(floatBytes, TagDataType.Real, 0));
        Assert.Equal(36.75f, decodedFloat, 3);

        byte[] intBytes = new byte[2];
        BinaryPrimitives.WriteInt16BigEndian(intBytes, -1234);
        Assert.Equal((short)-1234, S7Poller.DecodeValue(intBytes, TagDataType.Int, 0));
    }

    [Fact]
    public void S7Poller_ReconnectBackoff_TransitionsToTwoMinutesAfterTenFailures()
    {
        Assert.Equal(2, S7Poller.GetNextRetryDelaySeconds(1));
        Assert.Equal(5, S7Poller.GetNextRetryDelaySeconds(2));
        Assert.Equal(10, S7Poller.GetNextRetryDelaySeconds(3));
        Assert.Equal(10, S7Poller.GetNextRetryDelaySeconds(9));
        Assert.Equal(120, S7Poller.GetNextRetryDelaySeconds(10));
        Assert.Equal(120, S7Poller.GetNextRetryDelaySeconds(25));
    }

    [Fact]
    public void ConfigManager_SaveAndLoad_PreservesSettings()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"s7relay_cfg_{Guid.NewGuid():N}.json");
        try
        {
            var mgr = new ConfigManager(tempPath);
            var cfg = ConfigManager.CreateDefaultConfig();
            cfg.HttpApi.Port = 9090;
            cfg.ModbusTcp.ByteOrder = ModbusByteOrder.CDAB;
            cfg.Tags.Add(new TagConfig { TagName = "Speed", PlcName = "PLC_1", DbNumber = 1, ByteOffset = 4, DataType = TagDataType.Real });

            mgr.Save(cfg);
            var loaded = mgr.Load();

            Assert.Equal(9090, loaded.HttpApi.Port);
            Assert.Equal(ModbusByteOrder.CDAB, loaded.ModbusTcp.ByteOrder);
            Assert.Single(loaded.Tags);
            Assert.Equal("DB1.DBD4", loaded.Tags[0].S7Address);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void SecretProtector_EncryptsAndDecryptsMySqlPasswordOnDisk()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"s7relay_sec_{Guid.NewGuid():N}.json");
        try
        {
            var mgr = new ConfigManager(tempPath);
            var cfg = ConfigManager.CreateDefaultConfig();
            cfg.MySql.Password = "SuperSecret#123";
            mgr.Save(cfg);

            // In-memory password stays plain, on-disk JSON is DPAPI encrypted
            Assert.Equal("SuperSecret#123", cfg.MySql.Password);
            var rawJson = File.ReadAllText(tempPath);
            Assert.DoesNotContain("SuperSecret#123", rawJson);
            Assert.Contains("dpapi:", rawJson);

            var loaded = mgr.Load();
            Assert.Equal("SuperSecret#123", loaded.MySql.Password);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void ModbusAddressHelper_DetectsOverlapAndAutoAssignsCleanly()
    {
        var tags = new List<TagConfig>
        {
            new() { TagName = "Temp", DataType = TagDataType.Real, ModbusAddress = 40001 }, // occupies 40001..40002
            new() { TagName = "Speed", DataType = TagDataType.Int, ModbusAddress = 40002 }, // overlaps 40002!
            new() { TagName = "Barcode", DataType = TagDataType.String, StringLength = 20 }
        };

        var conflicts = ModbusAddressHelper.DetectConflicts(tags);
        Assert.Single(conflicts);
        Assert.Contains("40002", conflicts[0]);

        int assigned = ModbusAddressHelper.AutoAssign(tags, 40001);
        Assert.Equal(2, assigned);
        Assert.Equal(40001, tags[0].ModbusAddress);
        Assert.Equal(40003, tags[1].ModbusAddress);
        Assert.Null(tags[2].ModbusAddress);
        Assert.Empty(ModbusAddressHelper.DetectConflicts(tags));
    }

    [Fact]
    public void S7Poller_DecodesS7StringAndSupportsMIQAddresses()
    {
        byte[] s7Str = [16, 5, (byte)'H', (byte)'e', (byte)'l', (byte)'l', (byte)'o', 0, 0];
        Assert.Equal("Hello", S7Poller.DecodeValue(s7Str, TagDataType.String, 0));

        var mTag = new TagConfig { TagName = "Flag", Area = PlcMemoryArea.M, ByteOffset = 10, BitOffset = 2, DataType = TagDataType.Bool };
        var iTag = new TagConfig { TagName = "InW", Area = PlcMemoryArea.I, ByteOffset = 4, DataType = TagDataType.Word };
        Assert.Equal("M10.2", mTag.S7Address);
        Assert.Equal("IW4", iTag.S7Address);

        var chunks = S7Poller.BuildReadChunks([mTag, iTag]);
        Assert.Equal(2, chunks.Count);
        Assert.Contains(chunks, c => c.Area == PlcMemoryArea.M && c.StartByte == 10);
        Assert.Contains(chunks, c => c.Area == PlcMemoryArea.I && c.StartByte == 4);
    }

    [Fact]
    public async Task S7Poller_SimulatorMode_ProducesLiveGoodData()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_sim_{Guid.NewGuid():N}");
        using var logger = new AppLogger(logDir);
        var hub = new TagHub();
        var plc = new PlcConfig { Name = "SimPLC", Model = PlcModel.Simulator, PollIntervalMs = 100 };
        var tags = new List<TagConfig>
        {
            new() { TagName = "SimTemp", PlcName = "SimPLC", DataType = TagDataType.Real },
            new() { TagName = "SimSN", PlcName = "SimPLC", DataType = TagDataType.String }
        };
        hub.SyncTags(tags);

        using var poller = new S7Poller(plc, tags, hub, logger);
        poller.Start();
        try
        {
            await Task.Delay(250);
            Assert.Equal(PlcConnectionState.Connected, poller.State);
            Assert.True(hub.TryGet("SimTemp", out var tempData));
            Assert.Equal(TagQuality.Good, tempData!.Quality);
            Assert.IsType<float>(tempData.Value);
            Assert.True(hub.TryGet("SimSN", out var snData));
            Assert.StartsWith("SN-", snData!.Value as string);
        }
        finally
        {
            await poller.StopAsync();
            logger.Dispose();
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }
}
