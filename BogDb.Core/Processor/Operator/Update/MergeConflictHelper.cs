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
        out object? nodeId,
        out Dictionary<string, object>? existingProps)
    {
        string keyName = PrimaryKeyHelper.GetName(tableEntry) ?? "id";
        existingProps = null;
        nodeId = null;

        if (PrimaryKeyHelper.TryGetValue(tableEntry, properties, out var explicitId) &&
            table.TryGetProperties(context.Transaction, explicitId!, out var propsById) &&
            propsById != null)
        {
            if (!MatchesProperties(propsById, explicitId!))
                throw new InvalidOperationException(PrimaryKeyHelper.DuplicateKeyMessage(explicitId!));

            existingProps = new Dictionary<string, object>(propsById, StringComparer.OrdinalIgnoreCase)
            {
                [keyName] = explicitId
            };
            nodeId = explicitId;
            return true;
        }

        if (explicitId != null && table.IsStoragePrimaryKey(keyName))
        {
            foreach (var offset in table.LookupPrimaryKey(keyName, explicitId, context.Transaction))
            {
                if (table.TryGetByOffset(context.Transaction, offset, out var candidate, out var visible) &&
                    visible != null && MatchesProperties(visible, candidate))
                {
                    existingProps = new Dictionary<string, object>(visible, StringComparer.OrdinalIgnoreCase) { [keyName] = candidate };
                    nodeId = candidate;
                    return true;
                }
            }
            return false;
        }

        foreach (var (candidateNodeId, props) in table.EnumerateRows(context.Transaction))
        {
            if (!MatchesProperties(props, candidateNodeId))
                continue;

            existingProps = new Dictionary<string, object>(props, StringComparer.OrdinalIgnoreCase)
            {
                [keyName] = candidateNodeId
            };
            nodeId = candidateNodeId;
            return true;
        }

        return false;

        bool MatchesProperties(Dictionary<string, object> stored, object storageKey)
        {
            foreach (var (name, expected) in properties)
            {
                var actual = name.Equals(keyName, StringComparison.OrdinalIgnoreCase)
                    ? storageKey : stored.GetValueOrDefault(name);
                if (!StructuralValueComparer.AreEqual(actual, expected))
                    return false;
            }
            return true;
        }
    }
}
