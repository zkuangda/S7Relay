using System.Buffers.Binary;
using System.IO;
using S7CommPlusDriver;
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

    [Fact]
    public void PlcProtocol_NormalizesByHardwareModel()
    {
        Assert.False(PlcModel.S7200Smart.SupportsS7CommPlus());
        Assert.False(PlcModel.S7300.SupportsS7CommPlus());
        Assert.False(PlcModel.S7400.SupportsS7CommPlus());
        Assert.True(PlcModel.S71200.SupportsS7CommPlus());
        Assert.True(PlcModel.S71500.SupportsS7CommPlus());

        Assert.Equal(PlcProtocolMode.S7Classic, PlcModel.S7200Smart.NormalizeProtocol(PlcProtocolMode.Auto));
        Assert.Equal(PlcProtocolMode.S7Classic, PlcModel.S7300.NormalizeProtocol(PlcProtocolMode.S7CommPlus));
        Assert.Equal(PlcProtocolMode.Auto, PlcModel.S71200.NormalizeProtocol(PlcProtocolMode.Auto));
        Assert.Equal(PlcProtocolMode.S7CommPlus, PlcModel.S71500.NormalizeProtocol(PlcProtocolMode.S7CommPlus));
        Assert.Equal(PlcProtocolMode.S7Classic, PlcModel.S71500.NormalizeProtocol(PlcProtocolMode.S7Classic));
    }

    [Fact]
    public void ConfigManager_EncryptsPlcPasswordAndPreservesDualProtocolSettings()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"s7relay_dual_{Guid.NewGuid():N}.json");
        try
        {
            var mgr = new ConfigManager(tempPath);
            var cfg = ConfigManager.CreateDefaultConfig();
            cfg.Plcs[0].Model = PlcModel.S71500;
            cfg.Plcs[0].Protocol = PlcProtocolMode.S7CommPlus;
            cfg.Plcs[0].SecurityPolicy = S7PlusSecurityPolicy.Tls;
            cfg.Plcs[0].PlcUsername = "hmi_reader";
            cfg.Plcs[0].PlcPassword = "PlcAccess#2026";
            cfg.Tags.Add(new TagConfig
            {
                TagName = "Opt_Speed",
                PlcName = "PLC_1",
                AddressingMode = TagAddressingMode.Symbolic,
                SymbolPath = "DataBlock_1.Motor.Speed",
                DataType = TagDataType.Real
            });

            mgr.Save(cfg);

            Assert.Equal("PlcAccess#2026", cfg.Plcs[0].PlcPassword);
            var rawJson = File.ReadAllText(tempPath);
            Assert.DoesNotContain("PlcAccess#2026", rawJson);
            Assert.Contains("dpapi:", rawJson);

            var loaded = mgr.Load();
            Assert.Equal(PlcProtocolMode.S7CommPlus, loaded.Plcs[0].Protocol);
            Assert.Equal(S7PlusSecurityPolicy.Tls, loaded.Plcs[0].SecurityPolicy);
            Assert.Equal("hmi_reader", loaded.Plcs[0].PlcUsername);
            Assert.Equal("PlcAccess#2026", loaded.Plcs[0].PlcPassword);
            Assert.Single(loaded.Tags);
            Assert.True(loaded.Tags[0].IsSymbolic);
            Assert.Equal("DataBlock_1.Motor.Speed", loaded.Tags[0].S7Address);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void ExcelTagParser_ExportAndImport_SupportsBothClassicAndSymbolicTags()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"s7relay_dual_xl_{Guid.NewGuid():N}.xlsx");
        try
        {
            var original = new List<TagConfig>
            {
                new() { TagName = "Classic_Temp", PlcName = "PLC_1", AddressingMode = TagAddressingMode.ClassicOffset, Area = PlcMemoryArea.DB, DbNumber = 1, ByteOffset = 4, DataType = TagDataType.Real, ModbusAddress = 40001 },
                new() { TagName = "Sym_Speed", PlcName = "PLC_1", AddressingMode = TagAddressingMode.Symbolic, SymbolPath = "MotorDB.Drive.Speed", DataType = TagDataType.Int, Scale = 0.5, ModbusAddress = 40003, Description = "优化块符号点位" }
            };

            ExcelTagParser.ExportTemplate(tempFile, original);
            var imported = ExcelTagParser.Import(tempFile);

            Assert.Empty(imported.Warnings);
            Assert.Equal(2, imported.Tags.Count);
            Assert.False(imported.Tags[0].IsSymbolic);
            Assert.Equal("DB1.DBD4", imported.Tags[0].S7Address);
            Assert.True(imported.Tags[1].IsSymbolic);
            Assert.Equal("MotorDB.Drive.Speed", imported.Tags[1].S7Address);
            Assert.Equal(0.5, imported.Tags[1].Scale, 4);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void S7CommPlusTransport_ClassicOffsetIndex_DistinguishesNonOptimizedAndOptimizedDbs()
    {
        var catalog = new List<VarInfo>
        {
            // Non-optimized DB1 (distinct NonOptAddress values)
            new() { Name = "DB1.Flag", AccessSequence = "8A0E0001.1", Softdatatype = Softdatatype.S7COMMP_SOFTDATATYPE_BOOL, NonOptAddress = 0, NonOptBitoffset = 2, OptAddress = 0 },
            new() { Name = "DB1.Temp", AccessSequence = "8A0E0001.2", Softdatatype = Softdatatype.S7COMMP_SOFTDATATYPE_REAL, NonOptAddress = 4, NonOptBitoffset = 0, OptAddress = 4 },
            // Optimized DB2 (all NonOptAddress == 0 while OptAddress varies)
            new() { Name = "OptDB.A", AccessSequence = "8A0E0002.1", Softdatatype = Softdatatype.S7COMMP_SOFTDATATYPE_INT, NonOptAddress = 0, NonOptBitoffset = 0, OptAddress = 0 },
            new() { Name = "OptDB.B", AccessSequence = "8A0E0002.2", Softdatatype = Softdatatype.S7COMMP_SOFTDATATYPE_REAL, NonOptAddress = 0, NonOptBitoffset = 0, OptAddress = 4 },
            // M area tag
            new() { Name = "Tag_MW20", AccessSequence = "52.1", Softdatatype = Softdatatype.S7COMMP_SOFTDATATYPE_WORD, NonOptAddress = 20, NonOptBitoffset = 0 }
        };

        S7CommPlusTransport.BuildClassicOffsetIndex(catalog, out var index, out var optimizedDbs);

        Assert.True(index.TryGetValue((PlcMemoryArea.DB, 1, 0, 2), out var db1Bool));
        Assert.Equal("DB1.Flag", db1Bool!.Name);
        Assert.True(index.TryGetValue((PlcMemoryArea.DB, 1, 4, 0), out var db1Real));
        Assert.Equal("DB1.Temp", db1Real!.Name);
        Assert.True(index.TryGetValue((PlcMemoryArea.M, 0, 20, 0), out var mw20));
        Assert.Equal("Tag_MW20", mw20!.Name);

        Assert.Contains(2, optimizedDbs);
        Assert.DoesNotContain(1, optimizedDbs);
    }

    [Fact]
    public async Task S7PlusBrowserService_AndSimulator_SupportSymbolicTagsEndToEnd()
    {
        var simPlc = new PlcConfig { Name = "Sim_Plus", Model = PlcModel.Simulator, PollIntervalMs = 80 };
        var snapshot = await S7PlusBrowserService.BrowseAsync(simPlc);

        Assert.NotEmpty(snapshot.Symbols);
        Assert.True(snapshot.CommentedCount > 0);
        var symTags = snapshot.Symbols.Take(2).Select(s => S7PlusBrowserService.ToTagConfig(s, simPlc.Name)).ToList();
        Assert.All(symTags, t => Assert.True(t.IsSymbolic));
        Assert.Equal(snapshot.Symbols[0].Comment, symTags[0].Description);

        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_simsym_{Guid.NewGuid():N}");
        using var logger = new AppLogger(logDir);
        var hub = new TagHub();
        hub.SyncTags(symTags);

        using var poller = new S7Poller(simPlc, symTags, hub, logger);
        poller.Start();
        try
        {
            await Task.Delay(250);
            Assert.Equal(PlcConnectionState.Connected, poller.State);
            Assert.True(hub.TryGet(symTags[0].TagName, out var runtime));
            Assert.Equal(TagQuality.Good, runtime!.Quality);
            Assert.Equal(symTags[0].SymbolPath, runtime.S7Address);
        }
        finally
        {
            await poller.StopAsync();
            logger.Dispose();
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }

    [Fact]
    public void S7Poller_AutoFallbackGuard_SkipsFallbackOnTimeoutOrPasswordError()
    {
        Assert.False(S7Poller.ShouldFallbackToClassic(new Exception("outer", new TimeoutException("connect timeout"))));
        Assert.False(S7Poller.ShouldFallbackToClassic(new Exception("outer", new OperationCanceledException())));
        Assert.False(S7Poller.ShouldFallbackToClassic(new InvalidOperationException("PLC password legitimation failed")));
        Assert.False(S7Poller.ShouldFallbackToClassic(new InvalidOperationException("Connection timed out")));
        Assert.True(S7Poller.ShouldFallbackToClassic(new InvalidOperationException("Remote TSAP SIMATIC-ROOT-HMI rejected")));
    }

    [Fact]
    public void S7CommPlusTransport_NormalizeValue_FormatsArraysAndPreservesVersion()
    {
        var arrText = S7CommPlusTransport.NormalizeValue(new float[] { 1.5f, 2.5f }, TagDataType.String);
        Assert.Equal("[1.5, 2.5]", arrText);

        var ver = typeof(S7Poller).Assembly.GetName().Version;
        Assert.NotNull(ver);
        Assert.Equal(2, ver!.Major);
        Assert.Equal(0, ver.Minor);
        Assert.Equal(0, ver.Build);
    }

    [Fact]
    public void S7PlusBrowserService_SelectsPreferredLanguageComment()
    {
        var multi = new Dictionary<int, string>
        {
            [1031] = "Motordrehzahl",
            [1033] = "Motor Speed",
            [2052] = "主电机转速\r\n(RPM)"
        };
        Assert.Equal("主电机转速 (RPM)", S7PlusBrowserService.SelectPreferredComment(multi));

        var enDe = new Dictionary<int, string>
        {
            [1031] = "Temperatur",
            [1033] = "Tank Temperature"
        };
        Assert.Equal("Tank Temperature", S7PlusBrowserService.SelectPreferredComment(enDe));

        var deOnly = new Dictionary<int, string> { [1031] = "Druck" };
        Assert.Equal("Druck", S7PlusBrowserService.SelectPreferredComment(deOnly));

        Assert.Equal("Station1.Data (DB12)", S7PlusBrowserService.ExtractBlockGroup("\"Station1.Data\".Motor.Speed", "8A0E000C.1"));
    }
}
