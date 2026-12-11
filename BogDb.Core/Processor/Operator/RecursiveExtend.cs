using System.Collections.Generic;
using System.Linq;
using BogDb.Core.Binder;
using BogDb.Core.Common;
using BogDb.Core.Parser;

namespace BogDb.Core.Processor.Operator;

public sealed class RecursiveExtend : PhysicalOperator
{
    private readonly Main.BogDatabase _database;
    private readonly QueryRel _queryRel;
    private readonly int _lowerBound;
    private readonly int _upperBound;
    private readonly long _earlyStopLimit;
    private ExecutionState? _inputState;
    private IEnumerator<FoundPath>? _iterator;

    // One hop of a path: the relationship crossed and the node it reached.
    private readonly record struct PathStep(
        Main.EdgeKey Edge, string RelTableName, Dictionary<string, object> RelProperties, object NodeId, string NodeTableName);

    private sealed record FoundPath(object DstId, string DstTableName, List<PathStep> Steps, double? Cost)
    {
        public List<Main.EdgeKey> Edges { get; } = Steps.Select(step => step.Edge).ToList();
    }
    private long _emittedCount;

    public long EarlyStopLimit => _earlyStopLimit;

    public RecursiveExtend(
        Main.BogDatabase database,
        QueryRel queryRel,
        int lowerBound,
        int upperBound,
        long earlyStopLimit,
        PhysicalOperator child,
        uint id)
        : base(PhysicalOperatorType.RECURSIVE_EXTEND, child, id)
    {
        _database = database;
        _queryRel = queryRel;
        _lowerBound = lowerBound;
        _upperBound = upperBound;
        _earlyStopLimit = earlyStopLimit;
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        if (_earlyStopLimit >= 0 && _emittedCount >= _earlyStopLimit)
        {
            return false;
        }

        while (true)
        {
            if (_inputState == null)
            {
                if (!Children[0].GetNextTuple(context))
                {
                    return false;
                }
                _inputState = context.CaptureState();
                
                object? boundSrcId = null;
                bool hasSrc = context.CurrentVariableIds != null && 
                              context.CurrentVariableIds.TryGetValue(_queryRel.SrcNode.VariableName, out boundSrcId);
                
                if (!hasSrc || boundSrcId == null)
                {
                    _inputState = null;
                    continue;
                }

                if (!TryResolveNode(boundSrcId, Main.NodeProperties.Owner(context, _queryRel.SrcNode.VariableName) is { } owner ? new[] { owner } : _queryRel.SrcNode.TableNames,
                        context.Transaction, out var actualSrcTableName, out _))
                {
                    _inputState = null;
                    continue;
                }

                _iterator = GetRecursivePaths(boundSrcId, actualSrcTableName, context).GetEnumerator();
            }

            context.RestoreState(_inputState);
            while (_iterator!.MoveNext())
            {
                var found = _iterator.Current;
                var dstId = found.DstId;
                var dstTableName = found.DstTableName;
                var edges = found.Edges;

                if (IsFilteredBySemiMask(context, dstTableName, dstId))
                {
                    continue;
                }

                if (!TryResolveNode(context.CurrentVariableIds![_queryRel.SrcNode.VariableName], Main.NodeProperties.Owner(context, _queryRel.SrcNode.VariableName) is { } sourceOwner ? new[] { sourceOwner } : _queryRel.SrcNode.TableNames,
                        context.Transaction, out var actualSrcTableName, out var srcProps) ||
                    (_queryRel.DstNode.TableNames.Count > 0 && !_queryRel.DstNode.TableNames.Contains(dstTableName, StringComparer.OrdinalIgnoreCase)) ||
                    !TryResolveNode(dstId, new[] { dstTableName },
                        context.Transaction, out var actualDstTableName, out var dstProps) ||
                    !string.Equals(actualDstTableName, dstTableName, System.StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                context.CurrentNodeId = dstId;
                context.CurrentNodeProperties = dstProps;
                context.CurrentVariableIds ??= new Dictionary<string, object>();
                context.CurrentVariableProperties ??= new Dictionary<string, Dictionary<string, object>>();

                context.CurrentVariableIds[_queryRel.DstNode.VariableName] = dstId;
                context.CurrentVariableProperties[_queryRel.SrcNode.VariableName] = srcProps;
                context.CurrentVariableProperties[_queryRel.DstNode.VariableName] = dstProps;

                if (!string.IsNullOrEmpty(_queryRel.VariableName))
                {
                    context.CurrentVariableIds[_queryRel.VariableName] = edges; // Store as List<EdgeKey>
                }

                if (!InlinePropertyMatcher.Matches(_queryRel.DstNode.InlineProperties, _queryRel.DstNode.InlinePropertyBag, dstProps, context, dstId))
                {
                    context.RestoreState(_inputState);
                    continue;
                }

                if (!string.IsNullOrEmpty(_queryRel.VariableName) || !string.IsNullOrEmpty(_queryRel.PathVariableName))
                {
                    var pathDict = BuildPathValue(context, srcProps, found);
                    context.CurrentScalarBindings ??= new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

                    if (!string.IsNullOrEmpty(_queryRel.VariableName))
                    {
                        context.CurrentScalarBindings[_queryRel.VariableName] = pathDict;
                        context.CurrentVariableProperties[_queryRel.VariableName] = pathDict
                            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                    }

                    if (!string.IsNullOrEmpty(_queryRel.PathVariableName))
                    {
                        context.CurrentScalarBindings[_queryRel.PathVariableName] = pathDict;
                        context.CurrentVariableProperties[_queryRel.PathVariableName] = pathDict
                            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                    }
                }

                context.CurrentProjectionRow = null;
                _emittedCount++;
                return true;
            }

            _inputState = null;
        }
    }

    private bool IsFilteredBySemiMask(ExecutionContext context, string dstTableName, object dstId)
    {
        if (context.SemiMasks == null)
            return false;

        var entry = _database.Catalog.GetTableEntry(dstTableName);
        var dstTableId = entry?.TableID ?? 0;

        if (dstTableId == 0)
            return false;

        return context.SemiMasks.TryGetValue(dstTableId, out var set) && !set.Contains(dstId);
    }

    private IEnumerable<FoundPath> GetRecursivePaths(
        object startId,
        string startTableName,
        ExecutionContext context)
        => _queryRel.PathType switch
        {
            RecursivePathType.Shortest => ShortestPaths(startId, startTableName, context, all: false),
            RecursivePathType.AllShortest => ShortestPaths(startId, startTableName, context, all: true),
            RecursivePathType.WeightedShortest => WeightedShortestPaths(startId, startTableName, context, all: false),
            RecursivePathType.AllWeightedShortest => WeightedShortestPaths(startId, startTableName, context, all: true),
            RecursivePathType.Trail => DepthFirstPaths(startId, startTableName, context, repeatNodes: true),
            _ => DepthFirstPaths(startId, startTableName, context, repeatNodes: false)
        };

    private IReadOnlyList<string> RelTableNames => _queryRel.TableNames.Count > 0
        ? _queryRel.TableNames
        : (IReadOnlyList<string>)new List<string>(_database.RelTables.Keys);

    private IEnumerable<PathStep> NextSteps(object currentId, string currentTableName, ExecutionContext context)
    {
        foreach (var relTableName in RelTableNames)
        {
            if (!_database.RelTables.TryGetValue(relTableName, out var relTable))
                continue;
            foreach (var step in EnumerateNextSteps(relTableName, relTable, currentId, currentTableName, context))
                yield return new PathStep(step.Edge, relTableName, step.Properties, step.NextId, step.NextTableName);
        }
    }

    // Every path within the bounds. ACYCLIC (the default here) repeats no node; TRAIL repeats no
    // relationship. A relationship row is identified by its property map, so parallel edges differ.
    private IEnumerable<FoundPath> DepthFirstPaths(object startId, string startTableName, ExecutionContext context, bool repeatNodes)
    {
        var stack = new Stack<(object Id, string TableName, List<PathStep> Path, HashSet<(string, object)> Nodes, HashSet<object> Rels)>();
        stack.Push((startId, startTableName, new List<PathStep>(),
            new HashSet<(string, object)> { (startTableName, startId) },
            new HashSet<object>(ReferenceEqualityComparer.Instance)));

        while (stack.Count > 0)
        {
            var (currId, currentTableName, path, nodes, rels) = stack.Pop();

            if (path.Count >= _lowerBound && path.Count <= _upperBound)
                yield return new FoundPath(currId, currentTableName, path, null);

            if (path.Count >= _upperBound)
                continue;

            foreach (var step in NextSteps(currId, currentTableName, context))
            {
                var nodeKey = (step.NodeTableName, step.NodeId);
                if (repeatNodes ? rels.Contains(step.RelProperties) : nodes.Contains(nodeKey))
                    continue;
                stack.Push((step.NodeId, step.NodeTableName, new List<PathStep>(path) { step },
                    new HashSet<(string, object)>(nodes) { nodeKey },
                    new HashSet<object>(rels, ReferenceEqualityComparer.Instance) { step.RelProperties }));
            }
        }
    }

    // SHORTEST / ALL SHORTEST: breadth-first, so a node's first depth is its distance. SHORTEST keeps the
    // first path to each node; ALL SHORTEST keeps and expands every path of that length.
    private IEnumerable<FoundPath> ShortestPaths(object startId, string startTableName, ExecutionContext context, bool all)
    {
        var start = (startTableName, startId);
        var distance = new Dictionary<(string, object), int> { [start] = 0 };
        var found = new List<((string TableName, object Id) Node, List<PathStep> Path)>();
        var frontier = new List<((string TableName, object Id) Node, List<PathStep> Path)> { (start, new List<PathStep>()) };

        for (var depth = 1; depth <= _upperBound && frontier.Count > 0; depth++)
        {
            var next = new List<((string TableName, object Id) Node, List<PathStep> Path)>();
            foreach (var (node, path) in frontier)
            {
                foreach (var step in NextSteps(node.Id, node.TableName, context))
                {
                    var key = (step.NodeTableName, step.NodeId);
                    if (distance.TryGetValue(key, out var known) && (known < depth || !all))
                        continue;
                    distance[key] = depth;
                    var extended = new List<PathStep>(path) { step };
                    next.Add((key, extended));
                    found.Add((key, extended));
                }
            }
            frontier = next;
        }

        foreach (var (node, path) in found)
            if (path.Count >= _lowerBound)
                yield return new FoundPath(node.Id, node.TableName, path, null);
    }

    // WSHORTEST(prop) / ALL WSHORTEST(prop): Dijkstra over the relationship property, which must be a
    // non-negative number. Paths longer than the upper bound are not followed.
    private IEnumerable<FoundPath> WeightedShortestPaths(object startId, string startTableName, ExecutionContext context, bool all)
    {
        var property = _queryRel.WeightProperty!;
        var start = (startTableName, startId);
        var cost = new Dictionary<(string, object), double> { [start] = 0 };
        var paths = new Dictionary<(string, object), List<List<PathStep>>> { [start] = [new List<PathStep>()] };
        var settled = new HashSet<(string, object)>();
        var order = new List<(string TableName, object Id)>();
        var queue = new PriorityQueue<(string TableName, object Id), double>();
        queue.Enqueue(start, 0);

        while (queue.TryDequeue(out var node, out var nodeCost))
        {
            if (!settled.Add(node) || nodeCost > cost[node])
                continue;
            if (!node.Equals(start))
                order.Add(node);

            foreach (var path in paths[node].ToList())
            {
                if (path.Count >= _upperBound)
                    continue;
                foreach (var step in NextSteps(node.Id, node.TableName, context))
                {
                    var key = (step.NodeTableName, step.NodeId);
                    if (key.Equals(start) || settled.Contains(key))
                        continue;
                    var weight = Weight(step, property);
                    var candidate = nodeCost + weight;
                    var extended = new List<PathStep>(path) { step };
                    if (!cost.TryGetValue(key, out var known) || candidate < known)
                    {
                        cost[key] = candidate;
                        paths[key] = [extended];
                        queue.Enqueue(key, candidate);
                    }
                    else if (all && candidate == known)
                        paths[key].Add(extended);
                }
                if (!all)
                    break;
            }
        }

        foreach (var node in order)
            foreach (var path in all ? paths[node] : paths[node].Take(1))
                if (path.Count >= _lowerBound)
                    yield return new FoundPath(node.Id, node.TableName, path, cost[node]);
    }

    private double Weight(PathStep step, string property)
    {
        var properties = _database.NormalizeRelPropertiesForRead(step.RelTableName, step.RelProperties);
        if (!properties.TryGetValue(property, out var raw) || TypeCoercionHelper.Normalize(raw) is not { } value)
            throw new InvalidOperationException(
                $"WSHORTEST needs a value of {property} on every {step.RelTableName} relationship it crosses.");
        var weight = TypeCoercionHelper.ToDouble(value);
        if (weight < 0)
            throw new InvalidOperationException($"WSHORTEST needs non-negative weights, but {property} is {weight}.");
        return weight;
    }

    private IEnumerable<(object NextId, string NextTableName, Main.EdgeKey Edge, Dictionary<string, object> Properties)> EnumerateNextSteps(
        string relTableName,
        Main.RelTableData relTable,
        object currentId,
        string currentTableName,
        ExecutionContext context)
    {
        var tx = context.Transaction;
        // Each listing says which way the edge is crossed: outgoing rows forward, incoming rows backward.
        // With a key shared across tables, one edge can appear in both listings of a node.
        IEnumerable<(KeyValuePair<Main.EdgeKey, Dictionary<string, object>> Row, bool Forward)> edges = _queryRel.Direction switch
        {
            ArrowDirection.LEFT => relTable.EnumerateIncomingRows(currentId, tx).Select(row => (row, false)),
            ArrowDirection.BOTH => EnumerateBothDirections(relTable, currentId, tx),
            _ => relTable.EnumerateOutgoingRows(currentId, tx).Select(row => (row, true))
        };

        foreach (var (kvp, crossesForward) in edges)
        {
            var edge = kvp.Key;
            if (!Equals(crossesForward ? edge.From : edge.To, currentId))
                continue;
            var nextId = crossesForward ? edge.To : edge.From;

            if ((_queryRel.InlineProperties.Count > 0 || _queryRel.InlinePropertyBag != null) &&
                !InlinePropertyMatcher.Matches(_queryRel.InlineProperties, _queryRel.InlinePropertyBag,
                    _database.NormalizeRelPropertiesForRead(relTableName, kvp.Value), context))
                continue;

            foreach (var nextTableName in ResolveNextTableNames(relTableName, currentTableName, crossesForward, nextId, tx))
            {
                if (edge.FromTableId.HasValue)
                {
                    var current = _database.Catalog.GetTableEntry(currentTableName)?.TableID;
                    var next = _database.Catalog.GetTableEntry(nextTableName)?.TableID;
                    bool forward = crossesForward && edge.FromTableId == current && edge.ToTableId == next;
                    bool backward = !crossesForward && edge.ToTableId == current && edge.FromTableId == next;
                    if (!forward && !backward) continue;
                }
                if (_queryRel.PerHopPredicate != null &&
                    !PassesPerHopPredicate(context, relTableName, kvp.Value, nextId, nextTableName, tx)) continue;
                yield return (nextId, nextTableName, edge, kvp.Value);
            }
        }
    }

    // Evaluates the variable-length per-hop predicate against a candidate edge (and the node it reaches),
    // binding the comprehension's edge variable (rr) and node variable (nn) into the evaluation context.
    private bool PassesPerHopPredicate(
        ExecutionContext context,
        string relTableName,
        Dictionary<string, object> rawEdgeProperties,
        object nextId, string nextTableName,
        BogDb.Core.Transaction.Transaction tx)
    {
        var edgeProperties = new Dictionary<string, object>(
            _database.NormalizeRelPropertiesForRead(relTableName, rawEdgeProperties))
        {
            ["_label"] = relTableName,
            ["_type"] = relTableName
        };

        var variables = context.CurrentVariableProperties ??= new Dictionary<string, Dictionary<string, object>>();

        // Scope the comprehension variables (rr, nn) to THIS evaluation only: bind them, evaluate, then
        // restore any prior binding of the same name. Without the restore, a comprehension variable that
        // shadows an outer variable would leak the per-hop value downstream and corrupt that variable's rows.
        var relKey = _queryRel.PerHopRelVariable!;
        var hadRel = variables.TryGetValue(relKey, out var priorRel);
        variables[relKey] = edgeProperties;

        var nodeKey = _queryRel.PerHopNodeVariable;
        var hasNodeKey = !string.IsNullOrEmpty(nodeKey);
        var hadNode = false;
        Dictionary<string, object>? priorNode = null;
        if (hasNodeKey)
        {
            hadNode = variables.TryGetValue(nodeKey!, out priorNode);
            if (TryResolveNode(nextId, new[] { nextTableName }, tx, out _, out var nodeProperties))
                variables[nodeKey!] = nodeProperties;
            else
                variables.Remove(nodeKey!); // landing node unresolved → nn.* is null, not a stale prior value
        }

        try
        {
            return ExpressionExecutionHelper.EvaluatePredicate(_queryRel.PerHopPredicate!, context);
        }
        finally
        {
            if (hadRel) variables[relKey] = priorRel!;
            else variables.Remove(relKey);

            if (hasNodeKey)
            {
                if (hadNode) variables[nodeKey!] = priorNode!;
                else variables.Remove(nodeKey!);
            }
        }
    }

    private static IEnumerable<(KeyValuePair<Main.EdgeKey, Dictionary<string, object>> Row, bool Forward)> EnumerateBothDirections(
        Main.RelTableData relTable,
        object nodeId,
        BogDb.Core.Transaction.Transaction tx)
    {
        foreach (var edge in relTable.EnumerateOutgoingRows(nodeId, tx))
            yield return (edge, true);
        foreach (var edge in relTable.EnumerateIncomingRows(nodeId, tx))
            if (!IsQualifiedSelfLoop(edge.Key))
                yield return (edge, false);
    }

    // A qualified self-loop is in both lists, so the outgoing pass already crossed it. Equal keys in
    // different tables are distinct nodes: A(1)->B(1) must also be crossed backwards from B(1).
    private static bool IsQualifiedSelfLoop(Main.EdgeKey key)
        => key.FromTableId.HasValue && key.FromTableId == key.ToTableId && Equals(key.From, key.To);

    private bool TryResolveNode(
        object nodeId,
        IReadOnlyList<string> candidateTableNames,
        BogDb.Core.Transaction.Transaction tx,
        out string actualTableName,
        out Dictionary<string, object> properties)
    {
        var tableNames = candidateTableNames.Count > 0
            ? candidateTableNames
            : (IReadOnlyList<string>)new List<string>(_database.NodeTables.Keys);
        var sawConfiguredCandidate = false;

        foreach (var tableName in tableNames)
        {
            if (!_database.NodeTables.TryGetValue(tableName, out var table))
                continue;
            sawConfiguredCandidate = true;
            if (!table.TryGetProperties(tx, nodeId, out var props) || props is null)
                continue;

            properties = _database.NormalizeNodePropertiesForRead(tableName, props);
            if (!properties.ContainsKey("id"))
                properties["id"] = nodeId;
            actualTableName = tableName;
            return true;
        }

        if (candidateTableNames.Count > 0 && !sawConfiguredCandidate)
        {
            actualTableName = candidateTableNames[0];
            properties = new Dictionary<string, object> { ["id"] = nodeId };
            return true;
        }

        actualTableName = string.Empty;
        properties = null!;
        return false;
    }

    private IEnumerable<string> ResolveNextTableNames(
        string relTableName,
        string currentTableName,
        bool crossesForward,
        object nextId,
        BogDb.Core.Transaction.Transaction tx)
    {
        // Connections are oriented in the direction of travel. Another node table may hold the
        // current key, so this edge can belong to a different node: follow it only through a
        // connection that leaves the current node's table.
        var candidateTableNames = new List<string>();
        var declared = false;
        foreach (var connection in _queryRel.AllowedConnections)
        {
            if (!string.Equals(connection.TableName, relTableName, System.StringComparison.OrdinalIgnoreCase))
                continue;
            declared = true;
            if (!string.Equals(connection.SrcTableName, currentTableName, System.StringComparison.OrdinalIgnoreCase))
                continue;
            if (!candidateTableNames.Contains(connection.DstTableName, System.StringComparer.OrdinalIgnoreCase))
                candidateTableNames.Add(connection.DstTableName);
        }

        var tableNamesToProbe = declared
            ? candidateTableNames
            : new List<string>(_database.NodeTables.Keys);
        var schema = (_database.Catalog.GetTableEntry(relTableName) as Catalog.RelGroupCatalogEntry)?.GetConnections();

        var yielded = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var tableName in tableNamesToProbe)
        {
            if (schema != null && !Crosses(schema, crossesForward, currentTableName, tableName))
                continue;
            if (!_database.NodeTables.TryGetValue(tableName, out var table))
                continue;
            if (!table.TryGetProperties(tx, nextId, out var props) || props is null)
                continue;
            if (yielded.Add(tableName))
                yield return tableName;
        }
    }

    // Connections admitted for an undirected hop run both ways, so check that the schema connects
    // these tables in the direction this edge is crossed.
    private static bool Crosses(IReadOnlyList<Catalog.RelConnection> schema, bool crossesForward,
        string currentTableName, string nextTableName)
    {
        var (from, to) = crossesForward ? (currentTableName, nextTableName) : (nextTableName, currentTableName);
        foreach (var connection in schema)
            if (string.Equals(connection.SrcTableName, from, System.StringComparison.OrdinalIgnoreCase) &&
                string.Equals(connection.DstTableName, to, System.StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    // A path carries the ids it crossed (_nodes, _rels) for internal checks, and the nodes and
    // relationships themselves (nodes, rels) for nodes(p), rels(p) and properties(nodes(p), 'k').
    private Dictionary<string, object?> BuildPathValue(ExecutionContext context, Dictionary<string, object> srcProps, FoundPath found)
    {
        var nodeIds = new List<object?>(found.Steps.Count + 1);
        nodeIds.Add(context.CurrentVariableIds!.TryGetValue(_queryRel.SrcNode.VariableName, out var sId) ? sId : context.CurrentNodeId);
        var nodes = new List<object?>(found.Steps.Count + 1) { srcProps };
        var rels = new List<object?>(found.Steps.Count);
        foreach (var step in found.Steps)
        {
            nodeIds.Add(step.NodeId);
            nodes.Add(TryResolveNode(step.NodeId, new[] { step.NodeTableName }, context.Transaction, out _, out var props)
                ? props : null);
            rels.Add(PathRelationship(_database, step.RelTableName, step.RelProperties));
        }

        var value = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["_nodes"] = nodeIds,
            ["_rels"] = found.Edges.Select(edge => (object?)edge).ToList(),
            ["_length"] = (long)found.Steps.Count,
            ["nodes"] = nodes,
            ["rels"] = rels
        };
        if (found.Cost is { } cost)
            value["_cost"] = cost;
        return value;
    }

    /// <summary>A relationship as path functions return it: its properties and its table.</summary>
    internal static Dictionary<string, object> PathRelationship(Main.BogDatabase database, string tableName, Dictionary<string, object> properties)
        => new(database.NormalizeRelPropertiesForRead(tableName, properties), StringComparer.OrdinalIgnoreCase)
        {
            ["_label"] = tableName,
            ["_type"] = tableName
        };
}
