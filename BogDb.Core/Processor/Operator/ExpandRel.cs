using System.Collections.Generic;
using System.Linq;
using BogDb.Core.Binder;
using BogDb.Core.Main;
using BogDb.Core.Parser;

namespace BogDb.Core.Processor.Operator;

/// <summary>
/// Physical operator for relationship traversal: given a bound source node, iterates
/// all edges in each named relationship table that match the source binding and direction,
/// yielding one output tuple per matching edge, across ALL matched relationship types.
///
/// C++ parity: ScanRelTableColumns / RelTableScan + AdjListScan + scan_multi_rel_tables.
///
/// Multi-table support: when a query pattern like MATCH (a)-[r:KNOWS|LIKES]->(b) is
/// bound, QueryRel.TableNames contains {"KNOWS","LIKES"}.  For each input (source) row
/// we cycle through every table in sequence. For undirected traversal (BOTH), each table
/// is scanned forward then reversed before moving to the next table.
/// </summary>
public sealed class ExpandRel : PhysicalOperator
{
    private readonly Main.BogDatabase _database;
    private readonly QueryRel _queryRel;

    // Per-input-row state
    private ExecutionState? _inputState;
    private Queue<string>? _pendingTableNames;   // tables still to scan for current input row
    private IEnumerator<KeyValuePair<Main.RelRowRef, Dictionary<string, object>>>? _iterator;
    private string _currentRelTableName = "";
    private bool _doingReverseForCurrentTable;   // BOTH-direction: true while doing reverse pass

    public ExpandRel(Main.BogDatabase database, QueryRel queryRel, PhysicalOperator child, uint id)
        : base(PhysicalOperatorType.SCAN_REL_PROPERTY, child, id)
    {
        _database = database;
        _queryRel = queryRel;
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        while (true)
        {
            // ── Phase 1: need a new input row ────────────────────────────────
            if (_inputState == null)
            {
                if (!Children[0].GetNextTuple(context))
                    return false;

                _inputState = context.CaptureState();
                _doingReverseForCurrentTable = false;

                // Build the ordered queue of rel-table names to scan for this input row.
                // If the query specifies relationship types, use them; otherwise scan every
                // rel table registered in the database (untyped MATCH (a)-[r]->(b)).
                var tableList = _queryRel.TableNames.Count > 0
                    ? _queryRel.TableNames
                    : (IReadOnlyList<string>)new List<string>(_database.RelTables.Keys);

                _pendingTableNames = new Queue<string>(tableList);
                _iterator = null;
            }

            // ── Phase 2: advance to next table if no current iterator ─────────
            if (_iterator == null)
            {
                if (_pendingTableNames!.Count == 0)
                {
                    // All tables exhausted for this input row → next input row
                    _inputState = null;
                    continue;
                }

                _currentRelTableName = _pendingTableNames.Dequeue();
                _doingReverseForCurrentTable = false;
                _iterator = OpenIterator(_currentRelTableName, context.Transaction);
            }

            context.RestoreState(_inputState!);

            // ── Phase 3: iterate edges from current table ─────────────────────
            while (_iterator.MoveNext())
            {
                var relRef = _iterator.Current.Key;
                var edge = relRef.EdgeKey;
                var edgeProperties = _database.NormalizeRelPropertiesForRead(_currentRelTableName, _iterator.Current.Value);

                if (!TryMatchEdge(edge, edgeProperties, context,
                        out var dstId, out var dstProps, out var actualSrcId, out var actualDstId,
                        out var srcProps))
                    continue;

                // Populate context for downstream operators
                context.CurrentNodeId = dstId;
                context.CurrentNodeProperties = dstProps;
                context.CurrentVariableIds ??= new Dictionary<string, object>();
                context.CurrentVariableProperties ??= new Dictionary<string, Dictionary<string, object>>();
                context.CurrentVariableIds[_queryRel.SrcNode.VariableName] = actualSrcId;
                context.CurrentVariableIds[_queryRel.DstNode.VariableName] = actualDstId;
                context.CurrentVariableProperties[_queryRel.SrcNode.VariableName] = srcProps;
                context.CurrentVariableProperties[_queryRel.DstNode.VariableName] = dstProps;
                if (!string.IsNullOrEmpty(_queryRel.VariableName))
                {
                    context.CurrentVariableIds[_queryRel.VariableName] = relRef;
                    // Include the rel type so type(r) works even with multi-table
                    var enriched = new Dictionary<string, object>(edgeProperties)
                        { ["_label"] = _currentRelTableName, ["_type"] = _currentRelTableName };
                    context.CurrentVariableProperties[_queryRel.VariableName] = enriched;
                }

                if (!InlinePropertyMatcher.Matches(_queryRel.InlineProperties, _queryRel.InlinePropertyBag, edgeProperties, context) ||
                    !InlinePropertyMatcher.Matches(_queryRel.DstNode.InlineProperties, _queryRel.DstNode.InlinePropertyBag, dstProps, context, actualDstId))
                {
                    context.RestoreState(_inputState!);
                    continue;
                }

                if (!string.IsNullOrEmpty(_queryRel.PathVariableName))
                {
                    var pathDict = BuildSingleHopPath(actualSrcId, actualDstId, relRef, srcProps, dstProps,
                        RecursiveExtend.PathRelationship(relRef, edgeProperties));
                    context.CurrentScalarBindings ??= new Dictionary<string, object?>(System.StringComparer.OrdinalIgnoreCase);
                    context.CurrentScalarBindings[_queryRel.PathVariableName] = pathDict;
                    context.CurrentVariableProperties[_queryRel.PathVariableName] = pathDict
                        .ToDictionary(kv => kv.Key, kv => kv.Value, System.StringComparer.OrdinalIgnoreCase);
                }

                context.CurrentProjectionRow = null;
                return true;
            }

            // ── Phase 4: current iterator exhausted ───────────────────────────
            if (_queryRel.Direction == ArrowDirection.BOTH && !_doingReverseForCurrentTable)
            {
                // Replay same table in reverse direction
                _doingReverseForCurrentTable = true;
                _iterator = OpenIterator(_currentRelTableName, context.Transaction);
                continue;
            }

            // Done with this table; move to next
            _iterator = null;
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    // Materializes a relationship enumeration into a private list before it is iterated, so a concurrent
    // write to the underlying adjacency structure in the same statement cannot invalidate the iterator.
    private static IEnumerator<KeyValuePair<Main.RelRowRef, Dictionary<string, object>>> Snapshot(
        IEnumerable<KeyValuePair<Main.RelRowRef, Dictionary<string, object>>> rows)
        => new List<KeyValuePair<Main.RelRowRef, Dictionary<string, object>>>(rows).GetEnumerator();

    private IEnumerator<KeyValuePair<Main.RelRowRef, Dictionary<string, object>>> OpenIterator(
        string relTableName,
        BogDb.Core.Transaction.Transaction tx)
    {
        if (_database.RelTables.TryGetValue(relTableName, out var tbl))
        {
            // ── Fast path: adjacency-indexed O(degree) lookup ────────────
            // When the source node is bound, use the adjacency index instead
            // of scanning all edges. This is the CSR-equivalent optimization.
            object? boundSrcId = null;
            if (_inputState != null)
            {
                _inputState.CurrentVariableIds?.TryGetValue(_queryRel.SrcNode.VariableName, out boundSrcId);
            }

            if (boundSrcId != null)
            {
                // Snapshot the adjacency rows before iterating: a write in the SAME statement — e.g.
                // `MATCH (a)-[:R]->(b) MERGE (a)-[:R]->(c)` — inserts into the very adjacency list being
                // walked, which throws "Collection was modified" on the next MoveNext. The unbound
                // fallback below already materializes for this reason; the fast path must too.
                if (_queryRel.Direction == ArrowDirection.LEFT)
                {
                    // LEFT arrow: source is the dst in storage, so look up incoming to source
                    return Snapshot(tbl.EnumerateIncomingRowsWithRefs(relTableName, boundSrcId, tx));
                }
                else if (_queryRel.Direction == ArrowDirection.RIGHT || !_doingReverseForCurrentTable)
                {
                    // RIGHT arrow or first pass of BOTH: outgoing from source
                    return Snapshot(tbl.EnumerateOutgoingRowsWithRefs(relTableName, boundSrcId, tx));
                }
                else
                {
                    // Reverse pass of BOTH: incoming to source
                    return Snapshot(tbl.EnumerateIncomingRowsWithRefs(relTableName, boundSrcId, tx));
                }
            }

            // ── Fallback: full table scan (unbound source, cartesian product) ──
            return Snapshot(tbl.EnumerateRowsWithRefs(relTableName, tx));
        }

        // Fall back to GraphStore if not in in-memory dict
        var list = _database.GraphStore.EnumerateRels(relTableName)
            .Select(kvp => new KeyValuePair<Main.RelRowRef, Dictionary<string, object>>(
                new Main.RelRowRef(relTableName, -1, kvp.Key), kvp.Value))
            .ToList();
        return list.GetEnumerator();
    }

    private bool TryMatchEdge(
        Main.EdgeKey edge,
        Dictionary<string, object> edgeProperties,
        ExecutionContext context,
        out object dstId,
        out Dictionary<string, object> dstProps,
        out object actualSrcId,
        out object actualDstId,
        out Dictionary<string, object> srcProps)
    {
        // Resolve canonical (from, to) based on direction and reverse flag
        object fromId, toId;
        if (_queryRel.Direction == ArrowDirection.LEFT ||
            (_queryRel.Direction == ArrowDirection.BOTH && _doingReverseForCurrentTable))
        {
            fromId = edge.To;
            toId   = edge.From;
        }
        else
        {
            fromId = edge.From;
            toId   = edge.To;
        }

        dstId     = toId;
        actualSrcId = fromId;
        actualDstId = toId;
        dstProps  = null!;
        srcProps  = null!;

        // Validate bound source node matches
        object? boundSrcId = null;
        bool hasSrc = context.CurrentVariableIds != null &&
                      context.CurrentVariableIds.TryGetValue(_queryRel.SrcNode.VariableName, out boundSrcId);
        if (hasSrc && !Equals(boundSrcId, fromId))
            return false;

        bool reverse = _queryRel.Direction == ArrowDirection.LEFT || _doingReverseForCurrentTable;
        var sourceTable = reverse ? edge.ToTableId : edge.FromTableId;
        var targetTable = reverse ? edge.FromTableId : edge.ToTableId;
        // A bound source is the node in the table it was bound from, whatever other table holds its key.
        var sourceOwner = hasSrc ? Main.NodeProperties.Owner(context, _queryRel.SrcNode.VariableName) : null;

        // Several node tables may hold the same key. Pair the candidate tables of both endpoints
        // and keep the first pair this relationship table connects.
        var targets = ResolveNodes(toId, _queryRel.DstNode.TableNames, context, targetTable, null).ToList();
        foreach (var (actualSrcTableName, resolvedSrcProps) in
                 ResolveNodes(fromId, _queryRel.SrcNode.TableNames, context, sourceTable, sourceOwner))
        {
            foreach (var (actualDstTableName, resolvedDstProps) in targets)
            {
                if (!_queryRel.IsConnectionAllowed(_currentRelTableName, actualSrcTableName, actualDstTableName) ||
                    !RunsThisWay(actualSrcTableName, actualDstTableName))
                    continue;
                srcProps = resolvedSrcProps;
                dstProps = resolvedDstProps;
                return true;
            }
        }
        return false;
    }

    // An undirected pattern admits both orientations of a connection. The pass says which way this
    // edge was read, so the schema must connect its tables in that direction.
    private bool RunsThisWay(string srcTableName, string dstTableName)
    {
        if (_queryRel.Direction != ArrowDirection.BOTH ||
            _database.Catalog.GetTableEntry(_currentRelTableName) is not Catalog.RelGroupCatalogEntry relEntry)
            return true;
        var (from, to) = _doingReverseForCurrentTable ? (dstTableName, srcTableName) : (srcTableName, dstTableName);
        foreach (var connection in relEntry.GetConnections())
            if (string.Equals(connection.SrcTableName, from, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(connection.DstTableName, to, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private IEnumerable<(string TableName, Dictionary<string, object> Properties)> ResolveNodes(
        object nodeId,
        IReadOnlyList<string> candidateTableNames,
        ExecutionContext context, ulong? requiredId, string? boundOwner)
    {
        var tableNames = candidateTableNames.Count > 0
            ? candidateTableNames
            : (IReadOnlyList<string>)new List<string>(_database.NodeTables.Keys);
        var sawConfiguredCandidate = false;

        foreach (var tableName in tableNames)
        {
            if (boundOwner != null && !string.Equals(boundOwner, tableName, StringComparison.OrdinalIgnoreCase)) continue;
            if (requiredId.HasValue && _database.Catalog.GetTableEntry(tableName)?.TableID != requiredId) continue;
            if (!_database.NodeTables.TryGetValue(tableName, out var table))
                continue;
            sawConfiguredCandidate = true;
            if (!table.TryGetProperties(context.Transaction, nodeId, out var props) || props is null)
                continue;

            var properties = _database.NormalizeNodePropertiesForRead(tableName, props, nodeId);
            if (!properties.ContainsKey("id"))
                properties["id"] = nodeId;
            yield return (tableName, properties);
        }

        // Nodes known only to the graph log have no table rows: take the bound or declared table.
        if (!requiredId.HasValue && candidateTableNames.Count > 0 && !sawConfiguredCandidate)
        {
            var table = boundOwner ?? candidateTableNames[0];
            yield return (table, new Main.NodeProperties(table, 1) { NodeId = nodeId, ["id"] = nodeId });
        }
    }

    private static Dictionary<string, object?> BuildSingleHopPath(
        object srcId, object dstId, Main.RelRowRef relRef,
        Dictionary<string, object> srcProps, Dictionary<string, object> dstProps, Dictionary<string, object> rel)
    {
        return new Dictionary<string, object?>(System.StringComparer.OrdinalIgnoreCase)
        {
            ["_nodes"] = new List<object?> { srcId, dstId },
            ["_rels"] = new List<object?> { relRef },
            ["_length"] = 1L,
            ["nodes"] = new List<object?> { srcProps, dstProps },
            ["rels"] = new List<object?> { rel }
        };
    }
}
