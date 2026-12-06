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
            ExecuteMerge(context);
        }
        context.RestoreState(_results.Dequeue());
        return true;
    }

    private sealed record NodeInsert(string TableName, object Id, Dictionary<string, object> Properties);
    private sealed record EdgeBinding(string Variable, Main.RelTableData Table, Main.RelRowRef Row,
        Dictionary<string, object> Properties);
    private sealed record PatternMatch(ExecutionState State, List<NodeInsert> NewNodes, EdgeBinding[] Edges);

    private void ExecuteMerge(ExecutionContext context)
    {
        var matches = new List<PatternMatch>();
        PatternMatch? fallback = null;
        var selected = new EdgeBinding[_mergeGraph.GetNumQueryRels()];
        var used = new HashSet<Main.RelRowRef>();

        // Bind each prefix before evaluating the next relationship's expressions. Stage any
        // missing rows until all alternatives have been checked: a complete match wins.
        void Visit(int index, List<NodeInsert> newNodes, bool missingEdge)
        {
            if (index == selected.Length)
            {
                foreach (var node in _standaloneNodes)
                    ResolveNode(node, newNodes, context);
                var match = new PatternMatch(context.CaptureState(), newNodes, selected.ToArray());
                if (missingEdge || newNodes.Count != 0)
                    fallback ??= match;
                else
                    matches.Add(match);
                return;
            }

            var rel = _mergeGraph.GetQueryRel(index);
            var (from, source) = ResolveNode(rel.SrcNode, newNodes, context);
            var (to, target) = ResolveNode(rel.DstNode, newNodes, context);
            var (name, table) = ResolveRelTable(rel, source, target);
            var key = new Main.EdgeKey(from, to);
            var props = PropertyValueCoercion.CoerceProperties(ResolveRelCatalogEntry(rel), EvaluateRelInlineProperties(rel, context));
            var prefix = context.CaptureState();
            bool found = false;
            foreach (var (row, visible) in table.EnumerateOutgoingRowsWithRefs(name, from, context.Transaction))
            {
                if (row.EdgeKey != key || !MatchesRelProperties(visible, props) || !used.Add(row))
                    continue;
                found = true;
                selected[index] = new EdgeBinding(rel.VariableName, table, row, visible);
                BindRelContext(rel.VariableName, row, visible, context);
                Visit(index + 1, new List<NodeInsert>(newNodes), missingEdge);
                used.Remove(row);
                context.RestoreState(prefix);
                if (missingEdge || newNodes.Count != 0)
                    break;
            }
            if (!found && fallback == null && matches.Count == 0)
            {
                var proposed = new Main.RelRowRef(name, -1 - index, key);
                selected[index] = new EdgeBinding(rel.VariableName, table, proposed, props);
                BindRelContext(rel.VariableName, proposed, props, context);
                Visit(index + 1, newNodes, true);
            }
        }

        Visit(0, new List<NodeInsert>(), false);
        if (matches.Count == 0)
            ApplyMatch(fallback!, true, context);
        else
            foreach (var match in matches)
                ApplyMatch(match, false, context);
    }

    private void ApplyMatch(PatternMatch match, bool created, ExecutionContext context)
    {
        context.RestoreState(match.State);
        foreach (var node in match.NewNodes)
        {
            var table = _database.NodeTables[node.TableName];
            table.Upsert(context.Transaction, node.Id, node.Properties);
            _database.GraphLog.AppendNode(node.TableName, node.Id, node.Properties);
            _database.UpdateNodeIndexes(node.TableName, context.Transaction, node.Id, node.Properties, table);
        }

        // Earlier ON MATCH actions may have updated nodes or edges shared by multiple matches.
        if (match.State.CurrentVariableProperties is { } boundProperties && context.CurrentVariableIds != null)
        {
            foreach (var (variable, properties) in boundProperties)
            {
                if (properties is Main.NodeProperties node && context.CurrentVariableIds.TryGetValue(variable, out var id) &&
                    _database.NodeTables[node.TableName].TryGetProperties(context.Transaction, id, out var visible) && visible != null)
                    BindNodeContext(variable, id, new Main.NodeProperties(node.TableName, visible), context);
            }
        }
        var bindings = new Dictionary<string, (Main.RelRowRef, Main.RelTableData)>(StringComparer.OrdinalIgnoreCase);
        foreach (var edge in match.Edges)
        {
            var row = edge.Row;
            var props = edge.Properties;
            if (row.RowIndex < 0)
            {
                row = row with { RowIndex = edge.Table.Insert(context.Transaction, row.EdgeKey, props) };
                _database.GraphLog.AppendRelInsert(row.TableName, row.EdgeKey.From, row.EdgeKey.To, props);
            }
            else if (edge.Table.TryGetRowByIndex(context.Transaction, row.RowIndex, out _, out var visible) && visible != null)
                props = visible;

            BindRelContext(edge.Variable, row, props, context);
            bindings[edge.Variable] = (row, edge.Table);
        }
        ApplyActions(created, bindings, context);
        _results.Enqueue(context.CaptureState());
    }

    private (object NodeId, string TableName) ResolveNode(
        QueryNode node, List<NodeInsert> newNodes,
        ExecutionContext context)
    {
        if (context.CurrentVariableIds != null &&
            !string.IsNullOrEmpty(node.VariableName) &&
            context.CurrentVariableIds.TryGetValue(node.VariableName, out var existingId))
        {
            var existingTableName = Main.NodeProperties.Owner(context, node.VariableName) ?? ResolveNodeTableName(existingId, node.TableNames, context);
            if (newNodes.Any(node => node.TableName == existingTableName && Equals(node.Id, existingId)))
                return (existingId, existingTableName);
            if (!_database.NodeTables.TryGetValue(existingTableName, out var existingTable) ||
                !existingTable.TryGetProperties(context.Transaction, existingId, out var existingProps) ||
                existingProps == null)
            {
                throw new InvalidOperationException("MERGE endpoint node must be visible in its resolved table.");
            }

            var visibleProps = new Dictionary<string, object>(existingProps, StringComparer.OrdinalIgnoreCase);
            visibleProps[PrimaryKeyHelper.GetName(ResolveNodeCatalogEntry(existingTableName)) ?? "id"] = existingId;
            BindNodeContext(node.VariableName, existingId, new Main.NodeProperties(existingTableName, visibleProps), context);
            return (existingId, existingTableName);
        }

        var tableName = node.TableNames.Count > 0 ? node.TableNames[0] : string.Empty;
        if (string.IsNullOrEmpty(tableName) || !_database.NodeTables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException("MERGE endpoint node table must exist.");

        var nodeEntry = ResolveNodeCatalogEntry(tableName);
        var properties = PropertyValueCoercion.CoerceProperties(nodeEntry, EvaluateNodeInlineProperties(node, context));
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
            var proposed = newNodes.FirstOrDefault(node => node.TableName == tableName && MatchesRelProperties(node.Properties, properties));
            if (proposed == null)
            {
                nodeId = PrimaryKeyHelper.Resolve(nodeEntry, tableName, properties);
                if (newNodes.Any(node => node.TableName == tableName && Equals(node.Id, nodeId)))
                    throw new InvalidOperationException(PrimaryKeyHelper.DuplicateKeyMessage(nodeId));
                proposed = new NodeInsert(tableName, nodeId, properties);
                newNodes.Add(proposed);
            }
            nodeId = proposed.Id;
            visibleNodeProps = proposed.Properties;
        }

        BindNodeContext(node.VariableName, nodeId, new Main.NodeProperties(tableName, visibleNodeProps), context);
        return (nodeId, tableName);
    }

    private static Dictionary<string, object> EvaluateNodeInlineProperties(QueryNode node, ExecutionContext context)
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
                if (normalized is not null)
                    properties[key] = normalized;
            }
        }

        foreach (var (key, expression) in node.InlineProperties)
        {
            var normalized = TypeCoercionHelper.Normalize(ExpressionExecutionHelper.Evaluate(expression, context));
            if (normalized is not null)
                properties[key] = normalized;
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

    private static bool MatchesRelProperties(
        Dictionary<string, object> visibleProps,
        Dictionary<string, object> expectedProperties)
    {
        foreach (var (key, expectedValue) in expectedProperties)
        {
            var actual = visibleProps.TryGetValue(key, out var value) ? value : null;
            if (!StructuralValueComparer.AreEqual(actual, expectedValue))
                return false;
        }

        return true;
    }

    private void ApplyActions(
        bool created,
        IReadOnlyDictionary<string, (Main.RelRowRef RelRef, Main.RelTableData Table)> mergedRels,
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

                if (comp.Left is VariableExpression variableExpr)
                {
                    if (variableExpr.QueryRel != null || variableExpr.DataType == LogicalTypeID.REL)
                    {
                        ApplyRelPropertyBagReplacement(variableExpr.VariableName, comp.Right, mergedRels, context);
                        continue;
                    }

                    if (variableExpr.QueryNode != null || variableExpr.DataType == LogicalTypeID.NODE)
                    {
                        ApplyNodePropertyBagReplacement(variableExpr, comp.Right, context);
                        continue;
                    }
                }

                if (comp.Left is not PropertyExpression propertyExpr)
                    continue;

                var value = TypeCoercionHelper.Normalize(ExpressionExecutionHelper.Evaluate(comp.Right, context));
                ApplyPropertyAssignment(propertyExpr, value, mergedRels, context);
            }
        }
    }

    private void ApplyPropertyAssignment(
        PropertyExpression property,
        object? value,
        IReadOnlyDictionary<string, (Main.RelRowRef RelRef, Main.RelTableData Table)> mergedRels,
        ExecutionContext context)
    {
        string variableName = property.NodeVariableName;
        string propertyName = property.PropertyName;
        if (mergedRels.TryGetValue(variableName, out var relState))
        {
            var relEntry = ResolveRelCatalogEntry(variableName);
            var assignedValue = relEntry != null && relEntry.ContainsProperty(propertyName)
                ? PropertyValueCoercion.CoercePropertyValue(relEntry.GetProperty(propertyName), value)
                : value;
            relState.Table.SetProperty(context.Transaction, relState.RelRef.RowIndex, propertyName, assignedValue);
            UpdateVisibleRelProperty(variableName, propertyName, assignedValue, context);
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
                UpdateVisibleNodeProperty(tableName, variableName, propertyName, assignedValue, context);
                return;
            }
        }
    }

    private void ApplyRelPropertyBagReplacement(
        string variableName,
        Expression propertyBagExpression,
        IReadOnlyDictionary<string, (Main.RelRowRef RelRef, Main.RelTableData Table)> mergedRels,
        ExecutionContext context)
    {
        if (!mergedRels.TryGetValue(variableName, out var relState))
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
        var replacement = PropertyValueCoercion.CoerceProperties(ResolveRelCatalogEntry(variableName), normalized);

        relState.Table.ReplaceRow(context.Transaction, relState.RelRef.RowIndex, replacement);
        context.CurrentVariableProperties ??= new Dictionary<string, Dictionary<string, object>>();
        context.CurrentVariableProperties[variableName] = new Dictionary<string, object>(replacement, StringComparer.OrdinalIgnoreCase);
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
            context.CurrentVariableProperties ??= new Dictionary<string, Dictionary<string, object>>();
            context.CurrentVariableProperties[variableName] = new Main.NodeProperties(tableName, coercedReplacement);
            return;
        }
    }

    private NodeTableCatalogEntry? ResolveNodeCatalogEntry(string tableName)
    {
        return _database.Catalog.GetTableCatalogEntry(null, tableName, useInternal: false) as NodeTableCatalogEntry;
    }

    private RelGroupCatalogEntry? ResolveRelCatalogEntry(QueryRel rel)
    {
        if (rel.TableNames.Count == 0)
            return null;

        return _database.Catalog.GetTableCatalogEntry(null, rel.TableNames[0], useInternal: false) as RelGroupCatalogEntry;
    }

    private RelGroupCatalogEntry? ResolveRelCatalogEntry(string variableName)
    {
        foreach (var rel in _mergeGraph.GetQueryRels())
        {
            if (string.Equals(rel.VariableName, variableName, StringComparison.OrdinalIgnoreCase))
                return ResolveRelCatalogEntry(rel);
        }

        return null;
    }

    private static void UpdateVisibleRelProperty(
        string variableName,
        string propertyName,
        object? value,
        ExecutionContext context)
    {
        if (context.CurrentVariableProperties == null ||
            !context.CurrentVariableProperties.TryGetValue(variableName, out var props))
            return;

        var updated = new Dictionary<string, object>(props, StringComparer.OrdinalIgnoreCase);
        if (value is null)
            updated.Remove(propertyName);
        else
            updated[propertyName] = value;
        context.CurrentVariableProperties[variableName] = updated;
    }

    private static void UpdateVisibleNodeProperty(
        string tableName,
        string variableName,
        string propertyName,
        object? value,
        ExecutionContext context)
    {
        if (context.CurrentVariableProperties != null &&
            context.CurrentVariableProperties.TryGetValue(variableName, out var props))
        {
            var updated = new Main.NodeProperties(tableName, props);
            if (value is null)
                updated.Remove(propertyName);
            else
                updated[propertyName] = value;
            context.CurrentVariableProperties[variableName] = updated;
            if (context.CurrentNodeId != null &&
                context.CurrentVariableIds != null &&
                context.CurrentVariableIds.TryGetValue(variableName, out var currentNodeId) &&
                Equals(context.CurrentNodeId, currentNodeId))
            {
                context.CurrentNodeProperties = updated;
            }
        }
    }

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
