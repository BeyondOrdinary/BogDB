using BogDb.Core.Catalog;
using BogDb.Core.Common;
using BogDb.Core.Main;

namespace BogDb.Core.GraphDataScience;

/// <summary>A node's declared primary key and owning table. Resolve it again for each new snapshot.</summary>
public sealed record GdsNodeKey(string TableName, object PrimaryKey);

internal static class GdsNodeKeys
{
    internal static IEnumerable<(uint Id, uint Ordinal, string Name, NodeTableData Table)> Tables(
        Dictionary<string, NodeTableData> tables, Catalog.Catalog? catalog, Transaction.Transaction? tx)
    {
        uint ordinal = 0;
        foreach (var (name, table) in tables)
        {
            var oid = catalog?.GetTableCatalogEntry(tx, name)?.TableID;
            uint id = catalog == null ? ordinal : oid is <= uint.MaxValue ? (uint)oid.Value : uint.MaxValue;
            yield return (id, ordinal++, name, table);
        }
    }

    internal static bool Matches(BogDatabase db, NodeTableData table, uint id, uint ordinal, NodeId input)
        => (input.TableId == id && table.IsLiveGdsLayout(input.Layout, input.Offset)) ||
           (input.Layout == Guid.Empty && input.TableId == ordinal &&
            table.AcceptLegacyGdsOffsets && !db.Catalog.NodeOrdinalsChanged);

    internal static NodeId? ResolveInput(BogDatabase db, Transaction.Transaction? tx, NodeId input)
    {
        foreach (var (id, ordinal, _, table) in Tables(db.NodeTables, db.Catalog, tx))
        {
            using var guard = table.GdsRowLock.EnterScope();
            if (Matches(db, table, id, ordinal, input))
                return input.Offset <= int.MaxValue ? table.IssueGdsId((long)input.Offset, id) : null;
        }
        return null;
    }

    /// <summary>True when the node's row is visible in <paramref name="tx"/>.</summary>
    internal static bool IsVisible(BogDatabase db, Transaction.Transaction tx, NodeId node)
    {
        foreach (var (id, ordinal, _, table) in Tables(db.NodeTables, db.Catalog, tx))
        {
            using var guard = table.GdsRowLock.EnterScope();
            if (Matches(db, table, id, ordinal, node))
                return node.Offset <= int.MaxValue && table.TryGetByOffset(tx, (long)node.Offset, out _, out _);
        }
        return false;
    }

    /// <summary>True when the node's offset in an <paramref name="earlier"/> layout of its table names the same row.</summary>
    internal static bool SameRowIn(BogDatabase db, Transaction.Transaction? tx, NodeId node, Guid earlier)
    {
        foreach (var (id, _, _, table) in Tables(db.NodeTables, db.Catalog, tx))
        {
            if (id != node.TableId) continue;
            using var guard = table.GdsRowLock.EnterScope();
            if (table.GdsLayouts.Owns(earlier))
                return table.IsLiveGdsLayout(earlier, node.Offset) && table.IsLiveGdsLayout(node.Layout, node.Offset);
        }
        return false;
    }

    internal static NodeId? Lookup(BogDatabase db, Transaction.Transaction tx, GdsNodeKey key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key.TableName);
        ArgumentNullException.ThrowIfNull(key.PrimaryKey);
        foreach (var (tableId, ordinal, name, table) in Tables(db.NodeTables, db.Catalog, tx))
        {
            if (!string.Equals(name, key.TableName, StringComparison.OrdinalIgnoreCase)) continue;
            if (db.Catalog.GetTableCatalogEntry(tx, name) is not NodeTableCatalogEntry entry ||
                entry.GetPrimaryKeyName() is not { } property) return null;
            using var guard = table.GdsRowLock.EnterScope();
            NodeId? result = null;
            foreach (long offset in table.LookupPrimaryKey(property, key.PrimaryKey, tx))
            {
                if (!table.TryGetByOffset(tx, offset, out _, out var props) || props == null ||
                    !props.TryGetValue(property, out var value) || !StructuralValueComparer.AreEqual(value, key.PrimaryKey)) continue;
                if (result.HasValue) throw new InvalidOperationException($"Ambiguous primary key in table '{name}'.");
                result = table.IssueGdsId(offset, tableId);
            }
            return result;
        }
        return null;
    }

    internal static GdsNodeKey? Lookup(BogDatabase db, Transaction.Transaction tx, NodeId id)
    {
        foreach (var (tableId, ordinal, name, table) in Tables(db.NodeTables, db.Catalog, tx))
        {
            using var guard = table.GdsRowLock.EnterScope();
            if (!Matches(db, table, tableId, ordinal, id)) continue;
            if (id.Offset <= int.MaxValue && db.Catalog.GetTableCatalogEntry(tx, name) is NodeTableCatalogEntry entry &&
                entry.GetPrimaryKeyName() is { } property && table.TryGetByOffset(tx, (long)id.Offset, out _, out var props) &&
                Matches(db, table, tableId, ordinal, id) && props != null && props.TryGetValue(property, out var value) && value != null)
                return new(name, value);
            break;
        }
        return null;
    }

    internal static NodeId Require(BogDatabase db, Transaction.Transaction tx, GdsNodeKey key)
        => Lookup(db, tx, key) ?? throw new InvalidOperationException($"No visible node in '{key.TableName}' has primary key '{key.PrimaryKey}'.");
}
