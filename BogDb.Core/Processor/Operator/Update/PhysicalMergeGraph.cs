using System;
using System.Collections.Generic;
using System.Linq;
using BogDb.Core.Binder;
using BogDb.Core.Catalog;
using BogDb.Core.Common;

namespace BogDb.Core.Processor.Operator.Update;

public class PhysicalMergeGraph : PhysicalOperator
{
    private readonly Main.BogDatabase _database;
    private readonly QueryGraph _mergeGraph;
    private readonly IReadOnlyList<QueryNode> _standaloneNodes;
    private readonly IReadOnlyList<BoundMergeAction> _actions;
    private readonly Queue<ExecutionState> _results = new();
    private ExecutionState? _input;
    private bool _created;

    public PhysicalMergeGraph(
        Main.BogDatabase database,
        QueryGraph mergeGraph,
        IReadOnlyList<BoundMergeAction> actions,
        PhysicalOperator? child,
        uint id)
        : this(database, mergeGraph, actions, child, id, PhysicalOperatorType.MERGE_GRAPH) { }

    private protected PhysicalMergeGraph(Main.BogDatabase database, QueryGraph mergeGraph,
        IReadOnlyList<BoundMergeAction> actions, PhysicalOperator? child, uint id, PhysicalOperatorType type)
        : base(type, id)
    {
        _database = database;
        _mergeGraph = mergeGraph;
        var endpoints = mergeGraph.GetQueryRels().SelectMany(rel => new[] { rel.SrcNode, rel.DstNode });
        _standaloneNodes = mergeGraph.GetQueryNodes().Except(endpoints).ToList();
        _actions = actions;
        if (child != null)
            Children.Add(child);
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        if (_results.Count == 0)
        {
            if (_input != null)
            {
                if (Children.Count == 0)
                    return false;
                context.RestoreState(_input);
            }
            if (Children.Count > 0 && !Children[0].GetNextTuple(context))
                return false;
            _input = context.CaptureState();
            FindMatches(0, new HashSet<Main.RelRowRef>(), context);
            _created = _results.Count == 0;
            if (_created)
            {
                context.RestoreState(_input);
                CreatePattern(context);
                _results.Enqueue(context.CaptureState());
            }
        }

        context.RestoreState(_results.Dequeue());
        RefreshBindings(context);
        ApplyActions(_created, context);
        return true;
    }

    private void FindMatches(int index, HashSet<Main.RelRowRef> used, ExecutionContext context)
    {
        var prefix = context.CaptureState();
        if (index >= _mergeGraph.GetNumQueryRels())
        {
            int standalone = index - _mergeGraph.GetNumQueryRels();
            if (standalone == _standaloneNodes.Count)
            {
                _results.Enqueue(prefix);
                return;
            }

            var node = _standaloneNodes[standalone];
            foreach (var candidate in MatchNodes(node, null, context))
            {
                BindNodeContext(node.VariableName, candidate.Id, candidate.Properties, context);
                FindMatches(index + 1, used, context);
                context.RestoreState(prefix);
            }
            return;
        }

        var rel = _mergeGraph.GetQueryRel(index);
        var boundEdge = context.CurrentVariableIds?.GetValueOrDefault(rel.VariableName);
        foreach (var source in MatchNodes(rel.SrcNode, null, context))
        {
            BindNodeContext(rel.SrcNode.VariableName, source.Id, source.Properties, context);
            var sourceState = context.CaptureState();
            foreach (var name in rel.TableNames)
            {
                if (!_database.RelTables.TryGetValue(name, out var table))
                    continue;
                foreach (var (row, visible, targetId, reverse) in AdjacentEdges(rel, name, table, source.Id, context))
                {
                    if ((boundEdge != null && !Equals(boundEdge, row)) || !used.Add(row))
                        continue;
                    foreach (var target in MatchNodes(rel.DstNode, targetId, context))
                    {
                        var fromTable = reverse ? target.Properties.TableName : source.Properties.TableName;
                        var toTable = reverse ? source.Properties.TableName : target.Properties.TableName;
                        if (row.EdgeKey.FromTableId.HasValue &&
                            (row.EdgeKey.FromTableId != _database.Catalog.GetTableEntry(fromTable)?.TableID ||
                             row.EdgeKey.ToTableId != _database.Catalog.GetTableEntry(toTable)?.TableID)) continue;
                        if (!rel.IsConnectionAllowed(name, source.Properties.TableName, target.Properties.TableName))
                            continue;
                        BindNodeContext(rel.DstNode.VariableName, target.Id, target.Properties, context);
                        var expected = PropertyValueCoercion.CoerceProperties(
                            ResolveRelCatalogEntry(name), EvaluateRelInlineProperties(rel, context));
                        if (MatchesProperties(visible, expected))
                        {
                            BindRelContext(rel.VariableName, row, visible, context);
                            FindMatches(index + 1, used, context);
                        }
                        context.RestoreState(sourceState);
                    }
                    used.Remove(row);
                }
            }
            context.RestoreState(prefix);
        }
    }

    private static IEnumerable<(Main.RelRowRef Row, Dictionary<string, object> Properties, object Target, bool Reverse)> AdjacentEdges(
        QueryRel rel, string name, Main.RelTableData table, object source, ExecutionContext context)
    {
        if (rel.Direction != Parser.ArrowDirection.LEFT)
            foreach (var (row, props) in table.EnumerateOutgoingRowsWithRefs(name, source, context.Transaction))
                yield return (row, props, row.EdgeKey.To, false);
        if (rel.Direction != Parser.ArrowDirection.RIGHT)
            foreach (var (row, props) in table.EnumerateIncomingRowsWithRefs(name, source, context.Transaction))
                if (rel.Direction == Parser.ArrowDirection.LEFT || !Equals(row.EdgeKey.StoredFrom, row.EdgeKey.StoredTo))
                    yield return (row, props, row.EdgeKey.From, true);
    }

    private IEnumerable<(object Id, Main.NodeProperties Properties)> MatchNodes(
        QueryNode node, object? requiredId, ExecutionContext context)
    {
        var boundId = context.CurrentVariableIds?.GetValueOrDefault(node.VariableName);
        if (requiredId != null && boundId != null && !Equals(requiredId, boundId))
            yield break;
        var owner = Main.NodeProperties.Owner(context, node.VariableName);
        foreach (var name in node.TableNames)
        {
            if (owner != null && !string.Equals(owner, name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!_database.NodeTables.TryGetValue(name, out var table))
                continue;
            var entry = ResolveNodeCatalogEntry(name);
            var props = boundId == null
                ? PropertyValueCoercion.CoerceProperties(entry, EvaluateNodeInlineProperties(node, context, entry))
                : new Dictionary<string, object>();
            PrimaryKeyHelper.TryGetValue(entry, props, out var key);
            var id = boundId ?? requiredId ?? key;
            if (id != null)
            {
                if (table.TryGetProperties(context.Transaction, id, out var visible) && visible != null &&
                    MatchesProperties(visible, props, PrimaryKeyHelper.GetName(entry) ?? "id", id))
                    yield return (id, NodeProperties(name, id, visible));
                continue;
            }
            foreach (var (candidate, visible) in table.EnumerateRows(context.Transaction))
                if (MatchesProperties(visible, props, PrimaryKeyHelper.GetName(entry) ?? "id", candidate))
                    yield return (candidate, NodeProperties(name, candidate, visible));
        }
    }

    private void CreatePattern(ExecutionContext context)
    {
        foreach (var rel in _mergeGraph.GetQueryRels())
        {
            var (from, source) = ResolveNode(rel.SrcNode, context);
            var (to, target) = ResolveNode(rel.DstNode, context);
            var (name, table) = ResolveRelTable(rel, source, target);
            var key = rel.Direction == Parser.ArrowDirection.LEFT
                ? _database.MakeEdgeKey(context.Transaction, name, target, to, source, from)
                : _database.MakeEdgeKey(context.Transaction, name, source, from, target, to);
            if (context.CurrentVariableIds?.GetValueOrDefault(rel.VariableName) is Main.RelRowRef bound)
            {
                if (bound.TableName != name || bound.EdgeKey != key)
                    throw new InvalidOperationException("Bound relationship does not connect the MERGE endpoints.");
                continue;
            }

            var relEntry = ResolveRelCatalogEntry(name);
            var props = PropertyValueCoercion.CoerceProperties(relEntry, EvaluateRelInlineProperties(rel, context));
            CatalogDefaults.Apply(relEntry, props);
            int row = table.Insert(context.Transaction, key, props);
            _database.GraphLog.AppendRelInsert(name, key.StoredFrom, key.StoredTo, props);
            BindRelContext(rel.VariableName, new Main.RelRowRef(name, row, key), props, context);
        }
        foreach (var node in _standaloneNodes)
            ResolveNode(node, context);
    }

    private void RefreshBindings(ExecutionContext context)
    {
        if (context.CurrentVariableIds == null || context.CurrentVariableProperties == null)
            return;
        // Matches are selected before any actions run. Read the current properties only
        // when emitting each row, so subsequent matches see writes by downstream clauses.
        foreach (var (variable, id) in context.CurrentVariableIds)
        {
            if (id is Main.RelRowRef row && _database.RelTables[row.TableName].TryGetRowByIndex(
                context.Transaction, row.RowIndex, out _, out var edgeProps) && edgeProps != null)
            {
                context.CurrentVariableProperties[variable] = new Dictionary<string, object>(edgeProps, StringComparer.OrdinalIgnoreCase)
                {
                    ["_label"] = row.TableName,
                    ["_type"] = row.TableName
                };
            }
            else if (Main.NodeProperties.Owner(context, variable) is string name &&
                _database.NodeTables[name].TryGetProperties(context.Transaction, id, out var nodeProps) && nodeProps != null)
            {
                var fresh = NodeProperties(name, id, nodeProps);
                if (ReferenceEquals(context.CurrentNodeProperties, context.CurrentVariableProperties[variable]))
                    context.CurrentNodeProperties = fresh;
                context.CurrentVariableProperties[variable] = fresh;
            }
        }
    }

    private (object NodeId, string TableName) ResolveNode(QueryNode node, ExecutionContext context)
    {
        if (context.CurrentVariableIds != null &&
            !string.IsNullOrEmpty(node.VariableName) &&
            context.CurrentVariableIds.TryGetValue(node.VariableName, out var existingId))
        {
            var existingTableName = Main.NodeProperties.Owner(context, node.VariableName) ?? ResolveNodeTableName(existingId, node.TableNames, context);
            if (!_database.NodeTables.TryGetValue(existingTableName, out var existingTable) ||
                !existingTable.TryGetProperties(context.Transaction, existingId, out var existingProps) ||
                existingProps == null)
            {
                throw new InvalidOperationException("MERGE endpoint node must be visible in its resolved table.");
            }

            BindNodeContext(node.VariableName, existingId, NodeProperties(existingTableName, existingId, existingProps), context);
            return (existingId, existingTableName);
        }

        var tableName = node.TableNames.Count > 0 ? node.TableNames[0] : string.Empty;
        if (string.IsNullOrEmpty(tableName) || !_database.NodeTables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException("MERGE endpoint node table must exist.");

        var nodeEntry = ResolveNodeCatalogEntry(tableName);
        var properties = PropertyValueCoercion.CoerceProperties(nodeEntry, EvaluateNodeInlineProperties(node, context, nodeEntry));
        var foundId = TryFindExistingNodeId(table, nodeEntry, properties, context, out var existingNodeProps);

        object nodeId;
        Dictionary<string, object> visibleNodeProps;
        if (foundId != null)
        {
            nodeId = foundId;
            visibleNodeProps = existingNodeProps ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            CatalogDefaults.Apply(nodeEntry, properties);
            nodeId = PrimaryKeyHelper.Resolve(nodeEntry, tableName, properties, table, context.Transaction);
            table.Upsert(context.Transaction, nodeId, properties);
            _database.GraphLog.AppendNode(tableName, nodeId, properties);
            _database.UpdateNodeIndexes(tableName, context.Transaction, nodeId, properties, table);
            visibleNodeProps = properties;
        }

        BindNodeContext(node.VariableName, nodeId, new Main.NodeProperties(tableName, visibleNodeProps), context);
        return (nodeId, tableName);
    }

    private static Dictionary<string, object> EvaluateNodeInlineProperties(QueryNode node, ExecutionContext context, Catalog.TableCatalogEntry? entry)
    {
        var properties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        if (node.InlinePropertyBag != null)
        {
            var propertyBag = ExpressionExecutionHelper.Evaluate(node.InlinePropertyBag, context);
            if (propertyBag is not Dictionary<string, object> dict)
                throw new InvalidOperationException("MERGE endpoint property bag expressions must evaluate to a dictionary.");

            foreach (var (key, value) in dict)
            {
                var normalized = TypeCoercionHelper.Normalize(value);
                PrimaryKeyHelper.AddSuppliedProperty(properties, entry, key, normalized);
            }
        }

        foreach (var (key, expression) in node.InlineProperties)
        {
            var normalized = TypeCoercionHelper.Normalize(ExpressionExecutionHelper.Evaluate(expression, context));
            PrimaryKeyHelper.AddSuppliedProperty(properties, entry, key, normalized);
        }

        return properties;
    }

    private static Dictionary<string, object> EvaluateRelInlineProperties(QueryRel rel, ExecutionContext context)
    {
        var properties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        if (rel.InlinePropertyBag != null)
        {
            var propertyBag = ExpressionExecutionHelper.Evaluate(rel.InlinePropertyBag, context);
            if (propertyBag is not Dictionary<string, object> dict)
                throw new InvalidOperationException("MERGE relationship property bag expressions must evaluate to a dictionary.");

            foreach (var (key, value) in dict)
            {
                var normalized = TypeCoercionHelper.Normalize(value);
                if (normalized is not null)
                    properties[key] = normalized;
            }
        }

        foreach (var (key, expression) in rel.InlineProperties)
        {
            var normalized = TypeCoercionHelper.Normalize(ExpressionExecutionHelper.Evaluate(expression, context));
            if (normalized is not null)
                properties[key] = normalized;
        }

        return properties;
    }

    private string ResolveNodeTableName(
        object nodeId,
        IReadOnlyList<string> candidateTableNames,
        ExecutionContext context)
    {
        var tableNames = candidateTableNames.Count > 0
            ? candidateTableNames
            : (IReadOnlyList<string>)new List<string>(_database.NodeTables.Keys);

        foreach (var tableName in tableNames)
        {
            if (_database.NodeTables.TryGetValue(tableName, out var table) &&
                table.TryGetProperties(context.Transaction, nodeId, out _))
            {
                return tableName;
            }
        }

        throw new InvalidOperationException($"Could not resolve bound node {nodeId} to an eligible endpoint table for MERGE.");
    }

    private static object? TryFindExistingNodeId(
        Main.NodeTableData table,
        Catalog.TableCatalogEntry? tableEntry,
        Dictionary<string, object> properties,
        ExecutionContext context,
        out Dictionary<string, object>? existingProps)
    {
        return MergeConflictHelper.TryFindExistingNodeIdOrThrow(
            table,
            tableEntry,
            properties,
            context,
            out var nodeId,
            out existingProps)
            ? nodeId
            : null;
    }

    private (string TableName, Main.RelTableData Table) ResolveRelTable(QueryRel rel, string actualSrcTable, string actualDstTable)
    {
        var candidateTableNames = rel.TableNames.Count > 0
            ? rel.TableNames
            : (IReadOnlyList<string>)new List<string>(_database.RelTables.Keys);

        foreach (var tableName in candidateTableNames)
        {
            if (!rel.IsConnectionAllowed(tableName, actualSrcTable, actualDstTable))
                continue;

            if (_database.RelTables.TryGetValue(tableName, out var table))
                return (tableName, table);
        }

        throw new InvalidOperationException("MERGE relationship table must exist and accept the resolved endpoint tables.");
    }

    private Main.NodeProperties NodeProperties(string table, object id, Dictionary<string, object> properties)
    {
        var visible = new Main.NodeProperties(table, properties);
        visible[PrimaryKeyHelper.GetName(ResolveNodeCatalogEntry(table)) ?? "id"] = id;
        return visible;
    }

    private static bool MatchesProperties(
        Dictionary<string, object> visibleProps,
        Dictionary<string, object> expectedProperties, string? primaryKey = null, object? id = null)
    {
        foreach (var (key, expectedValue) in expectedProperties)
        {
            var actual = string.Equals(key, primaryKey, StringComparison.OrdinalIgnoreCase) ? id : visibleProps.GetValueOrDefault(key);
            if (!StructuralValueComparer.AreEqual(actual, expectedValue))
                return false;
        }

        return true;
    }

    private void ApplyActions(
        bool created,
        ExecutionContext context)
    {
        foreach (var action in _actions)
        {
            if (created == action.IsOnMatch)
                continue;

            foreach (var setItem in action.SetClause.SetItems)
            {
                if (setItem is not BoundComparisonExpression comp || comp.ExpressionType != ExpressionType.EQUALS)
                    continue;

                if (comp.Left is VariableExpression variable)
                {
                    if (variable.QueryRel != null || variable.DataType == LogicalTypeID.REL)
                        ApplyRelPropertyBagReplacement(variable.VariableName, comp.Right, context);
                    else if (variable.QueryNode != null || variable.DataType == LogicalTypeID.NODE)
                        ApplyNodePropertyBagReplacement(variable, comp.Right, context);
                }
                else if (comp.Left is PropertyExpression property)
                {
                    var value = TypeCoercionHelper.Normalize(ExpressionExecutionHelper.Evaluate(comp.Right, context));
                    ApplyPropertyAssignment(property, value, context);
                }
                // Two variables can identify the same row. Subsequent SET items and
                // projections must observe this assignment through either variable.
                RefreshBindings(context);
            }
        }
    }

    private void ApplyPropertyAssignment(
        PropertyExpression property,
        object? value,
        ExecutionContext context)
    {
        string variableName = property.NodeVariableName;
        string propertyName = property.PropertyName;
        if (context.CurrentVariableIds?.GetValueOrDefault(variableName) is Main.RelRowRef row)
        {
            var relEntry = ResolveRelCatalogEntry(row.TableName);
            var assignedValue = relEntry != null && relEntry.ContainsProperty(propertyName)
                ? PropertyValueCoercion.CoercePropertyValue(relEntry.GetProperty(propertyName), value)
                : value;
            _database.RelTables[row.TableName].SetProperty(context.Transaction, row.RowIndex, propertyName, assignedValue);
            return;
        }

        if (context.CurrentVariableIds != null &&
            context.CurrentVariableIds.TryGetValue(variableName, out var nodeId))
        {
            var owner = Main.NodeProperties.Owner(context, variableName) ?? property.TableName;
            foreach (var (tableName, nodeTable) in _database.NodeTables)
            {
                if (owner != null && !string.Equals(owner, tableName, StringComparison.OrdinalIgnoreCase))
                    continue;
                var nodeEntry = ResolveNodeCatalogEntry(tableName);
                var assignedValue = nodeEntry != null && nodeEntry.ContainsProperty(propertyName)
                    ? PropertyValueCoercion.CoercePropertyValue(nodeEntry.GetProperty(propertyName), value)
                    : value;
                if (!nodeTable.SetProperty(context.Transaction, nodeId, propertyName, assignedValue))
                    continue;

                _database.RefreshNodeIndexesForVisibleRow(tableName, context.Transaction, nodeId, nodeTable);
                return;
            }
        }
    }

    private void ApplyRelPropertyBagReplacement(
        string variableName,
        Expression propertyBagExpression,
        ExecutionContext context)
    {
        if (context.CurrentVariableIds?.GetValueOrDefault(variableName) is not Main.RelRowRef row)
            return;

        var raw = ExpressionExecutionHelper.Evaluate(propertyBagExpression, context);
        if (raw is not Dictionary<string, object> dict)
            throw new InvalidOperationException("MERGE SET relationship property bag expressions must evaluate to a dictionary.");

        var normalized = dict.ToDictionary(
            kvp => kvp.Key,
            kvp => TypeCoercionHelper.Normalize(kvp.Value),
            StringComparer.OrdinalIgnoreCase)
            .Where(kvp => kvp.Value is not null)
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value!, StringComparer.OrdinalIgnoreCase);
        var replacement = PropertyValueCoercion.CoerceProperties(ResolveRelCatalogEntry(row.TableName), normalized);

        _database.RelTables[row.TableName].ReplaceRow(context.Transaction, row.RowIndex, replacement);
    }

    private void ApplyNodePropertyBagReplacement(
        VariableExpression variable,
        Expression propertyBagExpression,
        ExecutionContext context)
    {
        var variableName = variable.VariableName;
        if (context.CurrentVariableIds == null ||
            !context.CurrentVariableIds.TryGetValue(variableName, out var nodeId))
            return;

        foreach (var (tableName, table) in _database.NodeTables)
        {
            var owner = Main.NodeProperties.Owner(context, variableName);
            if (owner != null && !string.Equals(owner, tableName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (variable.QueryNode?.TableNames is { Count: > 0 } names && !names.Contains(tableName, StringComparer.OrdinalIgnoreCase))
                continue;
            if (!table.TryGetProperties(context.Transaction, nodeId, out _))
                continue;

            var coercedReplacement = PrimaryKeyHelper.ReplaceProperties(ResolveNodeCatalogEntry(tableName), nodeId, propertyBagExpression, context);
            table.Upsert(context.Transaction, nodeId, coercedReplacement);
            _database.RefreshNodeIndexesForVisibleRow(tableName, context.Transaction, nodeId, table);
            return;
        }
    }

    private NodeTableCatalogEntry? ResolveNodeCatalogEntry(string tableName)
    {
        return _database.Catalog.GetTableCatalogEntry(null, tableName, useInternal: false) as NodeTableCatalogEntry;
    }

    private RelGroupCatalogEntry? ResolveRelCatalogEntry(string tableName)
        => _database.Catalog.GetTableCatalogEntry(null, tableName, useInternal: false) as RelGroupCatalogEntry;

    private static void BindNodeContext(
        string variableName,
        object nodeId,
        Dictionary<string, object> props,
        ExecutionContext context)
    {
        context.CurrentNodeId = nodeId;
        context.CurrentNodeProperties = props;
        context.CurrentVariableIds ??= new Dictionary<string, object>();
        context.CurrentVariableProperties ??= new Dictionary<string, Dictionary<string, object>>();
        if (!string.IsNullOrEmpty(variableName))
        {
            context.CurrentVariableIds[variableName] = nodeId;
            context.CurrentVariableProperties[variableName] = props;
        }
        context.CurrentProjectionRow = null;
    }

    private static void BindRelContext(
        string variableName,
        Main.RelRowRef relRef,
        Dictionary<string, object> props,
        ExecutionContext context)
    {
        context.CurrentVariableIds ??= new Dictionary<string, object>();
        context.CurrentVariableProperties ??= new Dictionary<string, Dictionary<string, object>>();
        if (!string.IsNullOrEmpty(variableName))
        {
            context.CurrentVariableIds[variableName] = relRef;
            context.CurrentVariableProperties[variableName] = props;
        }
        context.CurrentProjectionRow = null;
    }
}
