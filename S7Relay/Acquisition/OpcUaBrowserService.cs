using Opc.Ua;
using Opc.Ua.Client;
using S7Relay.Core.Models;

namespace S7Relay.Acquisition;

/// <summary>
/// 南向 OPC UA 在线节点浏览器服务：
/// 连接西门子 S7-1200/1500 内置 OPC UA Server 或任意标准 OPC UA Server，
/// 递归浏览 Objects 节点树（自动跳过 Server 诊断子树），批量读取变量数据类型与描述并输出统一的 PlcBrowseSnapshot。
/// </summary>
public static class OpcUaBrowserService
{
    private const int MaxBrowseDepth = 6;
    private const int MaxDiscoveredVariables = 4000;
    private const int MaxVisitedNodes = 6000;
    private const int AttributeBatchSize = 100;

    private static readonly HashSet<NodeId> SkippedSystemObjects = new()
    {
        ObjectIds.Server,
        ObjectIds.Aliases
    };

    public static async Task<PlcBrowseSnapshot> BrowseAsync(
        PlcConfig config,
        bool loadDescriptions = true,
        CancellationToken ct = default)
    {
        var session = await OpcUaClientTransport.CreateSessionAsync(config, ct);
        try
        {
            var protocolLabel = OpcUaClientTransport.FormatNegotiatedLabel(session);
            var serverSummary = await ReadServerSummaryAsync(session, config.GetResolvedOpcUaEndpointUrl(), ct);

            var discovered = new List<DiscoveredNode>();
            var visited = new HashSet<NodeId>();

            await BrowseRecursiveAsync(
                session,
                ObjectIds.ObjectsFolder,
                topGroup: string.Empty,
                browsePath: string.Empty,
                depth: 0,
                visited,
                discovered,
                ct);

            var symbols = new List<BrowsedPlcSymbol>(discovered.Count);
            int skipped = 0;
            int commentedCount = 0;

            if (discovered.Count > 0)
            {
                var metadata = await ReadVariableMetadataAsync(session, discovered, loadDescriptions, ct);
                for (int i = 0; i < discovered.Count; i++)
                {
                    var node = discovered[i];
                    var meta = metadata[i];

                    // Skip non-scalar arrays (ValueRank >= 1) for scalar tag import
                    if (meta.ValueRank >= 1)
                    {
                        skipped++;
                        continue;
                    }

                    if (!TryMapDataType(meta.DataTypeId, session.TypeTree, out var mappedType, out var typeName))
                    {
                        skipped++;
                        continue;
                    }

                    var comment = meta.Description ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(comment)) commentedCount++;

                    var group = string.IsNullOrWhiteSpace(node.TopGroup) ? "Objects" : node.TopGroup;
                    var suggestedName = S7PlusBrowserService.MakeSafeTagName(node.BrowsePath);

                    symbols.Add(new BrowsedPlcSymbol(
                        SymbolPath: node.NodeId.ToString(),
                        BlockGroup: group,
                        PlcTypeName: typeName,
                        MappedDataType: mappedType,
                        StringLength: mappedType == TagDataType.String ? 64 : 32,
                        SuggestedTagName: suggestedName,
                        OffsetHint: node.BrowsePath,
                        Comment: comment));
                }
            }

            symbols.Sort((a, b) =>
            {
                int g = string.Compare(a.BlockGroup, b.BlockGroup, StringComparison.OrdinalIgnoreCase);
                return g != 0 ? g : string.Compare(a.OffsetHint, b.OffsetHint, StringComparison.OrdinalIgnoreCase);
            });

            return new PlcBrowseSnapshot(protocolLabel, serverSummary, symbols, skipped, commentedCount);
        }
        finally
        {
            try { await session.CloseAsync(); } catch { }
            try { session.Dispose(); } catch { }
        }
    }

    private static async Task<string> ReadServerSummaryAsync(Session session, string fallbackUrl, CancellationToken ct)
    {
        try
        {
            var nodes = new ReadValueIdCollection
            {
                new() { NodeId = VariableIds.Server_ServerStatus_BuildInfo_ProductName, AttributeId = Attributes.Value },
                new() { NodeId = VariableIds.Server_ServerStatus_BuildInfo_SoftwareVersion, AttributeId = Attributes.Value }
            };
            var resp = await session.ReadAsync(null, 0, TimestampsToReturn.Neither, nodes, ct);
            var parts = new List<string>();
            if (resp.Results is { Count: >= 1 } && StatusCode.IsGood(resp.Results[0].StatusCode) &&
                resp.Results[0].Value is string prod && !string.IsNullOrWhiteSpace(prod))
            {
                parts.Add(prod.Trim());
            }
            if (resp.Results is { Count: >= 2 } && StatusCode.IsGood(resp.Results[1].StatusCode) &&
                resp.Results[1].Value is string ver && !string.IsNullOrWhiteSpace(ver))
            {
                parts.Add($"v{ver.Trim()}");
            }
            if (parts.Count > 0)
            {
                return string.Join(" · ", parts);
            }
        }
        catch
        {
            // Server build info is optional metadata
        }
        return fallbackUrl;
    }

    private static async Task BrowseRecursiveAsync(
        Session session,
        NodeId parentId,
        string topGroup,
        string browsePath,
        int depth,
        HashSet<NodeId> visited,
        List<DiscoveredNode> discovered,
        CancellationToken ct)
    {
        if (depth > MaxBrowseDepth || discovered.Count >= MaxDiscoveredVariables || visited.Count >= MaxVisitedNodes) return;
        if (!visited.Add(parentId)) return;

        var refs = await BrowseChildrenAsync(session, parentId, ct);
        foreach (var r in refs)
        {
            ct.ThrowIfCancellationRequested();
            if (discovered.Count >= MaxDiscoveredVariables) break;

            var childId = ExpandedNodeId.ToNodeId(r.NodeId, session.NamespaceUris);
            if (NodeId.IsNull(childId)) continue;

            if (depth == 0 && SkippedSystemObjects.Contains(childId))
            {
                continue;
            }

            var displayName = !string.IsNullOrWhiteSpace(r.DisplayName?.Text)
                ? r.DisplayName.Text
                : (r.BrowseName?.Name ?? childId.ToString());

            // Skip noisy Siemens internal metadata nodes (e.g. Icon, NamespaceUri, ServerCapabilities)
            if (childId.NamespaceIndex == 0 && r.NodeClass == NodeClass.Variable)
            {
                continue;
            }

            var childPath = string.IsNullOrEmpty(browsePath) ? displayName : $"{browsePath}.{displayName}";
            var childGroup = string.IsNullOrEmpty(topGroup) ? displayName : topGroup;

            if (r.NodeClass == NodeClass.Variable)
            {
                discovered.Add(new DiscoveredNode(childId, childGroup, childPath));
                // Also descend into structured variables (e.g. Siemens DB structs / UDTs exposed as nested Variables)
                if (depth < MaxBrowseDepth)
                {
                    await BrowseRecursiveAsync(session, childId, childGroup, childPath, depth + 1, visited, discovered, ct);
                }
            }
            else if (r.NodeClass == NodeClass.Object && depth < MaxBrowseDepth)
            {
                await BrowseRecursiveAsync(session, childId, childGroup, childPath, depth + 1, visited, discovered, ct);
            }
        }
    }

    private static async Task<List<ReferenceDescription>> BrowseChildrenAsync(Session session, NodeId nodeId, CancellationToken ct)
    {
        var result = new List<ReferenceDescription>();
        var nodesToBrowse = new BrowseDescriptionCollection
        {
            new()
            {
                NodeId = nodeId,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true,
                NodeClassMask = (uint)(NodeClass.Object | NodeClass.Variable),
                ResultMask = (uint)BrowseResultMask.All
            }
        };

        var browseResponse = await session.BrowseAsync(null, null, 0, nodesToBrowse, ct);
        if (browseResponse.Results is null || browseResponse.Results.Count == 0)
        {
            return result;
        }

        var first = browseResponse.Results[0];
        if (first.References is not null)
        {
            result.AddRange(first.References);
        }

        var cp = first.ContinuationPoint;
        while (cp is { Length: > 0 } && result.Count < MaxDiscoveredVariables)
        {
            ct.ThrowIfCancellationRequested();
            var nextResp = await session.BrowseNextAsync(null, false, new ByteStringCollection { cp }, ct);
            if (nextResp.Results is null || nextResp.Results.Count == 0) break;
            var next = nextResp.Results[0];
            if (next.References is not null)
            {
                result.AddRange(next.References);
            }
            cp = next.ContinuationPoint;
        }

        return result;
    }

    private static async Task<List<VariableMeta>> ReadVariableMetadataAsync(
        Session session,
        List<DiscoveredNode> nodes,
        bool loadDescriptions,
        CancellationToken ct)
    {
        var metas = new List<VariableMeta>(nodes.Count);
        int attrsPerNode = loadDescriptions ? 3 : 2;
        int nodesPerBatch = Math.Max(1, AttributeBatchSize / attrsPerNode);

        for (int offset = 0; offset < nodes.Count; offset += nodesPerBatch)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(nodesPerBatch, nodes.Count - offset);
            var toRead = new ReadValueIdCollection(count * attrsPerNode);

            for (int i = 0; i < count; i++)
            {
                var nid = nodes[offset + i].NodeId;
                toRead.Add(new ReadValueId { NodeId = nid, AttributeId = Attributes.DataType });
                toRead.Add(new ReadValueId { NodeId = nid, AttributeId = Attributes.ValueRank });
                if (loadDescriptions)
                {
                    toRead.Add(new ReadValueId { NodeId = nid, AttributeId = Attributes.Description });
                }
            }

            var resp = await session.ReadAsync(null, 0, TimestampsToReturn.Neither, toRead, ct);
            var results = resp.Results;

            for (int i = 0; i < count; i++)
            {
                int baseIdx = i * attrsPerNode;
                NodeId? dtId = null;
                int valueRank = ValueRanks.Scalar;
                string? desc = null;

                if (results is not null && baseIdx < results.Count && StatusCode.IsGood(results[baseIdx].StatusCode))
                {
                    dtId = results[baseIdx].Value as NodeId;
                }
                if (results is not null && baseIdx + 1 < results.Count && StatusCode.IsGood(results[baseIdx + 1].StatusCode))
                {
                    if (results[baseIdx + 1].Value is int vr) valueRank = vr;
                }
                if (loadDescriptions && results is not null && baseIdx + 2 < results.Count && StatusCode.IsGood(results[baseIdx + 2].StatusCode))
                {
                    desc = (results[baseIdx + 2].Value as LocalizedText)?.Text;
                }

                metas.Add(new VariableMeta(dtId, valueRank, desc));
            }
        }

        return metas;
    }

    internal static bool TryMapDataType(NodeId? dataTypeId, out TagDataType mappedType, out string typeName) =>
        TryMapDataType(dataTypeId, null, out mappedType, out typeName);

    internal static bool TryMapDataType(NodeId? dataTypeId, ITypeTable? typeTree, out TagDataType mappedType, out string typeName)
    {
        mappedType = TagDataType.String;
        typeName = string.Empty;

        if (NodeId.IsNull(dataTypeId)) return false;

        var builtIn = typeTree is not null
            ? TypeInfo.GetBuiltInType(dataTypeId, typeTree)
            : TypeInfo.GetBuiltInType(dataTypeId);
        return TryMapBuiltInType(builtIn, out mappedType, out typeName);
    }

    internal static bool TryMapBuiltInType(BuiltInType builtIn, out TagDataType mappedType, out string typeName)
    {
        switch (builtIn)
        {
            case BuiltInType.Boolean:
                mappedType = TagDataType.Bool; typeName = "Boolean"; return true;
            case BuiltInType.Byte:
                mappedType = TagDataType.Byte; typeName = "Byte"; return true;
            case BuiltInType.SByte:
                mappedType = TagDataType.Int; typeName = "SByte"; return true;
            case BuiltInType.UInt16:
                mappedType = TagDataType.Word; typeName = "UInt16"; return true;
            case BuiltInType.Int16:
                mappedType = TagDataType.Int; typeName = "Int16"; return true;
            case BuiltInType.UInt32:
                mappedType = TagDataType.DWord; typeName = "UInt32"; return true;
            case BuiltInType.Int32:
                mappedType = TagDataType.DInt; typeName = "Int32"; return true;
            case BuiltInType.Float:
                mappedType = TagDataType.Real; typeName = "Float"; return true;
            case BuiltInType.Double:
                mappedType = TagDataType.Real; typeName = "Double"; return true;
            case BuiltInType.Int64:
                mappedType = TagDataType.Real; typeName = "Int64"; return true;
            case BuiltInType.UInt64:
                mappedType = TagDataType.Real; typeName = "UInt64"; return true;
            case BuiltInType.String:
                mappedType = TagDataType.String; typeName = "String"; return true;
            case BuiltInType.LocalizedText:
                mappedType = TagDataType.String; typeName = "LocalizedText"; return true;
            case BuiltInType.DateTime:
                mappedType = TagDataType.String; typeName = "DateTime"; return true;
            case BuiltInType.Guid:
                mappedType = TagDataType.String; typeName = "Guid"; return true;
            default:
                mappedType = TagDataType.String; typeName = string.Empty; return false;
        }
    }

    private sealed record DiscoveredNode(NodeId NodeId, string TopGroup, string BrowsePath);
    private sealed record VariableMeta(NodeId? DataTypeId, int ValueRank, string? Description);
}
