using BogDb.Core.GraphDataScience;
using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.GraphDataScience;

public class GdsNodeIdentityTests
{
    [Fact]
    public void FrontierScansHonorTableAndLayoutWhenOffsetsOverlap()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE X(id STRING PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE NODE TABLE D(id STRING PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE (:X {id:'x'}), (:D {id:'d'})").ThrowIfFailed();
        var frontier = new GdsFrontier();
        frontier.AddNode(c.GetGdsNodeId("X", "x")!.Value);
        frontier.AddNode(c.GetGdsNodeId("D", "d")!.Value);
        Assert.Equal(2, frontier.ActiveCount);
        c.Query("DROP TABLE X").ThrowIfFailed();
        c.Query("CREATE NODE TABLE Y(id STRING PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE (:Y {id:'y'})").ThrowIfFailed();
        var scan = new BogDb.Core.Processor.Operator.Scan.PhysicalScanFrontier(db, ["Y", "D"], "n", frontier, 0);
        var context = new BogDb.Core.Processor.ExecutionContext(db.GetReadSnapshot(), db.BufferManager, db);
        Assert.True(scan.GetNextTuple(context));
        Assert.Equal("d", context.CurrentNodeProperties!["id"]);
        Assert.False(scan.GetNextTuple(context));
    }

    [Fact]
    public void DroppingOtherTablesAndRenamingTheOwnerPreserveIdentity()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        void Write(string query) => c.Query(query).ThrowIfFailed();
        Write("CREATE NODE TABLE X(id STRING PRIMARY KEY)");
        Write("CREATE NODE TABLE D(id STRING PRIMARY KEY)");
        Write("CREATE (:X {id:'x'}), (:D {id:'a'})");
        var x = c.GetGdsNodeId("X", "x")!.Value;
        var d = c.GetGdsNodeId("D", "a")!.Value;
        Write("DROP TABLE X");
        Write("CREATE NODE TABLE Y(id STRING PRIMARY KEY)");
        Write("CREATE (:Y {id:'y'})");
        Assert.Null(c.GetGdsNodeKey(x));
        Assert.Equal(d, c.GetGdsNodeId("D", "a"));
        Assert.Equal(new GdsNodeKey("D", "a"), c.GetGdsNodeKey(d));
        Write("ALTER TABLE D RENAME TO Renamed");
        Write("ALTER TABLE Renamed ADD v INT64");
        Assert.Equal(d, c.GetGdsNodeId("Renamed", "a"));
        Assert.Equal(new GdsNodeKey("Renamed", "a"), c.GetGdsNodeKey(d));
        Write("DROP TABLE Renamed");
        Write("CREATE NODE TABLE Renamed(id STRING PRIMARY KEY)");
        Write("CREATE (:Renamed {id:'a'})");
        Assert.Null(c.GetGdsNodeKey(d));
        Assert.NotEqual(d, c.GetGdsNodeId("Renamed", "a"));
    }

    [Fact]
    public void LegacyOrdinalAndQualifiedCatalogIdBothAddressTheSameNode()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        void Write(string query) => c.Query(query).ThrowIfFailed();
        Write("CREATE NODE TABLE X(id INT64 PRIMARY KEY)");
        Write("CREATE REL TABLE R(FROM X TO X)");
        Write("CREATE NODE TABLE D(id INT64 PRIMARY KEY)");
        Write("CREATE REL TABLE L(FROM D TO D)");
        Write("CREATE (:D {id:2}), (:D {id:3})");
        Write("MATCH (a:D {id:2}), (b:D {id:3}) CREATE (a)-[:L]->(b)");
        var d = c.GetGdsNodeId("D", 2L)!.Value;
        Assert.Equal(2u, d.TableId);
        Assert.True(NodeId.TryParse(d.ToString(), out var parsed));
        Assert.Equal(d, parsed);
        foreach (string input in new[] { "1:0", d.ToString() })
        {
            Assert.True(NodeId.TryParse(input, out var id));
            Assert.Equal(new GdsNodeKey("D", 2L), c.GetGdsNodeKey(id));
            Assert.Equal(1L, c.Query($"RETURN node_degree('{input}')").ThrowIfFailed().Single().GetInt64(0));
            var options = new GdsCallOptions { SourceNode = id, MaxHops = 1 };
            var algorithm = GdsRegistry.CreateFromDb("k_hop", db, options)!;
            algorithm.Execute(options);
            Assert.Single(algorithm.GetResults());
            Assert.Single(c.Query($"CALL k_hop('{input}', 1) RETURN *").ThrowIfFailed());
        }
        Write("DROP TABLE R");
        Write("DROP TABLE X");
        Assert.Null(c.GetGdsNodeKey(new NodeId(0, 1)));
        Assert.Equal(new GdsNodeKey("D", 2L), c.GetGdsNodeKey(d));
    }

    [Fact]
    public void RollbackCannotRecycleAnIssuedIdentity()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY)").ThrowIfFailed();
        c.BeginWriteTransaction();
        c.Query("CREATE (:D {id:1})").ThrowIfFailed();
        var abandoned = c.GetGdsNodeId("D", 1L)!.Value;
        c.Rollback();
        c.Query("CREATE (:D {id:2})").ThrowIfFailed();
        Assert.Null(c.GetGdsNodeKey(abandoned));
        Assert.NotEqual(abandoned, c.GetGdsNodeId("D", 2L));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReopenAfterCheckpointOrWalReplayRejectsPriorOffsets(bool replay)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        var copy = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var db = BogDatabase.Open(path, new BogDatabaseOptions().WithCheckpointThresholdBytes(long.MaxValue));
            using var c = new BogConnection(db);
            c.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY)").ThrowIfFailed();
            c.Query("CREATE (:D {id:1}), (:D {id:2})").ThrowIfFailed();
            var old = c.GetGdsNodeId("D", 1L)!.Value;
            var live = c.GetGdsNodeId("D", 2L)!.Value;
            if (replay) db.Checkpoint();
            c.Query("MATCH (d:D {id:1}) DELETE d").ThrowIfFailed();
            c.Query("CREATE (:D {id:3})").ThrowIfFailed();
            if (!replay) db.Checkpoint();
            Assert.Equal(new GdsNodeKey("D", 2L), c.GetGdsNodeKey(live));
            foreach (string file in new[] { "catalog.bin", "graph-data.bin", "graph-log.bin", "data.wal" })
                File.Copy(Path.Combine(path, file), Path.Combine(copy, file));
            if (replay) Assert.True(new FileInfo(Path.Combine(copy, "data.wal")).Length > 0);
            using var reopened = BogDatabase.Open(copy);
            using var reader = new BogConnection(reopened);
            Assert.Null(reader.GetGdsNodeKey(old));
            Assert.Null(reader.GetGdsNodeKey(live));
            Assert.Null(reader.GetGdsNodeKey(new NodeId(0)));
            foreach (long key in new long[] { 2, 3 })
                Assert.Equal(new GdsNodeKey("D", key), reader.GetGdsNodeKey(reader.GetGdsNodeId("D", key)!.Value));
        }
        finally
        {
            Directory.Delete(copy, true);
            Directory.Delete(path, true);
        }
    }
}
