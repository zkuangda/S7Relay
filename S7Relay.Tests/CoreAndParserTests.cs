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
        Assert.Equal(1, ver.Minor);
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

    [Fact]
    public void DbSourceParser_VarBlockWithNestedStruct_ParsesFieldsAfterEndStructAndKnownUnsupportedSizes()
    {
        const string dbSource = """
            DATA_BLOCK "DB20"
            { S7_Optimized_Access := 'FALSE' }
            VERSION : 0.1
            VAR RETAIN
                Motor : STRUCT
                    Run : Bool;
                    Speed : Int;
                END_STRUCT;
                TankTemp : Real;
                CreatedAt : DTL;
                FinalWord : Word;
            END_VAR
            BEGIN
            END_DATA_BLOCK
            """;

        var result = DbSourceParser.ParseContent(dbSource, "PLC_1", defaultDbNumber: 1);

        Assert.Equal(20, result.DetectedDbNumber);
        var byName = result.Tags.ToDictionary(t => t.TagName);
        Assert.Equal("DB20.DBX0.0", byName["Motor.Run"].S7Address);
        Assert.Equal("DB20.DBW2", byName["Motor.Speed"].S7Address);
        // After Motor (ends at byte 4), TankTemp must still be parsed inside VAR block!
        Assert.True(byName.ContainsKey("TankTemp"));
        Assert.Equal("DB20.DBD4", byName["TankTemp"].S7Address);
        // DTL occupies 12 bytes (8..20), so FinalWord must start at byte 20
        Assert.True(byName.ContainsKey("FinalWord"));
        Assert.Equal("DB20.DBW20", byName["FinalWord"].S7Address);
        Assert.Single(result.Warnings);
    }

    [Fact]
    public void ExcelTagParser_ExportAndImport_PreservesCustomStringLength()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"s7relay_strlen_{Guid.NewGuid():N}.xlsx");
        try
        {
            var original = new List<TagConfig>
            {
                new() { TagName = "Classic_Str", PlcName = "PLC_1", Area = PlcMemoryArea.DB, DbNumber = 1, ByteOffset = 0, DataType = TagDataType.String, StringLength = 64 },
                new() { TagName = "Sym_Str", PlcName = "PLC_1", AddressingMode = TagAddressingMode.Symbolic, SymbolPath = "DB1.OrderCode", DataType = TagDataType.String, StringLength = 100 }
            };

            ExcelTagParser.ExportTemplate(tempFile, original);
            var imported = ExcelTagParser.Import(tempFile);

            Assert.Empty(imported.Warnings);
            Assert.Equal(2, imported.Tags.Count);
            Assert.Equal(64, imported.Tags[0].StringLength);
            Assert.Equal("DB1.STRING0[64]", imported.Tags[0].S7Address);
            Assert.Equal(100, imported.Tags[1].StringLength);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task ConfigManager_Save_NeverMutatesInMemorySecrets()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"s7relay_race_{Guid.NewGuid():N}.json");
        try
        {
            var mgr = new ConfigManager(tempPath);
            var cfg = ConfigManager.CreateDefaultConfig();
            cfg.MySql.Password = "PlainMySqlPwd!";
            cfg.Plcs[0].PlcPassword = "PlainPlcPwd!";

            bool sawCiphertextInMemory = false;
            using var cts = new CancellationTokenSource();
            var readerTask = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    if (cfg.MySql.Password.StartsWith("dpapi:", StringComparison.Ordinal) ||
                        cfg.Plcs[0].PlcPassword.StartsWith("dpapi:", StringComparison.Ordinal))
                    {
                        sawCiphertextInMemory = true;
                        break;
                    }
                }
            });

            for (int i = 0; i < 20; i++)
            {
                mgr.Save(cfg);
            }

            await cts.CancelAsync();
            await readerTask.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(sawCiphertextInMemory);
            Assert.Equal("PlainMySqlPwd!", cfg.MySql.Password);
            Assert.Equal("PlainPlcPwd!", cfg.Plcs[0].PlcPassword);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void TagHub_SyncTags_ClonesExistingEntryWithoutInPlaceMutation()
    {
        var hub = new TagHub();
        hub.SyncTags([new TagConfig { TagName = "T1", PlcName = "PLC_1", DbNumber = 1, ByteOffset = 0, DataType = TagDataType.Int }]);
        Assert.True(hub.TryGet("T1", out var before));
        Assert.Equal("DB1.DBW0", before!.S7Address);

        hub.SyncTags([new TagConfig { TagName = "T1", PlcName = "PLC_2", DbNumber = 2, ByteOffset = 4, DataType = TagDataType.Real }]);
        Assert.True(hub.TryGet("T1", out var after));

        // Prior snapshot reference must remain untouched
        Assert.Equal("PLC_1", before.PlcName);
        Assert.Equal("DB1.DBW0", before.S7Address);
        Assert.Equal("PLC_2", after!.PlcName);
        Assert.Equal("DB2.DBD4", after.S7Address);
    }

    [Fact]
    public async Task DevicesViewModel_DeduplicatesRenamedTagAndPreservesUserModbusOnDemo()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s7relay_vm_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var cfgPath = Path.Combine(tempDir, "config.json");
        var logDir = Path.Combine(tempDir, "logs");

        await using var host = new GatewayHost(cfgPath, logDir);
        try
        {
            var vm = new S7Relay.UI.ViewModels.DevicesAndTagsViewModel(host);
            vm.AddOrUpdateTag(new TagConfig { TagName = "TagA", PlcName = "PLC_1", DbNumber = 1, ByteOffset = 0, DataType = TagDataType.Real, ModbusAddress = 40100 });
            vm.AddOrUpdateTag(new TagConfig { TagName = "TagB", PlcName = "PLC_1", DbNumber = 1, ByteOffset = 4, DataType = TagDataType.Int, ModbusAddress = 40102 });

            // Renaming TagA to TagB must not produce duplicate TagName entries
            vm.AddOrUpdateTag(new TagConfig { TagName = "TagB", PlcName = "PLC_1", DbNumber = 1, ByteOffset = 8, DataType = TagDataType.Real, ModbusAddress = 40100 }, originalTagName: "TagA");
            Assert.Single(host.Config.Tags, t => t.TagName == "TagB");

            // Creating simulator demo must preserve existing TagB Modbus address (40100) and assign demo tags conflict-free
            await vm.CreateSimulatorDemoCommand.ExecuteAsync(null);
            var preserved = host.Config.Tags.Single(t => t.TagName == "TagB");
            Assert.Equal(40100, preserved.ModbusAddress);
            Assert.Empty(ModbusAddressHelper.DetectConflicts(host.Config.Tags));
        }
        finally
        {
            await host.DisposeAsync();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void DbSourceParser_MultiLineBlockComments_AreIgnoredWithoutShiftingOffsets()
    {
        const string dbSource = """
            DATA_BLOCK DB30
            VAR
                (*
                   CommentedOut1 : Real;
                   CommentedOut2 : DInt;
                *)
                ActiveWord : Word; // 有效字 (* 行内块注释 *)
                ActiveReal : Real;
            END_VAR
            BEGIN
            END_DATA_BLOCK
            """;

        var result = DbSourceParser.ParseContent(dbSource, "PLC_1", defaultDbNumber: 1);
        Assert.Equal(2, result.Tags.Count);
        Assert.Equal("ActiveWord", result.Tags[0].TagName);
        Assert.Equal("DB30.DBW0", result.Tags[0].S7Address);
        Assert.Equal("ActiveReal", result.Tags[1].TagName);
        Assert.Equal("DB30.DBD2", result.Tags[1].S7Address);
    }

    [Fact]
    public void S7CommPlusTransport_ClassicOffsetLookup_SeparatesOverlappingBoolByteWordDWord()
    {
        var catalog = new List<VarInfo>
        {
            new() { Name = "Tag_M0_0", AccessSequence = "52.1", Softdatatype = Softdatatype.S7COMMP_SOFTDATATYPE_BOOL, NonOptAddress = 0, NonOptBitoffset = 0 },
            new() { Name = "Tag_MB0", AccessSequence = "52.2", Softdatatype = Softdatatype.S7COMMP_SOFTDATATYPE_BYTE, NonOptAddress = 0, NonOptBitoffset = 0 },
            new() { Name = "Tag_MW0", AccessSequence = "52.3", Softdatatype = Softdatatype.S7COMMP_SOFTDATATYPE_WORD, NonOptAddress = 0, NonOptBitoffset = 0 },
            new() { Name = "Tag_MD0", AccessSequence = "52.4", Softdatatype = Softdatatype.S7COMMP_SOFTDATATYPE_DWORD, NonOptAddress = 0, NonOptBitoffset = 0 }
        };

        S7CommPlusTransport.BuildClassicOffsetLookup(catalog, out var lookup, out _);

        Assert.True(lookup.TryGetValue((PlcMemoryArea.M, 0, 0, 0, true), out var boolCands));
        Assert.Equal("Tag_M0_0", S7CommPlusTransport.SelectBestClassicMatch(boolCands, TagDataType.Bool)!.Name);

        Assert.True(lookup.TryGetValue((PlcMemoryArea.M, 0, 0, 0, false), out var numCands));
        Assert.Equal("Tag_MB0", S7CommPlusTransport.SelectBestClassicMatch(numCands, TagDataType.Byte)!.Name);
        Assert.Equal("Tag_MW0", S7CommPlusTransport.SelectBestClassicMatch(numCands, TagDataType.Word)!.Name);
        Assert.Equal("Tag_MD0", S7CommPlusTransport.SelectBestClassicMatch(numCands, TagDataType.DWord)!.Name);
    }

    [Fact]
    public void TagConfig_TryParseOffset_RejectsMalformedNonBoolSuffixes()
    {
        Assert.True(TagConfig.TryParseOffset("4", TagDataType.Real, out int b1, out _));
        Assert.Equal(4, b1);
        Assert.True(TagConfig.TryParseOffset("4.0", TagDataType.Real, out int b2, out _));
        Assert.Equal(4, b2);

        Assert.False(TagConfig.TryParseOffset("4.5", TagDataType.Real, out _, out _));
        Assert.False(TagConfig.TryParseOffset("4.abc", TagDataType.Int, out _, out _));
        Assert.False(TagConfig.TryParseOffset("4.0.0", TagDataType.Word, out _, out _));
    }

    [Fact]
    public void ModbusAddressHelper_FlagsOutOfRangeAddresses()
    {
        Assert.True(ModbusAddressHelper.IsValidHoldingRegisterAddress(40001, TagDataType.Real));
        Assert.False(ModbusAddressHelper.IsValidHoldingRegisterAddress(400001, TagDataType.Int));
        Assert.False(ModbusAddressHelper.IsValidHoldingRegisterAddress(105536, TagDataType.Real));

        var conflicts = ModbusAddressHelper.DetectConflicts([
            new TagConfig { TagName = "TooHigh", DataType = TagDataType.Int, ModbusAddress = 400001 }
        ]);
        Assert.Single(conflicts);
        Assert.Contains("超出保持寄存器范围", conflicts[0]);
    }

    [Fact]
    public void AppLogger_PreservesBracesVerbatimAndTracksSequence()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"s7relay_brace_{Guid.NewGuid():N}");
        try
        {
            using var logger = new AppLogger(logDir);
            long seq0 = logger.Sequence;
            logger.Info("JSON{Test}", "Payload: {\"a\": 1, \"b\": \"{0}\"}");
            Assert.True(logger.Sequence > seq0);

            logger.Dispose();
            var logFile = Directory.GetFiles(logDir, "s7relay-*.log").Single();
            var content = File.ReadAllText(logFile);
            Assert.Contains("[JSON{Test}] Payload: {\"a\": 1, \"b\": \"{0}\"}", content);
        }
        finally
        {
            if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
        }
    }

    [Fact]
    public void DbSourceParser_CapsHugeArrayWithoutOomAndParsesChineseIdentifiers()
    {
        const string dbSource = """
            DATA_BLOCK DB40
            VAR
                HugeArr : ARRAY[0..99999] OF Int;
                水箱温度 : Real;
            END_VAR
            BEGIN
            END_DATA_BLOCK
            """;

        var result = DbSourceParser.ParseContent(dbSource, "PLC_1", defaultDbNumber: 1);
        Assert.Single(result.Tags);
        Assert.Equal("水箱温度", result.Tags[0].TagName);
        Assert.Equal("DB40.DBD200000", result.Tags[0].S7Address);
        Assert.Single(result.Warnings);
    }

    [Fact]
    public async Task DevicesViewModel_ImportDbForSecondPlc_DoesNotOverwriteFirstPlcTags()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s7relay_dbimp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var cfgPath = Path.Combine(tempDir, "config.json");
        var logDir = Path.Combine(tempDir, "logs");
        var dbPath = Path.Combine(tempDir, "DB1.db");
        File.WriteAllText(dbPath, """
            DATA_BLOCK DB1
            VAR
                Run : Bool;
                Temp : Real;
            END_VAR
            BEGIN
            END_DATA_BLOCK
            """);

        await using var host = new GatewayHost(cfgPath, logDir);
        try
        {
            var vm = new S7Relay.UI.ViewModels.DevicesAndTagsViewModel(host);
            vm.ImportDbFile(dbPath, "PLC_1", 1);
            vm.ImportDbFile(dbPath, "PLC_2", 1);

            Assert.Equal(4, host.Config.Tags.Count);
            Assert.Contains(host.Config.Tags, t => t.PlcName == "PLC_1" && t.TagName == "Temp");
            Assert.Contains(host.Config.Tags, t => t.PlcName == "PLC_2" && t.TagName == "PLC_2_Temp");
        }
        finally
        {
            await host.DisposeAsync();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task DevicesViewModel_DemoModbus_UsesFreeGapWhenTopRegisterOccupied()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s7relay_gap_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var cfgPath = Path.Combine(tempDir, "config.json");
        var logDir = Path.Combine(tempDir, "logs");

        await using var host = new GatewayHost(cfgPath, logDir);
        try
        {
            var vm = new S7Relay.UI.ViewModels.DevicesAndTagsViewModel(host);
            vm.AddOrUpdateTag(new TagConfig { TagName = "TopTag", PlcName = "PLC_1", DbNumber = 1, ByteOffset = 0, DataType = TagDataType.Int, ModbusAddress = 105536 });

            await vm.CreateSimulatorDemoCommand.ExecuteAsync(null);
            Assert.Empty(ModbusAddressHelper.DetectConflicts(host.Config.Tags));
            var simTag = host.Config.Tags.First(t => t.TagName == "Sim_Motor_Run");
            Assert.Equal(40001, simTag.ModbusAddress);
        }
        finally
        {
            await host.DisposeAsync();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void TagFormattedValue_AndMySqlFormat_UseInvariantDecimalDotAndPreserveSmallValues()
    {
        var prevCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var runtime = new TagRuntimeData { Value = 0.0004f, DataType = TagDataType.Real };
            Assert.Equal("0.0004", runtime.FormattedValue);
            Assert.Equal("25.5", S7Relay.Forwarding.MySqlForwarder.FormatDbValue(25.5d));
            Assert.Equal("0.0004", S7Relay.Forwarding.MySqlForwarder.FormatDbValue(0.0004f));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = prevCulture;
        }
    }
}
