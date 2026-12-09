using BogDb.Core.Catalog;
using BogDb.Core.Storage;
using BogDb.Core.Transaction;

namespace BogDb.Core.Main;

internal static class RecoveryTableIdentity
{
    private static InvalidDataException Ambiguous(string table) => new(
        $"Recovery cannot determine which table owns records for '{table}'. Keep a copy of the database. " +
        "Open it read-only with ReadCommittedRecoveryState disabled to export the last checkpoint, or restore a backup.");

    internal static List<WALRecordBase> Check(string path, WALReplayer wal, Catalog.Catalog catalog,
        Dictionary<string, NodeTableData> nodes, Dictionary<string, RelTableData> rels, long start)
    {
        // Use the committed page images that writable replay will install. In particular,
        // an incomplete graph-log file must not hide a disagreement with the logical WAL.
        var pages = new Dictionary<long, byte[]>();
        var records = wal.ReadCommittedRecordsWithoutTruncation(page =>
        {
            if (Path.GetFileName(page.FilePath) == "graph-log.bin")
                pages[checked((long)page.PageIdx * page.PageData.Length)] = page.PageData;
        });
        if (records.Count == 0) return records;

        var tables = catalog.GetNodeTableEntries().Concat(catalog.GetRelTableEntries()).ToList();
        var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var create in records.OfType<CreateCatalogEntryWALRecord>())
        {
            if (create.SerializedEntry.Length == 0) continue;
            if (create.ReadEntry() is TableCatalogEntry table)
            {
                created.Add(table.Name);
                tables.Add(table);
            }
        }

        // A recorded DROP/CREATE may reuse a name. Keep both recorded IDs so that
        // a later snapshot cannot hide the ID named by an earlier commit.
        var identities = tables.Select(t => (t.Name, t.OID, Rel: t is RelGroupCatalogEntry)).ToList();
        foreach (var alter in records.OfType<AlterTableEntryWALRecord>().Where(a => a.TableName.Length > 0))
        {
            identities.Add((alter.TableName, alter.TableId, alter.IsRelationship));
            if (alter.AlterType == 0) identities.Add((alter.NewName, alter.TableId, alter.IsRelationship));
        }
        var byName = identities.ToLookup(t => t.Name, StringComparer.OrdinalIgnoreCase);

        // A checkpoint has a section even for an empty table. A populated orphan
        // alongside a missing catalog table of the same kind can be a cut rename.
        void CheckSnapshot(IEnumerable<string> names, IEnumerable<string> populated, IEnumerable<TableCatalogEntry> entries)
        {
            var orphan = populated.FirstOrDefault(name => !byName.Contains(name));
            if (orphan != null && entries.Any(t => !created.Contains(t.Name) &&
                !names.Contains(t.Name, StringComparer.OrdinalIgnoreCase)))
                throw Ambiguous(orphan);
        }
        CheckSnapshot(nodes.Keys, nodes.Where(p => p.Value.HasCompatibilityRows).Select(p => p.Key), catalog.GetNodeTableEntries());
        CheckSnapshot(rels.Keys, rels.Where(p => p.Value.HasCompatibilityRows).Select(p => p.Key), catalog.GetRelTableEntries());

        // Legacy schemaless writes used id zero. They are distinguishable when
        // table zero is absent or is of the other entity kind.
        bool nodeZero = tables.Any(t => t.OID == 0 && t is NodeTableCatalogEntry);
        bool relZero = tables.Any(t => t.OID == 0 && t is RelGroupCatalogEntry);

        var graphPath = Path.Combine(path, "graph-log.bin");
        if (!File.Exists(graphPath)) return records; // Physical replay also skips absent files.
        using var file = File.Open(graphPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var graph = new CommittedPages(file, pages) { Position = start };
        using var reader = new BinaryReader(graph);
        var nodeIds = new HashSet<uint>();
        var relIds = new HashSet<uint>();
        foreach (var record in records)
        {
            switch (record)
            {
                case TableInsertionWALRecord insert:
                    (insert.TableType == 0 ? nodeIds : relIds).Add(insert.TableId);
                    break;
                case NodeDeletionWALRecord del: nodeIds.Add(del.TableId); break;
                case NodeUpdateWALRecord update: nodeIds.Add(update.TableId); break;
                case RelDeletionWALRecord del: relIds.Add(del.TableId); break;
                case RelUpdateWALRecord update: relIds.Add(update.TableId); break;
                case CommitWALRecord commit:
                    while (graph.Position < commit.GraphLogCommittedOffset && GraphLogFormat.TryReadRecord(reader, out var row))
                    {
                        bool rel = GraphLogFormat.HasSecondId(row.Type);
                        var ids = rel ? relIds : nodeIds;
                        if (ids.Count == 0) continue; // Older graph-only records carry a name.
                        var named = byName[row.TableName].Where(t => rel == t.Rel);
                        if (named.Any())
                        {
                            var owners = named.Select(t => checked((uint)t.OID)).Distinct().Count(ids.Contains);
                            if (owners != 1) throw Ambiguous(row.TableName);
                        }
                        else if (!ids.Contains(uint.MaxValue) && !(ids.Contains(0) && !(rel ? relZero : nodeZero)))
                            throw Ambiguous(row.TableName);
                    }
                    nodeIds.Clear();
                    relIds.Clear();
                    break;
            }
        }
        return records;
    }

    // Read the committed image without installing pages into the database.
    private sealed class CommittedPages(FileStream file, Dictionary<long, byte[]> pages) : Stream
    {
        public override long Position { get; set; }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            const int pageSize = GraphLogWriter.PageSize;
            int copied = 0;
            while (copied < buffer.Length)
            {
                int within = (int)(Position % pageSize);
                var part = buffer.Slice(copied, Math.Min(pageSize - within, buffer.Length - copied));
                int n;
                if (pages.TryGetValue(Position - within, out var page))
                {
                    page.AsSpan(within, part.Length).CopyTo(part);
                    n = part.Length;
                }
                else
                    n = RandomAccess.Read(file.SafeFileHandle, part, Position);
                if (n == 0) break;
                Position += n;
                copied += n;
            }
            return copied;
        }
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
