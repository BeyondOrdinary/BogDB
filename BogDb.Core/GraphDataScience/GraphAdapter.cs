using System;
using System.Collections.Generic;
using System.Linq;
using BogDb.Core.Catalog;
using BogDb.Core.Main;

namespace BogDb.Core.GraphDataScience;

/// <summary>Immutable projection of visible node and relationship rows for a GDS query.</summary>
internal sealed class GraphAdapter : IGraph
{
    private readonly Dictionary<NodeId, IReadOnlyDictionary<string, object?>> _properties = new();
    private readonly Dictionary<NodeId, List<GdsEdge>> _outAdj = new();
    private readonly Dictionary<NodeId, List<GdsEdge>> _inAdj = new();

    private readonly Dictionary<uint, Guid> _layouts = new();
    private readonly Dictionary<(uint Table, Guid Layout), int> _retiredLayouts = new();
    private readonly Dictionary<uint, (uint Table, Guid Layout)> _legacyTables = new();

    public string? WeightProperty { get; }
    public long NodeCount => _properties.Count;

    public GraphAdapter(Dictionary<string, NodeTableData> nodeTables,
        Dictionary<string, RelTableData> relTables, Transaction.Transaction? tx = null,
        string? weightProperty = null, Catalog.Catalog? catalog = null)
    {
        WeightProperty = weightProperty;
        var keys = new Dictionary<string, Dictionary<object, NodeId>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tableId, ordinal, name, table) in GdsNodeKeys.Tables(nodeTables, catalog, tx))
        {
            var visible = new Dictionary<object, NodeId>();
            keys.Add(name, visible);
            using var guard = table.GdsRowLock.EnterScope();
            foreach (var row in table.EnumerateRowsWithOffsets(tx))
            {
                var node = table.IssueGdsId(row.Offset, tableId);
                visible.Add(row.Id, node);
                _properties.Add(node, row.Properties);
            }
            _layouts[tableId] = table.GdsLayout;
            foreach (var (layout, validBelow) in table.RetiredGdsLayouts)
                _retiredLayouts[(tableId, layout)] = validBelow;
            if (table.AcceptLegacyGdsOffsets && catalog?.NodeOrdinalsChanged != true)
                _legacyTables[ordinal] = (tableId, table.GdsLayout);
        }

        foreach (var (name, table) in relTables)
        {
            IEnumerable<RelConnection> connections;
            if (catalog?.GetTableCatalogEntry(tx, name) is RelGroupCatalogEntry entry)
                connections = entry.GetConnections();
            else if (table.TryGetEndpointTables(out var from, out var to))
                connections = new[] { new RelConnection(from, to) };
            else
                connections = from src in keys.Keys from dst in keys.Keys select new RelConnection(src, dst);

            var endpoints = connections.Where(c => keys.ContainsKey(c.SrcTableName) && keys.ContainsKey(c.DstTableName))
                .Select(c => (Source: keys[c.SrcTableName], Target: keys[c.DstTableName],
                    From: catalog?.GetTableEntry(c.SrcTableName)?.TableID, To: catalog?.GetTableEntry(c.DstTableName)?.TableID)).ToArray();
            foreach (var (key, properties) in table.EnumerateRows(tx))
            {
                foreach (var (sources, targets, fromId, toId) in endpoints)
                {
                    if (key.FromTableId.HasValue && (key.FromTableId != fromId || key.ToTableId != toId)) continue;
                    if (!sources.TryGetValue(key.From, out var source) || !targets.TryGetValue(key.To, out var target))
                        continue;
                    var weight = weightProperty != null && properties.TryGetValue(weightProperty, out var value)
                        ? value switch { double d => d, float f => f, long l => l, int i => i, _ => 1d } : 1d;
                    var edge = new GdsEdge(source, target, weight, properties);
                    if (!_outAdj.TryGetValue(source, out var outgoing)) _outAdj[source] = outgoing = new();
                    if (!_inAdj.TryGetValue(target, out var incoming)) _inAdj[target] = incoming = new();
                    outgoing.Add(edge);
                    incoming.Add(edge);
                }
            }
        }
    }

    public GraphAdapter(Dictionary<string, NodeTableData> nodeTables,
        Dictionary<string, RelTableData> relTables, string? weightProperty)
        : this(nodeTables, relTables, null, weightProperty) { }

    internal NodeId? Resolve(NodeId input)
    {
        if (_layouts.TryGetValue(input.TableId, out var current))
        {
            if (input.Layout == current) return input;
            if (_retiredLayouts.TryGetValue((input.TableId, input.Layout), out var validBelow) && input.Offset < (ulong)validBelow)
                return NodeId.InLayout(input.Offset, input.TableId, current);
        }
        if (input.Layout == Guid.Empty && _legacyTables.TryGetValue(input.TableId, out var table))
            return NodeId.InLayout(input.Offset, table.Table, table.Layout);
        return null;
    }

    public IEnumerable<NodeId> AllNodes() => _properties.Keys;
    public IReadOnlyDictionary<string, object?>? GetNodeProperties(NodeId id) => _properties.GetValueOrDefault(id);
    public IEnumerable<GdsEdge> GetOutEdges(NodeId src) => _outAdj.TryGetValue(src, out var edges) ? edges : Enumerable.Empty<GdsEdge>();
    public IEnumerable<GdsEdge> GetInEdges(NodeId dst) => _inAdj.TryGetValue(dst, out var edges) ? edges : Enumerable.Empty<GdsEdge>();
    public IEnumerable<GdsEdge> GetBothEdges(NodeId n) => GetOutEdges(n).Concat(GetInEdges(n).Where(edge => edge.Source != n));
    public long OutDegree(NodeId n) => _outAdj.GetValueOrDefault(n)?.Count ?? 0;
    public long InDegree(NodeId n) => _inAdj.GetValueOrDefault(n)?.Count ?? 0;
}
