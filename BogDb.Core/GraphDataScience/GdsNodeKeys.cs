using BogDb.Core.Catalog;
using BogDb.Core.Common;
using BogDb.Core.Main;

namespace BogDb.Core.GraphDataScience;

/// <summary>A node's declared primary key and owning table. Resolve it again for each new snapshot.</summary>
public sealed record GdsNodeKey(string TableName, object PrimaryKey);

internal static class GdsNodeKeys
{
    // GraphAdapter uses these same ordinals for its public table:offset identifiers.
    internal static IEnumerable<(uint Id, string Name, NodeTableData Table)> Tables(
        Dictionary<string, NodeTableData> tables)
    {
        uint id = 0;
        foreach (var (name, table) in tables) yield return (id++, name, table);
    }

    internal static NodeId? Lookup(BogDatabase db, Transaction.Transaction tx, GdsNodeKey key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key.TableName);
        ArgumentNullException.ThrowIfNull(key.PrimaryKey);
        foreach (var (tableId, name, table) in Tables(db.NodeTables))
        {
            if (!string.Equals(name, key.TableName, StringComparison.OrdinalIgnoreCase)) continue;
            if (db.Catalog.GetTableCatalogEntry(tx, name) is not NodeTableCatalogEntry entry ||
                entry.GetPrimaryKeyName() is not { } property) return null;
            NodeId? result = null;
            foreach (long offset in table.LookupPrimaryKey(property, key.PrimaryKey, tx))
            {
                if (!table.TryGetByOffset(tx, offset, out _, out var props) || props == null ||
                    !props.TryGetValue(property, out var value) || !StructuralValueComparer.AreEqual(value, key.PrimaryKey)) continue;
                if (result.HasValue) throw new InvalidOperationException($"Ambiguous primary key in table '{name}'.");
                result = new NodeId((ulong)offset, tableId);
            }
            return result;
        }
        return null;
    }

    internal static GdsNodeKey? Lookup(BogDatabase db, Transaction.Transaction tx, NodeId id)
    {
        foreach (var (tableId, name, table) in Tables(db.NodeTables))
        {
            if (id.TableId != tableId) continue;
            if (id.Offset <= int.MaxValue && db.Catalog.GetTableCatalogEntry(tx, name) is NodeTableCatalogEntry entry &&
                entry.GetPrimaryKeyName() is { } property && table.TryGetByOffset(tx, (long)id.Offset, out _, out var props) &&
                props != null && props.TryGetValue(property, out var value) && value != null)
                return new(name, value);
            break;
        }
        return null;
    }

    internal static NodeId Require(BogDatabase db, Transaction.Transaction tx, GdsNodeKey key)
        => Lookup(db, tx, key) ?? throw new InvalidOperationException($"No visible node in '{key.TableName}' has primary key '{key.PrimaryKey}'.");
}
