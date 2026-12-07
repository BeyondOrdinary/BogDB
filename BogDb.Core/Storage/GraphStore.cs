using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BogDb.Core.Main;
using BogDb.Core.Storage.Table;

namespace BogDb.Core.Storage;

internal sealed class GraphStore
{
    private readonly string _dbPath;
    private readonly string _graphDataPath;
    private readonly string _graphLogPath;
    private readonly bool _inMemory;

    public GraphStore(string dbPath, bool inMemory)
    {
        _dbPath = dbPath;
        _inMemory = inMemory;
        _graphDataPath = Path.Combine(dbPath, "graph-data.bin");
        _graphLogPath = Path.Combine(dbPath, "graph-log.bin");
    }

    public IEnumerable<KeyValuePair<object, Dictionary<string, object>>> EnumerateNodes(string tableName)
    {
        if (_inMemory)
            yield break;

        ColumnarTableSerializer.ReplayPosition position = default;
        var orderedIds = new List<object>();
        var propertiesById = new Dictionary<object, Dictionary<string, object>>();
        var seenIds = new HashSet<object>();

        if (File.Exists(_graphDataPath))
        {
            var snapshotNodes = new Dictionary<string, NodeTableData>(StringComparer.OrdinalIgnoreCase);
            var snapshotRels = new Dictionary<string, RelTableData>(StringComparer.OrdinalIgnoreCase);
            if (ColumnarTableSerializer.TryReadSnapshot(_graphDataPath, snapshotNodes, snapshotRels, out position) &&
                snapshotNodes.TryGetValue(tableName, out var nodeTable))
            {
                foreach (var (id, props) in nodeTable.EnumerateRows())
                {
                    orderedIds.Add(id);
                    seenIds.Add(id);
                    propertiesById[id] = props;
                }
            }
        }

        if (File.Exists(_graphLogPath))
        {
            using var stream = new FileStream(_graphLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Position = position.StartIn(_dbPath);
            if (stream.Length > 0)
            {
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
                while (stream.Position < stream.Length)
                {
                    if (!GraphLogFormat.TryReadRecord(reader, out var record))
                    {
                        yield break;
                    }

                    if (!string.Equals(record.TableName, tableName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (record.Type == GraphLogRecordType.NodeUpsert)
                    {
                        if (seenIds.Add(record.Id))
                            orderedIds.Add(record.Id);
                        propertiesById[record.Id] = record.Properties;
                    }
                    else if (record.Type == GraphLogRecordType.NodeDelete)
                    {
                        propertiesById.Remove(record.Id);
                    }
                }
            }
        }

        foreach (var id in orderedIds)
        {
            if (propertiesById.TryGetValue(id, out var props))
                yield return new KeyValuePair<object, Dictionary<string, object>>(id, props);
        }
    }

    public IEnumerable<KeyValuePair<EdgeKey, Dictionary<string, object>>> EnumerateRels(string tableName)
    {
        if (_inMemory)
            yield break;

        var nodes = new Dictionary<string, NodeTableData>(StringComparer.OrdinalIgnoreCase);
        var rels = new Dictionary<string, RelTableData>(StringComparer.OrdinalIgnoreCase);
        ColumnarTableSerializer.TryReadSnapshot(_graphDataPath, nodes, rels, out var position);

        if (File.Exists(_graphLogPath))
        {
            using var stream = new FileStream(_graphLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Position = position.StartIn(_dbPath);
            using var reader = new BinaryReader(stream);
            while (GraphLogFormat.TryReadRecord(reader, out var record))
            {
                if (GraphLogFormat.HasSecondId(record.Type) &&
                    string.Equals(record.TableName, tableName, StringComparison.OrdinalIgnoreCase))
                    GraphLogFormat.Apply(record, nodes, rels);
            }
        }

        if (rels.TryGetValue(tableName, out var table))
        {
            foreach (var row in table.EnumerateRows())
                yield return row;
        }
    }

    public bool TryGetNodeByOffset(string tableName, long offset, out object nodeId, out Dictionary<string, object> props)
    {
        nodeId = string.Empty;
        props = new Dictionary<string, object>();

        if (_inMemory || offset < 0)
            return false;

        long idx = 0;
        foreach (var (id, properties) in EnumerateNodes(tableName))
        {
            if (idx == offset)
            {
                nodeId = id;
                props = properties;
                return true;
            }
            idx++;
        }
        return false;
    }

    public static void BuildSnapshotFile(string dbPath, string outputPath)
    {
        var graphDataPath = Path.Combine(dbPath, "graph-data.bin");

        var nodeTables = new Dictionary<string, NodeTableData>(StringComparer.OrdinalIgnoreCase);
        var relTables = new Dictionary<string, RelTableData>(StringComparer.OrdinalIgnoreCase);

        ColumnarTableSerializer.TryReadSnapshot(graphDataPath, nodeTables, relTables, out var position);
        GraphLogReader.ApplyLog(dbPath, nodeTables, relTables, long.MaxValue, position.StartIn(dbPath));

        Directory.CreateDirectory(dbPath);
        ColumnarTableSerializer.WriteSnapshot(outputPath, nodeTables, relTables);
    }
}
