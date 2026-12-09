using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BogDb.Core.Main;
using BogDb.Core.Transaction;

namespace BogDb.Core.Storage;

internal sealed class GraphLogWriter : IDisposable
{
    internal const int PageSize = 4096;
    private readonly string _logPath;
    private readonly WAL _wal;
    private readonly bool _inMemory;
    private readonly bool _readOnly;
    private readonly object _lock = new object();
    private FileStream? _stream;
    private BinaryWriter? _writer;
    private bool _needsDurableFlush;
    internal Action<FileStream> FlushForCommit { get; set; } = stream => stream.Flush(flushToDisk: true);

    internal long FlushAndGetCommitOffset()
    {
        lock (_lock)
        {
            if (_stream == null) return 0;
            if (_needsDurableFlush)
            {
                FlushForCommit(_stream);
                _needsDurableFlush = false;
            }
            return _stream.Length;
        }
    }

    public GraphLogWriter(string dbPath, WAL wal, bool inMemory, bool readOnly = false)
    {
        _inMemory = inMemory;
        _readOnly = readOnly;
        _wal = wal;
        _logPath = Path.Combine(dbPath, "graph-log.bin");

        if (_inMemory || _readOnly) return;

        Directory.CreateDirectory(dbPath);
        _stream = new FileStream(_logPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        _stream.Seek(0, SeekOrigin.End);
        _writer = new BinaryWriter(_stream, Encoding.UTF8, leaveOpen: true);
    }

    public void AppendNode(string tableName, object id, Dictionary<string, object> props)
    {
        AppendRecord(GraphLogRecordType.NodeUpsert, tableName, id, null, props);
    }

    internal void AppendSerialValue(string tableName, long value) =>
        AppendRecord(GraphLogRecordType.SerialValue, tableName, value, null, null);

    public void AppendNodeDelete(string tableName, object id)
    {
        AppendRecord(GraphLogRecordType.NodeDelete, tableName, id, null, props: null);
    }

    public void AppendRel(string tableName, object fromId, object toId, Dictionary<string, object> props)
    {
        AppendRecord(GraphLogRecordType.RelUpsert, tableName, fromId, toId, props);
    }

    public void AppendRelInsert(string tableName, object fromId, object toId, Dictionary<string, object> props)
    {
        AppendRecord(GraphLogRecordType.RelInsert, tableName, fromId, toId, props);
    }

    public void AppendRelDelete(string tableName, object fromId, object toId)
    {
        AppendRecord(GraphLogRecordType.RelDelete, tableName, fromId, toId, props: null);
    }

    internal bool IsEnabled => _writer != null;

    public void AppendEdgeChange(string tableName, EdgeKey key, int ordinal, Dictionary<string, object>? properties)
    {
        var type = properties == null ? GraphLogRecordType.RelDeleteAt : GraphLogRecordType.RelReplaceAt;
        AppendRecord(type, tableName, key.StoredFrom, key.StoredTo, properties, ordinal);
    }

    public void Clear()
    {
        if (_inMemory || _readOnly || _stream == null) return;
        lock (_lock)
        {
            _stream.SetLength(0);
            _stream.Seek(0, SeekOrigin.Begin);
            _stream.Flush(true);
            _needsDurableFlush = false;
        }
    }

    public ulong GetFileSize()
    {
        if (_inMemory || _stream == null)
            return 0;

        lock (_lock)
        {
            return checked((ulong)_stream.Length);
        }
    }

    public void Truncate(ulong length)
    {
        if (_inMemory || _readOnly || _stream == null) return;

        lock (_lock)
        {
            _stream.SetLength(checked((long)length));
            _stream.Seek(0, SeekOrigin.End);
            _stream.Flush(true);
            _needsDurableFlush = false;
        }
    }

    private void AppendRecord(GraphLogRecordType recordType, string tableName, object id, object? id2, Dictionary<string, object>? props, int edgeOrdinal = 0)
    {
        if (_inMemory || _readOnly || _stream == null || _writer == null) return;

        lock (_lock)
        {
            var startOffset = _stream.Position;

            GraphLogFormat.WriteRecord(_writer, recordType, tableName, id, id2, props, edgeOrdinal);
            _writer.Flush();
            // WAL page images still see every record. Sync the graph file once before
            // publishing the commit marker that makes this transaction's tail visible.
            _needsDurableFlush = true;

            var endOffset = _stream.Position;
            LogTouchedPages(startOffset, endOffset);
        }
    }

    private void LogTouchedPages(long startOffset, long endOffset)
    {
        if (_stream == null) return;

        var startPage = (int)(startOffset / PageSize);
        var endPage = (int)((endOffset - 1) / PageSize);

        var originalPos = _stream.Position;
        for (var page = startPage; page <= endPage; page++)
        {
            var buffer = new byte[PageSize];
            _stream.Seek(page * PageSize, SeekOrigin.Begin);
            var read = _stream.Read(buffer, 0, buffer.Length);
            if (read < buffer.Length)
            {
                Array.Clear(buffer, read, buffer.Length - read);
            }
            _wal.LogPageUpdateWithData(_logPath, (ulong)page, buffer, PageSize);
        }
        _stream.Seek(originalPos, SeekOrigin.Begin);
    }

    public void Dispose()
    {
        _writer?.Dispose();
        _stream?.Dispose();
    }
}

internal static class GraphLogReader
{
    public static void ApplyLog(string dbPath, Dictionary<string, NodeTableData> nodeTables, Dictionary<string, RelTableData> relTables)
    {
        ApplyLog(dbPath, nodeTables, relTables, long.MaxValue);
    }

    public static void ApplyLog(
        string dbPath,
        Dictionary<string, NodeTableData> nodeTables,
        Dictionary<string, RelTableData> relTables,
        long maxOffset, long startOffset = 0)
    {
        using var reader = OpenAt(dbPath, startOffset);
        ApplyUntil(reader, maxOffset, nodeTables, relTables);
    }

    internal static BinaryReader? OpenAt(string dbPath, long startOffset)
    {
        var path = Path.Combine(dbPath, "graph-log.bin");
        if (!File.Exists(path)) return null;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Position = startOffset;
        return new BinaryReader(stream, Encoding.UTF8);
    }

    internal static void ApplyUntil(BinaryReader? reader, long maxOffset,
        Dictionary<string, NodeTableData> nodeTables, Dictionary<string, RelTableData> relTables)
    {
        if (reader == null) return;
        var stream = reader.BaseStream;
        var readLimit = Math.Min(stream.Length, maxOffset);
        while (stream.Position < readLimit)
        {
            if (!GraphLogFormat.TryReadRecord(reader, out var record))
                return;

            GraphLogFormat.Apply(record, nodeTables, relTables);
        }
    }
}
