using BogDb.Core.Extension;
using BogDb.Core.Main;
using BogDb.Core.Storage;
using BogDb.Extensions.FTS;
using BogDb.Extensions.Vector;
using Xunit;

namespace BogDb.Tests.Main;

public class ConcurrentDataReadTests
{
    [Theory]
    [InlineData("scan")]
    [InlineData("primary key")]
    [InlineData("hash")]
    [InlineData("FTS")]
    [InlineData("vector")]
    [InlineData("WCC")]
    [InlineData("PageRank")]
    [InlineData("ReadNode")]
    [InlineData("GetNodeById")]
    [InlineData("edges")]
    [InlineData("extraction")]
    public void ReaderKeepsSnapshotDuringInsertAndPublication(string path)
    {
        using var db = BogDatabase.CreateInMemory();
        new FtsExtension().Load(db);
        new VectorExtension().Load(db);
        using var writer = new BogConnection(db);
        using var reader = new BogConnection(db);
        foreach (var query in new[] { "CREATE NODE TABLE D(id INT64 PRIMARY KEY, text STRING, emb FLOAT[])",
            "CREATE NODE TABLE S(id STRING PRIMARY KEY)", "CREATE REL TABLE L(FROM D TO D)",
            "CREATE (:D {id:1,text:'old',emb:[9.0,9.0]})", "CALL create_index('D','text') RETURN *",
            "CALL CREATE_FTS_INDEX('D','f',['text']) RETURN *", "CALL create_vector_index('D','v','emb','l2') RETURN *" })
            writer.Query(query).ThrowIfFailed();
        reader.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();

        long Read() => path switch
        {
            "scan" => reader.Query("MATCH (d:D) RETURN count(*)").Single().GetInt64(0),
            "primary key" => reader.Query("MATCH (d:D {id:2}) RETURN d.id").Count(),
            "hash" => reader.Query("MATCH (d:D) WHERE d.text='fresh' RETURN d.id").Count(),
            "FTS" => reader.Query("CALL QUERY_FTS_INDEX('f','fresh') RETURN *").Count(),
            "vector" => reader.Query("CALL query_vector_index('D','v',[1.0,2.0],1) RETURN *").Single().GetInt64(1),
            "WCC" => reader.Query("CALL wcc() RETURN *").Count(),
            "PageRank" => reader.Query("CALL page_rank() YIELD node,rank RETURN count(*)").Single().GetInt64(0),
            "ReadNode" => reader.ReadNode("D", 2L) == null ? 0 : 1,
            "GetNodeById" => reader.GetNodeById("new", out _) == null ? 0 : 1,
            "edges" => reader.GetOutgoingEdges("1", "L").Count,
            _ => reader.ExtractGraphNeighborhood("D", 1L).NodeTables["D"].Rows.Count
        };
        var before = Read();
        var observed = new List<long>();
        writer.BeginWriteTransaction();
        writer.Query("CREATE (:S {id:'new'})").ThrowIfFailed();
        writer.Query("MATCH (d:D {id:1}) CREATE (d)-[:L]->(d)").ThrowIfFailed();
        db.RegisterNodeMutationListener(new Probe(() => observed.Add(Read())));
        writer.Query("CREATE (:D {id:2,text:'fresh',emb:[1.0,2.0]})").ThrowIfFailed();
        writer.Query("MATCH (a:D {id:1}),(b:D {id:2}) CREATE (a)-[:L]->(b)").ThrowIfFailed();
        writer.Commit();
        Assert.Equal(new[] { before, before }, observed);
        Assert.Equal(before, Read());
        reader.Query("COMMIT").ThrowIfFailed();
        Assert.True(Read() > before, path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunningScanResumesWhileWriterIsInsideInsertOrCommit(bool publishing)
    {
        using var db = BogDatabase.CreateInMemory();
        using var writer = new BogConnection(db);
        using var reader = new BogConnection(db);
        writer.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY)").ThrowIfFailed();
        writer.Query("UNWIND [1,2] AS i CREATE (:D {id:i})").ThrowIfFailed();
        using var first = new ManualResetEventSlim();
        using var writerPaused = new ManualResetEventSlim();
        using var second = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(10);
        db.ScalarFunctionRegistry.Register("step", args =>
        {
            if (Equals(args[0], 1L))
            {
                first.Set();
                Assert.True(writerPaused.Wait(timeout));
            }
            else second.Set();
            return args[0];
        });

        var scan = Task.Run(() => reader.Query("MATCH (d:D) RETURN step(d.id)").Select(row => row.GetInt64(0)).ToArray());
        Assert.True(first.Wait(timeout));
        int stage = 0;
        db.RegisterNodeMutationListener(new Probe(() =>
        {
            if (++stage != (publishing ? 2 : 1)) return;
            writerPaused.Set();
            Assert.True(second.Wait(timeout));
        }));
        writer.Query("CREATE (:D {id:3})").ThrowIfFailed();
        Assert.Equal(new long[] { 1, 2 }, await scan);
        Assert.Equal(3L, reader.Query("MATCH (d:D) RETURN count(*)").Single().GetInt64(0));
    }

    [Fact]
    public void DatabaseOffsetReadsUseTheFullyPublishedSnapshot()
    {
        using var db = BogDatabase.CreateInMemory();
        using var writer = new BogConnection(db);
        writer.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY)").ThrowIfFailed();
        writer.Query("CREATE (:D {id:1})").ThrowIfFailed();
        var steps = new List<long>();
        db.RegisterNodeMutationListener(new Probe(() =>
        {
            steps.Add(db.EnumerateNodeRowsWithOffsets("D").Count());
            Assert.False(db.TryGetNodeOffset("D", 2L, out _));
            Assert.False(db.TryGetNodeRowByOffset("D", 1, null, out _));
        }));
        writer.Query("CREATE (:D {id:2})").ThrowIfFailed();
        Assert.Equal(new long[] { 1, 1 }, steps);
        Assert.True(db.TryGetNodeOffset("D", 2L, out long offset));
        Assert.True(db.TryGetNodeRowByOffset("D", offset, null, out var row));
        Assert.Equal(2L, row!.Id);
    }

    private sealed class Probe(Action read) : INodeMutationListener
    {
        public void OnNodeMutation(BogDb.Core.Transaction.Transaction tx, string table, object id, NodeMutationKind kind,
            IReadOnlyDictionary<string, object>? properties)
        {
            read();
            tx.TrackVersionedAction(UndoRecordType.UPDATE_INFO, read, () => { });
        }
    }
}
