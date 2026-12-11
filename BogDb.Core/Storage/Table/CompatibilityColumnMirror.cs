using System;
using System.Collections.Generic;

namespace BogDb.Core.Storage.Table;

internal sealed class CompatibilityColumnMirror
{
    private readonly IDictionary<string, List<object?>> _columns;
    private readonly IDictionary<string, Column> _columnStores;
    private ColumnFactory? _columnFactory;

    public CompatibilityColumnMirror(
        IDictionary<string, List<object?>> columns,
        IDictionary<string, Column> columnStores)
    {
        _columns = columns;
        _columnStores = columnStores;
    }

    internal void SetColumnFactory(ColumnFactory? factory) => _columnFactory = factory;

    public void AppendRow(int rowCount, Dictionary<string, object> properties)
    {
        var rowIndex = rowCount - 1;
        foreach (var column in _columns.Values)
            column.Add(null);
        foreach (var columnStore in _columnStores.Values)
            columnStore.Append(null);

        ApplyValues(rowIndex, rowCount, properties);
    }

    // A recovered row already has its committed values. Append them once so chunk
    // statistics and MVCC baselines can be maintained incrementally.
    public void AppendCommittedRow(int rowCount, Dictionary<string, object> properties)
    {
        if (!properties.Comparer.Equals(StringComparer.OrdinalIgnoreCase))
        {
            var values = new Dictionary<string, object>(properties.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in properties) values[name] = value;
            properties = values;
        }
        foreach (var name in properties.Keys)
        {
            if (!_columns.ContainsKey(name))
            {
                var column = new List<object?>(rowCount);
                for (int i = 1; i < rowCount; i++) column.Add(null);
                _columns.Add(name, column);
            }
            if (!_columnStores.ContainsKey(name))
            {
                var store = _columnFactory?.CreateColumn(name) ?? new Column(name);
                for (int i = 1; i < rowCount; i++) store.Append(null);
                _columnStores.Add(name, store);
            }
        }
        foreach (var (name, column) in _columns)
            column.Add(properties.GetValueOrDefault(name));
        foreach (var (name, store) in _columnStores)
            store.AppendCommitted(properties.GetValueOrDefault(name), VersionInfo.AlwaysInsertedVersion);
    }

    public void OverwriteRow(int rowIndex, int rowCount, Dictionary<string, object> properties)
    {
        foreach (var (name, column) in _columns)
            if (!properties.ContainsKey(name)) column[rowIndex] = null;
        foreach (var (name, store) in _columnStores)
            if (!properties.ContainsKey(name)) store.Update(rowIndex, null);

        ApplyValues(rowIndex, rowCount, properties);
    }

    public void Truncate(int rowCount)
    {
        foreach (var column in _columns.Values)
        {
            if (column.Count > rowCount)
                column.RemoveRange(rowCount, column.Count - rowCount);
        }

        foreach (var columnStore in _columnStores.Values)
            columnStore.Truncate(rowCount);
    }

    private void ApplyValues(int rowIndex, int rowCount, Dictionary<string, object> properties)
    {
        foreach (var (name, value) in properties)
        {
            if (!_columns.TryGetValue(name, out var column))
            {
                column = new List<object?>(rowCount);
                for (var i = 0; i < rowCount; i++)
                    column.Add(null);
                _columns[name] = column;
            }

            if (!_columnStores.TryGetValue(name, out var columnStore))
            {
                columnStore = _columnFactory?.CreateColumn(name, Math.Max(1024, rowCount))
                    ?? new Column(name, Math.Max(1024, rowCount));
                for (var i = 0; i < rowCount; i++)
                    columnStore.Append(null);
                _columnStores[name] = columnStore;
            }

            column[rowIndex] = value;
            columnStore.Update(rowIndex, value);
        }
    }
}
