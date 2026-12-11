using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BogDb.Core.Common;
using BogDb.Core.Common.Diagnostics;
using BogDb.Core.Common.FileSystem;
using BogDb.Core.Extraction;
using BogDb.Core.Main.QueryResult;
using BogDb.Core.Storage;
using BogDb.Core.Storage.Table;
using BogDb.Core.Storage.Index;
using BogDb.Core.Transaction;
using CatalogModel = BogDb.Core.Catalog.Catalog;

namespace BogDb.Core.Main;

internal class NodeTableData : IVersionedTransactionParticipant, IRowUndoReplayHost
{
    internal long LastSerial { get; set; } = -1;

    internal long AllocateSerial(Transaction.Transaction tx)
    {
        long previous = LastSerial;
        long next = checked(previous + 1);
        tx.TrackVersionedAction(UndoRecordType.UPDATE_INFO, () => { }, () => LastSerial = previous);
        LastSerial = next;
        _graphLog?.AppendSerialValue(_tableName!, next);
        return next;
    }

    private readonly List<object> _nodeIds = new();
    private readonly Dictionary<object, int> _rowIndexById = new();
    private readonly Dictionary<string, List<object?>> _columns = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Column> _columnStores = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Threading.Lock _rowLock = new();
    private readonly RowVersionStore _rowVersions = new();
    private readonly CompatibilityColumnMirror _columnMirror;
    private readonly VersionedPropertyStore _propertyStore;
    private readonly CompatibilityKeyedRowStore<object> _compatibilityRows;
    private readonly RowKeyIndex<object> _rowKeyIndex;
    private RowUndoReplayHandler? _undoReplayHandler;
    private string? _tableName;
    private GraphLogWriter? _graphLog;
    private WAL? _wal;
    private uint _tableId;
    private ColumnFactory? _columnFactory;

    // Compatibility view for existing call sites; do not mutate directly in new code.
    private readonly Dictionary<object, Dictionary<string, object>> _data = new();
    private volatile bool _compatibilityViewExposed;
    internal bool HasCompatibilityRows => _data.Count != 0;
    public Dictionary<object, Dictionary<string, object>> Data
    {
        get
        {
            _compatibilityViewExposed = true;
            return _data;
        }
    }
    private RowUndoReplayHandler UndoReplayHandler => _undoReplayHandler ??= new RowUndoReplayHandler(_rowVersions, _columnStores, this, _rowLock);

    internal System.Threading.Lock GdsRowLock => _rowLock;
    internal GraphDataScience.GdsLayoutState GdsLayouts { get; private set; } = GraphDataScience.GdsLayoutState.Plain;
    internal Guid GdsLayout => GdsLayouts.Current;
    internal bool AcceptLegacyGdsOffsets { get; private set; } = true;

    // A rollback releases only the offsets at the tail it trims, and it moves to a new layout only
    // when an ID may name one of them. This is the end of the offsets any live ID may name; anyone
    // can write a plain ID, so a table still on plain IDs counts every offset.
    private long _gdsIssuedEnd = long.MaxValue;

    internal void ScopeGdsOffsets(bool allowLegacy)
    {
        GdsLayouts = GraphDataScience.GdsLayoutState.Fresh();
        AcceptLegacyGdsOffsets = allowLegacy;
        _gdsIssuedEnd = 0;
    }

    /// <summary>Issues the ID for a row in the current layout. Call under <see cref="GdsRowLock"/>.</summary>
    internal GraphDataScience.NodeId IssueGdsId(long offset, uint tableId)
    {
        // Only an offset with a row slot can be released, so record no further than the slots.
        _gdsIssuedEnd = Math.Max(_gdsIssuedEnd, Math.Min(offset + 1, (long)_rowVersions.Count));
        return GraphDataScience.NodeId.InLayout((ulong)offset, tableId, GdsLayout);
    }

    /// <summary>
    /// True when an ID in <paramref name="layout"/> still names the row it was issued for.
    /// Call under <see cref="GdsRowLock"/>.
    /// </summary>
    internal bool IsLiveGdsLayout(Guid layout, ulong offset) => GdsLayouts.IsLive(layout, offset);

    private void ReleaseGdsOffsetsFrom(int firstReleased)
    {
        // Hand-written table:offset strings are not tracked, so stop accepting them.
        AcceptLegacyGdsOffsets = false;
        if (firstReleased >= _gdsIssuedEnd) return;
        GdsLayouts = GdsLayouts.Release(firstReleased);
        // IDs from earlier layouts stay live below the released offsets.
        _gdsIssuedEnd = firstReleased;
    }

    public NodeTableData()
    {
        _columnMirror = new CompatibilityColumnMirror(_columns, _columnStores);
        _propertyStore = new VersionedPropertyStore(_columnStores, () => _nodeIds.Count);
        _compatibilityRows = new CompatibilityKeyedRowStore<object>(_nodeIds, _data, _columnMirror);
        _rowKeyIndex = new RowKeyIndex<object>(_nodeIds, _rowIndexById);
    }

    // The physical row key can differ from the declared key in old files and direct API writes.
    // Once a mismatch occurs, retain scan semantics for all MVCC snapshots of this table.
    private volatile string? _storagePrimaryKey;
    internal bool IsStoragePrimaryKey(string name) =>
        string.Equals(name, _storagePrimaryKey, StringComparison.OrdinalIgnoreCase);

    // Keep all physical incarnations of a declared key. Structural equality also covers
    // numerically equal keys supplied by clients using different CLR numeric types.
    private readonly Dictionary<object, int> _primaryKeyOffsets = new(StructuralValueComparer.Instance);
    private readonly Dictionary<int, int> _previousKeyOffsets = new();

    private void DisablePrimaryKeyLookup()
    {
        _storagePrimaryKey = null;
        _primaryKeyOffsets.Clear();
        _previousKeyOffsets.Clear();
    }

    private void AddPrimaryKeyOffset(object key, int offset)
    {
        if (_storagePrimaryKey == null) return;
        if (_primaryKeyOffsets.TryGetValue(key, out var previous))
            _previousKeyOffsets.Add(offset, previous);
        _primaryKeyOffsets[key] = offset;
    }

    private void RebuildPrimaryKeyOffsets()
    {
        _primaryKeyOffsets.Clear();
        _previousKeyOffsets.Clear();
        if (_storagePrimaryKey == null) return;
        for (int i = 0; i < _rowKeyIndex.Count; i++) AddPrimaryKeyOffset(_rowKeyIndex[i], i);
    }

    internal IReadOnlyList<long> LookupPrimaryKey(string property, object key, Transaction.Transaction tx)
    {
        using var guard = _rowLock.EnterScope();
        SyncFromCompatibilityViewIfNeeded();
        if (IsStoragePrimaryKey(property))
        {
            if (!_primaryKeyOffsets.TryGetValue(key, out int offset)) return [];
            if (!_previousKeyOffsets.ContainsKey(offset)) return [offset];
            var offsets = new List<long>();
            do { offsets.Add(offset); } while (_previousKeyOffsets.TryGetValue(offset, out offset));
            offsets.Reverse();
            return offsets;
        }
        // A direct API write or legacy file can store a different physical id. Recheck the
        // declared property on visible rows if this happened after the query was planned.
        return EnumerateRowsWithOffsets(tx).Where(row => row.Properties.TryGetValue(property, out var value) &&
            StructuralValueComparer.AreEqual(value, key)).Select(row => row.Offset).ToArray();
    }

    private void ObserveRowKey(object id, Dictionary<string, object> properties)
    {
        if (_storagePrimaryKey is { } key && (!properties.TryGetValue(key, out var value) || !Equals(id, value)))
            DisablePrimaryKeyLookup();
    }

    internal void BindPersistenceSurface(string tableName, GraphLogWriter graphLog, WAL? wal = null, uint tableId = 0,
        ColumnFactory? columnFactory = null, string? primaryKey = null)
    {
        // First bind is either an empty table or the committed rows loaded during open.
        // Rebinding on a rename must never re-enable the shortcut over older row versions.
        if (_tableName == null && primaryKey != null && _data.Count == _rowKeyIndex.Count &&
            _data.All(row => row.Value.TryGetValue(primaryKey, out var value) && Equals(row.Key, value)))
        {
            _storagePrimaryKey = primaryKey;
            RebuildPrimaryKeyOffsets();
        }
        _tableName = tableName;
        _graphLog = graphLog;
        _wal = wal;
        _tableId = tableId;
        _columnFactory = columnFactory;
        _propertyStore.SetColumnFactory(columnFactory);
        _columnMirror.SetColumnFactory(columnFactory);
    }

    internal void RenameProperty(string propertyName, string newPropertyName)
    {
        SyncFromCompatibilityViewIfNeeded();
        if (string.Equals(propertyName, newPropertyName, StringComparison.OrdinalIgnoreCase))
            return;
        if (!_columnStores.TryGetValue(propertyName, out var columnStore))
            return; // A declared but entirely-null property may have no physical column.
        if (_columnStores.ContainsKey(newPropertyName))
            throw new InvalidOperationException($"Property {newPropertyName} already exists.");

        if (IsStoragePrimaryKey(propertyName))
            DisablePrimaryKeyLookup();
        _columnStores.Remove(propertyName);
        _columnStores[newPropertyName] = columnStore;

        if (_columns.TryGetValue(propertyName, out var compatibilityColumn))
        {
            _columns.Remove(propertyName);
            _columns[newPropertyName] = compatibilityColumn;
        }

        foreach (var row in _data.Values)
        {
            if (!row.TryGetValue(propertyName, out var value))
                continue;
            row.Remove(propertyName);
            row[newPropertyName] = value;
        }
    }

    public int Count
    {
        get
        {
            using var guard = _rowLock.EnterScope();
            SyncFromCompatibilityViewIfNeeded();
            return _nodeIds.Count;
        }
    }

    public void Upsert(object id, Dictionary<string, object> properties)
    {
        using var guard = _rowLock.EnterScope();
        ObserveRowKey(id, properties);
        UpsertInternal(id, properties, VersionInfo.AlwaysInsertedVersion);
    }

    public void Upsert(Transaction.Transaction tx, object id, Dictionary<string, object> properties)
    {
        using var guard = _rowLock.EnterScope();
        ObserveRowKey(id, properties);
        SyncFromCompatibilityViewIfNeeded();
        if (_rowKeyIndex.TryGetIndex(id, out var latestRowIndexForKey))
        {
            var latestRowVersion = _rowVersions.Get(latestRowIndexForKey);
            if (latestRowVersion.DeleteVersion == tx.ID)
            {
                var appendedRowIndex = AppendNewRowVersion(id, properties, tx.ID);
                RegisterInsertUndo(tx, appendedRowIndex, id);
                LogNodeInsertionToWal(properties);
                return;
            }
        }

        if (TryFindVisibleRowIndex(tx, id, out var rowIndex))
        {
            var rowVersion = _rowVersions.Get(rowIndex);
            if (HasDeleteConflict(tx, rowVersion))
                throw new InvalidOperationException($"Write-write conflict updating row {rowIndex}.");

            if (rowVersion.DeleteVersion == tx.ID)
            {
                _rowVersions.Set(rowIndex, rowVersion with { DeleteVersion = VersionInfo.InvalidVersion });
            }

            ThrowIfColumnWriteConflict(rowIndex, tx, "updating");
            RegisterRowUpdateUndo(tx, rowIndex, id);
            _propertyStore.ClearRowProperties(tx, rowIndex);
            _propertyStore.ApplyRowProperties(tx, rowIndex, properties);
            PersistNodeChange(rowIndex, properties);
            LogNodeInsertionToWal(properties);
            return;
        }

        if (_rowKeyIndex.TryGetIndex(id, out rowIndex))
        {
            var rowVersion = _rowVersions.Get(rowIndex);
            if (rowVersion.DeleteVersion != VersionInfo.InvalidVersion &&
                rowVersion.DeleteVersion != tx.ID &&
                VersionInfo.IsVersionVisible(tx, rowVersion.DeleteVersion))
            {
                rowIndex = AppendNewRowVersion(id, properties, tx.ID);
                RegisterInsertUndo(tx, rowIndex, id);
                LogNodeInsertionToWal(properties);
                return;
            }

            if (TryGetLatestCommittedSnapshotCommitTs(rowIndex, out var latestCommitTs) &&
                latestCommitTs != VersionInfo.AlwaysInsertedVersion &&
                latestCommitTs > tx.StartTS)
            {
                throw new InvalidOperationException($"Write-write conflict updating row {rowIndex}.");
            }
        }

        rowIndex = UpsertInternal(id, properties, tx.ID);
        RegisterInsertUndo(tx, rowIndex, id);
        LogNodeInsertionToWal(properties);
    }

    private int UpsertInternal(object id, Dictionary<string, object> properties, ulong insertVersion)
    {
        if (_rowKeyIndex.TryGetIndex(id, out var rowIndex))
        {
            _compatibilityRows.ReplaceRow(rowIndex, properties);
            if (insertVersion == VersionInfo.AlwaysInsertedVersion)
                CommitColumnSnapshot(rowIndex, properties, VersionInfo.AlwaysInsertedVersion);
            var rowVersion = _rowVersions.Get(rowIndex);
            if (rowVersion.InsertVersion == VersionInfo.InvalidVersion)
                rowVersion = rowVersion with { InsertVersion = insertVersion };
            if (rowVersion.DeleteVersion == insertVersion)
                rowVersion = rowVersion with { DeleteVersion = VersionInfo.InvalidVersion };
            _rowVersions.Set(rowIndex, rowVersion);
            return rowIndex;
        }

        rowIndex = _rowKeyIndex.Count;
        _rowKeyIndex.Add(id);
        AddPrimaryKeyOffset(id, rowIndex);
        _data[id] = properties;
        _rowVersions.Add(insertVersion);
        if (insertVersion == VersionInfo.AlwaysInsertedVersion)
            _columnMirror.AppendCommittedRow(_nodeIds.Count, properties);
        else
            AppendColumnRow(properties);
        return rowIndex;
    }

    private int AppendNewRowVersion(object id, Dictionary<string, object> properties, ulong insertVersion)
    {
        var rowIndex = _rowKeyIndex.Count;
        _rowKeyIndex.Add(id);
        AddPrimaryKeyOffset(id, rowIndex);
        _rowVersions.Add(insertVersion);
        AppendColumnRow(properties);
        return rowIndex;
    }

    internal void NormalizeCommittedValues(BogDb.Core.Catalog.TableCatalogEntry? entry)
    {
        SyncFromCompatibilityViewIfNeeded();
        for (var rowIndex = 0; rowIndex < _rowKeyIndex.Count; rowIndex++)
        {
            if (!_rowVersions.IsCommittedVisible(rowIndex))
                continue;

            var props = BuildVisibleProperties(ulong.MaxValue, rowIndex);
            if (props is null)
                continue;

            var normalized = BogDb.Core.Catalog.PropertyValueCoercion.CoerceProperties(entry, props);
            if (!HaveEquivalentProperties(props, normalized))
            {
                _compatibilityRows.ReplaceRow(rowIndex, normalized);
                CommitColumnSnapshot(rowIndex, normalized, VersionInfo.AlwaysInsertedVersion);
            }
        }
    }

    public bool Remove(object id)
    {
        using var guard = _rowLock.EnterScope();
        if (!_rowKeyIndex.TryGetIndex(id, out var rowIndex))
            return false;
        ScopeGdsOffsets(allowLegacy: false);
        var (lastIndex, _, _) = _rowKeyIndex.RemoveSwap(id, rowIndex);
        _data.Remove(id);
        RebuildPrimaryKeyOffsets();
        _rowVersions.Copy(rowIndex, lastIndex);
        _rowVersions.RemoveLast();

        // Swap-remove each column vector entry.
        foreach (var col in _columns.Values)
        {
            col[rowIndex] = col[lastIndex];
            col.RemoveAt(lastIndex);
        }
        foreach (var columnStore in _columnStores.Values)
        {
            if (rowIndex != lastIndex)
                columnStore.MoveRow(lastIndex, rowIndex);
            columnStore.Truncate(lastIndex);
        }

        return true;
    }

    public bool Remove(Transaction.Transaction tx, object id)
    {
        using var guard = _rowLock.EnterScope();
        SyncFromCompatibilityViewIfNeeded();
        if (!TryFindVisibleRowIndex(tx, id, out var rowIndex))
            return false;

        var rowVersion = _rowVersions.Get(rowIndex);
        if (rowVersion.DeleteVersion == tx.ID)
            return true;
        if (rowVersion.DeleteVersion != VersionInfo.InvalidVersion && rowVersion.DeleteVersion > tx.StartTS)
            throw new InvalidOperationException($"Write-write conflict deleting row {rowIndex}.");
        ThrowIfColumnWriteConflict(rowIndex, tx, "deleting");
        tx.TrackVersionedRowAction(Storage.UndoRecordType.DELETE_INFO, UndoReplayHandler, rowIndex);
        _rowVersions.Set(rowIndex, rowVersion with { DeleteVersion = tx.ID });
        PersistNodeChange(rowIndex, null);
        _wal?.LogNodeDeletion(_tableId, rowIndex, id);
        return true;
    }

    public bool TryGetProperties(object id, out Dictionary<string, object>? props)
    {
        using var guard = _rowLock.EnterScope();
        SyncFromCompatibilityViewIfNeeded();
        if (!_rowKeyIndex.TryGetIndex(id, out var rowIndex))
        {
            props = null;
            return false;
        }

        var rowVersion = _rowVersions.Get(rowIndex);
        if (rowVersion.InsertVersion == VersionInfo.InvalidVersion ||
            rowVersion.DeleteVersion != VersionInfo.InvalidVersion)
        {
            props = null;
            return false;
        }

        return _data.TryGetValue(id, out props);
    }

    public bool TryGetProperties(Transaction.Transaction tx, object id, out Dictionary<string, object>? props)
    {
        using var guard = _rowLock.EnterScope();
        SyncFromCompatibilityViewIfNeeded();
        if (!TryFindVisibleRowIndex(tx, id, out var rowIndex))
        {
            props = null;
            return false;
        }

        props = GetVisibleProperties(tx, rowIndex, id);
        return props is not null;
    }

    public bool SetProperty(Transaction.Transaction tx, object id, string propertyName, object? value)
    {
        using var guard = _rowLock.EnterScope();
        SyncFromCompatibilityViewIfNeeded();
        if (!TryFindVisibleRowIndex(tx, id, out var rowIndex))
            return false;
        var rowVersion = _rowVersions.Get(rowIndex);
        if (HasDeleteConflict(tx, rowVersion))
            throw new InvalidOperationException($"Write-write conflict updating row {rowIndex}.");

        ThrowIfColumnWriteConflict(rowIndex, tx, "updating");
        if (IsStoragePrimaryKey(propertyName) && !Equals(id, value))
            DisablePrimaryKeyLookup();
        RegisterRowUpdateUndo(tx, rowIndex, id, propertyName);
        var columnStore = GetOrCreateColumnStore(propertyName);
        columnStore.Update(tx, rowIndex, value);
        if (_graphLog?.IsEnabled == true)
            PersistNodeChange(rowIndex, _propertyStore.BuildVisibleProperties(tx, rowIndex));
        _wal?.LogNodeUpdate(_tableId, GetColumnOrdinal(propertyName), rowIndex, value);
        return true;
    }

    private uint GetColumnOrdinal(string propertyName)
    {
        uint ordinal = 0;
        foreach (var colName in _columnStores.Keys)
        {
            if (string.Equals(colName, propertyName, StringComparison.OrdinalIgnoreCase))
                return ordinal;
            ordinal++;
        }
        return ordinal;
    }

    /// <summary>
    /// WAL recovery: directly updates a property value at the given row offset,
    /// bypassing transaction checks and WAL logging (since we're replaying the WAL).
    /// </summary>
    internal void SetPropertyByRowIndex(long rowOffset, string propertyName, object? value)
    {
        SyncFromCompatibilityViewIfNeeded();
        var rowIndex = (int)rowOffset;
        if (rowIndex < 0 || rowIndex >= _nodeIds.Count)
            return;

        if (IsStoragePrimaryKey(propertyName) && !Equals(_nodeIds[rowIndex], value))
            DisablePrimaryKeyLookup();
        var columnStore = GetOrCreateColumnStore(propertyName);
        columnStore.DirectSet(rowIndex, value);

        // Also update the compatibility view
        var id = _nodeIds[rowIndex];
        if (_data.TryGetValue(id, out var props))
            props[propertyName] = value!;
    }

    private void LogNodeInsertionToWal(Dictionary<string, object> properties)
    {
        if (_wal == null) return;
        var colNames = properties.Keys.ToArray();
        var row = new List<object?>(properties.Values.Select(v => (object?)v));
        _wal.LogTableInsertion(_tableId, 0 /* NODE */, colNames, new List<List<object?>> { row });
    }

    public bool TryGetOffset(object id, out long offset, Transaction.Transaction? snapshot = null)
    {
        using var guard = _rowLock.EnterScope();
        SyncFromCompatibilityViewIfNeeded();
        int idx;
        if (snapshot == null ? _rowKeyIndex.TryGetIndex(id, out idx) : TryFindVisibleRowIndex(snapshot, id, out idx))
        {
            offset = idx;
            return true;
        }

        offset = -1;
        return false;
    }

    public bool TryGetByOffset(long offset, out object nodeId, out Dictionary<string, object>? props)
    {
        using var guard = _rowLock.EnterScope();
        SyncFromCompatibilityViewIfNeeded();
        if (offset < 0 || offset >= _rowKeyIndex.Count)
        {
            nodeId = string.Empty;
            props = null;
            return false;
        }

        if (!_rowVersions.IsCommittedVisible((int)offset))
        {
            nodeId = string.Empty;
            props = null;
            return false;
        }

        nodeId = _rowKeyIndex[(int)offset];
        props = _data[nodeId];
        return true;
    }

    public bool TryGetByOffset(
        Transaction.Transaction tx,
        long offset,
        out object nodeId,
        out Dictionary<string, object>? props)
    {
        using var guard = _rowLock.EnterScope();
        SyncFromCompatibilityViewIfNeeded();
        if (offset < 0 || offset >= _rowKeyIndex.Count)
        {
            nodeId = string.Empty;
            props = null;
            return false;
        }

        if (!_rowVersions.IsVisible(tx, (int)offset))
        {
            nodeId = string.Empty;
            props = null;
            return false;
        }

        nodeId = _rowKeyIndex[(int)offset];
        props = GetVisibleProperties(tx, (int)offset, nodeId);
        return props is not null;
    }

    private bool TryReadScanRow(int index, Transaction.Transaction? tx, out object key, out Dictionary<string, object> properties)
    {
        using var guard = _rowLock.EnterScope();
        if (index >= _rowKeyIndex.Count || !(tx == null ? _rowVersions.IsCommittedVisible(index) : _rowVersions.IsVisible(tx, index)))
        {
            key = default!;
            properties = null!;
            return false;
        }
        key = _rowKeyIndex[index];
        properties = (tx == null ? BuildVisibleProperties(ulong.MaxValue, index) : GetVisibleProperties(tx, index, key))!;
        return properties != null;
    }

    public IEnumerable<NodeRow> EnumerateRowsWithOffsets(Transaction.Transaction? tx)
    {
        int limit = Count;
        for (int i = 0; i < limit; ++i)
            if (TryReadScanRow(i, tx, out var key, out var properties))
                yield return new(key, properties, i);
    }

    public IEnumerable<KeyValuePair<object, Dictionary<string, object>>> EnumerateRows(Transaction.Transaction? tx = null)
    {
        // Release the table lock before passing a row to downstream operators.
        int limit = Count;
        for (int i = 0; i < limit; ++i)
            if (TryReadScanRow(i, tx, out var key, out var properties))
                yield return new(key, properties);
    }

    public IReadOnlyDictionary<string, List<object?>> Columns => _columns;

    private void AppendColumnRow(Dictionary<string, object> properties)
        => _columnMirror.AppendRow(_nodeIds.Count, properties);

    private void OverwriteColumnRow(int rowIndex, Dictionary<string, object> properties)
        => _columnMirror.OverwriteRow(rowIndex, _nodeIds.Count, properties);

    private void SyncFromCompatibilityViewIfNeeded()
    {
        if (!_compatibilityViewExposed && _storagePrimaryKey != null) return;
        if (_data.Count <= _rowKeyIndex.Count)
        {
            foreach (var id in _data.Keys)
            {
                if (!_rowKeyIndex.ContainsKey(id))
                {
                    RebuildFromCompatibilityView();
                    return;
                }
            }
            return;
        }

        RebuildFromCompatibilityView();
    }

    private void RebuildFromCompatibilityView()
    {
        ScopeGdsOffsets(allowLegacy: false);
        DisablePrimaryKeyLookup();
        _rowKeyIndex.Clear();
        _columns.Clear();
        _columnStores.Clear();
        _rowVersions.Clear();

        foreach (var (id, props) in _data)
        {
            var rowIndex = _rowKeyIndex.Count;
            _rowKeyIndex.Add(id);
            _rowVersions.Add(VersionInfo.AlwaysInsertedVersion);

            foreach (var col in _columns.Values)
                col.Add(null);

            foreach (var (key, value) in props)
            {
                if (!_columns.TryGetValue(key, out var col))
                {
                    col = new List<object?>(_rowKeyIndex.Count);
                    for (var i = 0; i < _rowKeyIndex.Count; i++)
                        col.Add(null);
                    _columns[key] = col;
                }

                col[rowIndex] = value;
            }
            CommitColumnSnapshot(rowIndex, props, VersionInfo.AlwaysInsertedVersion);
        }
    }

    private static bool HaveEquivalentProperties(
        Dictionary<string, object> left,
        Dictionary<string, object> right)
    {
        if (left.Count != right.Count)
            return false;

        foreach (var (key, leftValue) in left)
        {
            if (!right.TryGetValue(key, out var rightValue) || !Equals(leftValue, rightValue))
                return false;
        }

        return true;
    }

    private void RefreshCommittedCompatibilityView()
    {
        _data.Clear();
        for (var rowIndex = 0; rowIndex < _rowKeyIndex.Count; rowIndex++)
        {
            if (!_rowVersions.IsCommittedVisible(rowIndex))
                continue;

            var key = _rowKeyIndex[rowIndex];
            var props = _propertyStore.BuildVisibleProperties(ulong.MaxValue, rowIndex);
            _data[key] = props;
        }
    }

    public void CommitVersionedChanges(Transaction.Transaction tx, ulong commitTS)
    {
        using var guard = _rowLock.EnterScope();
        var insertedRows = new HashSet<int>();
        var rowsWithColumnUpdates = new HashSet<int>();

        for (var i = 0; i < _rowVersions.Count; i++)
        {
            if (_propertyStore.HasRowColumnVersion(i, tx.ID))
                rowsWithColumnUpdates.Add(i);
        }
        _rowVersions.Commit(tx, commitTS, insertedRows);

        foreach (var columnStore in _columnStores.Values)
            columnStore.CommitUpdates(tx, commitTS);

        var committedReader = new Transaction.Transaction(
            TransactionType.READ_ONLY,
            id: 1,
            startTS: commitTS);

        foreach (var rowIndex in rowsWithColumnUpdates)
        {
            var nodeId = _rowKeyIndex[rowIndex];
            var props = _propertyStore.BuildVisibleProperties(committedReader, rowIndex);
            _compatibilityRows.ReplaceRow(rowIndex, props);
        }

        foreach (var rowIndex in insertedRows)
        {
            if (rowsWithColumnUpdates.Contains(rowIndex))
                continue;
            var props = _propertyStore.BuildVisibleProperties(committedReader, rowIndex);
            _propertyStore.CommitSnapshot(rowIndex, props, commitTS);
        }

        RefreshCommittedCompatibilityView();
    }

    public void CommitVersions(Transaction.Transaction tx, ulong commitTS)
        => CommitVersionedChanges(tx, commitTS);

    public void RollbackVersionedChanges(Transaction.Transaction tx)
    {
        using var guard = _rowLock.EnterScope();
        _rowVersions.Rollback(tx);

        foreach (var columnStore in _columnStores.Values)
            columnStore.RollbackUpdates(tx);
        TrimRolledBackTail();
        RefreshCommittedCompatibilityView();
    }

    public void RollbackVersions(Transaction.Transaction tx)
        => RollbackVersionedChanges(tx);

    private Dictionary<string, object>? GetVisibleProperties(Transaction.Transaction tx, int rowIndex, object id)
        => GetCommittedPropertiesVisibleTo(tx, rowIndex, id);

    private bool HasDeleteConflict(Transaction.Transaction tx, RowVersionState rowVersion)
        => rowVersion.DeleteVersion != VersionInfo.InvalidVersion &&
           rowVersion.DeleteVersion != tx.ID &&
           rowVersion.DeleteVersion > tx.StartTS;

    private void ThrowIfColumnWriteConflict(int rowIndex, Transaction.Transaction tx, string operation)
        => _propertyStore.ThrowIfWriteConflict(rowIndex, tx, operation);

    private void TrimRolledBackTail()
    {
        var newCount = _rowVersions.GetTrimmedRowCount();

        if (newCount == _rowVersions.Count)
            return;

        ReleaseGdsOffsetsFrom(newCount);
        _compatibilityRows.TrimTail(newCount, (id, offset) =>
        {
            _rowKeyIndex.Remove(id);
            if (_storagePrimaryKey == null) return;
            if (!_previousKeyOffsets.Remove(offset, out var previous))
            {
                _primaryKeyOffsets.Remove(id);
                return;
            }
            _primaryKeyOffsets[id] = previous;
            do
            {
                if (!Equals(_rowKeyIndex[previous], id)) continue;
                _rowIndexById[id] = previous;
                break;
            } while (_previousKeyOffsets.TryGetValue(previous, out previous));
        });
        _rowVersions.RemoveRange(newCount, _rowVersions.Count - newCount);
    }

    private Dictionary<string, object>? GetCommittedPropertiesVisibleTo(
        Transaction.Transaction tx,
        int rowIndex,
        object id)
    {
        if (_columnStores.Count > 0)
        {
            if (TryGetLatestCommittedSnapshotCommitTs(rowIndex, out var latestCommitTs) &&
                latestCommitTs != VersionInfo.AlwaysInsertedVersion &&
                latestCommitTs > tx.StartTS)
            {
                return _propertyStore.BuildVisibleProperties(tx.StartTS, rowIndex);
            }

            return _propertyStore.BuildVisibleProperties(tx, rowIndex);
        }

        return _data.TryGetValue(id, out var props) ? props : null;
    }

    private void CommitColumnSnapshot(int rowIndex, Dictionary<string, object> properties, ulong commitTs)
        => _propertyStore.CommitSnapshot(rowIndex, properties, commitTs);

    private bool TryGetLatestCommittedSnapshotCommitTs(int rowIndex, out ulong commitTs)
        => _propertyStore.TryGetLatestCommittedSnapshotCommitTs(rowIndex, out commitTs);

    private Dictionary<string, object> BuildVisibleProperties(Transaction.Transaction tx, int rowIndex)
        => _propertyStore.BuildVisibleProperties(tx, rowIndex);

    private Dictionary<string, object> BuildVisibleProperties(ulong visibleCommitVersion, int rowIndex)
        => _propertyStore.BuildVisibleProperties(visibleCommitVersion, rowIndex);

    private Column GetOrCreateColumnStore(string name)
    {
        if (_columnStores.TryGetValue(name, out var existing))
            return existing;

        var columnStore = _columnFactory?.CreateColumn(name, Math.Max(1024, _rowKeyIndex.Count))
            ?? new Column(name, Math.Max(1024, _rowKeyIndex.Count));
        for (var i = 0; i < _rowKeyIndex.Count; i++)
            columnStore.Append(null);
        _columnStores[name] = columnStore;
        return columnStore;
    }

    private bool HasRowColumnVersion(int rowIndex, ulong version)
        => _propertyStore.HasRowColumnVersion(rowIndex, version);

    internal bool AddProperty(string propertyName, object? defaultValue = null)
    {
        SyncFromCompatibilityViewIfNeeded();
        if (_columnStores.ContainsKey(propertyName))
            return false;

        var columnStore = _columnFactory?.CreateColumn(propertyName, Math.Max(1024, _rowKeyIndex.Count))
            ?? new Column(propertyName, Math.Max(1024, _rowKeyIndex.Count));
        var compatibilityColumn = new List<object?>(_rowKeyIndex.Count);
        for (var i = 0; i < _rowKeyIndex.Count; i++)
        {
            columnStore.Append(defaultValue);
            compatibilityColumn.Add(defaultValue);
        }

        _columnStores[propertyName] = columnStore;
        _columns[propertyName] = compatibilityColumn;
        if (defaultValue is not null)
        {
            foreach (var row in _data.Values)
                row[propertyName] = defaultValue;
        }
        return true;
    }

    internal bool DropProperty(string propertyName)
    {
        SyncFromCompatibilityViewIfNeeded();
        if (IsStoragePrimaryKey(propertyName))
            DisablePrimaryKeyLookup();
        var removed = _columnStores.Remove(propertyName);
        removed = _columns.Remove(propertyName) || removed;
        if (!removed)
            return false;

        foreach (var row in _data.Values)
            row.Remove(propertyName);

        return true;
    }

    private bool TryFindVisibleRowIndex(Transaction.Transaction tx, object id, out int rowIndex)
    {
        if (_storagePrimaryKey == null)
            return _rowKeyIndex.TryFindVisibleIndex(id, i => IsRowVisibleTo(tx, i), out rowIndex);
        if (_primaryKeyOffsets.TryGetValue(id, out rowIndex))
        {
            do
            {
                if (Equals(_rowKeyIndex[rowIndex], id) && IsRowVisibleTo(tx, rowIndex)) return true;
            } while (_previousKeyOffsets.TryGetValue(rowIndex, out rowIndex));
        }
        rowIndex = -1;
        return false;
    }

    private bool IsRowVisibleTo(Transaction.Transaction tx, int rowIndex)
        => _rowVersions.IsVisible(tx, rowIndex);

    private void RegisterInsertUndo(Transaction.Transaction tx, int rowIndex, object id)
    {
        tx.TrackVersionedRowAction(Storage.UndoRecordType.INSERT_INFO, UndoReplayHandler, rowIndex);
    }

    private void RegisterRowUpdateUndo(
        Transaction.Transaction tx,
        int rowIndex,
        object id,
        string? propertyName = null)
    {
        tx.TrackVersionedRowAction(Storage.UndoRecordType.UPDATE_INFO, UndoReplayHandler, rowIndex);
    }

    void IRowUndoReplayHost.ReplaceCommittedRow(int rowIndex, Dictionary<string, object> properties)
        => _compatibilityRows.ReplaceRow(rowIndex, properties);

    void IRowUndoReplayHost.TrimRolledBackTail()
        => TrimRolledBackTail();

    private void PersistNodeChange(int rowIndex, Dictionary<string, object>? properties)
    {
        if (_graphLog?.IsEnabled != true || _tableName == null) return;
        if (properties == null) _graphLog.AppendNodeDelete(_tableName, _rowKeyIndex[rowIndex]);
        else _graphLog.AppendNode(_tableName, _rowKeyIndex[rowIndex], properties);
    }
}

internal class RelTableData : IVersionedTransactionParticipant, IRowUndoReplayHost
{
    internal readonly record struct AdjacencyEntry(int RowIndex);

    private readonly List<EdgeKey> _edgeKeys = new();
    private readonly Dictionary<EdgeKey, int> _rowIndexByKey = new();
    private readonly Dictionary<string, List<object?>> _columns = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Column> _columnStores = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Threading.Lock _rowLock = new();
    private readonly RowVersionStore _rowVersions = new();
    private readonly CompatibilityColumnMirror _columnMirror;
    private readonly VersionedPropertyStore _propertyStore;
    private readonly CompatibilityKeyedRowStore<EdgeKey> _compatibilityRows;
    private readonly RowKeyIndex<EdgeKey> _rowKeyIndex;
    private RowUndoReplayHandler? _undoReplayHandler;
    private readonly Dictionary<object, List<AdjacencyEntry>> _outAdj = new();
    private readonly Dictionary<object, List<AdjacencyEntry>> _inAdj = new();
    private readonly RelAdjacencyIndex _adjacencyIndex;
    private string? _tableName;
    private GraphLogWriter? _graphLog;
    private WAL? _wal;
    private uint _tableId;
    private ColumnFactory? _columnFactory;

    // Compatibility view for existing call sites; do not mutate directly in new code.
    private readonly Dictionary<EdgeKey, Dictionary<string, object>> _data = new();
    internal bool HasCompatibilityRows => _data.Count != 0;
    private RowUndoReplayHandler UndoReplayHandler => _undoReplayHandler ??= new RowUndoReplayHandler(_rowVersions, _columnStores, this, _rowLock);
    public string FromTableName { get; private set; } = string.Empty;
    public string ToTableName { get; private set; } = string.Empty;

    public RelTableData()
    {
        _columnMirror = new CompatibilityColumnMirror(_columns, _columnStores);
        _propertyStore = new VersionedPropertyStore(_columnStores, () => _edgeKeys.Count);
        _compatibilityRows = new CompatibilityKeyedRowStore<EdgeKey>(_edgeKeys, _data, _columnMirror);
        _rowKeyIndex = new RowKeyIndex<EdgeKey>(_edgeKeys, _rowIndexByKey);
        _adjacencyIndex = new RelAdjacencyIndex(_outAdj, _inAdj);
    }

    public RelTableData(string fromTableName, string toTableName)
    {
        _columnMirror = new CompatibilityColumnMirror(_columns, _columnStores);
        _propertyStore = new VersionedPropertyStore(_columnStores, () => _edgeKeys.Count);
        _compatibilityRows = new CompatibilityKeyedRowStore<EdgeKey>(_edgeKeys, _data, _columnMirror);
        _rowKeyIndex = new RowKeyIndex<EdgeKey>(_edgeKeys, _rowIndexByKey);
        _adjacencyIndex = new RelAdjacencyIndex(_outAdj, _inAdj);
        SetEndpointTables(fromTableName, toTableName);
    }

    internal void BindPersistenceSurface(string tableName, GraphLogWriter graphLog, WAL? wal = null, uint tableId = 0, ColumnFactory? columnFactory = null)
    {
        _tableName = tableName;
        _graphLog = graphLog;
        _wal = wal;
        _tableId = tableId;
        _columnFactory = columnFactory;
        _propertyStore.SetColumnFactory(columnFactory);
        _columnMirror.SetColumnFactory(columnFactory);
    }

    internal void RenameProperty(string propertyName, string newPropertyName)
    {
        if (string.Equals(propertyName, newPropertyName, StringComparison.OrdinalIgnoreCase))
            return;
        if (!_columnStores.TryGetValue(propertyName, out var columnStore))
            return; // A declared but entirely-null property may have no physical column.
        if (_columnStores.ContainsKey(newPropertyName))
            throw new InvalidOperationException($"Property {newPropertyName} already exists.");

        _columnStores.Remove(propertyName);
        _columnStores[newPropertyName] = columnStore;

        if (_columns.TryGetValue(propertyName, out var compatibilityColumn))
        {
            _columns.Remove(propertyName);
            _columns[newPropertyName] = compatibilityColumn;
        }

        foreach (var row in _data.Values)
        {
            if (!row.TryGetValue(propertyName, out var value))
                continue;
            row.Remove(propertyName);
            row[newPropertyName] = value;
        }
    }

    public int Count
    {
        get
        {
            using var guard = _rowLock.EnterScope();
            return _edgeKeys.Count;
        }
    }
    public IReadOnlyDictionary<string, List<object?>> Columns => _columns;

    public void SetEndpointTables(string? fromTableName, string? toTableName)
    {
        var normalizedFrom = fromTableName?.Trim() ?? string.Empty;
        var normalizedTo = toTableName?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(normalizedFrom) || string.IsNullOrEmpty(normalizedTo))
            return;

        FromTableName = normalizedFrom;
        ToTableName = normalizedTo;
    }

    public void ClearEndpointTables()
    {
        FromTableName = string.Empty;
        ToTableName = string.Empty;
    }

    public bool TryGetEndpointTables(out string fromTableName, out string toTableName)
    {
        fromTableName = FromTableName;
        toTableName = ToTableName;
        return !string.IsNullOrEmpty(fromTableName) && !string.IsNullOrEmpty(toTableName);
    }

    public void Upsert(EdgeKey key, Dictionary<string, object> properties)
    {
        using var guard = _rowLock.EnterScope();
        UpsertInternal(key, properties, VersionInfo.AlwaysInsertedVersion);
    }

    internal void NormalizeCommittedValues(BogDb.Core.Catalog.TableCatalogEntry? entry)
    {
        for (var rowIndex = 0; rowIndex < _rowKeyIndex.Count; rowIndex++)
        {
            if (!_rowVersions.IsCommittedVisible(rowIndex))
                continue;

            var props = BuildVisibleProperties(ulong.MaxValue, rowIndex);
            if (props is null)
                continue;

            var normalized = BogDb.Core.Catalog.PropertyValueCoercion.CoerceProperties(entry, props);
            if (!HaveEquivalentProperties(props, normalized))
            {
                _compatibilityRows.ReplaceRow(rowIndex, normalized);
                CommitColumnSnapshot(rowIndex, normalized, VersionInfo.AlwaysInsertedVersion);
            }
        }
    }

    public int Insert(EdgeKey key, Dictionary<string, object> properties)
    {
        using var guard = _rowLock.EnterScope();
        return AppendCommittedRow(key, properties);
    }

    public bool Upsert(Transaction.Transaction tx, EdgeKey key, Dictionary<string, object> properties)
    {
        using var guard = _rowLock.EnterScope();
        if (_rowKeyIndex.TryGetIndex(key, out var latestRowIndexForKey))
        {
            var latestRowVersion = _rowVersions.Get(latestRowIndexForKey);
            if (latestRowVersion.DeleteVersion == tx.ID)
            {
                var appendedRowIndex = AppendNewRowVersion(key, properties, tx.ID);
                RegisterInsertUndo(tx, appendedRowIndex, key);
                LogRelInsertionToWal(key, properties);
                return true;
            }
        }

        if (TryFindVisibleRowIndex(tx, key, out var rowIndex))
        {
            var rowVersion = _rowVersions.Get(rowIndex);
            if (HasDeleteConflict(tx, rowVersion))
                throw new InvalidOperationException($"Write-write conflict updating row {rowIndex}.");

            if (rowVersion.DeleteVersion == tx.ID)
            {
                _rowVersions.Set(rowIndex, rowVersion with { DeleteVersion = VersionInfo.InvalidVersion });
            }

            ThrowIfColumnWriteConflict(rowIndex, tx, "updating");
            RegisterRowUpdateUndo(tx, rowIndex, key);
            _propertyStore.ClearRowProperties(tx, rowIndex);
            _propertyStore.ApplyRowProperties(tx, rowIndex, properties);
            PersistEdgeChange(tx, rowIndex, properties);
            LogRelInsertionToWal(key, properties);
            return false;
        }

        if (_rowKeyIndex.TryGetIndex(key, out rowIndex))
        {
            var rowVersion = _rowVersions.Get(rowIndex);
            if (rowVersion.DeleteVersion != VersionInfo.InvalidVersion &&
                rowVersion.DeleteVersion != tx.ID &&
                VersionInfo.IsVersionVisible(tx, rowVersion.DeleteVersion))
            {
                rowIndex = AppendNewRowVersion(key, properties, tx.ID);
                RegisterInsertUndo(tx, rowIndex, key);
                LogRelInsertionToWal(key, properties);
                return true;
            }

            if (TryGetLatestCommittedSnapshotCommitTs(rowIndex, out var latestCommitTs) &&
                latestCommitTs != VersionInfo.AlwaysInsertedVersion &&
                latestCommitTs > tx.StartTS)
            {
                throw new InvalidOperationException($"Write-write conflict updating row {rowIndex}.");
            }
        }

        rowIndex = UpsertInternal(key, properties, tx.ID);
        RegisterInsertUndo(tx, rowIndex, key);
        LogRelInsertionToWal(key, properties);
        return true;
    }

    public int Insert(Transaction.Transaction tx, EdgeKey key, Dictionary<string, object> properties)
    {
        using var guard = _rowLock.EnterScope();
        var rowIndex = AppendNewRowVersion(key, properties, tx.ID);
        RegisterInsertUndo(tx, rowIndex, key);
        LogRelInsertionToWal(key, properties);
        return rowIndex;
    }

    private int UpsertInternal(EdgeKey key, Dictionary<string, object> properties, ulong insertVersion)
    {
        if (_rowKeyIndex.TryGetIndex(key, out var rowIndex))
        {
            _compatibilityRows.ReplaceRow(rowIndex, properties);
            if (insertVersion == VersionInfo.AlwaysInsertedVersion)
                CommitColumnSnapshot(rowIndex, properties, VersionInfo.AlwaysInsertedVersion);
            var rowVersion = _rowVersions.Get(rowIndex);
            if (rowVersion.InsertVersion == VersionInfo.InvalidVersion)
                rowVersion = rowVersion with { InsertVersion = insertVersion };
            if (rowVersion.DeleteVersion == insertVersion)
                rowVersion = rowVersion with { DeleteVersion = VersionInfo.InvalidVersion };
            _rowVersions.Set(rowIndex, rowVersion);
            return rowIndex;
        }

        rowIndex = _rowKeyIndex.Count;
        _rowKeyIndex.Add(key);
        _data[key] = properties;
        _rowVersions.Add(insertVersion);
        if (insertVersion == VersionInfo.AlwaysInsertedVersion)
            _columnMirror.AppendCommittedRow(_edgeKeys.Count, properties);
        else
            AppendColumnRow(properties);
        _adjacencyIndex.Add(key, rowIndex);
        return rowIndex;
    }

    private int AppendCommittedRow(EdgeKey key, Dictionary<string, object> properties)
    {
        var rowIndex = _rowKeyIndex.Count;
        _rowKeyIndex.Add(key);
        _rowVersions.Add(VersionInfo.AlwaysInsertedVersion);
        _columnMirror.AppendCommittedRow(_edgeKeys.Count, properties);
        _adjacencyIndex.Add(key, rowIndex);
        _data[key] = _propertyStore.BuildVisibleProperties(ulong.MaxValue, rowIndex);
        return rowIndex;
    }

    private int AppendNewRowVersion(EdgeKey key, Dictionary<string, object> properties, ulong insertVersion)
    {
        var rowIndex = _rowKeyIndex.Count;
        _rowKeyIndex.Add(key);
        _rowVersions.Add(insertVersion);
        AppendColumnRow(properties);
        _adjacencyIndex.Add(key, rowIndex);
        return rowIndex;
    }

    public bool Remove(EdgeKey key)
    {
        using var guard = _rowLock.EnterScope();
        if (!_rowKeyIndex.TryGetIndex(key, out var rowIndex))
            return false;
        var (lastIndex, lastKey, moved) = _rowKeyIndex.RemoveSwap(key, rowIndex);

        _adjacencyIndex.Remove(key, rowIndex);

        if (moved)
        {
            _adjacencyIndex.Replace(lastKey, lastIndex, rowIndex);
        }
        _data.Remove(key);
        _rowVersions.Copy(rowIndex, lastIndex);
        _rowVersions.RemoveLast();

        foreach (var col in _columns.Values)
        {
            col[rowIndex] = col[lastIndex];
            col.RemoveAt(lastIndex);
        }
        foreach (var columnStore in _columnStores.Values)
        {
            if (rowIndex != lastIndex)
                columnStore.MoveRow(lastIndex, rowIndex);
            columnStore.Truncate(lastIndex);
        }

        return true;
    }

    public bool Remove(Transaction.Transaction tx, EdgeKey key)
    {
        using var guard = _rowLock.EnterScope();
        if (!TryFindVisibleRowIndex(tx, key, out var rowIndex))
            return false;
        return Remove(tx, rowIndex);
    }

    public bool Remove(Transaction.Transaction tx, int rowIndex)
    {
        using var guard = _rowLock.EnterScope();
        return RemoveRow(tx, rowIndex, firstParallel: false);
    }

    private bool RemoveRow(Transaction.Transaction tx, int rowIndex, bool firstParallel)
    {
        if (rowIndex < 0 || rowIndex >= _rowKeyIndex.Count || !_rowVersions.IsVisible(tx, rowIndex))
            return false;

        var rowVersion = _rowVersions.Get(rowIndex);
        if (rowVersion.DeleteVersion == tx.ID)
            return true;
        if (rowVersion.DeleteVersion != VersionInfo.InvalidVersion && rowVersion.DeleteVersion > tx.StartTS)
            throw new InvalidOperationException($"Write-write conflict deleting row {rowIndex}.");
        ThrowIfColumnWriteConflict(rowIndex, tx, "deleting");
        tx.TrackVersionedRowAction(Storage.UndoRecordType.DELETE_INFO, UndoReplayHandler, rowIndex);
        _rowVersions.Set(rowIndex, rowVersion with { DeleteVersion = tx.ID });
        var key = _rowKeyIndex[rowIndex];
        PersistEdgeChange(tx, rowIndex, null, firstParallel);
        _wal?.LogRelDeletion(_tableId, key.From.GetHashCode(), key.To.GetHashCode(), rowIndex);
        return true;
    }

    /// <summary>Whether the node has a relationship in this table that the transaction can see.</summary>
    internal bool HasIncident(Transaction.Transaction tx, object id, ulong? tableId, bool outgoing, bool incoming)
    {
        using var guard = _rowLock.EnterScope();
        return (outgoing && Any(_adjacencyIndex.GetOutgoing(id), true)) ||
               (incoming && Any(_adjacencyIndex.GetIncoming(id), false));

        bool Any(IReadOnlyList<AdjacencyEntry> rows, bool source)
        {
            foreach (var row in rows)
            {
                if (row.RowIndex >= _rowKeyIndex.Count || !_rowVersions.IsVisible(tx, row.RowIndex)) continue;
                var key = _rowKeyIndex[row.RowIndex];
                var owner = source ? key.FromTableId : key.ToTableId;
                if (owner == null || owner == tableId) return true;
            }
            return false;
        }
    }

    internal void RemoveIncident(Transaction.Transaction tx, object id, ulong? tableId, bool outgoing, bool incoming)
    {
        using var guard = _rowLock.EnterScope();
        if (outgoing) RemoveDirection(_adjacencyIndex.GetOutgoing(id), true);
        if (incoming) RemoveDirection(_adjacencyIndex.GetIncoming(id), false);

        void RemoveDirection(IReadOnlyList<AdjacencyEntry> rows, bool source)
        {
            // Once earlier parallel edges have been deleted, each graph-log deletion addresses ordinal zero.
            // Normal inserts append in physical order. A legacy swap-remove can disturb that order.
            if (_graphLog?.IsEnabled == true)
                for (int i = 1; i < rows.Count; i++)
                    if (rows[i].RowIndex < rows[i - 1].RowIndex)
                    {
                        rows = rows.OrderBy(row => row.RowIndex).ToArray();
                        break;
                    }
            foreach (var row in rows)
            {
                var key = _rowKeyIndex[row.RowIndex];
                var owner = source ? key.FromTableId : key.ToTableId;
                if (owner == null || owner == tableId) RemoveRow(tx, row.RowIndex, firstParallel: true);
            }
        }
    }

    /// <summary>
    /// WAL recovery: directly removes the relationship at the given row index,
    /// bypassing transaction checks and WAL logging.
    /// </summary>
    internal void RemoveByRowIndex(long rowOffset)
    {
        var rowIndex = (int)rowOffset;
        if (rowIndex < 0 || rowIndex >= _edgeKeys.Count)
            return;

        var key = _edgeKeys[rowIndex];
        _rowVersions.Set(rowIndex, _rowVersions.Get(rowIndex) with
        {
            DeleteVersion = VersionInfo.AlwaysInsertedVersion
        });
        _data.Remove(key);
    }

    /// <summary>
    /// WAL recovery: directly updates a property value at the given row offset,
    /// bypassing transaction checks and WAL logging.
    /// </summary>
    internal void SetPropertyByRowIndex(long rowOffset, string propertyName, object? value)
    {
        var rowIndex = (int)rowOffset;
        if (rowIndex < 0 || rowIndex >= _edgeKeys.Count)
            return;

        var columnStore = GetOrCreateColumnStore(propertyName);
        columnStore.DirectSet(rowIndex, value);

        // Also update the compatibility _data view
        var key = _edgeKeys[rowIndex];
        if (_data.TryGetValue(key, out var props))
            props[propertyName] = value!;
    }

    public bool TryGetProperties(EdgeKey key, out Dictionary<string, object>? props)
    {
        using var guard = _rowLock.EnterScope();
        if (!_rowKeyIndex.TryGetIndex(key, out var rowIndex))
        {
            props = null;
            return false;
        }

        if (!_rowVersions.IsCommittedVisible(rowIndex))
        {
            props = null;
            return false;
        }

        return _data.TryGetValue(key, out props);
    }

    public bool TryGetProperties(
        Transaction.Transaction tx,
        EdgeKey key,
        out Dictionary<string, object>? props)
    {
        using var guard = _rowLock.EnterScope();
        if (!TryFindVisibleRowIndex(tx, key, out var rowIndex))
        {
            props = null;
            return false;
        }

        props = GetVisibleProperties(tx, rowIndex);
        return props is not null;
    }

    public bool SetProperty(Transaction.Transaction tx, EdgeKey key, string propertyName, object? value)
    {
        using var guard = _rowLock.EnterScope();
        if (!TryFindVisibleRowIndex(tx, key, out var rowIndex))
            return false;
        return SetProperty(tx, rowIndex, propertyName, value);
    }

    public bool SetProperty(Transaction.Transaction tx, int rowIndex, string propertyName, object? value)
    {
        using var guard = _rowLock.EnterScope();
        if (rowIndex < 0 || rowIndex >= _rowKeyIndex.Count || !_rowVersions.IsVisible(tx, rowIndex))
            return false;
        var rowVersion = _rowVersions.Get(rowIndex);
        if (HasDeleteConflict(tx, rowVersion))
            throw new InvalidOperationException($"Write-write conflict updating row {rowIndex}.");

        ThrowIfColumnWriteConflict(rowIndex, tx, "updating");
        RegisterRowUpdateUndo(tx, rowIndex, _rowKeyIndex[rowIndex], propertyName);
        var columnStore = GetOrCreateColumnStore(propertyName);
        columnStore.Update(tx, rowIndex, value);
        var key = _rowKeyIndex[rowIndex];
        if (_graphLog?.IsEnabled == true)
            PersistEdgeChange(tx, rowIndex, _propertyStore.BuildVisibleProperties(tx, rowIndex));
        _wal?.LogRelUpdate(_tableId, GetColumnOrdinal(propertyName),
            key.From.GetHashCode(), key.To.GetHashCode(), rowIndex, value);
        return true;
    }

    private uint GetColumnOrdinal(string propertyName)
    {
        uint ordinal = 0;
        foreach (var colName in _columnStores.Keys)
        {
            if (string.Equals(colName, propertyName, StringComparison.OrdinalIgnoreCase))
                return ordinal;
            ordinal++;
        }
        return ordinal;
    }

    private void LogRelInsertionToWal(EdgeKey key, Dictionary<string, object> properties)
    {
        if (_wal == null) return;
        var colNames = properties.Keys.ToArray();
        var row = new List<object?>(properties.Values.Select(v => (object?)v));
        _wal.LogTableInsertion(_tableId, 1 /* REL */, colNames, new List<List<object?>> { row });
    }

    private bool TryReadScanRow(int index, Transaction.Transaction? tx, out EdgeKey key, out Dictionary<string, object> properties)
    {
        using var guard = _rowLock.EnterScope();
        if (index >= _rowKeyIndex.Count || !(tx == null ? _rowVersions.IsCommittedVisible(index) : _rowVersions.IsVisible(tx, index)))
        {
            key = default!;
            properties = null!;
            return false;
        }
        key = _rowKeyIndex[index];
        properties = (tx == null ? BuildVisibleProperties(ulong.MaxValue, index) : GetVisibleProperties(tx, index))!;
        return properties != null;
    }

    public IEnumerable<KeyValuePair<EdgeKey, Dictionary<string, object>>> EnumerateRows(Transaction.Transaction? tx = null)
    {
        // Release the table lock before passing a row to downstream operators.
        int limit = Count;
        for (int i = 0; i < limit; ++i)
            if (TryReadScanRow(i, tx, out var key, out var properties))
                yield return new(key, properties);
    }

    public IEnumerable<KeyValuePair<RelRowRef, Dictionary<string, object>>> EnumerateRowsWithRefs(
        string tableName, Transaction.Transaction tx)
    {
        // Release the table lock before passing a row to downstream operators.
        int limit = Count;
        for (int i = 0; i < limit; ++i)
            if (TryReadScanRow(i, tx, out var key, out var properties))
                yield return new(new RelRowRef(tableName, i, key), properties);
    }

    public IReadOnlyList<AdjacencyEntry> GetOutgoingEdgeRows(object nodeId)
    {
        using var guard = _rowLock.EnterScope();
        return _adjacencyIndex.GetOutgoing(nodeId).ToArray();
    }

    public IReadOnlyList<AdjacencyEntry> GetIncomingEdgeRows(object nodeId)
    {
        using var guard = _rowLock.EnterScope();
        return _adjacencyIndex.GetIncoming(nodeId).ToArray();
    }

    public bool TryGetRowByIndex(int rowIndex, out EdgeKey key, out Dictionary<string, object>? props)
    {
        using var guard = _rowLock.EnterScope();
        if (rowIndex < 0 || rowIndex >= _rowKeyIndex.Count)
        {
            key = default;
            props = null;
            return false;
        }

        if (!_rowVersions.IsCommittedVisible(rowIndex))
        {
            key = default;
            props = null;
            return false;
        }

        key = _rowKeyIndex[rowIndex];
        props = BuildVisibleProperties(ulong.MaxValue, rowIndex);
        return props is not null;
    }

    public bool TryGetRowByIndex(
        Transaction.Transaction tx,
        int rowIndex,
        out EdgeKey key,
        out Dictionary<string, object>? props)
    {
        using var guard = _rowLock.EnterScope();
        if (rowIndex < 0 || rowIndex >= _rowKeyIndex.Count)
        {
            key = default;
            props = null;
            return false;
        }

        if (!_rowVersions.IsVisible(tx, rowIndex))
        {
            key = default;
            props = null;
            return false;
        }

        key = _rowKeyIndex[rowIndex];
        props = GetVisibleProperties(tx, rowIndex);
        return props is not null;
    }

    public bool ReplaceRow(Transaction.Transaction tx, int rowIndex, Dictionary<string, object> properties)
    {
        using var guard = _rowLock.EnterScope();
        if (rowIndex < 0 || rowIndex >= _rowKeyIndex.Count || !_rowVersions.IsVisible(tx, rowIndex))
            return false;

        var rowVersion = _rowVersions.Get(rowIndex);
        if (HasDeleteConflict(tx, rowVersion))
            throw new InvalidOperationException($"Write-write conflict updating row {rowIndex}.");

        ThrowIfColumnWriteConflict(rowIndex, tx, "updating");
        RegisterRowUpdateUndo(tx, rowIndex, _rowKeyIndex[rowIndex]);
        _propertyStore.ClearRowProperties(tx, rowIndex);
        _propertyStore.ApplyRowProperties(tx, rowIndex, properties);
        PersistEdgeChange(tx, rowIndex, properties);
        return true;
    }

    public IEnumerable<KeyValuePair<EdgeKey, Dictionary<string, object>>> EnumerateOutgoingRows(
        object nodeId,
        Transaction.Transaction? tx = null)
    {
        foreach (var entry in GetOutgoingEdgeRows(nodeId))
        {
            if (tx is null)
            {
                if (TryGetRowByIndex(entry.RowIndex, out var key, out var props) && props is not null)
                    yield return new KeyValuePair<EdgeKey, Dictionary<string, object>>(key, props);
                continue;
            }

            if (TryGetRowByIndex(tx, entry.RowIndex, out var keyTx, out var propsTx) && propsTx is not null)
                yield return new KeyValuePair<EdgeKey, Dictionary<string, object>>(keyTx, propsTx);
        }
    }

    public IEnumerable<KeyValuePair<RelRowRef, Dictionary<string, object>>> EnumerateOutgoingRowsWithRefs(
        string tableName,
        object nodeId,
        Transaction.Transaction tx)
    {
        foreach (var entry in GetOutgoingEdgeRows(nodeId))
        {
            if (TryGetRowByIndex(tx, entry.RowIndex, out var key, out var props) && props is not null)
                yield return new KeyValuePair<RelRowRef, Dictionary<string, object>>(new RelRowRef(tableName, entry.RowIndex, key), props);
        }
    }

    public IEnumerable<KeyValuePair<EdgeKey, Dictionary<string, object>>> EnumerateIncomingRows(
        object nodeId,
        Transaction.Transaction? tx = null)
    {
        foreach (var entry in GetIncomingEdgeRows(nodeId))
        {
            if (tx is null)
            {
                if (TryGetRowByIndex(entry.RowIndex, out var key, out var props) && props is not null)
                    yield return new KeyValuePair<EdgeKey, Dictionary<string, object>>(key, props);
                continue;
            }

            if (TryGetRowByIndex(tx, entry.RowIndex, out var keyTx, out var propsTx) && propsTx is not null)
                yield return new KeyValuePair<EdgeKey, Dictionary<string, object>>(keyTx, propsTx);
        }
    }

    public IEnumerable<KeyValuePair<RelRowRef, Dictionary<string, object>>> EnumerateIncomingRowsWithRefs(
        string tableName,
        object nodeId,
        Transaction.Transaction tx)
    {
        foreach (var entry in GetIncomingEdgeRows(nodeId))
        {
            if (TryGetRowByIndex(tx, entry.RowIndex, out var key, out var props) && props is not null)
                yield return new KeyValuePair<RelRowRef, Dictionary<string, object>>(new RelRowRef(tableName, entry.RowIndex, key), props);
        }
    }

    private void AppendColumnRow(Dictionary<string, object> properties)
        => _columnMirror.AppendRow(_edgeKeys.Count, properties);

    private void OverwriteColumnRow(int rowIndex, Dictionary<string, object> properties)
        => _columnMirror.OverwriteRow(rowIndex, _edgeKeys.Count, properties);

    private static bool HaveEquivalentProperties(
        Dictionary<string, object> left,
        Dictionary<string, object> right)
    {
        if (left.Count != right.Count)
            return false;

        foreach (var (key, leftValue) in left)
        {
            if (!right.TryGetValue(key, out var rightValue) || !Equals(leftValue, rightValue))
                return false;
        }

        return true;
    }

    private void RefreshCommittedCompatibilityView()
    {
        _data.Clear();
        for (var rowIndex = 0; rowIndex < _rowKeyIndex.Count; rowIndex++)
        {
            if (!_rowVersions.IsCommittedVisible(rowIndex))
                continue;

            var key = _rowKeyIndex[rowIndex];
            var props = _propertyStore.BuildVisibleProperties(ulong.MaxValue, rowIndex);
            _data[key] = props;
        }
    }

    public void CommitVersionedChanges(Transaction.Transaction tx, ulong commitTS)
    {
        using var guard = _rowLock.EnterScope();
        var insertedRows = new HashSet<int>();
        var rowsWithColumnUpdates = new HashSet<int>();

        for (var i = 0; i < _rowVersions.Count; i++)
        {
            if (_propertyStore.HasRowColumnVersion(i, tx.ID))
                rowsWithColumnUpdates.Add(i);
        }
        _rowVersions.Commit(tx, commitTS, insertedRows);

        foreach (var columnStore in _columnStores.Values)
            columnStore.CommitUpdates(tx, commitTS);

        var committedReader = new Transaction.Transaction(
            TransactionType.READ_ONLY,
            id: 1,
            startTS: commitTS);

        foreach (var rowIndex in rowsWithColumnUpdates)
        {
            var edgeKey = _rowKeyIndex[rowIndex];
            var props = _propertyStore.BuildVisibleProperties(committedReader, rowIndex);
            _compatibilityRows.ReplaceRow(rowIndex, props);
        }

        foreach (var rowIndex in insertedRows)
        {
            if (rowsWithColumnUpdates.Contains(rowIndex))
                continue;
            var props = _propertyStore.BuildVisibleProperties(committedReader, rowIndex);
            _propertyStore.CommitSnapshot(rowIndex, props, commitTS);
        }

        RefreshCommittedCompatibilityView();
    }

    public void CommitVersions(Transaction.Transaction tx, ulong commitTS)
        => CommitVersionedChanges(tx, commitTS);

    public void RollbackVersionedChanges(Transaction.Transaction tx)
    {
        using var guard = _rowLock.EnterScope();
        _rowVersions.Rollback(tx);

        foreach (var columnStore in _columnStores.Values)
            columnStore.RollbackUpdates(tx);
        TrimRolledBackTail();
        RefreshCommittedCompatibilityView();
    }

    public void RollbackVersions(Transaction.Transaction tx)
        => RollbackVersionedChanges(tx);

    private Dictionary<string, object>? GetVisibleProperties(Transaction.Transaction tx, int rowIndex)
        => GetCommittedPropertiesVisibleTo(tx, rowIndex);

    private bool HasDeleteConflict(Transaction.Transaction tx, RowVersionState rowVersion)
        => rowVersion.DeleteVersion != VersionInfo.InvalidVersion &&
           rowVersion.DeleteVersion != tx.ID &&
           rowVersion.DeleteVersion > tx.StartTS;

    private void ThrowIfColumnWriteConflict(int rowIndex, Transaction.Transaction tx, string operation)
        => _propertyStore.ThrowIfWriteConflict(rowIndex, tx, operation);

    private void TrimRolledBackTail()
    {
        var newCount = _rowVersions.GetTrimmedRowCount();

        if (newCount == _rowVersions.Count)
            return;

        _compatibilityRows.TrimTail(newCount, (key, i) =>
        {
            _adjacencyIndex.Remove(key, i);
            _rowKeyIndex.Remove(key);
            if (_outAdj.TryGetValue(key.From, out var siblings))
            {
                foreach (var sibling in siblings)
                    if (_rowKeyIndex[sibling.RowIndex] == key)
                        _rowIndexByKey[key] = sibling.RowIndex;
            }
        });
        _rowVersions.RemoveRange(newCount, _rowVersions.Count - newCount);
    }

    private Dictionary<string, object>? GetCommittedPropertiesVisibleTo(
        Transaction.Transaction tx,
        int rowIndex)
    {
        if (_columnStores.Count > 0)
        {
            if (TryGetLatestCommittedSnapshotCommitTs(rowIndex, out var latestCommitTs) &&
                latestCommitTs != VersionInfo.AlwaysInsertedVersion &&
                latestCommitTs > tx.StartTS)
            {
                return _propertyStore.BuildVisibleProperties(tx.StartTS, rowIndex);
            }

            return _propertyStore.BuildVisibleProperties(tx, rowIndex);
        }

        return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
    }

    private void CommitColumnSnapshot(int rowIndex, Dictionary<string, object> properties, ulong commitTs)
        => _propertyStore.CommitSnapshot(rowIndex, properties, commitTs);

    private bool TryGetLatestCommittedSnapshotCommitTs(int rowIndex, out ulong commitTs)
        => _propertyStore.TryGetLatestCommittedSnapshotCommitTs(rowIndex, out commitTs);

    private Dictionary<string, object> BuildVisibleProperties(Transaction.Transaction tx, int rowIndex)
        => _propertyStore.BuildVisibleProperties(tx, rowIndex);

    private Dictionary<string, object> BuildVisibleProperties(ulong visibleCommitVersion, int rowIndex)
        => _propertyStore.BuildVisibleProperties(visibleCommitVersion, rowIndex);

    private Column GetOrCreateColumnStore(string name)
    {
        if (_columnStores.TryGetValue(name, out var existing))
            return existing;

        var columnStore = _columnFactory?.CreateColumn(name, Math.Max(1024, _rowKeyIndex.Count))
            ?? new Column(name, Math.Max(1024, _rowKeyIndex.Count));
        for (var i = 0; i < _rowKeyIndex.Count; i++)
            columnStore.Append(null);
        _columnStores[name] = columnStore;
        return columnStore;
    }

    private bool HasRowColumnVersion(int rowIndex, ulong version)
        => _propertyStore.HasRowColumnVersion(rowIndex, version);

    internal bool AddProperty(string propertyName, object? defaultValue = null)
    {
        if (_columnStores.ContainsKey(propertyName))
            return false;

        var columnStore = _columnFactory?.CreateColumn(propertyName, Math.Max(1024, _rowKeyIndex.Count))
            ?? new Column(propertyName, Math.Max(1024, _rowKeyIndex.Count));
        var compatibilityColumn = new List<object?>(_rowKeyIndex.Count);
        for (var i = 0; i < _rowKeyIndex.Count; i++)
        {
            columnStore.Append(defaultValue);
            compatibilityColumn.Add(defaultValue);
        }

        _columnStores[propertyName] = columnStore;
        _columns[propertyName] = compatibilityColumn;
        if (defaultValue is not null)
        {
            foreach (var row in _data.Values)
                row[propertyName] = defaultValue;
        }
        return true;
    }

    internal bool DropProperty(string propertyName)
    {
        var removed = _columnStores.Remove(propertyName);
        removed = _columns.Remove(propertyName) || removed;
        if (!removed)
            return false;

        foreach (var row in _data.Values)
            row.Remove(propertyName);

        return true;
    }

    private bool TryFindVisibleRowIndex(Transaction.Transaction tx, EdgeKey key, out int rowIndex)
        => _rowKeyIndex.TryFindVisibleIndex(key, i => IsRowVisibleTo(tx, i), out rowIndex);

    private bool IsRowVisibleTo(Transaction.Transaction tx, int rowIndex)
        => _rowVersions.IsVisible(tx, rowIndex);

    private void RegisterInsertUndo(Transaction.Transaction tx, int rowIndex, EdgeKey key)
    {
        tx.TrackVersionedRowAction(Storage.UndoRecordType.INSERT_INFO, UndoReplayHandler, rowIndex);
    }

    private void RegisterRowUpdateUndo(
        Transaction.Transaction tx,
        int rowIndex,
        EdgeKey key,
        string? propertyName = null)
    {
        tx.TrackVersionedRowAction(Storage.UndoRecordType.UPDATE_INFO, UndoReplayHandler, rowIndex);
    }

    void IRowUndoReplayHost.ReplaceCommittedRow(int rowIndex, Dictionary<string, object> properties)
        => _compatibilityRows.ReplaceRow(rowIndex, properties);

    void IRowUndoReplayHost.TrimRolledBackTail()
        => TrimRolledBackTail();

    private void PersistEdgeChange(Transaction.Transaction tx, int rowIndex, Dictionary<string, object>? properties, bool firstParallel = false)
    {
        if (_graphLog?.IsEnabled != true || _tableName == null)
            return;

        var key = _rowKeyIndex[rowIndex];
        int ordinal = 0;
        // The graph log contains preceding changes in this writer’s operation order.
        if (!firstParallel)
        {
            foreach (var entry in _outAdj[key.From])
            {
                if (entry.RowIndex >= rowIndex || _rowKeyIndex[entry.RowIndex] != key)
                    continue;
                if (_rowVersions.IsVisible(tx, entry.RowIndex))
                    ordinal++;
            }
        }
        _graphLog.AppendEdgeChange(_tableName, key, ordinal, properties);
    }

    internal void ReplayEdgeChange(EdgeKey key, int ordinal, Dictionary<string, object>? properties)
    {
        foreach (var entry in GetOutgoingEdgeRows(key.From).OrderBy(entry => entry.RowIndex))
        {
            int row = entry.RowIndex;
            if (_rowKeyIndex[row] != key || !_rowVersions.IsCommittedVisible(row))
                continue;
            if (ordinal > 0)
            {
                ordinal--;
                continue;
            }
            if (ordinal < 0)
                break;

            if (properties == null)
                _rowVersions.Set(row, _rowVersions.Get(row) with { DeleteVersion = VersionInfo.AlwaysInsertedVersion });
            else
            {
                _compatibilityRows.ReplaceRow(row, properties);
                CommitColumnSnapshot(row, properties, VersionInfo.AlwaysInsertedVersion);
            }
            if (_rowKeyIndex.TryFindVisibleIndex(key, _rowVersions.IsCommittedVisible, out int latest))
                _data[key] = _propertyStore.BuildVisibleProperties(ulong.MaxValue, latest);
            else
                _data.Remove(key);
            return;
        }
        throw new System.IO.InvalidDataException($"Graph log refers to a missing relationship between {key.From} and {key.To}.");
    }

}

internal sealed record QualifiedEndpoint(ulong TableId, object Key);

internal record EdgeKey(object StoredFrom, object StoredTo)
{
    public override string ToString() => $"EdgeKey {{ From = {From}, To = {To} }}";
    public object From => StoredFrom is QualifiedEndpoint endpoint ? endpoint.Key : StoredFrom;
    public object To => StoredTo is QualifiedEndpoint endpoint ? endpoint.Key : StoredTo;
    public ulong? FromTableId => (StoredFrom as QualifiedEndpoint)?.TableId;
    public ulong? ToTableId => (StoredTo as QualifiedEndpoint)?.TableId;
}
internal readonly record struct RelRowRef(string TableName, int RowIndex, EdgeKey EdgeKey);
public sealed record NodeRow(object Id, Dictionary<string, object> Properties, long Offset);

/// <summary>
/// Core database object. Owns the catalog, buffer manager, transaction manager,
/// storage layer, graph log/store, and now node property indexes.
/// </summary>
public partial class BogDatabase : IDisposable
{
    private readonly DatabaseMetricsRegistry _metricsRegistry = new();

    internal DatabaseMetricsRegistry MetricsRegistry => _metricsRegistry;

    public BogDatabaseMetricsSnapshot GetMetricsSnapshot()
        => _metricsRegistry.Snapshot();

    public void ResetMetrics()
        => _metricsRegistry.Reset();

    public BogDatabaseOptions Options { get; }
    private readonly CatalogModel _catalog;
    public CatalogModel Catalog
    {
        get { TransactionManager.ThrowIfFaulted(); return _catalog; }
    }
    public Storage.BufferManager.BufferManager BufferManager { get; }
    public TransactionManager TransactionManager { get; }
    public Storage.StorageManager StorageManager { get; }
    internal Storage.GraphLogWriter GraphLog { get; }
    internal Storage.GraphStore GraphStore { get; }
    internal bool IsInMemory => _isInMemory;
    public bool IsReadOnly { get; }
    public string DatabasePath { get; }
    /// <summary>Registry of table functions registered by loaded extensions.</summary>
    public Extension.FunctionRegistry FunctionRegistry { get; }
    /// <summary>Registry of standalone table functions registered by loaded extensions.</summary>
    public Extension.StandaloneTableFunctionRegistry StandaloneTableFunctionRegistry { get; }
    /// <summary>Registry of scalar functions registered by loaded extensions.</summary>
    public Extension.ScalarFunctionRegistry ScalarFunctionRegistry { get; }
    /// <summary>This database's sequence counters (nextval/currval/setval, SHOW_SEQUENCES).</summary>
    internal Function.Sequence.SequenceStore Sequences { get; }
    public Extension.ExtensionManager ExtensionManager { get; }

    private readonly bool _isInMemory;
    private readonly bool _openedExistingLayout;
    private readonly ColumnFactory _columnFactory;
    private const string CatalogFileName = "catalog.bin";
    private const string GraphDataFileName = "graph-data.bin";
    private const string IndexDataFileName = "index-data.bin";
    private const string IndexDirectoryName = "indexes";
    private readonly Dictionary<string, VirtualFileSystem> _registeredFileSystems =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _registeredFileSystemOwners =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Extension.IStorageExtension> _registeredStorageExtensions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _registeredStorageExtensionOwners =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, object> _registeredExtensionServices =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _registeredExtensionServiceOwners =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Extension.AttachedDatabaseHandle> _attachedDatabases =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Extension.ExtensionOption> _extensionOptions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, object?> _extensionOptionValues =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _extensionOptionOwners =
        new(StringComparer.OrdinalIgnoreCase);
    private string? _currentExtensionOwner;

    private volatile Dictionary<string, NodeTableData> _nodeTables;
    private volatile Dictionary<string, RelTableData> _relTables;
    internal Dictionary<string, NodeTableData> NodeTables
    {
        get { TransactionManager.ThrowIfFaulted(); return _nodeTables; }
    }
    internal Dictionary<string, RelTableData> RelTables
    {
        get { TransactionManager.ThrowIfFaulted(); return _relTables; }
    }

    // Schemaless writes may introduce a storage table while a reader is traversing the
    // registry. The single writer publishes a new dictionary, preserving table order.
    internal void RegisterTable(string name, NodeTableData table)
    {
        var catalogId = Catalog.GetTableEntry(name)?.TableID;
        if (!_isInMemory || catalogId != (ulong)_nodeTables.Count || Catalog.NodeOrdinalsChanged)
            table.ScopeGdsOffsets(allowLegacy: !_openedExistingLayout && !Catalog.NodeOrdinalsChanged);
        BindTablePersistenceSurface(name, table);
        _nodeTables = new Dictionary<string, NodeTableData>(_nodeTables, _nodeTables.Comparer) { [name] = table };
    }

    internal void RegisterTable(string name, RelTableData table)
    {
        BindTablePersistenceSurface(name, table);
        _relTables = new Dictionary<string, RelTableData>(_relTables, _relTables.Comparer) { [name] = table };
    }

    // ── Hash Index Registry ───────────────────────────────────────────────────
    /// <summary>Per-table property indexes. Keyed by table name.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, NodePropertyIndex> _nodeIndexes
        = new(StringComparer.OrdinalIgnoreCase);
    internal IDictionary<string, NodePropertyIndex> NodeIndexes => _nodeIndexes;

    public IReadOnlyDictionary<string, VirtualFileSystem> RegisteredFileSystems => _registeredFileSystems;
    public IReadOnlyDictionary<string, Extension.IStorageExtension> RegisteredStorageExtensions => _registeredStorageExtensions;
    public IReadOnlyDictionary<string, Extension.AttachedDatabaseHandle> AttachedDatabases => _attachedDatabases;
    public IReadOnlyDictionary<string, Extension.ExtensionOption> ExtensionOptions => _extensionOptions;
    public IReadOnlyDictionary<string, object> RegisteredExtensionServices => _registeredExtensionServices;

    /// <summary>The snapshot to use for a table function invoked by the current statement.</summary>
    public Transaction.Transaction GetReadSnapshot() => TransactionManager.StatementSnapshot;

    /// <summary>Whether a committed-only index can serve this snapshot. Check under the
    /// index publication lock so a commit cannot change the index during the lookup.</summary>
    public bool CanReadLatestIndex(Transaction.Transaction snapshot) =>
        snapshot.IsReadOnly() && snapshot.StartTS == TransactionManager.LastCommittedTimestamp;

    /// <summary>Install a derived index built outside the commit lock only if no writer
    /// has changed it or staged an update since the build snapshot.</summary>
    public void PublishIndexIfCurrent(Transaction.Transaction snapshot, Action publish) =>
        TransactionManager.PublishIndexIfCurrent(snapshot, publish);

    public IEnumerable<KeyValuePair<object, Dictionary<string, object>>> EnumerateVisibleNodeRows(
        string tableName,
        Transaction.Transaction? transaction = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (!NodeTables.TryGetValue(tableName, out var table))
            return [];

        return table.EnumerateRows(transaction ?? TransactionManager.CaptureCommittedSnapshot());
    }

    public IEnumerable<NodeRow> EnumerateNodeRowsWithOffsets(
        string tableName,
        Transaction.Transaction? transaction = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (NodeTables.TryGetValue(tableName, out var table))
        {
            foreach (var row in table.EnumerateRowsWithOffsets(transaction ?? TransactionManager.CaptureCommittedSnapshot()))
                yield return new NodeRow(row.Id, NormalizeNodePropertiesForRead(tableName, row.Properties), row.Offset);

            yield break;
        }

        long persistedOffset = 0;
        foreach (var row in GraphStore.EnumerateNodes(tableName))
        {
            yield return new NodeRow(row.Key, NormalizeNodePropertiesForRead(tableName, row.Value), persistedOffset++);
        }
    }

    public bool TryGetNodeOffset(string tableName, object nodeId, out long offset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(nodeId);

        if (NodeTables.TryGetValue(tableName, out var table))
            return table.TryGetOffset(nodeId, out offset, TransactionManager.CaptureCommittedSnapshot());

        offset = 0;
        foreach (var row in GraphStore.EnumerateNodes(tableName))
        {
            if (StructuralValueComparer.AreEqual(row.Key, nodeId))
                return true;
            offset++;
        }

        offset = -1;
        return false;
    }

    public bool TryGetNodeRowByOffset(
        string tableName,
        long offset,
        Transaction.Transaction? transaction,
        out NodeRow? row)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        row = null;

        if (NodeTables.TryGetValue(tableName, out var table))
        {
            var found = table.TryGetByOffset(transaction ?? TransactionManager.CaptureCommittedSnapshot(),
                offset, out var nodeId, out var properties);
            if (!found || properties is null)
                return false;

            row = new NodeRow(nodeId, NormalizeNodePropertiesForRead(tableName, properties), offset);
            return true;
        }

        if (!GraphStore.TryGetNodeByOffset(tableName, offset, out var persistedNodeId, out var persistedProperties))
            return false;

        row = new NodeRow(persistedNodeId, NormalizeNodePropertiesForRead(tableName, persistedProperties), offset);
        return true;
    }

    public void RegisterFileSystem(string name, VirtualFileSystem fileSystem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(fileSystem);
        _registeredFileSystems[name] = fileSystem;
        if (!string.IsNullOrWhiteSpace(_currentExtensionOwner))
            _registeredFileSystemOwners[name] = _currentExtensionOwner;
        else
            _registeredFileSystemOwners.Remove(name);
    }

    public bool TryGetFileSystem(string name, out VirtualFileSystem fileSystem)
        => _registeredFileSystems.TryGetValue(name, out fileSystem!);

    public void RegisterStorageExtension(string name, Extension.IStorageExtension storageExtension)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(storageExtension);
        _registeredStorageExtensions[name] = storageExtension;
        if (!string.IsNullOrWhiteSpace(_currentExtensionOwner))
            _registeredStorageExtensionOwners[name] = _currentExtensionOwner;
        else
            _registeredStorageExtensionOwners.Remove(name);
    }

    public bool TryGetStorageExtension(string name, out Extension.IStorageExtension storageExtension)
        => _registeredStorageExtensions.TryGetValue(name, out storageExtension!);

    public bool TryResolveStorageExtension(string dbType, out Extension.IStorageExtension storageExtension)
    {
        if (_registeredStorageExtensions.TryGetValue(dbType, out storageExtension!))
            return true;

        foreach (var extension in _registeredStorageExtensions.Values)
        {
            if (extension.CanHandle(dbType))
            {
                storageExtension = extension;
                return true;
            }
        }

        storageExtension = null!;
        return false;
    }

    public void RegisterExtensionService(string name, object service)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(service);
        _registeredExtensionServices[name] = service;
        if (!string.IsNullOrWhiteSpace(_currentExtensionOwner))
            _registeredExtensionServiceOwners[name] = _currentExtensionOwner;
        else
            _registeredExtensionServiceOwners.Remove(name);
    }

    public bool TryGetExtensionService<T>(string name, out T service) where T : class
    {
        if (_registeredExtensionServices.TryGetValue(name, out var raw) && raw is T typed)
        {
            service = typed;
            return true;
        }

        service = null!;
        return false;
    }

    public void AddAttachedDatabase(Extension.AttachedDatabaseHandle attachedDatabase)
    {
        ArgumentNullException.ThrowIfNull(attachedDatabase);
        if (_attachedDatabases.ContainsKey(attachedDatabase.Alias))
            throw new InvalidOperationException($"Attached database alias '{attachedDatabase.Alias}' already exists.");
        foreach (var table in attachedDatabase.Tables.Values)
        {
            var functionName = GetAttachedTableFunctionName(attachedDatabase.Alias, table.Name);
            if (StandaloneTableFunctionRegistry.Contains(functionName))
            {
                throw new InvalidOperationException(
                    $"Attached table function '{functionName}' already exists.");
            }
        }

        _attachedDatabases[attachedDatabase.Alias] = attachedDatabase;
        foreach (var table in attachedDatabase.Tables.Values)
        {
            StandaloneTableFunctionRegistry.Register(
                new Extension.AttachedTableFunction(this, attachedDatabase.Alias, table));
        }
    }

    public bool TryGetAttachedDatabase(string alias, out Extension.AttachedDatabaseHandle attachedDatabase)
        => _attachedDatabases.TryGetValue(alias, out attachedDatabase!);

    public static string GetAttachedTableFunctionName(string alias, string tableName)
        => $"{alias}.{tableName}";

    public bool RemoveAttachedDatabase(string alias)
    {
        if (!_attachedDatabases.TryGetValue(alias, out var attachedDatabase))
            return false;

        foreach (var table in attachedDatabase.Tables.Values)
            StandaloneTableFunctionRegistry.Unregister(GetAttachedTableFunctionName(alias, table.Name));

        return _attachedDatabases.Remove(alias);
    }

    public void AddExtensionOption(string name, LogicalTypeID type, object? defaultValue, bool isConfidential = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var option = new Extension.ExtensionOption(name, type, defaultValue, isConfidential);
        _extensionOptions[name] = option;
        _extensionOptionValues[name] = defaultValue;
        if (!string.IsNullOrWhiteSpace(_currentExtensionOwner))
            _extensionOptionOwners[name] = _currentExtensionOwner;
        else
            _extensionOptionOwners.Remove(name);
    }

    public bool TryGetExtensionOption(string name, out Extension.ExtensionOption option)
        => _extensionOptions.TryGetValue(name, out option!);

    public object? GetExtensionOptionValue(string name)
    {
        if (!_extensionOptionValues.TryGetValue(name, out var value))
            throw new KeyNotFoundException($"Extension option {name} not found.");
        return value;
    }

    public void SetExtensionOption(string name, object? value)
    {
        if (!_extensionOptions.ContainsKey(name))
            throw new KeyNotFoundException($"Extension option {name} not found.");
        _extensionOptionValues[name] = value;
    }

    public IEnumerable<KeyValuePair<object, Dictionary<string, object>>> EnumerateNodeRows(string tableName)
    {
        var rows = NodeTables.TryGetValue(tableName, out var table)
            ? table.EnumerateRows(GetReadSnapshot())
            : GraphStore.EnumerateNodes(tableName);
        foreach (var (id, properties) in rows)
        {
            _metricsRegistry.AddNodeReads(1);
            yield return new(id, NormalizeNodePropertiesForRead(tableName, properties));
        }
    }

    /// <summary>
    /// Returns an amortized O(1), best-effort fingerprint of node-write activity for
    /// <paramref name="tableName"/>, reflecting the rows currently staged in the in-memory
    /// (uncheckpointed) overlay. Derived indexes such as the vector HNSW graph capture this at
    /// build time and re-check it at query time to detect that live inserts may have made them
    /// stale, so they can fall back to an exact scan for correctness. This is a staleness *hint*,
    /// not an authoritative row count: it does not by itself observe in-place property updates,
    /// and a checkpoint that flushes the overlay may shift it. Rebuild an index to refresh it fully.
    /// </summary>
    public long GetNodeWriteFingerprint(string tableName)
        => NodeTables.TryGetValue(tableName, out var table) ? table.Count : 0L;

    internal Dictionary<string, object> NormalizeNodePropertiesForRead(
        string tableName,
        Dictionary<string, object> properties,
        object? nodeId = null)
    {
        var entry = Catalog.GetTableCatalogEntry(null, tableName, useInternal: false);
        return BogDb.Core.Catalog.PropertyValueCoercion.CoerceProperties(entry, properties, new NodeProperties(tableName, properties.Count) { NodeId = nodeId });
    }

    internal Dictionary<string, object> NormalizeRelPropertiesForRead(
        string tableName,
        Dictionary<string, object> properties)
    {
        var entry = Catalog.GetTableCatalogEntry(null, tableName, useInternal: false);
        return BogDb.Core.Catalog.PropertyValueCoercion.CoerceProperties(entry, properties);
    }

    internal IDisposable EnterExtensionRegistrationScope(string owner)
    {
        var previousOwner = _currentExtensionOwner;
        _currentExtensionOwner = owner;
        return new ExtensionRegistrationScope(this, previousOwner);
    }

    internal void RemoveExtensionRegistrations(string owner)
    {
        FunctionRegistry.UnregisterOwnedBy(owner);
        StandaloneTableFunctionRegistry.UnregisterOwnedBy(owner);
        ScalarFunctionRegistry.UnregisterOwnedBy(owner);

        foreach (var entry in _registeredFileSystemOwners.Where(kvp =>
                     string.Equals(kvp.Value, owner, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _registeredFileSystems.Remove(entry.Key);
            _registeredFileSystemOwners.Remove(entry.Key);
        }

        foreach (var entry in _registeredStorageExtensionOwners.Where(kvp =>
                     string.Equals(kvp.Value, owner, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _registeredStorageExtensions.Remove(entry.Key);
            _registeredStorageExtensionOwners.Remove(entry.Key);
        }

        foreach (var entry in _registeredExtensionServiceOwners.Where(kvp =>
                     string.Equals(kvp.Value, owner, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _registeredExtensionServices.Remove(entry.Key);
            _registeredExtensionServiceOwners.Remove(entry.Key);
        }

        foreach (var entry in _attachedDatabases.Where(kvp =>
                     string.Equals(kvp.Value.ExtensionName, owner, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            RemoveAttachedDatabase(entry.Key);
        }

        foreach (var entry in _extensionOptionOwners.Where(kvp =>
                     string.Equals(kvp.Value, owner, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _extensionOptions.Remove(entry.Key);
            _extensionOptionValues.Remove(entry.Key);
            _extensionOptionOwners.Remove(entry.Key);
        }
    }

    /// <summary>Get (or create) the NodePropertyIndex for a given table.</summary>
    internal NodePropertyIndex GetNodePropertyIndex(string tableName)
        => _nodeIndexes.GetOrAdd(tableName, static _ => new NodePropertyIndex());

    /// <summary>
    /// Look up a key in the named table's property index.
    /// Returns true and sets <paramref name="nodeOffset"/> if found.
    /// </summary>
    internal bool TryIndexLookup(string tableName, string propertyName, object key, out long nodeOffset)
    {
        _metricsRegistry.AddIndexLookups(1);
        nodeOffset = -1;
        if (!NodeIndexes.TryGetValue(tableName, out var idx) ||
            !idx.TryLookupAll(propertyName, key, out var nodeOffsets))
        {
            return false;
        }

        if (NodeTables.TryGetValue(tableName, out var table))
        {
            for (var i = nodeOffsets.Count - 1; i >= 0; i--)
            {
                if (!table.TryGetByOffset(nodeOffsets[i], out _, out var props) || props is null)
                    continue;

                var normalizedProps = NormalizeNodePropertiesForRead(tableName, props);
                if (!normalizedProps.TryGetValue(propertyName, out var propertyValue) ||
                    !StructuralValueComparer.AreEqual(propertyValue, key))
                {
                    continue;
                }

                nodeOffset = nodeOffsets[i];
                return true;
            }
        }
        else
        {
            for (var i = nodeOffsets.Count - 1; i >= 0; i--)
            {
                if (!GraphStore.TryGetNodeByOffset(tableName, nodeOffsets[i], out _, out var props) || props is null)
                    continue;

                var normalizedProps = NormalizeNodePropertiesForRead(tableName, props);
                if (!normalizedProps.TryGetValue(propertyName, out var propertyValue) ||
                    !StructuralValueComparer.AreEqual(propertyValue, key))
                {
                    continue;
                }

                nodeOffset = nodeOffsets[i];
                return true;
            }
        }

        return false;
    }

    private readonly List<BogDb.Core.Extension.INodeMutationListener> _nodeMutationListeners = new();

    /// <summary>
    /// Registers a listener notified of node upserts/deletes so extensions can incrementally maintain
    /// derived indexes (vector, FTS). Notifications fire inside write transactions, before commit; see
    /// <see cref="BogDb.Core.Extension.INodeMutationListener"/> for the commit-deferral contract.
    /// </summary>
    public void RegisterNodeMutationListener(BogDb.Core.Extension.INodeMutationListener listener)
    {
        if (listener != null && !_nodeMutationListeners.Contains(listener))
            _nodeMutationListeners.Add(listener);
    }

    internal void NotifyNodeMutation(
        Transaction.Transaction tx,
        string tableName,
        object id,
        BogDb.Core.Extension.NodeMutationKind kind,
        IReadOnlyDictionary<string, object>? properties)
    {
        // Only fire for live write transactions with registered listeners — recovery/checkpoint/dummy
        // transactions are excluded (indexes are rebuilt on open), and the common no-listener case is free.
        if (_nodeMutationListeners.Count == 0 || tx == null || !tx.IsWriteTransaction())
            return;

        foreach (var listener in _nodeMutationListeners)
            listener.OnNodeMutation(tx, tableName, id, kind, properties);
    }

    /// <summary>
    /// Update all registered property indexes for a node that was just written.
    /// Called by PhysicalInsert and BogConnection insert paths after writing to NodeTables.
    /// Only indexed properties are touched — mirrors UpdateIndexesForNode in BogConnection.
    /// </summary>
    internal void UpdateNodeIndexes(string tableName, Transaction.Transaction tx, object id, Dictionary<string, object> props, NodeTableData table)
    {
        NotifyNodeMutation(tx, tableName, id, BogDb.Core.Extension.NodeMutationKind.Upsert, props);

        if (!NodeIndexes.TryGetValue(tableName, out var nodeIdx) || !nodeIdx.HasAnyIndex)
            return;

        if (!table.TryGetOffset(id, out var offset))
            return;

        var normalizedProps = NormalizeNodePropertiesForRead(tableName, props);
        var oldProps = table.TryGetByOffset(offset, out _, out var committed) && committed != null
            ? NormalizeNodePropertiesForRead(tableName, committed) : null;

        foreach (var propertyName in nodeIdx.IndexedProperties)
        {
            normalizedProps.TryGetValue(propertyName, out var value);
            if (oldProps != null && oldProps.TryGetValue(propertyName, out var old) && old != null &&
                !StructuralValueComparer.AreEqual(old, value))
                RetirePosting(tableName, table, tx, nodeIdx, offset, propertyName, old);
            if (value != null) nodeIdx.Put(propertyName, value, offset);
        }
    }

    internal void RefreshNodeIndexesForVisibleRow(
        string tableName,
        Transaction.Transaction tx,
        object id,
        NodeTableData table)
    {
        // Refresh if there is a core property index OR an extension mutation listener to notify — an
        // update on a table with only a vector/FTS index must still reach UpdateNodeIndexes (which fires
        // the Upsert notification before its own core-index guard).
        var hasCoreIndex = NodeIndexes.TryGetValue(tableName, out var nodeIdx) && nodeIdx.HasAnyIndex;
        if (!hasCoreIndex && _nodeMutationListeners.Count == 0)
            return;

        if (!table.TryGetProperties(tx, id, out var props) || props is null)
            return;

        UpdateNodeIndexes(tableName, tx, id, props, table);
    }

    /// <summary>
    /// Remove the node's current indexed property values from all property indexes
    /// for the given table. Must be called BEFORE the row is deleted from storage.
    /// </summary>
    internal void RemoveNodeFromIndexes(
        string tableName,
        Transaction.Transaction tx,
        object id,
        NodeTableData table)
    {
        NotifyNodeMutation(tx, tableName, id, BogDb.Core.Extension.NodeMutationKind.Delete, null);

        if (!NodeIndexes.TryGetValue(tableName, out var nodeIdx) || !nodeIdx.HasAnyIndex)
            return;

        if (!table.TryGetProperties(tx, id, out var props) || props is null)
            return;

        if (!table.TryGetOffset(id, out var offset))
            return;

        var normalizedProps = NormalizeNodePropertiesForRead(tableName, props);

        foreach (var property in nodeIdx.IndexedProperties)
            if (normalizedProps.TryGetValue(property, out var value) && value != null)
                RetirePosting(tableName, table, tx, nodeIdx, offset, property, value);
    }

    private void RetirePosting(string tableName, NodeTableData table, Transaction.Transaction tx,
        NodePropertyIndex index, long offset, string property, object old)
    {
        if (tx.ShouldAppendToUndoBuffer())
            tx.TrackVersionedAction(Storage.UndoRecordType.UPDATE_INFO,
                () => RetireCommittedPosting(tableName, table, index, offset, property, old, tx.CommitTS), () => { });
        else
            index.Remove(property, old, offset);
    }

    private bool IsCurrentPosting(string tableName, NodeTableData table, long offset, string property, object key)
        => table.TryGetByOffset(offset, out _, out var row) && row != null &&
           NormalizeNodePropertiesForRead(tableName, row).TryGetValue(property, out var current) &&
           StructuralValueComparer.AreEqual(key, current);

    private void RetireCommittedPosting(string tableName, NodeTableData table, NodePropertyIndex index,
        long offset, string property, object key, ulong version)
    {
        TransactionManager.RetireIndexPosting(table, offset, version, () =>
        {
            // A writer can restore this value while an older snapshot pins the posting.
            if (!IsCurrentPosting(tableName, table, offset, property, key))
                index.Remove(property, key, offset);
        });
    }

    internal EdgeKey MakeEdgeKey(Transaction.Transaction tx, string relName,
        string? source, object from, string? target, object to)
    {
        if (Catalog.GetTableCatalogEntry(tx, relName) is not Catalog.RelGroupCatalogEntry group ||
            group.GetConnections().Count <= 1)
            return new EdgeKey(from, to);
        var pairs = group.GetConnections().Where(c =>
            (source != null ? string.Equals(source, c.SrcTableName, StringComparison.OrdinalIgnoreCase)
                : NodeTables[c.SrcTableName].TryGetProperties(tx, from, out _)) &&
            (target != null ? string.Equals(target, c.DstTableName, StringComparison.OrdinalIgnoreCase)
                : NodeTables[c.DstTableName].TryGetProperties(tx, to, out _))).Take(2).ToArray();
        if (pairs.Length != 1)
            throw new InvalidOperationException($"Relationship '{relName}' requires unambiguous endpoint tables.");
        return Qualify(pairs[0], from, to);
    }

    private EdgeKey Qualify(Catalog.RelConnection pair, object from, object to) => new(
        new QualifiedEndpoint(Catalog.GetTableEntry(pair.SrcTableName)!.TableID, from),
        new QualifiedEndpoint(Catalog.GetTableEntry(pair.DstTableName)!.TableID, to));

    internal sealed record IncidentTable(RelTableData Table, ulong? NodeTableId, bool Outgoing, bool Incoming);

    internal List<IncidentTable> GetIncidentTables(Transaction.Transaction tx, string nodeTable)
    {
        var tableId = Catalog.GetTableCatalogEntry(tx, nodeTable)?.TableID;
        List<IncidentTable> result = [];
        bool Matches(string name) => string.Equals(nodeTable, name, StringComparison.OrdinalIgnoreCase);
        foreach (var (name, table) in RelTables)
        {
            bool outgoing = true, incoming = true;
            if (Catalog.GetTableCatalogEntry(tx, name) is Catalog.RelGroupCatalogEntry group)
            {
                var pairs = group.GetConnections();
                outgoing = pairs.Any(p => Matches(p.SrcTableName));
                incoming = pairs.Any(p => Matches(p.DstTableName));
            }
            else if (table.TryGetEndpointTables(out var from, out var to))
                (outgoing, incoming) = (Matches(from), Matches(to));
            if (outgoing || incoming) result.Add(new(table, tableId, outgoing, incoming));
        }
        return result;
    }

    internal void DropTable(Transaction.Transaction transaction, string tableName)
    {
        var entry = Catalog.GetTableCatalogEntry(transaction, tableName)
            ?? throw new KeyNotFoundException($"Table {tableName} not found.");

        if (entry is BogDb.Core.Catalog.NodeTableCatalogEntry)
        {
            foreach (var relEntry in Catalog.GetRelTableEntries())
            {
                if (relEntry is not BogDb.Core.Catalog.RelGroupCatalogEntry relGroupEntry)
                    continue;
                if (relGroupEntry.ReferencesNodeTable(tableName))
                {
                    throw new InvalidOperationException(
                        $"Cannot drop node table '{tableName}' while relationship table '{relEntry.Name}' still references it.");
                }
            }

            NodeTables.Remove(tableName);
            NodeIndexes.Remove(tableName);
        }
        else if (entry is BogDb.Core.Catalog.RelGroupCatalogEntry)
        {
            RelTables.Remove(tableName);
        }

        StorageManager.GetWAL().LogDropTableRecord(checked((uint)entry.TableID));
        var beforeDrop = Catalog.SchemaVersion;
        Catalog.DropIndexEntriesForTable(transaction, tableName);
        Catalog.DropTableEntry(transaction, tableName);
        transaction.LoggedSchemaChanges += Catalog.SchemaVersion - beforeDrop;
    }

    internal void AlterTableAddProperty(
        Transaction.Transaction transaction,
        string tableName,
        string propertyName,
        LogicalTypeID type,
        string? declaredType = null,
        object? defaultValue = null,
        string defaultExpressionName = "")
    {
        var entry = Catalog.GetTableCatalogEntry(transaction, tableName)
            ?? throw new KeyNotFoundException($"Table {tableName} not found.");

        if (entry.ContainsProperty(propertyName))
            return;

        var record = NewAlter(entry, AlterKind.AddProperty, propertyName, declaredType: declaredType,
            type: type, defaultValue: defaultValue, expression: defaultExpressionName);
        ExecuteAlter(transaction, record);
    }

    internal void AlterTableDropProperty(Transaction.Transaction transaction, string tableName, string propertyName)
    {
        var entry = Catalog.GetTableCatalogEntry(transaction, tableName)
            ?? throw new KeyNotFoundException($"Table {tableName} not found.");
        if (entry.ContainsProperty(propertyName))
            ExecuteAlter(transaction, NewAlter(entry, AlterKind.DropProperty, propertyName));
    }

    internal void AlterTableRename(Transaction.Transaction transaction, string tableName, string newTableName)
    {
        var entry = Catalog.GetTableCatalogEntry(transaction, tableName)
            ?? throw new KeyNotFoundException($"Table {tableName} not found.");
        if (Catalog.ContainsTable(transaction, newTableName))
            throw new InvalidOperationException($"Table {newTableName} already exists.");
        ExecuteAlter(transaction, NewAlter(entry, AlterKind.RenameTable, "", newTableName));
    }

    internal void AlterTableRenameProperty(Transaction.Transaction transaction, string tableName, string propertyName, string newPropertyName)
    {
        var entry = Catalog.GetTableCatalogEntry(transaction, tableName)
            ?? throw new KeyNotFoundException($"Table {tableName} not found.");
        if (!entry.ContainsProperty(propertyName))
            throw new KeyNotFoundException($"Property {propertyName} not found.");
        if (entry.ContainsProperty(newPropertyName))
            throw new InvalidOperationException($"Property {newPropertyName} already exists.");
        ExecuteAlter(transaction, NewAlter(entry, AlterKind.RenameProperty, propertyName, newPropertyName));
    }

    internal void AlterTableConnectionChange(
        Transaction.Transaction transaction,
        string tableName,
        bool isAdd,
        bool ignoreIfPresentOrMissing,
        string fromTableName,
        string toTableName)
    {
        var entry = Catalog.GetTableCatalogEntry(transaction, tableName)
            ?? throw new KeyNotFoundException($"Table {tableName} not found.");
        if (entry is not BogDb.Core.Catalog.RelGroupCatalogEntry relEntry)
            throw new InvalidOperationException($"ALTER TABLE ... {(isAdd ? "ADD" : "DROP")} FROM/TO is only supported for relationship tables.");

        EnsureNodeTableExists(transaction, fromTableName);
        EnsureNodeTableExists(transaction, toTableName);

        var hasConnection = relEntry.ContainsConnection(fromTableName, toTableName);
        if (isAdd)
        {
            if (hasConnection)
            {
                if (ignoreIfPresentOrMissing)
                    return;
                throw new InvalidOperationException($"{fromTableName}->{toTableName} already exists in {tableName} table.");
            }
        }
        else
        {
            if (!hasConnection)
            {
                if (ignoreIfPresentOrMissing)
                    return;
                throw new InvalidOperationException($"{fromTableName}->{toTableName} does not exist in {tableName} table.");
            }

            if (RelTables.TryGetValue(tableName, out var relTable))
            {
                foreach (var edge in new List<EdgeKey>(GetMatchingConnectionEdges(relTable, fromTableName, toTableName)))
                    relTable.Remove(transaction, edge);
            }
        }

        // A single connection implicitly identifies both tables. Materialize it before adding
        // a second connection, and return to the compact representation when dropping to one.
        var oldPairs = relEntry.GetConnections();
        if (RelTables.TryGetValue(tableName, out var changing) &&
            ((isAdd && oldPairs.Count == 1) || (!isAdd && oldPairs.Count == 2)))
        {
            foreach (var (row, props) in changing.EnumerateRowsWithRefs(tableName, transaction).ToArray())
            {
                var key = isAdd ? Qualify(oldPairs[0], row.EdgeKey.From, row.EdgeKey.To)
                    : new EdgeKey(row.EdgeKey.From, row.EdgeKey.To);
                if (key == row.EdgeKey) continue;
                changing.Remove(transaction, row.RowIndex);
                changing.Insert(transaction, key, props);
                GraphLog.AppendRelInsert(tableName, key.StoredFrom, key.StoredTo, props);
            }
        }
        ExecuteAlter(transaction, NewAlter(relEntry, isAdd ? AlterKind.AddConnection : AlterKind.DropConnection,
            fromTableName, toTableName));
    }

    /// <summary>Reads index definitions published in the same snapshot as the core catalog.</summary>
    public string? GetExtensionIndexDefinitions(string extension)
    {
        using var read = TransactionManager.ReadCatalog();
        return Catalog.ExtensionIndexDefinitions.GetValueOrDefault(extension);
    }

    /// <summary>Stages extension index definitions in the active catalog change.</summary>
    public void SetExtensionIndexDefinitions(string extension, string definitions)
    {
        using var mutation = TransactionManager.EnterCatalogMutation();
        if (TransactionManager.ActiveStatementOwner == null)
            throw new InvalidOperationException("Index definitions require an active catalog change.");
        Catalog.ExtensionIndexDefinitions[extension] = definitions;
        Catalog.IncrementVersion();
    }

    /// <summary>Runs a standalone catalog change for a database extension under the schema mutation lock.</summary>
    public T ExecuteCatalogChange<T>(Func<T> change)
    {
        T result = default!;
        ExecuteCatalogChange(() => { result = change(); });
        return result;
    }

    private void ExecuteCatalogChange(Action change)
    {
        using var mutation = TransactionManager.EnterCatalogMutation();
        if (TransactionManager.ActiveStatementOwner is { } owner)
        {
            if (owner.IsReadOnly()) throw new InvalidOperationException("Cannot change the catalog in a read-only transaction.");
            TransactionManager.BeginSchemaChange(owner);
            change();
            return;
        }

        using var connection = new BogConnection(this);
        connection.RunStandaloneSchemaChange(change);
    }

    /// <summary>
    /// Create an index on <paramref name="propertyName"/> for <paramref name="tableName"/>
    /// and (re)build it from the current node data (in-memory or GraphStore).
    /// For file-backed databases, uses a DiskBackedNodeIndex with a per-property .kzix file.
    /// </summary>
    public void CreateIndex(string tableName, string propertyName)
        => ExecuteCatalogChange(() => BuildNodeIndex(tableName, propertyName));

    private void BuildNodeIndex(string tableName, string propertyName)
    {
        var propIdx = GetNodePropertyIndex(tableName);

        // An active reader may predate a committed update/delete. Include its visible
        // keys in the new index before making that index available to the planner.
        var rows = EnumerateNodeRowsByOffset(tableName);
        var historical = new Dictionary<long, HashSet<object>>();
        if (NodeTables.TryGetValue(tableName, out var table))
        {
            foreach (var reader in TransactionManager.GetOlderReaderSnapshots())
            {
                foreach (var (offset, properties) in EnumerateNodeRowsByOffset(tableName, reader))
                {
                    if (!properties.TryGetValue(propertyName, out var key) || key == null ||
                        IsCurrentPosting(tableName, table, offset, propertyName, key)) continue;
                    if (!historical.TryGetValue(offset, out var keys))
                        historical[offset] = keys = new HashSet<object>(StructuralValueComparer.Instance);
                    keys.Add(key);
                }
            }
        }
        var indexPath = _isInMemory ? null : GetIndexFilePath(tableName, propertyName);
        propIdx.BuildAndPublish(propertyName, indexPath, rows, historical);
        foreach (var (offset, keys) in historical)
            foreach (var key in keys)
                RetireCommittedPosting(tableName, table!, propIdx, offset, propertyName, key,
                    TransactionManager.LastCommittedTimestamp);

        LogicalTypeID? propertyType = null;
        if (Catalog.GetTableCatalogEntry(null, tableName) is BogDb.Core.Catalog.TableCatalogEntry tableEntry &&
            tableEntry.ContainsProperty(propertyName))
        {
            propertyType = tableEntry.GetProperty(propertyName).Type;
        }

        Catalog.CreateIndexEntry(tableName, propertyName, propertyType: propertyType);
    }

    /// <summary>
    /// Returns the path for a per-property disk-backed index file.
    /// Layout: {DatabasePath}/indexes/{tableName}.{propertyName}.kzix
    /// </summary>
    private string GetIndexFilePath(string tableName, string propertyName)
    {
        var indexDir = Path.Combine(DatabasePath, IndexDirectoryName);
        return Path.Combine(indexDir, $"{tableName}.{propertyName}.kzix");
    }

    private void EnsureNodeTableExists(Transaction.Transaction transaction, string tableName)
    {
        var entry = Catalog.GetTableCatalogEntry(transaction, tableName)
            ?? throw new InvalidOperationException($"Table {tableName} does not exist.");
        if (entry is not BogDb.Core.Catalog.NodeTableCatalogEntry)
            throw new InvalidOperationException($"Table {tableName} is not a node table.");
    }

    private List<EdgeKey> GetMatchingConnectionEdges(RelTableData relTable, string fromTableName, string toTableName)
    {
        var matches = new List<EdgeKey>();
        if (!NodeTables.TryGetValue(fromTableName, out var fromTable) ||
            !NodeTables.TryGetValue(toTableName, out var toTable))
        {
            return matches;
        }

        foreach (var (edgeKey, _) in relTable.EnumerateRows())
        {
            if (edgeKey.FromTableId.HasValue &&
                (edgeKey.FromTableId != Catalog.GetTableEntry(fromTableName)?.TableID ||
                 edgeKey.ToTableId != Catalog.GetTableEntry(toTableName)?.TableID)) continue;
            if (!fromTable.TryGetOffset(edgeKey.From, out _))
                continue;
            if (!toTable.TryGetOffset(edgeKey.To, out _))
                continue;
            matches.Add(edgeKey);
        }

        return matches;
    }

    private static void SyncRelTableEndpoints(RelTableData relTable, BogDb.Core.Catalog.RelGroupCatalogEntry relEntry)
    {
        var connections = relEntry.GetConnections();
        if (connections.Count == 0)
        {
            relTable.ClearEndpointTables();
            return;
        }

        relTable.SetEndpointTables(connections[0].SrcTableName, connections[0].DstTableName);
    }

    private BogDatabase(
        string path,
        BogDatabaseOptions? options = null,
        CatalogModel? catalog = null,
        Dictionary<string, NodeTableData>? nodeTables = null,
        Dictionary<string, RelTableData>? relTables = null,
        Storage.DatabaseLockManager? preAcquiredLockManager = null,
        bool openedExistingLayout = false)
    {
        DatabasePath = path;
        _openedExistingLayout = openedExistingLayout;
        Options = (options ?? new BogDatabaseOptions()).Clone();
        _isInMemory = string.Equals(path, ":memory:", StringComparison.OrdinalIgnoreCase);
        IsReadOnly = Options.ReadOnly;
        _catalog = catalog ?? new CatalogModel();
        _nodeTables = nodeTables ?? new Dictionary<string, NodeTableData>();
        _relTables = relTables ?? new Dictionary<string, RelTableData>();
        FunctionRegistry = new Extension.FunctionRegistry(() => _currentExtensionOwner);
        StandaloneTableFunctionRegistry = new Extension.StandaloneTableFunctionRegistry(() => _currentExtensionOwner);
        ScalarFunctionRegistry = new Extension.ScalarFunctionRegistry(() => _currentExtensionOwner);
        ExtensionManager = new Extension.ExtensionManager(this);
        StorageManager = new Storage.StorageManager(path, IsReadOnly, preAcquiredLockManager);
        BufferManager = new Storage.BufferManager.BufferManager(
            Options.BufferPoolSizeBytes,
            Options.MaxMappedDatabaseSizeBytes,
            StorageManager.GetWAL());
        GraphLog = new Storage.GraphLogWriter(path, StorageManager.GetWAL(), _isInMemory, IsReadOnly);
        TransactionManager = new TransactionManager(StorageManager, DiscardPendingRecoveryArtifacts, FinishLogRetirement,
            GraphLog.FlushAndGetCommitOffset);
        GraphStore = new Storage.GraphStore(path, _isInMemory);
        Catalog.AttachMutationGuard(TransactionManager.EnterCatalogMutation, TransactionManager.ReadCatalog);
        _columnFactory = new Storage.Table.ColumnFactory(BufferManager, path, _isInMemory);
        BindTablePersistenceSurfaces();
        RegisterCatalogTableFunctions();
        if (!_isInMemory) Catalog.OpenSequenceStore(path, preAcquiredLockManager);
        Sequences = new(Catalog, IsReadOnly);
        Function.Sequence.SequenceFunctions.RegisterFor(ScalarFunctionRegistry, Sequences);
    }

    internal IReadOnlyList<string>? GetTableFunctionColumns(string name)
    {
        if (StandaloneTableFunctionRegistry.TryGet(name, out var function) || FunctionRegistry.TryGet(name, out function))
            return function.Schema?.Select(column => column.Name).ToArray();
        return GraphDataScience.GdsRegistry.GetOutputColumns(name);
    }

    /// <summary>
    /// Registers built-in catalog introspection table functions (C++ parity).
    /// </summary>
    private void RegisterCatalogTableFunctions()
    {
        StandaloneTableFunctionRegistry.Register(new Function.ShowTablesTableFunction());
        StandaloneTableFunctionRegistry.Register(new Function.TableInfoTableFunction());
        StandaloneTableFunctionRegistry.Register(new Function.CreateIndexTableFunction(this));
        StandaloneTableFunctionRegistry.Register(new Function.ShowFunctionsTableFunction());
        StandaloneTableFunctionRegistry.Register(new Function.ShowIndexesTableFunction());
        StandaloneTableFunctionRegistry.Register(new Function.ShowSequencesTableFunction());
        StandaloneTableFunctionRegistry.Register(new Function.ShowMacrosTableFunction());
        StandaloneTableFunctionRegistry.Register(new Function.ShowAttachedDatabasesTableFunction());
        StandaloneTableFunctionRegistry.Register(new Function.ShowLoadedExtensionsTableFunction());
        StandaloneTableFunctionRegistry.Register(new Function.ClearWarningsTableFunction());
        StandaloneTableFunctionRegistry.Register(new Function.ShowWarningsTableFunction());
    }

    // Pin all components, including links in the target of another directory link.
    // Later checkpoints must use the same directory as the database lock.
    private static string ResolveDatabaseDirectory(string path, int linksFollowed = 0)
    {
        var root = Path.GetPathRoot(path)!;
        var current = root;
        foreach (var component in path[root.Length..].Split(Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (component == ".") continue;
            if (component == "..")
            {
                current = Path.GetDirectoryName(current) ?? root;
                continue;
            }
            var parent = current;
            current = Path.Combine(parent, component);
            if (new DirectoryInfo(current).LinkTarget is not { } target) continue;
            if (++linksFollowed > 64)
                throw new IOException($"Too many directory links in database path '{path}'.");
            current = ResolveDatabaseDirectory(Path.Combine(parent, target), linksFollowed);
        }
        return current;
    }

    /// <summary>
    /// Opens or creates a BogDbDB instance at the specified path.
    /// </summary>
    public static BogDatabase Open(string path, BogDatabaseOptions? options = null)
    {
        var effectiveOptions = (options ?? new BogDatabaseOptions()).Clone();

        if (string.Equals(path, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return new BogDatabase(path, effectiveOptions);
        }

        var requestedPath = Path.GetFullPath(path);
        // On Unix a symlink preceding ".." must be traversed before its parent.
        path = ResolveDatabaseDirectory(OperatingSystem.IsWindows() ? requestedPath :
            Path.Combine(Environment.CurrentDirectory, path));
        if (effectiveOptions.ReadOnly)
        {
            if (!Directory.Exists(path))
                throw new DirectoryNotFoundException($"Database directory '{path}' does not exist.");

            var catalog = LoadCatalog(path, out var catalogStart) ?? new CatalogModel();
            var (nodeTables, relTables, replayStart, graphWalStart, version) = LoadGraphData(path);

            bool replayedGraph = false;
            if (effectiveOptions.ReadCommittedRecoveryState)
            {
                var walReplayer = new WALReplayer(path);
                var replayedWalRecords = RecoveryTableIdentity.Check(path, walReplayer, catalog, nodeTables, relTables, replayStart);
                replayedGraph = ReplayCommittedChanges(path, catalog, nodeTables, relTables, replayedWalRecords,
                    catalogStart, graphWalStart, replayStart);
            }

            BackfillRelTableMetadata(catalog, relTables);
            var database = new BogDatabase(path, effectiveOptions, catalog, nodeTables, relTables);
            database.GraphSnapshotVersion = replayedGraph ? null : version;
            database.NormalizeLoadedValuesFromCatalog();
            if (replayedGraph || !database.TryLoadNodeIndexesFromSnapshot())
                database.RebuildNodeIndexesFromCatalog();
            return database;
        }

        Directory.CreateDirectory(path);
        void ValidateRecovery()
        {
            var walFile = new System.IO.FileInfo(Path.Combine(path, "data.wal"));
            if (!walFile.Exists || walFile.Length == 0) return;
            var schema = LoadCatalog(path, out var catalogStart) ?? new CatalogModel();
            var (nodes, rels, start, _, _) = LoadGraphData(path);
            RecoveryTableIdentity.Check(path, new WALReplayer(path), schema, nodes, rels, start);
        }
        var lockManager = Storage.DatabaseLockManager.Acquire(path, requestedPath, ValidateRecovery);

        try
        {
            var walReplayer = new WALReplayer(path);
            var replayedWalRecords = walReplayer.Replay();
            var shouldApplyGraphLog = ShouldApplyGraphLogFromRecords(path, replayedWalRecords);
            SanitizeGraphLogFromRecords(path, shouldApplyGraphLog, replayedWalRecords);
            var catalog = LoadCatalog(path, out var catalogStart) ?? new CatalogModel();
            var (nodeTables, relTables, replayStart, graphWalStart, version) = LoadGraphData(path);

            bool replayedGraph = ReplayCommittedChanges(path, catalog, nodeTables, relTables, replayedWalRecords,
                catalogStart, graphWalStart, replayStart);
            BackfillRelTableMetadata(catalog, relTables);
            var database = new BogDatabase(path, effectiveOptions, catalog, nodeTables, relTables, lockManager,
                openedExistingLayout: version != null || catalogStart > 0 || replayedWalRecords.Count > 0);
            lockManager = null;
            database.GraphSnapshotVersion = replayedGraph ? null : version;
            database.NormalizeLoadedValuesFromCatalog();
            if (replayedGraph || !database.TryLoadNodeIndexesFromSnapshot())
                database.RebuildNodeIndexesFromCatalog();
            return database;
        }
        catch
        {
            lockManager?.Dispose();
            throw;
        }
    }

    private static bool ReplayCommittedChanges(string path, CatalogModel catalog, Dictionary<string, NodeTableData> nodes,
        Dictionary<string, RelTableData> rels, IReadOnlyList<WALRecordBase> records, long catalogStart, long graphWalStart, long graphStart)
    {
        var tx = Transaction.Transaction.DUMMY_TRANSACTION;
        if (records.Count == 0) return false;
        using var graph = GraphLogReader.OpenAt(path, graphStart);
        bool changed = false;
        // Catalog and graph snapshots publish separately. Each skips the WAL prefix
        // it already contains, even for a schema-only commit with no new graph bytes.
        foreach (var record in records)
        {
            bool schema = record.EndOffset > catalogStart, data = record.EndOffset > graphWalStart;
            switch (record)
            {
                case CreateCatalogEntryWALRecord create when create.SerializedEntry.Length > 0:
                    if (create.ReadEntry() is not Catalog.TableCatalogEntry table) break;
                    if (schema && !catalog.ContainsTable(null, table.Name))
                        catalog.CreateTableEntry(tx, table);
                    if (data && table is Catalog.RelGroupCatalogEntry rel)
                        rels.TryAdd(table.Name, new RelTableData(rel.SrcTableName, rel.DstTableName));
                    else if (data && table is Catalog.NodeTableCatalogEntry)
                        nodes.TryAdd(table.Name, new NodeTableData());
                    break;
                case DropCatalogEntryWALRecord drop:
                    if (schema) ApplyDroppedTableRecord(catalog, nodes, rels, drop.EntryId);
                    break;
                case AlterTableEntryWALRecord alter when schema || data:
                    if (alter.TableName.Length == 0 && catalog.GetTableCatalogEntryByOID(alter.TableId) is { } existing)
                        alter = WithTableIdentity(alter, existing);
                    if (schema) ApplyAlterCatalog(catalog, tx, alter);
                    if (data) ApplyAlterData(nodes, rels, alter);
                    changed = true;
                    break;
                case CommitWALRecord commit when commit.GraphLogCommittedOffset > graphStart:
                    GraphLogReader.ApplyUntil(graph, commit.GraphLogCommittedOffset, nodes, rels);
                    graphStart = commit.GraphLogCommittedOffset;
                    changed = true;
                    break;
            }
        }
        if (records.OfType<AlterTableEntryWALRecord>().Any()) SyncRecoveredEndpoints(catalog, rels);
        return changed;
    }

    /// <summary>Alias for Open in embedded/in-process mode.</summary>
    public static BogDatabase CreateInMemory(BogDatabaseOptions? options = null) => Open(":memory:", options);

    public GraphShardExtractor CreateGraphShardExtractor() => new(this);

    public GraphShard ExtractGraphNeighborhood(
        string seedTable,
        object seedNodeId,
        GraphShardExtractionOptions? options = null,
        Transaction.Transaction? tx = null)
        => CreateGraphShardExtractor().ExtractNeighborhood(seedTable, seedNodeId, options, tx);

    public GraphShard ExtractGraphNeighborhood(
        IEnumerable<GraphNodeSelector> seeds,
        GraphShardExtractionOptions? options = null,
        Transaction.Transaction? tx = null)
        => CreateGraphShardExtractor().ExtractNeighborhood(seeds, options, tx);

    public GraphShard ExtractGraphNodeSet(
        IEnumerable<GraphNodeSelector> nodes,
        GraphShardExtractionOptions? options = null,
        Transaction.Transaction? tx = null)
        => CreateGraphShardExtractor().ExtractNodeSet(nodes, options, tx);

    public string ExportGraphNeighborhoodAsJson(
        string seedTable,
        object seedNodeId,
        GraphShardExtractionOptions? options = null,
        bool writeIndented = false,
        Transaction.Transaction? tx = null)
        => GraphShardJson.Serialize(
            ExtractGraphNeighborhood(seedTable, seedNodeId, options, tx),
            writeIndented);

    public string ExportGraphNeighborhoodAsJson(
        IEnumerable<GraphNodeSelector> seeds,
        GraphShardExtractionOptions? options = null,
        bool writeIndented = false,
        Transaction.Transaction? tx = null)
        => GraphShardJson.Serialize(
            ExtractGraphNeighborhood(seeds, options, tx),
            writeIndented);

    public string ExportGraphNodeSetAsJson(
        IEnumerable<GraphNodeSelector> nodes,
        GraphShardExtractionOptions? options = null,
        bool writeIndented = false,
        Transaction.Transaction? tx = null)
        => GraphShardJson.Serialize(
            ExtractGraphNodeSet(nodes, options, tx),
            writeIndented);

    public void Dispose()
    {
        try
        {
            if (!TransactionManager.MustReopen) PersistState();
        }
        finally
        {
            DisposeStorage();
        }
    }

    private void DisposeStorage()
    {
        ExtensionManager.Dispose();
        GraphLog.Dispose();
        // Dispose column factory before StorageManager — releases references
        // to PageBackedColumn instances so their FileHandles can be flushed.
        _columnFactory?.Dispose();
        // Release all storage file handles (data.kz, data.wal) AFTER flushing,
        // so the next Open() can read/replay them without access errors.
        StorageManager.Dispose();
        _catalog.Dispose();
        BufferManager.Close(flushDirtyPages: !TransactionManager.MustReopen);
    }

    public void Checkpoint()
    {
        TransactionManager.ThrowIfFaulted();
        if (!PersistState())
            throw new InvalidOperationException("Cannot checkpoint while a write transaction is active.");
    }

    private sealed class ExtensionRegistrationScope : IDisposable
    {
        private readonly BogDatabase _database;
        private readonly string? _previousOwner;
        private bool _disposed;

        public ExtensionRegistrationScope(BogDatabase database, string? previousOwner)
        {
            _database = database;
            _previousOwner = previousOwner;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _database._currentExtensionOwner = _previousOwner;
            _disposed = true;
        }
    }

    /// <summary>Identifies the recovered graph snapshot for validating derived index files.
    /// Null when replay has advanced the graph beyond that snapshot.</summary>
    public string? GraphSnapshotVersion { get; private set; }

    private bool _retiringCheckpointLogs;
    /// <summary>Returns a consistent snapshot of checkpoint health for this database handle.</summary>
    public CheckpointStatus CheckpointStatus => TransactionManager.CheckpointStatus;
    internal bool CheckpointPending => CheckpointStatus.IsPending;

    internal void CheckpointAfterCommit(bool requiresCatalogSnapshot)
    {
        if (_isInMemory || IsReadOnly) return;
        // Unlogged schema is durable at catalog replacement. Failures in the remaining
        // checkpoint work can be retried, just as they can for a WAL-backed commit.
        if (requiresCatalogSnapshot)
        {
            TransactionManager.PublishSchema(WriteCatalogSnapshot);
            TransactionManager.TryPersistSnapshot(WriteDataSnapshot, afterCommit: true);
            return;
        }

        TransactionManager.TryPersistSnapshot(WriteSnapshot, afterCommit: true, isDue: () =>
            CheckpointStatus.LastError != null ||
            StorageManager.GetWAL().GetFileSize() + GraphLog.GetFileSize() >= (ulong)Options.CheckpointThresholdBytes);
    }

    internal bool PersistState()
        => _isInMemory || IsReadOnly || TransactionManager.TryPersistSnapshot(WriteSnapshot);

    private void WriteSnapshot()
    {
        WriteCatalogSnapshot();
        WriteDataSnapshot();
    }

    private void WriteCatalogSnapshot()
    {
        StorageManager.EnsureDirectoryOwnership();
        FinishLogRetirement();
        Directory.CreateDirectory(DatabasePath);

        var catalogPath = Path.Combine(DatabasePath, CatalogFileName);
        using (var stream = new FileStream(catalogPath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new BinaryWriter(stream))
        {
            Catalog.Serialize(writer);
            var wal = StorageManager.GetWAL();
            if (wal.GetFileSize() > 0 || Catalog.ExtensionIndexDefinitions.Count > 0)
            {
                writer.Write(wal.DatabaseId.ToByteArray());
                writer.Write(wal.GetFileSize());
                if (Catalog.ExtensionIndexDefinitions.Count > 0)
                {
                    writer.Write(Catalog.ExtensionIndexDefinitions.Count);
                    foreach (var (extension, definitions) in Catalog.ExtensionIndexDefinitions)
                    {
                        writer.Write(extension);
                        writer.Write(definitions);
                    }
                }
            }
            writer.Flush();
            stream.Flush(true);
        }
        File.Move(catalogPath + ".tmp", catalogPath, overwrite: true);
    }

    private void WriteDataSnapshot()
    {
        // Flush all page-backed columns to their .kz files and write the manifest
        _columnFactory?.CheckpointAll();

        var indexDataPath = Path.Combine(DatabasePath, IndexDataFileName);
        IndexSnapshotSerializer.Write(indexDataPath, _nodeIndexes, NodeTables);

        var graphDataPath = Path.Combine(DatabasePath, GraphDataFileName);
        // Publish the graph and its replay position together. A checkpoint interrupted
        // before log retirement may be followed by more commits in the same WAL.
        var position = new ColumnarTableSerializer.ReplayPosition(StorageManager.GetWAL().DatabaseId,
            checked((long)GraphLog.GetFileSize()), checked((long)StorageManager.GetWAL().GetFileSize()));
        var staged = graphDataPath + ".tmp";
        try
        {
            ColumnarTableSerializer.WriteSnapshot(staged, NodeTables, RelTables, position);
            File.Move(staged, graphDataPath, overwrite: true);
        }
        finally
        {
            File.Delete(staged);
        }

        GraphSnapshotVersion = SnapshotVersion(position);
        foreach (var participant in RegisteredExtensionServices.Values.OfType<Extension.IDatabasePersistenceParticipant>())
            participant.Persist(this);

        // Checkpoint any disk-backed property indexes that have dirty data
        foreach (var nodeIdx in NodeIndexes.Values)
            nodeIdx.CheckpointDiskIndexes();

        _retiringCheckpointLogs = true;
        FinishLogRetirement();
    }

    // The published snapshot names this WAL generation and graph-log offset. Finish
    // retiring both before accepting another writer, even if an earlier truncate failed.
    private void FinishLogRetirement()
    {
        if (!_retiringCheckpointLogs) return;
        GraphLog.Clear();
        StorageManager.GetWAL().Clear();
        _retiringCheckpointLogs = false;
    }

    internal void DiscardPendingRecoveryArtifacts(Transaction.Transaction transaction)
    {
        if (_isInMemory || IsReadOnly)
            return;

        ArgumentNullException.ThrowIfNull(transaction);

        StorageManager.GetWAL().Truncate(transaction.RecoveryWalOffset);
        GraphLog.Truncate(transaction.RecoveryGraphLogOffset);
    }

    private static CatalogModel? LoadCatalog(string databasePath, out long walStart)
    {
        walStart = 0;
        var catalogPath = Path.Combine(databasePath, CatalogFileName);
        if (!File.Exists(catalogPath)) return null;

        using var stream = new FileStream(catalogPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream);
        var catalog = CatalogModel.Deserialize(reader);
        if (stream.Position < stream.Length)
        {
            var generation = new Guid(reader.ReadBytes(16));
            var offset = reader.ReadInt64();
            if (generation == WAL.ReadGeneration(databasePath)) walStart = offset;
            if (stream.Position < stream.Length)
            {
                var count = reader.ReadInt32();
                for (int i = 0; i < count; i++)
                    catalog.ExtensionIndexDefinitions[reader.ReadString()] = reader.ReadString();
            }
        }
        return catalog;
    }

    private static (Dictionary<string, NodeTableData> nodeTables, Dictionary<string, RelTableData> relTables, long replayStart, long walStart, string? version) LoadGraphData(string databasePath)
    {
        var nodeTables = new Dictionary<string, NodeTableData>();
        var relTables  = new Dictionary<string, RelTableData>();
        var graphDataPath = Path.Combine(databasePath, GraphDataFileName);
        ColumnarTableSerializer.TryReadSnapshot(graphDataPath, nodeTables, relTables, out var position);
        return (nodeTables, relTables, position.StartIn(databasePath),
            position.WalOffset != 0 && WAL.ReadGeneration(databasePath) == position.Generation ? position.WalOffset : 0, SnapshotVersion(position));
    }

    private static string? SnapshotVersion(ColumnarTableSerializer.ReplayPosition position) =>
        position.Generation == Guid.Empty ? null : $"{position.Generation:N}/{position.WalOffset:X}";

    private static bool ShouldApplyGraphLogFromRecords(string databasePath, IReadOnlyList<WALRecordBase> replayedWalRecords)
    {
        var graphLogPath = Path.Combine(databasePath, "graph-log.bin");
        if (!File.Exists(graphLogPath))
            return false;

        // Apply graph-log whenever it has content — the log's own commit
        // framing handles distinguishing committed vs uncommitted data.
        var graphLogInfo = new System.IO.FileInfo(graphLogPath);
        if (graphLogInfo.Length > 0)
            return true;

        var graphDataPath = Path.Combine(databasePath, GraphDataFileName);
        if (!File.Exists(graphDataPath))
            return true;

        return false;
    }

    private static void SanitizeGraphLogFromRecords(
        string databasePath,
        bool shouldApplyGraphLog,
        IReadOnlyList<WALRecordBase> replayedWalRecords)
    {
        var graphLogPath = Path.Combine(databasePath, "graph-log.bin");
        if (!File.Exists(graphLogPath))
            return;

        if (!shouldApplyGraphLog)
        {
            using var clearStream = new FileStream(graphLogPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            clearStream.SetLength(0);
            clearStream.Flush(true);
            return;
        }

        // Truncate graph-log to the last committed offset from the WAL commit records.
        // This removes any uncommitted tail that was being built during a crash.
        long maxCommittedOffset = -1;
        foreach (var record in replayedWalRecords)
        {
            if (record is Transaction.CommitWALRecord commitRecord)
            {
                if (commitRecord.GraphLogCommittedOffset > maxCommittedOffset)
                    maxCommittedOffset = commitRecord.GraphLogCommittedOffset;
            }
        }

        // If we found committed records, truncate to the max committed offset.
        // If no commits were found (maxCommittedOffset == -1), the graph-log
        // data is entirely uncommitted — truncate to 0.
        var targetLength = maxCommittedOffset >= 0 ? maxCommittedOffset : 0;
        var currentLength = new System.IO.FileInfo(graphLogPath).Length;
        if (currentLength > targetLength)
        {
            using var fs = new FileStream(graphLogPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            fs.SetLength(targetLength);
            fs.Flush(true);
        }
    }

    /// <summary>
    /// Lookup a table name by its internal table ID for WAL recovery.
    /// </summary>
    public string? GetTableNameById(uint tableId)
    {
        var entry = Catalog.GetTableCatalogEntryByOID(tableId);
        return entry?.Name;
    }

    /// <summary>
    /// Reverse-map a WAL column ordinal back to the property name for WAL recovery.
    /// Returns null if the ordinal exceeds the number of properties.
    /// </summary>
    public string? GetColumnNameByOrdinal(uint tableId, uint columnOrdinal)
    {
        var entry = Catalog.GetTableCatalogEntryByOID(tableId);
        if (entry == null) return null;

        uint idx = 0;
        foreach (var propDef in entry.GetProperties())
        {
            if (idx == columnOrdinal)
                return propDef.Name;
            idx++;
        }
        return null;
    }

    /// <summary>
    /// Replay a CREATE TABLE from a deserialized catalog entry during WAL recovery.
    /// </summary>
    public void ReplayCreateTable(BogDb.Core.Catalog.CatalogEntry entry)
    {
        if (entry is not BogDb.Core.Catalog.TableCatalogEntry tableEntry)
            return;
        using var mutation = TransactionManager.EnterCatalogMutation();
        if (Catalog.ContainsTable(null, entry.Name))
            return;

        Catalog.CreateTableEntry(Transaction.Transaction.DUMMY_TRANSACTION, tableEntry);
        if (entry is BogDb.Core.Catalog.NodeTableCatalogEntry)
            RegisterTable(entry.Name, new NodeTableData());
        else if (entry is BogDb.Core.Catalog.RelGroupCatalogEntry relGroup)
            RelTables[entry.Name] = new RelTableData(relGroup.SrcTableName, relGroup.DstTableName);
    }

    private static void BackfillRelTableMetadata(
        CatalogModel catalog,
        Dictionary<string, RelTableData> relTables)
    {
        foreach (var (tableName, relTable) in relTables)
        {
            if (relTable.TryGetEndpointTables(out _, out _))
                continue;

            if (catalog.GetTableCatalogEntry(null, tableName) is BogDb.Core.Catalog.RelGroupCatalogEntry relEntry)
                SyncRelTableEndpoints(relTable, relEntry);
        }
    }

    private static void ApplyDroppedTableRecord(
        CatalogModel catalog,
        Dictionary<string, NodeTableData> nodeTables,
        Dictionary<string, RelTableData> relTables,
        uint tableId)
    {
        var entry = catalog.GetTableCatalogEntryByOID(tableId);
        if (entry is null)
            return;

        if (entry is BogDb.Core.Catalog.NodeTableCatalogEntry)
            nodeTables.Remove(entry.Name);
        else if (entry is BogDb.Core.Catalog.RelGroupCatalogEntry)
            relTables.Remove(entry.Name);

        catalog.DropIndexEntriesForTable(Transaction.Transaction.DUMMY_TRANSACTION, entry.Name);
        catalog.DropTableEntry(Transaction.Transaction.DUMMY_TRANSACTION, entry.Name);
    }

    private void RebuildNodeIndexesFromCatalog()
    {
        foreach (var indexEntry in Catalog.GetIndexEntries())
        {
            var tableName = indexEntry.TableName;
            var propertyName = indexEntry.PropertyName;
            var index = GetNodePropertyIndex(tableName);

            if (!_isInMemory && !IsReadOnly)
            {
                var indexPath = GetIndexFilePath(tableName, propertyName);
                index.CreateDiskBackedIndex(propertyName, indexPath);
            }
            else
            {
                index.CreateIndex(propertyName);
            }

            index.RebuildFromOffsets(propertyName, EnumerateNodeRowsByOffset(tableName));
        }
    }

    /// <summary>
    /// Yields each node row keyed by the PHYSICAL offset a scan will resolve it to (the same offset
    /// <see cref="EnumerateNodeRowsWithOffsets"/> reports and <see cref="TryIndexLookup"/> reads back),
    /// so index rebuilds stay aligned with the table even in the presence of tombstones.
    /// </summary>
    private IEnumerable<KeyValuePair<long, Dictionary<string, object>>> EnumerateNodeRowsByOffset(string tableName, Transaction.Transaction? reader = null)
    {
        foreach (var row in EnumerateNodeRowsWithOffsets(tableName, reader))
            yield return new KeyValuePair<long, Dictionary<string, object>>(row.Offset, row.Properties);
    }

    private bool TryLoadNodeIndexesFromSnapshot()
    {
        var indexDataPath = Path.Combine(DatabasePath, IndexDataFileName);
        IndexSnapshotSerializer.IndexSnapshot? snapshot;
        try
        {
            snapshot = IndexSnapshotSerializer.TryRead(indexDataPath);
        }
        catch
        {
            return false;
        }

        if (snapshot is null)
            return false;

        foreach (var indexEntry in Catalog.GetIndexEntries())
        {
            var tableName = indexEntry.TableName;
            var propertyName = indexEntry.PropertyName;
            if (!snapshot.Tables.TryGetValue(tableName, out var tableSnapshot) ||
                !tableSnapshot.Properties.TryGetValue(propertyName, out var propertySnapshot))
            {
                return false;
            }

            var index = GetNodePropertyIndex(tableName);

            if (!_isInMemory)
            {
                // Use DiskBackedNodeIndex as backing store — future writes persist to .kzix
                var indexPath = GetIndexFilePath(tableName, propertyName);
                index.CreateDiskBackedIndex(propertyName, indexPath);
                // CreateDiskBackedIndex loads the .kzix, but the snapshot (recomputed from live rows) is the
                // source of truth — the on-disk index can hold stale offsets after delete/reinsert cycles.
                // Clear the loaded entries first so we neither double-populate nor keep stale ones.
                index.ClearIndex(propertyName);
                foreach (var (key, offsets) in propertySnapshot.Entries)
                {
                    foreach (var nodeOffset in offsets)
                        index.Put(propertyName, key, nodeOffset);
                }
            }
            else
            {
                index.CreateIndex(propertyName);
                index.LoadEntries(propertyName, propertySnapshot.Entries);
            }
        }

        return true;
    }

    private void NormalizeLoadedValuesFromCatalog()
    {
        foreach (var (tableName, table) in NodeTables)
        {
            var entry = Catalog.GetTableCatalogEntry(null, tableName, useInternal: false);
            table.NormalizeCommittedValues(entry);
        }

        foreach (var (tableName, table) in RelTables)
        {
            var entry = Catalog.GetTableCatalogEntry(null, tableName, useInternal: false);
            table.NormalizeCommittedValues(entry);
        }
    }

    internal void BindTablePersistenceSurface(string tableName, NodeTableData table)
    {
        var entry = Catalog.GetTableCatalogEntry(null, tableName, useInternal: false);
        var tableId = (uint)(entry?.OID ?? uint.MaxValue);
        _columnFactory?.BeginTable(tableName);
        table.BindPersistenceSurface(tableName, GraphLog, StorageManager.GetWAL(), tableId, _columnFactory,
            (entry as Catalog.NodeTableCatalogEntry)?.GetPrimaryKeyName());
    }

    internal void BindTablePersistenceSurface(string tableName, RelTableData table)
    {
        var entry = Catalog.GetTableCatalogEntry(null, tableName, useInternal: false);
        var tableId = (uint)(entry?.OID ?? uint.MaxValue);
        _columnFactory?.BeginTable(tableName);
        table.BindPersistenceSurface(tableName, GraphLog, StorageManager.GetWAL(), tableId, _columnFactory);
    }

    private void BindTablePersistenceSurfaces()
    {
        foreach (var (tableName, table) in NodeTables)
        {
            // Snapshots omit deleted rows; replay may also swap-remove them.
            table.ScopeGdsOffsets(allowLegacy: false);
            BindTablePersistenceSurface(tableName, table);
        }

        foreach (var (tableName, table) in RelTables)
            BindTablePersistenceSurface(tableName, table);
    }

    private static void SerializeGraphData(
        BinaryWriter writer,
        Dictionary<string, NodeTableData> nodeTables,
        Dictionary<string, RelTableData> relTables)
    {
        writer.Write(nodeTables.Count);
        foreach (var (tableName, tableData) in nodeTables)
        {
            writer.Write(tableName);
            writer.Write(tableData.Count);
            foreach (var (id, properties) in tableData.EnumerateRows())
            {
                GraphDataSerializer.WriteValue(writer, id);
                GraphDataSerializer.WriteProperties(writer, properties);
            }
        }

        writer.Write(relTables.Count);
        foreach (var (tableName, tableData) in relTables)
        {
            writer.Write(tableName);
            writer.Write(tableData.Count);
            foreach (var (edgeKey, properties) in tableData.EnumerateRows())
            {
                GraphDataSerializer.WriteValue(writer, edgeKey.From);
                GraphDataSerializer.WriteValue(writer, edgeKey.To);
                GraphDataSerializer.WriteProperties(writer, properties);
            }
        }
    }
}
