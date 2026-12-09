using BogDb.Core.Catalog;
using BogDb.Core.Common;
using BogDb.Core.Transaction;
using CatalogModel = BogDb.Core.Catalog.Catalog;
using Tx = BogDb.Core.Transaction.Transaction;

namespace BogDb.Core.Main;

public partial class BogDatabase
{
    private enum AlterKind : byte { RenameTable, AddProperty, DropProperty, RenameProperty, AddConnection, DropConnection }

    private static AlterTableEntryWALRecord NewAlter(TableCatalogEntry entry, AlterKind kind,
        string property, string newName = "", string? declaredType = null, LogicalTypeID type = default,
        object? defaultValue = null, string expression = "")
    {
        using var payload = new MemoryStream();
        if (defaultValue != null)
        {
            using var writer = new BinaryWriter(payload, System.Text.Encoding.UTF8, leaveOpen: true);
            WALValueSerializer.WriteValue(writer, defaultValue);
        }
        return new AlterTableEntryWALRecord
        {
            TableId = checked((uint)entry.OID), TableName = entry.Name, IsRelationship = entry is RelGroupCatalogEntry,
            AlterType = (byte)kind, PropertyName = property, NewName = newName,
            PropertyTypeId = (byte)type, DeclaredType = declaredType ?? type.ToString(),
            DefaultExpression = expression, DefaultValuePayload = payload.ToArray()
        };
    }

    private void ExecuteAlter(Tx tx, AlterTableEntryWALRecord record)
    {
        var before = Catalog.SchemaVersion;
        ApplyAlterCatalog(Catalog, tx, record);
        ApplyAlterData(NodeTables, RelTables, record);
        var name = record.TableName;
        switch ((AlterKind)record.AlterType)
        {
            case AlterKind.RenameTable:
                if (record.IsRelationship)
                    BindTablePersistenceSurface(record.NewName, RelTables[record.NewName]);
                else
                {
                    BindTablePersistenceSurface(record.NewName, NodeTables[record.NewName]);
                    if (NodeIndexes.Remove(name, out var index)) NodeIndexes[record.NewName] = index;
                }
                break;
            case AlterKind.DropProperty:
                if (NodeIndexes.TryGetValue(name, out var dropped)) dropped.DropIndex(record.PropertyName);
                break;
            case AlterKind.RenameProperty:
                if (Catalog.ContainsIndexEntry(name, record.NewName) && NodeIndexes.TryGetValue(name, out var renamed))
                    renamed.RenameIndex(record.PropertyName, record.NewName);
                break;
        }
        if ((AlterKind)record.AlterType == AlterKind.RenameTable && !record.IsRelationship)
            SyncRecoveredEndpoints(Catalog, RelTables);
        else if ((AlterKind)record.AlterType is AlterKind.AddConnection or AlterKind.DropConnection)
            SyncRelTableEndpoints(RelTables[name], (RelGroupCatalogEntry)Catalog.GetTableEntry(name)!);
        if (!tx.IsDummy() && !tx.IsRecovery())
        {
            StorageManager.GetWAL().LogAlterTableEntry(record);
            tx.LoggedSchemaChanges += Catalog.SchemaVersion - before;
        }
    }

    internal void ReplayAlter(AlterTableEntryWALRecord record)
    {
        var entry = Catalog.GetTableCatalogEntryByOID(record.TableId);
        if (entry == null) return;
        var decoded = WithTableIdentity(record, entry);
        ExecuteAlter(Tx.DUMMY_TRANSACTION, decoded);
    }

    private static AlterTableEntryWALRecord WithTableIdentity(AlterTableEntryWALRecord record, TableCatalogEntry entry)
        => record.TableName.Length != 0 ? record : new AlterTableEntryWALRecord
        {
            TableName = entry.Name, IsRelationship = entry is RelGroupCatalogEntry, TableId = record.TableId,
            AlterType = record.AlterType, PropertyName = record.PropertyName, NewName = record.NewName,
            PropertyTypeId = record.PropertyTypeId, DefaultValuePayload = record.DefaultValuePayload
        };

    private static void ApplyAlterCatalog(CatalogModel catalog, Tx tx, AlterTableEntryWALRecord record)
    {
        var entry = catalog.GetTableCatalogEntryByOID(record.TableId)
            ?? throw new InvalidDataException($"Missing table {record.TableId} for ALTER TABLE recovery.");
        string name = entry.Name, property = record.PropertyName, target = record.NewName;
        switch ((AlterKind)record.AlterType)
        {
            case AlterKind.RenameTable:
                catalog.RenameTableEntry(tx, name, target);
                catalog.RenameIndexEntriesForTable(tx, name, target);
                if (entry is NodeTableCatalogEntry)
                    foreach (RelGroupCatalogEntry rel in catalog.GetRelTableEntries()) rel.RenameEndpointTable(name, target);
                return;
            case AlterKind.AddProperty:
                entry.AddProperty(new PropertyDefinition(new ColumnDefinition(property, (LogicalTypeID)record.PropertyTypeId,
                    string.IsNullOrEmpty(record.DeclaredType) ? null : record.DeclaredType), record.DefaultExpression));
                break;
            case AlterKind.DropProperty:
                catalog.DropIndexEntry(tx, name, property);
                entry.DropProperty(property);
                break;
            case AlterKind.RenameProperty:
                catalog.RenameIndexEntry(tx, name, property, name, target);
                entry.RenameProperty(property, target);
                break;
            case AlterKind.AddConnection: ((RelGroupCatalogEntry)entry).AddConnection(property, target); break;
            case AlterKind.DropConnection: ((RelGroupCatalogEntry)entry).DropConnection(property, target); break;
            default: throw new InvalidDataException($"Unknown ALTER TABLE operation {record.AlterType}.");
        }
        catalog.IncrementVersion();
    }

    private static void ApplyAlterData(Dictionary<string, NodeTableData> nodes, Dictionary<string, RelTableData> rels,
        AlterTableEntryWALRecord record)
    {
        var name = record.TableName;
        nodes.TryGetValue(name, out var node);
        rels.TryGetValue(name, out var rel);
        var property = record.PropertyName;
        switch ((AlterKind)record.AlterType)
        {
            case AlterKind.RenameTable:
                if (record.IsRelationship && rels.Remove(name)) rels.Add(record.NewName, rel!);
                if (!record.IsRelationship && nodes.Remove(name)) nodes.Add(record.NewName, node!);
                break;
            case AlterKind.AddProperty:
                using (var reader = new BinaryReader(new MemoryStream(record.DefaultValuePayload)))
                {
                    var value = record.DefaultValuePayload.Length == 0 ? null : WALValueSerializer.ReadValue(reader);
                    if (record.IsRelationship) rel?.AddProperty(property, value);
                    else node?.AddProperty(property, value);
                }
                break;
            case AlterKind.DropProperty:
                if (record.IsRelationship) rel?.DropProperty(property);
                else node?.DropProperty(property);
                break;
            case AlterKind.RenameProperty:
                // An empty or entirely-null snapshot can omit the physical column.
                if (record.IsRelationship) rel?.RenameProperty(property, record.NewName);
                else node?.RenameProperty(property, record.NewName);
                break;
        }
        // Endpoint removals log individual edge deletes. Refresh endpoint metadata
        // from the recovered catalog after both snapshots reach the same commit.
    }

    private static void SyncRecoveredEndpoints(CatalogModel catalog, Dictionary<string, RelTableData> rels)
    {
        foreach (RelGroupCatalogEntry rel in catalog.GetRelTableEntries())
            if (rels.TryGetValue(rel.Name, out var table)) SyncRelTableEndpoints(table, rel);
    }
}
