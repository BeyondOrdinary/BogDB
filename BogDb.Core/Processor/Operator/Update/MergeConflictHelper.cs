using System;
using System.Collections.Generic;
using BogDb.Core.Common;

namespace BogDb.Core.Processor.Operator.Update;

internal static class MergeConflictHelper
{
    internal static bool TryFindExistingNodeIdOrThrow(
        Main.NodeTableData table,
        Catalog.TableCatalogEntry? tableEntry,
        Dictionary<string, object> properties,
        ExecutionContext context,
        Func<Dictionary<string, object>, Dictionary<string, object>, object, bool> matchesProperties,
        out object? nodeId,
        out Dictionary<string, object>? existingProps)
    {
        existingProps = null;
        nodeId = null;

        if (PrimaryKeyHelper.TryGetValue(tableEntry, properties, out var explicitId) &&
            table.TryGetProperties(context.Transaction, explicitId!, out var propsById) &&
            propsById != null)
        {
            if (!matchesProperties(propsById, properties, explicitId!))
                throw new InvalidOperationException(PrimaryKeyHelper.DuplicateKeyMessage(explicitId!));

            existingProps = new Dictionary<string, object>(propsById, StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = explicitId
            };
            nodeId = explicitId;
            return true;
        }

        foreach (var (candidateNodeId, props) in table.EnumerateRows(context.Transaction))
        {
            if (!matchesProperties(props, properties, candidateNodeId))
                continue;

            existingProps = new Dictionary<string, object>(props, StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = candidateNodeId
            };
            nodeId = candidateNodeId;
            return true;
        }

        return false;
    }
}
