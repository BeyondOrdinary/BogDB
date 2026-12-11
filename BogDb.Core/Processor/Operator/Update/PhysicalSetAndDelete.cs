using System;
using System.Collections.Generic;
using System.Linq;
using BogDb.Core.Binder;
using BogDb.Core.Catalog;
using BogDb.Core.Common;

namespace BogDb.Core.Processor.Operator.Update;

/// <summary>
/// Evaluates SET property assignments for nodes, supporting any RHS expression
/// (literal, arithmetic, function call, etc.) via ExpressionExecutionHelper.
/// </summary>
public sealed class PhysicalSetNodeProperty : PhysicalOperator
{
    private readonly Main.BogDatabase _database;
    private readonly List<Expression> _setItems;

    public PhysicalSetNodeProperty(
        Main.BogDatabase database,
        List<Expression> setItems,
        PhysicalOperator child,
        uint id)
        : base(PhysicalOperatorType.SET_NODE_PROPERTY, id)
    {
        _database = database;
        _setItems = setItems;
        Children.Add(child);
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        if (!Children[0].GetNextTuple(context))
            return false;

        foreach (var setItem in _setItems)
        {
            if (setItem is not BoundComparisonExpression comp ||
                comp.ExpressionType != ExpressionType.EQUALS)
                continue;

            if (comp.Left is VariableExpression variableExpr &&
                (variableExpr.QueryNode != null || variableExpr.DataType == LogicalTypeID.NODE))
            {
                ApplyPropertyBagReplacement(variableExpr, comp.Right, context);
                continue;
            }

            if (comp.Left is not PropertyExpression propExpr)
                continue;

            var varName = propExpr.NodeVariableName;
            var propName = propExpr.PropertyName;
            if (context.CurrentVariableIds?.TryGetValue(varName, out var boundId) == true && boundId == null)
                continue;
            var rawValue = ExpressionExecutionHelper.Evaluate(comp.Right, context);
            object? assignedValue = null;
            var owner = Main.NodeProperties.Owner(context, varName) ?? propExpr.TableName;

            if (context.CurrentVariableIds != null &&
                context.CurrentVariableIds.TryGetValue(varName, out var nodeId))
            {
                foreach (var (tableName, table) in _database.NodeTables)
                {
                    if (owner != null && !string.Equals(owner, tableName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var tableEntry = _database.Catalog.GetTableCatalogEntry(context.Transaction, tableName, useInternal: false);
                    var newValue = tableEntry != null && tableEntry.ContainsProperty(propName)
                        ? PropertyValueCoercion.CoercePropertyValue(tableEntry.GetProperty(propName), rawValue)
                        : TypeCoercionHelper.Normalize(rawValue);
                    if (table.SetProperty(context.Transaction, nodeId!, propName, newValue))
                    {
                        owner = tableName;
                        assignedValue = newValue;
                        _database.RefreshNodeIndexesForVisibleRow(
                            tableName,
                            context.Transaction,
                            nodeId!,
                            table);
                        break;
                    }
                }
            }

            if (context.CurrentVariableProperties != null &&
                context.CurrentVariableProperties.TryGetValue(varName, out var props))
            {
                var updatedProps = owner != null
                    ? new Main.NodeProperties(owner, props)
                    : new Dictionary<string, object>(props, StringComparer.OrdinalIgnoreCase);
                SetPropertyValues.Assign(updatedProps, propName, assignedValue);
                context.CurrentVariableProperties[varName] = updatedProps;
                if (ReferenceEquals(context.CurrentNodeProperties, props))
                    context.CurrentNodeProperties = updatedProps;
            }
            else if (context.CurrentNodeProperties != null)
            {
                var updatedProps = new Dictionary<string, object>(context.CurrentNodeProperties);
                SetPropertyValues.Assign(updatedProps, propName, assignedValue);
                context.CurrentNodeProperties = updatedProps;
            }
        }
        return true;
    }

    private void ApplyPropertyBagReplacement(VariableExpression variable, Expression propertyBagExpression, ExecutionContext context)
    {
        var varName = variable.VariableName;
        if (context.CurrentVariableIds == null ||
            !context.CurrentVariableIds.TryGetValue(varName, out var nodeId))
            return;

        var owner = Main.NodeProperties.Owner(context, varName);
        foreach (var (tableName, table) in _database.NodeTables)
        {
            if (owner != null && !string.Equals(owner, tableName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (variable.QueryNode?.TableNames is { Count: > 0 } names && !names.Contains(tableName, StringComparer.OrdinalIgnoreCase))
                continue;
            if (!table.TryGetProperties(context.Transaction, nodeId, out _))
                continue;

            var entry = _database.Catalog.GetTableCatalogEntry(context.Transaction, tableName, useInternal: false);
            var replacement = PrimaryKeyHelper.ReplaceProperties(entry, nodeId, propertyBagExpression, context);
            table.Upsert(context.Transaction, nodeId, replacement);
            _database.RefreshNodeIndexesForVisibleRow(tableName, context.Transaction, nodeId, table);
            var visible = new Main.NodeProperties(tableName, replacement);
            (context.CurrentVariableProperties ??= new())[varName] = visible;
            if (context.CurrentNodeId == null || Equals(context.CurrentNodeId, nodeId))
                context.CurrentNodeProperties = visible;
            return;
        }
    }
}

/// <summary>
/// Evaluates SET property assignments for relationships, including whole-bag replacement.
/// </summary>
public sealed class PhysicalSetRelProperty : PhysicalOperator
{
    private readonly Main.BogDatabase _database;
    private readonly List<Expression> _setItems;

    public PhysicalSetRelProperty(
        Main.BogDatabase database,
        List<Expression> setItems,
        PhysicalOperator child,
        uint id)
        : base(PhysicalOperatorType.SET_REL_PROPERTY, id)
    {
        _database = database;
        _setItems = setItems;
        Children.Add(child);
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        if (!Children[0].GetNextTuple(context))
            return false;

        foreach (var setItem in _setItems)
        {
            if (setItem is not BoundComparisonExpression comp ||
                comp.ExpressionType != ExpressionType.EQUALS)
                continue;

            if (comp.Left is VariableExpression variableExpr &&
                (variableExpr.QueryRel != null || variableExpr.DataType == LogicalTypeID.REL))
            {
                ApplyPropertyBagReplacement(variableExpr.VariableName, comp.Right, context);
                continue;
            }

            if (comp.Left is not PropertyExpression propExpr)
                continue;

            var varName = propExpr.NodeVariableName;
            var propName = propExpr.PropertyName;
            var rawValue = ExpressionExecutionHelper.Evaluate(comp.Right, context);
            object? newValue = TypeCoercionHelper.Normalize(rawValue);
            object? assignedValue = null;

            if (context.CurrentVariableIds != null &&
                context.CurrentVariableIds.TryGetValue(varName, out var edgeKeyObj) &&
                edgeKeyObj is Main.RelRowRef relRef)
            {
                if (_database.RelTables.TryGetValue(relRef.TableName, out var table))
                {
                    var tableEntry = _database.Catalog.GetTableCatalogEntry(context.Transaction, relRef.TableName, useInternal: false);
                    if (tableEntry != null && tableEntry.ContainsProperty(propName))
                        newValue = PropertyValueCoercion.CoercePropertyValue(tableEntry.GetProperty(propName), rawValue);
                    table.SetProperty(context.Transaction, relRef.RowIndex, propName, newValue);
                    assignedValue = newValue;
                }
            }
            else if (context.CurrentVariableIds != null &&
                     context.CurrentVariableIds.TryGetValue(varName, out edgeKeyObj) &&
                     edgeKeyObj is Main.EdgeKey edgeKey)
            {
                foreach (var (tableName, table) in _database.RelTables)
                {
                    var tableEntry = _database.Catalog.GetTableCatalogEntry(context.Transaction, tableName, useInternal: false);
                    var coercedValue = tableEntry != null && tableEntry.ContainsProperty(propName)
                        ? PropertyValueCoercion.CoercePropertyValue(tableEntry.GetProperty(propName), rawValue)
                        : newValue;
                    if (table.SetProperty(context.Transaction, edgeKey, propName, coercedValue))
                    {
                        assignedValue = coercedValue;
                        break;
                    }
                }
            }

            if (context.CurrentVariableProperties != null &&
                context.CurrentVariableProperties.TryGetValue(varName, out var props))
            {
                var updatedProps = new Dictionary<string, object>(props);
                SetPropertyValues.Assign(updatedProps, propName, assignedValue);
                context.CurrentVariableProperties[varName] = updatedProps;
            }
        }
        return true;
    }

    private void ApplyPropertyBagReplacement(string varName, Expression propertyBagExpression, ExecutionContext context)
    {
        if (context.CurrentVariableIds == null ||
            !context.CurrentVariableIds.TryGetValue(varName, out var edgeKeyObj) ||
            edgeKeyObj is null)
            return;

        var replacement = EvaluateRelPropertyBag(propertyBagExpression, context);
        if (edgeKeyObj is Main.RelRowRef relRef)
        {
            if (_database.RelTables.TryGetValue(relRef.TableName, out var refTable))
            {
                var tableEntry = _database.Catalog.GetTableCatalogEntry(context.Transaction, relRef.TableName, useInternal: false);
                replacement = PropertyValueCoercion.CoerceProperties(tableEntry, replacement);
                refTable.ReplaceRow(context.Transaction, relRef.RowIndex, replacement);
            }
        }
        else if (edgeKeyObj is Main.EdgeKey edgeKey)
        {
            foreach (var (tableName, table) in _database.RelTables)
            {
                if (!table.TryGetProperties(context.Transaction, edgeKey, out _))
                    continue;

                var tableEntry = _database.Catalog.GetTableCatalogEntry(context.Transaction, tableName, useInternal: false);
                replacement = PropertyValueCoercion.CoerceProperties(tableEntry, replacement);
                table.Upsert(context.Transaction, edgeKey, replacement);
                break;
            }
        }

        context.CurrentVariableProperties ??= new Dictionary<string, Dictionary<string, object>>();
        context.CurrentVariableProperties[varName] = new Dictionary<string, object>(replacement, StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, object> EvaluateRelPropertyBag(Expression propertyBagExpression, ExecutionContext context)
    {
        var raw = ExpressionExecutionHelper.Evaluate(propertyBagExpression, context);
        if (raw is not Dictionary<string, object> dict)
            throw new InvalidOperationException("SET property bag expressions must evaluate to a dictionary.");

        return dict.ToDictionary(
            kvp => kvp.Key,
            kvp => TypeCoercionHelper.Normalize(kvp.Value) ?? string.Empty,
            StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Deletes matched nodes from all node tables in the database.
/// Each delete expression is a variable expression whose value is the node ID.
/// Searches all NodeTables for the ID and removes it.
/// </summary>
public sealed class PhysicalDeleteNode : PhysicalOperator
{
    private readonly Main.BogDatabase _database;
    private readonly List<Expression> _deleteNodes;
    private readonly Dictionary<string, List<Main.BogDatabase.IncidentTable>> _incidentTables = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _detach;

    public PhysicalDeleteNode(
        Main.BogDatabase database,
        List<Expression> deleteNodes,
        PhysicalOperator child,
        uint id,
        bool detach = false)
        : base(PhysicalOperatorType.DELETE_NODE, id)
    {
        _database = database;
        _deleteNodes = deleteNodes;
        _detach = detach;
        Children.Add(child);
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        if (!Children[0].GetNextTuple(context))
            return false;

        foreach (var deleteExpr in _deleteNodes)
        {
            string varName = deleteExpr is VariableExpression varExpr
                ? varExpr.VariableName
                : deleteExpr.ToString() ?? "";

            if (string.IsNullOrEmpty(varName))
                continue;

            object? nodeId = null;
            context.CurrentVariableIds?.TryGetValue(varName, out nodeId);
            // An ANY-typed UNWIND or projection can supply a relationship at execution time.
            if (nodeId is Main.RelRowRef relationship)
            {
                PhysicalDeleteRel.RemoveRow(_database, context, relationship);
                continue;
            }
            if (nodeId == null)
            {
                if (context.CurrentScalarBindings?.GetValueOrDefault(varName) != null)
                    throw new InvalidOperationException($"DELETE requires a graph entity for '{varName}'.");
                continue;
            }

            var owner = Main.NodeProperties.Owner(context, varName);
            foreach (var (tableName, table) in _database.NodeTables)
            {
                if (owner != null && !string.Equals(tableName, owner, StringComparison.OrdinalIgnoreCase)) continue;
                if (!table.TryGetProperties(context.Transaction, nodeId, out _))
                    continue;

                // Remove index entries BEFORE deleting the row, while properties are still readable
                if (!_incidentTables.TryGetValue(tableName, out var incident))
                    _incidentTables[tableName] = incident = _database.GetIncidentTables(context.Transaction, tableName);
                // Kùzu parity: DELETE leaves relationships alone and refuses a node that still has
                // some. DETACH DELETE removes them with the node.
                if (!_detach)
                    foreach (var target in incident)
                        if (target.Table.HasIncident(context.Transaction, nodeId, target.NodeTableId, target.Outgoing, target.Incoming))
                            throw new InvalidOperationException(
                                $"Node {nodeId} in table {tableName} has connected relationships, which cannot be deleted. " +
                                "Delete the relationships first or use DETACH DELETE.");
                foreach (var target in incident)
                    target.Table.RemoveIncident(context.Transaction, nodeId, target.NodeTableId, target.Outgoing, target.Incoming);
                _database.RemoveNodeFromIndexes(tableName, context.Transaction, nodeId, table);
                table.Remove(context.Transaction, nodeId);
                break;
            }
        }
        return true;
    }
}

/// <summary>
/// Deletes matched relationship edges from all rel tables in the database.
/// </summary>
public sealed class PhysicalDeleteRel : PhysicalOperator
{
    private readonly Main.BogDatabase _database;
    private readonly List<Expression> _deleteRels;

    public PhysicalDeleteRel(
        Main.BogDatabase database,
        List<Expression> deleteRels,
        PhysicalOperator child,
        uint id)
        : base(PhysicalOperatorType.DELETE_REL, id)
    {
        _database = database;
        _deleteRels = deleteRels;
        Children.Add(child);
    }

    public override bool GetNextTuple(ExecutionContext context)
    {
        if (!Children[0].GetNextTuple(context))
            return false;

        foreach (var deleteExpr in _deleteRels)
        {
            string varName = deleteExpr is VariableExpression varExpr
                ? varExpr.VariableName
                : deleteExpr.ToString() ?? "";

            if (string.IsNullOrEmpty(varName))
                continue;

            object? edgeKey = null;
            context.CurrentVariableIds?.TryGetValue(varName, out edgeKey);
            if (edgeKey is Main.RelRowRef relRef)
            {
                RemoveRow(_database, context, relRef);
                continue;
            }

            if (edgeKey is not Main.EdgeKey key)
            {
                if (context.CurrentScalarBindings?.GetValueOrDefault(varName) != null)
                    throw new InvalidOperationException($"DELETE requires a graph entity for '{varName}'.");
                continue;
            }

            foreach (var table in _database.RelTables.Values)
            {
                if (table.Remove(context.Transaction, key))
                    break;
            }
        }
        return true;
    }

    internal static void RemoveRow(Main.BogDatabase database, ExecutionContext context, Main.RelRowRef row)
    {
        if (database.RelTables.TryGetValue(row.TableName, out var table))
            table.Remove(context.Transaction, row.RowIndex);
    }
}

internal static class SetPropertyValues
{
    /// <summary>
    /// Updates a row the statement carries forward. Property maps represent null by leaving the key
    /// out, so <c>SET n.p = NULL RETURN n.p</c> returns null rather than an empty string.
    /// </summary>
    internal static void Assign(Dictionary<string, object> properties, string name, object? value)
    {
        if (value is null) properties.Remove(name);
        else properties[name] = value;
    }
}
