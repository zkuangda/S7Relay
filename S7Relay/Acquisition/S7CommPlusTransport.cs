using System.IO;
using S7CommPlusDriver;
using S7CommPlusDriver.ClientApi;
using S7Relay.Core;
using S7Relay.Core.Models;

namespace S7Relay.Acquisition;

/// <summary>
/// S7CommPlus 协议（0x72 / OMS）传输实现：
/// - 基于纯托管 BouncyCastle TLS 1.3 + HarpoS7 旧固件 Challenge + 明文自适应握手
/// - 无需在博途中开启 PUT/GET，也无需关闭 DB 块“优化的块访问”
/// - 默认以 HMI 角色连接（SIMATIC-ROOT-HMI），不抢占博途工程在线下载通道
/// - 同时支持符号路径点位（优化/非优化块）与传统绝对偏移点位（自动反查非优化块对象句柄）
/// </summary>
internal sealed class S7CommPlusTransport : IPlcTransport
{
    private const int ReadBatchSize = 80;
    private const uint DatablockAreaBase = 0x8A0E0000;
    private const int RebindFailureThreshold = 3;
    private static readonly TimeSpan PartialRebindCooldown = TimeSpan.FromSeconds(60);

    private readonly PlcConfig _config;
    private readonly IReadOnlyList<TagConfig> _tags;
    private S7CommPlusClient? _client;
    private readonly List<BoundTag> _boundTags = new();
    private readonly List<(TagConfig Tag, string Reason)> _unresolvedTags = new();
    private string _protocolLabel = "S7CommPlus";
    private int _consecutiveBoundFailurePolls;
    private DateTime _lastPartialRebindUtc = DateTime.MinValue;

    public string ProtocolLabel => _protocolLabel;
    public bool IsConnected => _client is { IsConnected: true };

    public S7CommPlusTransport(PlcConfig config, IReadOnlyList<TagConfig> tags)
    {
        _config = config;
        _tags = tags;
    }

    public static S7CommPlusClientOptions BuildClientOptions(PlcConfig config)
    {
        var timeoutMs = Math.Clamp(config.ReadTimeoutMs, 1500, 15000);
        return new S7CommPlusClientOptions
        {
            Address = config.IpAddress,
            Port = 102,
            TlsBackend = S7CommPlusTlsBackend.BouncyCastle,
            SecurityMode = MapSecurityMode(config.SecurityPolicy),
            SessionRole = S7CommPlusSessionRole.Hmi,
            WriteEnabled = false,
            AutoReconnect = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(Math.Max(3000, timeoutMs)),
            RequestTimeout = TimeSpan.FromMilliseconds(timeoutMs),
            BrowseTimeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs * 4, 10000, 60000)),
            DisconnectTimeout = TimeSpan.FromSeconds(3),
            Password = string.IsNullOrEmpty(config.PlcPassword) ? null : config.PlcPassword,
            Username = string.IsNullOrWhiteSpace(config.PlcUsername) ? null : config.PlcUsername.Trim(),
            LegacySessionKeyRefreshEnabled = true
        };
    }

    public static S7CommPlusSecurityMode MapSecurityMode(S7PlusSecurityPolicy policy) => policy switch
    {
        S7PlusSecurityPolicy.Tls => S7CommPlusSecurityMode.Tls,
        S7PlusSecurityPolicy.LegacyChallenge => S7CommPlusSecurityMode.LegacyChallenge,
        S7PlusSecurityPolicy.Plaintext => S7CommPlusSecurityMode.Plaintext,
        _ => S7CommPlusSecurityMode.Auto
    };

    public static string FormatNegotiatedLabel(S7CommPlusClient client)
    {
        return client.Options.NegotiatedSecurityMode switch
        {
            S7CommPlusSecurityMode.Tls => "S7CommPlus (TLS)",
            S7CommPlusSecurityMode.LegacyChallenge => "S7CommPlus (Legacy)",
            S7CommPlusSecurityMode.Plaintext => "S7CommPlus (明文)",
            _ => "S7CommPlus"
        };
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        await DisposeClientAsync();
        _boundTags.Clear();
        _unresolvedTags.Clear();
        _consecutiveBoundFailurePolls = 0;
        _lastPartialRebindUtc = DateTime.MinValue;

        var client = new S7CommPlusClient(BuildClientOptions(_config));
        try
        {
            await client.ConnectAsync(ct);
            _client = client;
            _protocolLabel = FormatNegotiatedLabel(client);

            if (_tags.Count > 0)
            {
                await BindTagsAsync(client, ct);
            }
        }
        catch
        {
            try { await client.DisposeAsync(); } catch { }
            _client = null;
            throw;
        }
    }

    public async Task<PollCycleOutcome> PollOnceAsync(TagHub tagHub, CancellationToken ct)
    {
        var client = _client ?? throw new InvalidOperationException("S7CommPlus 通道尚未连接。");
        if (!client.IsConnected)
        {
            throw new IOException("S7CommPlus 会话连接已断开。");
        }

        int succeeded = 0;
        int failed = 0;
        int boundFailed = 0;

        foreach (var (tag, reason) in _unresolvedTags)
        {
            failed++;
            tagHub.UpdateTag(tag.TagName, tag.PlcName, tag.S7Address, tag.DataType, null, TagQuality.Bad, reason);
        }

        if (_boundTags.Count == 0)
        {
            return new PollCycleOutcome(succeeded, failed, failed > 0 ? $"{failed} 个点位未能匹配 PLC 变量" : null);
        }

        for (int offset = 0; offset < _boundTags.Count; offset += ReadBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(ReadBatchSize, _boundTags.Count - offset);
            var batch = _boundTags.GetRange(offset, count);
            var readResult = await client.ReadAsync(batch.Select(b => b.DriverTag), ct);

            for (int i = 0; i < batch.Count; i++)
            {
                var bound = batch[i];
                if (i >= readResult.Items.Count)
                {
                    failed++;
                    boundFailed++;
                    tagHub.UpdateTag(bound.Config.TagName, bound.Config.PlcName, bound.Config.S7Address, bound.Config.DataType, null, TagQuality.Bad, "PLC 返回结果数量不完整");
                    continue;
                }

                var item = readResult.Items[i];
                if (!item.IsSuccess)
                {
                    failed++;
                    boundFailed++;
                    var errMsg = $"S7CommPlus 读取失败（错误码 0x{item.ItemError:X}）";
                    tagHub.UpdateTag(bound.Config.TagName, bound.Config.PlcName, bound.Config.S7Address, bound.Config.DataType, null, TagQuality.Bad, errMsg);
                    continue;
                }

                try
                {
                    var rawObj = item.Tag.GetValue();
                    var normalized = NormalizeValue(rawObj, bound.Config.DataType);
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

        // Self-healing: if TIA Portal downloaded a modified DB (even one out of many DBs), SymbolCrc becomes stale.
        // Invalidate catalog & rebind automatically after 3 consecutive failed cycles (partial rebinds throttled to once/60s).
        if (boundFailed > 0 && _boundTags.Count > 0)
        {
            _consecutiveBoundFailurePolls++;
            bool allFailed = succeeded == 0;
            bool cooldownElapsed = (DateTime.UtcNow - _lastPartialRebindUtc) >= PartialRebindCooldown;
            if (_consecutiveBoundFailurePolls >= RebindFailureThreshold && (allFailed || cooldownElapsed))
            {
                _consecutiveBoundFailurePolls = 0;
                if (!allFailed) _lastPartialRebindUtc = DateTime.UtcNow;
                try
                {
                    await client.InvalidateSymbolCatalogAsync(ct);
                    _boundTags.Clear();
                    _unresolvedTags.Clear();
                    await BindTagsAsync(client, ct);
                }
                catch
                {
                    throw new IOException("S7CommPlus 变量目录可能已变更且自动重载失败，正在触发重连。");
                }
            }
        }
        else
        {
            _consecutiveBoundFailurePolls = 0;
        }

        string? warning = failed > 0 ? $"{failed} 个点位读取或符号匹配异常" : null;
        return new PollCycleOutcome(succeeded, failed, warning);
    }

    private async Task BindTagsAsync(S7CommPlusClient client, CancellationToken ct)
    {
        var symbolicTags = _tags.Where(t => t.IsSymbolic).ToList();
        var classicTags = _tags.Where(t => !t.IsSymbolic).ToList();

        // 1. Resolve symbolic tags via fast bulk catalog API
        IReadOnlyDictionary<string, PlcTag>? resolvedSymbols = null;
        if (symbolicTags.Count > 0)
        {
            var uniquePaths = symbolicTags
                .Select(t => t.SymbolPath.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (uniquePaths.Count > 0)
            {
                resolvedSymbols = await client.GetTagsBySymbolsAsync(uniquePaths, ct);
            }
        }

        // Check whether we need a full browse catalog (for classic offsets or case-insensitive fallback)
        bool needCatalog = classicTags.Count > 0 || symbolicTags.Any(t =>
            !string.IsNullOrWhiteSpace(t.SymbolPath) &&
            (resolvedSymbols is null || !resolvedSymbols.ContainsKey(t.SymbolPath.Trim())));

        IReadOnlyList<VarInfo>? catalog = null;
        Dictionary<string, VarInfo>? catalogByName = null;
        Dictionary<string, VarInfo>? catalogByUnquotedName = null;
        Dictionary<(PlcMemoryArea Area, int Db, int ByteOffset, int BitOffset, bool IsBool), List<VarInfo>>? classicLookup = null;
        HashSet<int>? optimizedDbNumbers = null;

        if (needCatalog)
        {
            bool needArrayExpansion = classicTags.Count > 0 || symbolicTags.Any(t => t.SymbolPath.Contains('['));
            catalog = await client.BrowseAsync(new S7CommPlusBrowseOptions
            {
                ExpandPrimitiveArrayElements = needArrayExpansion
            }, ct);

            catalogByName = new Dictionary<string, VarInfo>(StringComparer.OrdinalIgnoreCase);
            catalogByUnquotedName = new Dictionary<string, VarInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in catalog)
            {
                if (string.IsNullOrWhiteSpace(v.Name)) continue;
                catalogByName.TryAdd(v.Name, v);
                var unquoted = v.Name.Replace("\"", string.Empty);
                catalogByUnquotedName.TryAdd(unquoted, v);
            }

            if (classicTags.Count > 0)
            {
                BuildClassicOffsetLookup(catalog, out classicLookup, out optimizedDbNumbers);
            }
        }

        // Bind symbolic tags
        foreach (var tag in symbolicTags)
        {
            var sym = tag.SymbolPath.Trim();
            if (string.IsNullOrWhiteSpace(sym))
            {
                _unresolvedTags.Add((tag, "符号路径为空，请编辑点位填写 PLC 变量路径"));
                continue;
            }

            if (resolvedSymbols is not null && resolvedSymbols.TryGetValue(sym, out var exactTag))
            {
                _boundTags.Add(new BoundTag(tag, exactTag));
                continue;
            }

            VarInfo? matchedCatalogVar = null;
            if (catalogByName is not null && catalogByName.TryGetValue(sym, out var ciVar))
            {
                matchedCatalogVar = ciVar;
            }
            else if (catalogByUnquotedName is not null &&
                     catalogByUnquotedName.TryGetValue(sym.Replace("\"", string.Empty), out var unquotedVar))
            {
                matchedCatalogVar = unquotedVar;
            }

            if (matchedCatalogVar is not null)
            {
                var created = CreatePlcTagFromVarInfo(matchedCatalogVar);
                if (created is not null)
                {
                    _boundTags.Add(new BoundTag(tag, created));
                    continue;
                }
            }

            _unresolvedTags.Add((tag, $"PLC 中未找到符号“{sym}”，请使用「在线浏览 PLC」重新选择"));
        }

        // Bind classic-offset tags (enables reading non-optimized DBs & M/I/Q over S7CommPlus without PUT/GET!)
        foreach (var tag in classicTags)
        {
            int dbKey = tag.Area == PlcMemoryArea.DB ? tag.DbNumber : 0;
            bool isBool = tag.DataType == TagDataType.Bool;
            int bitKey = isBool ? tag.BitOffset : 0;

            if (classicLookup is not null &&
                classicLookup.TryGetValue((tag.Area, dbKey, tag.ByteOffset, bitKey, isBool), out var candidates))
            {
                var matchedVar = SelectBestClassicMatch(candidates, tag.DataType);
                if (matchedVar is not null)
                {
                    var created = CreatePlcTagFromVarInfo(matchedVar);
                    if (created is not null)
                    {
                        _boundTags.Add(new BoundTag(tag, created));
                        continue;
                    }
                }
            }

            if (tag.Area == PlcMemoryArea.DB && optimizedDbNumbers is not null && optimizedDbNumbers.Contains(tag.DbNumber))
            {
                _unresolvedTags.Add((tag, $"DB{tag.DbNumber} 为「优化的块访问」，无固定字节偏移地址，请改用「在线浏览 PLC」按符号导入"));
            }
            else if (tag.Area == PlcMemoryArea.DB)
            {
                _unresolvedTags.Add((tag, $"未在 PLC 非优化块 DB{tag.DbNumber} 中找到偏移 {tag.OffsetText} 对应的变量，请核对地址或改用符号寻址"));
            }
            else
            {
                _unresolvedTags.Add((tag, $"未在 PLC 变量表中找到 {tag.S7Address} 对应的符号定义，请在博途变量表命名或改用符号寻址"));
            }
        }
    }

    internal static void BuildClassicOffsetIndex(
        IReadOnlyList<VarInfo> catalog,
        out Dictionary<(PlcMemoryArea Area, int Db, int ByteOffset, int BitOffset), VarInfo> index,
        out HashSet<int> optimizedDbs)
    {
        BuildClassicOffsetLookup(catalog, out var lookup, out optimizedDbs);
        index = new Dictionary<(PlcMemoryArea, int, int, int), VarInfo>();
        foreach (var (key, vars) in lookup)
        {
            if (vars.Count > 0)
            {
                index.TryAdd((key.Area, key.Db, key.ByteOffset, key.BitOffset), vars[0]);
            }
        }
    }

    internal static void BuildClassicOffsetLookup(
        IReadOnlyList<VarInfo> catalog,
        out Dictionary<(PlcMemoryArea Area, int Db, int ByteOffset, int BitOffset, bool IsBool), List<VarInfo>> lookup,
        out HashSet<int> optimizedDbs)
    {
        lookup = new Dictionary<(PlcMemoryArea, int, int, int, bool), List<VarInfo>>();
        optimizedDbs = new HashSet<int>();

        static void AddCandidate(
            Dictionary<(PlcMemoryArea, int, int, int, bool), List<VarInfo>> map,
            PlcMemoryArea area, int db, int byteOff, int bitOff, bool isBool, VarInfo v)
        {
            var k = (area, db, byteOff, bitOff, isBool);
            if (!map.TryGetValue(k, out var list))
            {
                list = new List<VarInfo>();
                map[k] = list;
            }
            list.Add(v);
        }

        // Group DB entries to detect optimized blocks (in TIA Portal, optimized DBs have NonOptAddress == 0 across fields while OptAddress varies)
        var dbEntries = new Dictionary<int, List<VarInfo>>();
        foreach (var v in catalog)
        {
            if (!TryParseAreaFromAccessSequence(v.AccessSequence, out var area, out int dbNumber))
                continue;

            if (area == PlcMemoryArea.DB)
            {
                if (!dbEntries.TryGetValue(dbNumber, out var list))
                {
                    list = new List<VarInfo>();
                    dbEntries[dbNumber] = list;
                }
                list.Add(v);
            }
            else
            {
                bool isBool = v.Softdatatype == Softdatatype.S7COMMP_SOFTDATATYPE_BOOL;
                int bit = isBool ? Math.Clamp(v.NonOptBitoffset, 0, 7) : 0;
                AddCandidate(lookup, area, 0, (int)v.NonOptAddress, bit, isBool, v);
            }
        }

        foreach (var (dbNum, vars) in dbEntries)
        {
            bool looksOptimized = vars.All(v => v.NonOptAddress == 0 && v.NonOptBitoffset == 0)
                && vars.Any(v => v.OptAddress > 0 || v.OptBitoffset > 0);

            if (looksOptimized)
            {
                optimizedDbs.Add(dbNum);
                continue;
            }

            foreach (var v in vars)
            {
                bool isBool = v.Softdatatype == Softdatatype.S7COMMP_SOFTDATATYPE_BOOL;
                int bit = isBool ? Math.Clamp(v.NonOptBitoffset, 0, 7) : 0;
                AddCandidate(lookup, PlcMemoryArea.DB, dbNum, (int)v.NonOptAddress, bit, isBool, v);
            }
        }
    }

    internal static VarInfo? SelectBestClassicMatch(List<VarInfo> candidates, TagDataType requestedType)
    {
        if (candidates.Count == 0) return null;
        if (candidates.Count == 1) return candidates[0];

        // 1. Exact mapped TagDataType match (e.g. MB0 vs MW0 vs MD0 at the same byte offset)
        foreach (var c in candidates)
        {
            if (S7PlusBrowserService.TryMapSoftDataType(c.Softdatatype, out var mapped, out _) && mapped == requestedType)
                return c;
        }

        // 2. Same byte width match (e.g. Word vs Int or DWord vs DInt/Real)
        int targetWidth = requestedType.GetByteSize();
        foreach (var c in candidates)
        {
            if (S7PlusBrowserService.TryMapSoftDataType(c.Softdatatype, out var mapped, out _) && mapped.GetByteSize() == targetWidth)
                return c;
        }

        return candidates[0];
    }

    internal static bool TryParseAreaFromAccessSequence(string? accessSequence, out PlcMemoryArea area, out int dbNumber)
    {
        area = PlcMemoryArea.DB;
        dbNumber = 0;
        if (string.IsNullOrWhiteSpace(accessSequence)) return false;

        int dotIdx = accessSequence.IndexOf('.');
        var head = dotIdx >= 0 ? accessSequence[..dotIdx] : accessSequence;
        if (!uint.TryParse(head, System.Globalization.NumberStyles.HexNumber, null, out uint areaId))
            return false;

        if (areaId >= DatablockAreaBase && areaId <= DatablockAreaBase + 0xFFFF)
        {
            area = PlcMemoryArea.DB;
            dbNumber = (int)(areaId - DatablockAreaBase);
            return dbNumber > 0;
        }

        if (areaId == (uint)Ids.NativeObjects_theMArea_Rid)
        {
            area = PlcMemoryArea.M;
            return true;
        }
        if (areaId == (uint)Ids.NativeObjects_theIArea_Rid)
        {
            area = PlcMemoryArea.I;
            return true;
        }
        if (areaId == (uint)Ids.NativeObjects_theQArea_Rid)
        {
            area = PlcMemoryArea.Q;
            return true;
        }

        return false;
    }

    internal static PlcTag? CreatePlcTagFromVarInfo(VarInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.AccessSequence)) return null;
        var addr = new ItemAddress(info.AccessSequence)
        {
            SymbolCrc = info.SymbolCrc
        };

        return info.Softdatatype switch
        {
            Softdatatype.S7COMMP_SOFTDATATYPE_BOOL => new PlcTagBool(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_BYTE => new PlcTagByte(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_CHAR => new PlcTagChar(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_WORD => new PlcTagWord(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_INT => new PlcTagInt(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_DWORD => new PlcTagDWord(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_DINT => new PlcTagDInt(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_REAL => new PlcTagReal(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_TIME => new PlcTagTime(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_TIMEOFDAY => new PlcTagTimeOfDay(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_STRING => new PlcTagString(info.Name, addr, info.Softdatatype, (byte)Math.Clamp(info.MaxStringLength > 0 ? info.MaxStringLength : 254, 1, 254)),
            Softdatatype.S7COMMP_SOFTDATATYPE_LREAL => new PlcTagLReal(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_USINT => new PlcTagUSInt(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_UINT => new PlcTagUInt(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_UDINT => new PlcTagUDInt(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_SINT => new PlcTagSInt(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_LINT => new PlcTagLInt(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_ULINT => new PlcTagULInt(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_LWORD => new PlcTagLWord(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_WCHAR => new PlcTagWChar(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_WSTRING => new PlcTagWString(info.Name, addr, info.Softdatatype, (ushort)Math.Clamp(info.MaxStringLength > 0 ? info.MaxStringLength : 254, 1, 16382)),
            Softdatatype.S7COMMP_SOFTDATATYPE_DATE => new PlcTagDate(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_DATEANDTIME => new PlcTagDateAndTime(info.Name, addr, info.Softdatatype),
            Softdatatype.S7COMMP_SOFTDATATYPE_DTL => new PlcTagDTL(info.Name, addr, info.Softdatatype),
            _ => null
        };
    }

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

    private async Task DisposeClientAsync()
    {
        var c = _client;
        _client = null;
        if (c is not null)
        {
            try { await c.DisconnectAsync(); } catch { }
            try { await c.DisposeAsync(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeClientAsync();
    }

    private sealed record BoundTag(TagConfig Config, PlcTag DriverTag);
}
