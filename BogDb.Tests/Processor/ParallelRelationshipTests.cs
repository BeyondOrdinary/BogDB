using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BogDb.Core.Main;
using BogDb.Core.Storage;
using Xunit;

namespace BogDb.Tests.Processor;

public sealed class ParallelRelationshipTests
{
    private const string Endpoints = "MATCH (a:Item {id:1}), (b:Item {id:5}) ";
    private const string ReadWeights = "MATCH ()-[r:R]->() RETURN r.w AS w ORDER BY w";

    private static List<long> Run(BogConnection conn, string query)
    {
        var result = conn.Query(query);
        Assert.True(result.IsSuccess, $"{query}\n{result.ErrorMessage}");
        var values = new List<long>();
        while (result.HasNext())
        {
            var row = result.GetNext().GetAsDictionary();
            if (row.TryGetValue("w", out var value))
                values.Add(Convert.ToInt64(value));
        }
        return values;
    }

    private static void CreateGraph(BogConnection conn)
    {
        Run(conn, "CREATE NODE TABLE Item (id INT64, x INT64, PRIMARY KEY(id))");
        Run(conn, "CREATE REL TABLE R (FROM Item TO Item, w INT64)");
        Run(conn, "CREATE (:Item {id:1,x:0}), (:Item {id:5,x:0})");
    }

    private static void Add(BogConnection conn, int weight)
        => Run(conn, Endpoints + $"CREATE (a)-[:R {{w:{weight}}}]->(b)");

    [Fact]
    public void ParallelEdgesCanBeTraversedUpdatedMergedAndDeletedIndividually()
    {
        using var db = BogDatabase.CreateInMemory();
        using var conn = new BogConnection(db);
        CreateGraph(conn);
        Add(conn, 1);
        Add(conn, 2);
        Assert.Equal(new long[] { 1, 2 }, Run(conn, ReadWeights));
        Assert.Equal(new long[] { 1, 2 }, Run(conn,
            "MATCH (:Item {id:5})<-[r:R]-(:Item {id:1}) RETURN r.w AS w ORDER BY w"));
        Run(conn, Endpoints + "MERGE (a)-[:R]->(b)");
        Run(conn, Endpoints + "MERGE (a)-[r:R {w:1}]->(b) ON MATCH SET r.w = 3");
        Assert.Equal(new long[] { 2, 3 }, Run(conn, ReadWeights));
        Run(conn, "MATCH ()-[r:R]->() WHERE r.w=2 SET r.w=4");
        Run(conn, "MATCH ()-[r:R]->() WHERE r.w=3 DELETE r");
        Assert.Equal(new long[] { 4 }, Run(conn, ReadWeights));
        Run(conn, Endpoints + "CREATE (a)-[r:R {w:5}]->(b) SET r.w=6");
        Assert.Equal(new long[] { 4, 6 }, Run(conn, ReadWeights));
    }

    [Fact]
    public void RollingBackParallelInsertPreservesExistingRows()
    {
        using var db = BogDatabase.CreateInMemory();
        using var conn = new BogConnection(db);
        CreateGraph(conn);
        Add(conn, 1);
        Add(conn, 2);
        Run(conn, "BEGIN TRANSACTION");
        Add(conn, 3);
        Run(conn, "ROLLBACK");
        Assert.Equal(new long[] { 1, 2 }, Run(conn, ReadWeights));
    }

    [Fact]
    public void CopyAndCreateSurviveGraphLogReplayAndCheckpointCompaction()
    {
        string path = Path.Combine(Path.GetTempPath(), $"bogdb-parallel-{Guid.NewGuid():N}");
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                CreateGraph(conn);
                // Leave a tombstone before the two live snapshot rows.
                Add(conn, 0);
                Add(conn, 1);
                Add(conn, 2);
                Run(conn, "MATCH ()-[r:R]->() WHERE r.w=0 DELETE r");
                string csv = Path.Combine(path, "edges.csv");
                File.WriteAllText(csv, "from_id,to_id,w\n1,5,3\n1,5,4\n");
                Run(conn, "BEGIN TRANSACTION");
                Run(conn, $"COPY R FROM '{csv}' (header=true)");
                Add(conn, 5);
                Run(conn, "MATCH ()-[r:R]->() WHERE r.w=2 SET r.w=22");
                Run(conn, "MATCH ()-[r:R]->() WHERE r.w IN [1,3] DELETE r");
                Run(conn, "MATCH ()-[r:R]->() WHERE r.w=4 SET r.w=44");
                // Commit the WAL and graph log without writing a new snapshot.
                conn.ClientContext.Commit();

                using var recovered = BogDatabase.Open(path,
                    new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState());
                using var reader = new BogConnection(recovered);
                Assert.Equal(new long[] { 5, 22, 44 }, Run(reader, ReadWeights));
                var store = new GraphStore(path, inMemory: false);
                Assert.Equal(new long[] { 5, 22, 44 },
                    store.EnumerateRels("R").Select(edge => Convert.ToInt64(edge.Value["w"])).Order());
                Run(conn, "CHECKPOINT");
            }

            using var reopened = BogDatabase.Open(path);
            using var connection = new BogConnection(reopened);
            Assert.Equal(new long[] { 5, 22, 44 }, Run(connection, ReadWeights));
        }
        finally
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
    }

    private static void WithFileGraph(Action<string, BogDatabase, BogConnection> test)
    {
        string path = Path.Combine(Path.GetTempPath(), $"bogdb-edge-{Guid.NewGuid():N}");
        try
        {
            using var db = BogDatabase.Open(path);
            using var conn = new BogConnection(db);
            CreateGraph(conn);
            Add(conn, 1);
            Add(conn, 2);
            test(path, db, conn);
        }
        finally
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
    }

    private static List<long> RecoveredWeights(string path, bool includeLog = true)
    {
        var options = new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState(includeLog);
        using var db = BogDatabase.Open(path, options);
        using var reader = new BogConnection(db);
        return Run(reader, ReadWeights);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndpointUpsertLogsTheSelectedRowOrInsert(bool commitDelete)
    {
        WithFileGraph((path, db, conn) =>
        {
            Run(conn, "BEGIN TRANSACTION");
            Run(conn, "MATCH ()-[r:R]->() WHERE r.w=2 DELETE r");
            if (commitDelete)
            {
                conn.ClientContext.Commit();
                Run(conn, "BEGIN TRANSACTION");
            }
            conn.UpsertRelationship("R", 1L, 5L, new() { ["w"] = 3L });
            var expected = commitDelete ? new long[] { 3 } : new long[] { 1, 3 };
            Assert.Equal(expected, Run(conn, ReadWeights));
            conn.ClientContext.Commit();
            Assert.Equal(expected, RecoveredWeights(path));
        });
    }

    [Fact]
    public void StringIdUpsertReplaysTheSameEdge()
    {
        WithFileGraph((path, db, conn) =>
        {
            Run(conn, "CREATE NODE TABLE Person (name STRING, PRIMARY KEY(name))");
            Run(conn, "CREATE REL TABLE Friend (FROM Person TO Person, w INT64)");
            Run(conn, "CREATE (a:Person {name:'a'}), (b:Person {name:'b'})");
            const string endpoints = "MATCH (a:Person {name:'a'}), (b:Person {name:'b'}) ";
            Run(conn, endpoints + "CREATE (a)-[:Friend {w:1}]->(b), (a)-[:Friend {w:2}]->(b)");
            Run(conn, "BEGIN TRANSACTION");
            Run(conn, "MATCH ()-[r:Friend]->() WHERE r.w=2 DELETE r");
            conn.UpsertRelationshipById("Friend", "a", "b", new() { ["w"] = 3L });
            const string weights = "MATCH ()-[r:Friend]->() RETURN r.w AS w ORDER BY w";
            Assert.Equal(new long[] { 1, 3 }, Run(conn, weights));
            conn.ClientContext.Commit();
            using var recovered = BogDatabase.Open(path, new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState());
            using var reader = new BogConnection(recovered);
            Assert.Equal(new long[] { 1, 3 }, Run(reader, weights));
        });
    }

    [Fact]
    public void ReaderCannotCheckpointFailedWritersPendingEdge()
    {
        WithFileGraph((path, db, conn) =>
        {
            db.Checkpoint();
            Run(conn, "BEGIN TRANSACTION");
            Add(conn, 3);
            Assert.False(conn.Query("UNWIND [7,7] AS x CREATE (:Item {id:x})").IsSuccess);
            using var reader = new BogConnection(db);
            Assert.Equal(new long[] { 1, 2 }, Run(reader, ReadWeights));
            Run(conn, "ROLLBACK");
            Assert.Equal(new long[] { 1, 2 }, RecoveredWeights(path, includeLog: false));
        });
    }

    [Fact]
    public void ClientContextRollbackDiscardsLogBeforeNextCommit()
    {
        WithFileGraph((path, db, conn) =>
        {
            Run(conn, "BEGIN TRANSACTION");
            Add(conn, 3);
            Assert.False(conn.Query("UNWIND [7,7] AS x CREATE (:Item {id:x})").IsSuccess);
            conn.ClientContext.Rollback();
            Run(conn, "BEGIN TRANSACTION");
            Add(conn, 4);
            conn.ClientContext.Commit();
            Assert.Equal(new long[] { 1, 2, 4 }, RecoveredWeights(path));
        });
    }

    [Fact]
    public void SqlRollbackClearsApiTransactionBeforeDisposal()
    {
        WithFileGraph((path, db, conn) =>
        {
            conn.BeginWriteTransaction();
            Add(conn, 3);
            Run(conn, "ROLLBACK");
            using var next = new BogConnection(db);
            next.BeginWriteTransaction();
            Add(next, 4);
            next.ClientContext.Commit();
            conn.Dispose();
            Assert.Equal(new long[] { 1, 2, 4 }, RecoveredWeights(path));
        });
    }

    [Fact]
    public void CopiedEndpointsAndParallelEdgesRecoverTogether()
    {
        WithFileGraph((path, db, conn) =>
        {
            var nodes = Path.Combine(path, "nodes.csv");
            var edges = Path.Combine(path, "edges.csv");
            File.WriteAllText(nodes, "id,x\n7,0\n");
            File.WriteAllText(edges, "from_id,to_id,w\n1,7,3\n1,7,4\n");
            Run(conn, "BEGIN TRANSACTION");
            Run(conn, $"COPY Item FROM '{nodes}' (header=true)");
            Run(conn, $"COPY R FROM '{edges}' (header=true)");
            conn.ClientContext.Commit();
            Assert.Equal(new long[] { 1, 2, 3, 4 }, RecoveredWeights(path));
        });
    }

    [Fact]
    public void MergeUpdatesAndReturnsEveryMatchingEdge()
    {
        using var db = BogDatabase.CreateInMemory();
        using var conn = new BogConnection(db);
        CreateGraph(conn);
        Add(conn, 1);
        Add(conn, 2);
        Assert.Equal(new long[] { 11, 12 }, Run(conn, Endpoints +
            "MERGE (a)-[r:R]->(b) ON MATCH SET r.w=r.w+10 RETURN r.w AS w ORDER BY w"));
        Assert.Equal(new long[] { 11, 12 }, Run(conn, ReadWeights));
    }

    [Fact]
    public void MergeChecksAllParallelAlternativesBeforeCreatingAMissingEdge()
    {
        using var db = BogDatabase.CreateInMemory();
        using var conn = new BogConnection(db);
        CreateGraph(conn);
        Add(conn, 1);
        Add(conn, 2);
        Run(conn, "CREATE (:Item {id:9})");
        Run(conn, "MATCH (b:Item {id:5}), (c:Item {id:9}) CREATE (b)-[:R {w:2}]->(c)");
        Assert.Equal(new long[] { 2 }, Run(conn,
            "MATCH (a:Item {id:1}), (b:Item {id:5}), (c:Item {id:9}) " +
            "MERGE (a)-[r:R]->(b)-[s:R {w:r.w}]->(c) RETURN r.w AS w"));
        Assert.Equal(new long[] { 1, 2, 2 }, Run(conn, ReadWeights));
    }

    [Fact]
    public void DistinctUsesRelationshipIdentityIncludingThroughAnAlias()
    {
        using var db = BogDatabase.CreateInMemory();
        using var conn = new BogConnection(db);
        CreateGraph(conn);
        Add(conn, 1);
        Add(conn, 1);
        const string input = "MATCH ()-[r:R]->() UNWIND [1,2] AS x ";
        Assert.Equal(new long[] { 2 }, Run(conn, input + "RETURN count(DISTINCT r) AS w"));
        Assert.Equal(new long[] { 2 }, Run(conn, input + "WITH DISTINCT r AS edge RETURN count(*) AS w"));
        Assert.Equal(new long[] { 2, 2 }, Run(conn, input + "RETURN r, count(*) AS w"));
        // Exceed the ORDER BY run size so the aliased relationships round-trip through a spill file.
        Assert.Equal(new long[] { 2 }, Run(conn, "MATCH ()-[r:R]->() UNWIND range(1,2100) AS x " +
            "WITH r AS edge, x ORDER BY x RETURN count(DISTINCT edge) AS w"));
    }

    private static void WithParallelEdges(Action<BogConnection> test)
    {
        using var db = BogDatabase.CreateInMemory();
        using var conn = new BogConnection(db);
        CreateGraph(conn);
        Add(conn, 1);
        Add(conn, 2);
        test(conn);
    }

    [Fact]
    public void MergeUpdatesTheRelationshipBoundByTheOuterMatch()
    {
        WithParallelEdges(conn =>
        {
            Assert.Equal(new long[] { 11, 21 }, Run(conn,
                "MATCH (a:Item)-[old:R]->(b:Item) WHERE old.w=1 " +
                "MERGE (a)-[r:R]->(b) ON MATCH SET old.w=old.w+10 RETURN old.w AS w ORDER BY w"));
            Assert.Equal(new long[] { 2, 21 }, Run(conn, ReadWeights));
        });
    }

    [Fact]
    public void MergeTriesOtherEdgesWhenAnEndpointPropertyDoesNotMatch()
    {
        WithParallelEdges(conn =>
        {
            Run(conn, "CREATE (:Item {id:9,x:2})");
            Run(conn, "MATCH (b:Item {id:5}),(c:Item {id:9}) CREATE (b)-[:R {w:9}]->(c)");
            Assert.Equal(new long[] { 2 }, Run(conn, Endpoints +
                "MERGE (a)-[r:R]->(b)-[:R]->(c:Item {id:9,x:r.w}) RETURN r.w AS w"));
            Assert.Equal(new long[] { 1, 2, 9 }, Run(conn, ReadWeights));
        });
    }

    [Fact]
    public void MergeRowsObserveDownstreamWritesToTheirSharedEndpoint()
    {
        WithParallelEdges(conn =>
        {
            Assert.Equal(new long[] { 1, 2 }, Run(conn, Endpoints +
                "MERGE (a)-[r:R]->(b) SET a.x=a.x+1 RETURN a.x AS w ORDER BY w"));
            Assert.Equal(new long[] { 2 }, Run(conn, "MATCH (a:Item {id:1}) RETURN a.x AS w"));
        });
    }

    [Fact]
    public void UnboundMergeDestinationComesFromTheMatchingEdges()
    {
        WithParallelEdges(conn =>
        {
            Assert.Equal(new long[] { 5, 5 }, Run(conn,
                "MATCH (a:Item {id:1}) MERGE (a)-[r:R]->(b:Item) RETURN b.id AS w"));
            Assert.Equal(new long[] { 1, 2 }, Run(conn, ReadWeights));
        });
    }

    [Fact]
    public void MergeCreatesBothUnboundRelationshipsWhenOnlyAPrefixExists()
    {
        WithParallelEdges(conn =>
        {
            Run(conn, "CREATE (:Item {id:9})");
            Run(conn, "MATCH (a:Item {id:1}),(b:Item {id:5}),(c:Item {id:9}) " +
                "MERGE (a)-[r:R]->(b)-[s:R]->(c) ON CREATE SET r.w=10,s.w=30");
            Assert.Equal(new long[] { 1, 2, 10 }, Run(conn,
                "MATCH (:Item {id:1})-[r:R]->(:Item {id:5}) RETURN r.w AS w ORDER BY w"));
            Assert.Equal(new long[] { 30 }, Run(conn,
                "MATCH (:Item {id:5})-[s:R]->(:Item {id:9}) RETURN s.w AS w"));
        });
    }

    [Fact]
    public void MergeReusesTheBoundRelationshipRow()
    {
        WithParallelEdges(conn => Assert.Equal(new long[] { 1 }, Run(conn,
            "MATCH (a:Item)-[r:R]->(b:Item) WHERE r.w=1 MERGE (a)-[r:R]->(b) RETURN r.w AS w")));
    }

    [Fact]
    public void SetAfterMultiHopMergeUpdatesEachMatchedRelationship()
    {
        WithParallelEdges(conn =>
        {
            Run(conn, "CREATE (:Item {id:9})");
            Run(conn, "MATCH (b:Item {id:5}),(c:Item {id:9}) CREATE (b)-[:R {w:3}]->(c)");
            Assert.Equal(new long[] { 55, 55 }, Run(conn,
                "MATCH (a:Item {id:1}),(b:Item {id:5}),(c:Item {id:9}) " +
                "MERGE (a)-[r:R]->(b)-[s:R]->(c) SET r.w=55 RETURN r.w AS w"));
            Assert.Equal(new long[] { 3, 55, 55 }, Run(conn, ReadWeights));
        });
    }

    [Fact]
    public void WriterCanMatchItsFirstPropertylessEdge()
    {
        WithParallelEdges(conn =>
        {
            Run(conn, "CREATE REL TABLE EmptyEdge(FROM Item TO Item)");
            Run(conn, "BEGIN TRANSACTION");
            Run(conn, Endpoints + "CREATE (a)-[:EmptyEdge]->(b)");
            const string count = "MATCH ()-[r:EmptyEdge]->() RETURN count(r) AS w";
            Assert.Equal(new long[] { 1 }, Run(conn, count));
            Run(conn, Endpoints + "MERGE (a)-[:EmptyEdge]->(b)");
            Run(conn, "COMMIT");
            Assert.Equal(new long[] { 1 }, Run(conn, count));
        });
    }

    [Fact]
    public void RolledBackPropertiesCanBeWrittenByTheNextTransaction()
    {
        WithFileGraph((path, db, conn) =>
        {
            Run(conn, "BEGIN TRANSACTION");
            Run(conn, "MATCH (a:Item)-[r:R]->() WHERE r.w=2 SET a.x=10,r.w=3");
            Run(conn, "ROLLBACK");
            using var next = new BogConnection(db);
            Assert.Equal(new long[] { 0 }, Run(next, "MATCH (a:Item {id:1}) RETURN a.x AS w"));
            Run(next, "MATCH (a:Item)-[r:R]->() WHERE r.w=2 SET a.x=20,r.w=4");
            Assert.Equal(new long[] { 20 }, Run(next, "MATCH (a:Item {id:1}) RETURN a.x AS w"));
            Assert.Equal(new long[] { 1, 4 }, Run(next, ReadWeights));
        });
    }

    [Fact]
    public void DirectEdgeReadersObserveOnlyTheirOwnPendingChanges()
    {
        WithFileGraph((path, db, conn) =>
        {
            using var reader = new BogConnection(db);
            Run(conn, "BEGIN TRANSACTION");
            Run(conn, "MATCH ()-[r:R]->() WHERE r.w=2 DELETE r");
            Add(conn, 3);
            Assert.Equal(new long[] { 1, 3 }, conn.GetOutgoingEdges("1").Select(e => (long)e.Properties["w"]));
            Assert.Equal(new long[] { 1, 2 }, reader.GetOutgoingEdges("1").Select(e => (long)e.Properties["w"]));
            Assert.Equal(new long[] { 1, 2 }, reader.GetIncomingEdges("5").Select(e => (long)e.Properties["w"]));
            Run(conn, "ROLLBACK");
            Assert.Equal(new long[] { 1, 2 }, Run(reader, ReadWeights));
        });
    }

    [Fact]
    public void CopiedNodesAreAvailableToAnExistingIndexBeforeAndAfterRecovery()
    {
        WithFileGraph((path, db, conn) =>
        {
            conn.CreateIndex("Item", "x");
            string csv = Path.Combine(path, "indexed.csv");
            File.WriteAllText(csv, "id,x\n9,42\n");
            Run(conn, "BEGIN TRANSACTION");
            Run(conn, $"COPY Item FROM '{csv}' (header=true)");
            const string lookup = "MATCH (n:Item {x:42}) RETURN n.id AS w";
            Assert.Equal(new long[] { 9 }, Run(conn, lookup));
            conn.ClientContext.Commit();
            using var recovered = BogDatabase.Open(path, new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState());
            using var reader = new BogConnection(recovered);
            Assert.Equal(new long[] { 9 }, Run(reader, lookup));
            Assert.Equal(new long[] { 9 }, Run(conn, lookup));
        });
    }

    private sealed class FailOneCheckpoint : BogDb.Core.Extension.IDatabasePersistenceParticipant
    {
        private bool _fail = true;

        public void Persist(BogDatabase database)
        {
            if (_fail)
            {
                _fail = false;
                throw new IOException("Simulated checkpoint interruption");
            }
        }
    }

    [Fact]
    public void InterruptedCheckpointReplaysOnlyCommitsBeyondItsSnapshot()
    {
        WithFileGraph((path, db, conn) =>
        {
            void CommitEdgeWithoutCheckpoint(int weight)
            {
                Run(conn, "BEGIN TRANSACTION");
                Add(conn, weight);
                conn.ClientContext.Commit();
            }

            CommitEdgeWithoutCheckpoint(3);
            db.RegisterExtensionService("interrupt", new FailOneCheckpoint());
            Assert.Throws<IOException>(() => db.Checkpoint());
            Assert.Equal(new long[] { 1, 2, 3 }, RecoveredWeights(path));
            CommitEdgeWithoutCheckpoint(4);
            Assert.Equal(new long[] { 1, 2, 3, 4 }, RecoveredWeights(path));
            var store = new GraphStore(path, inMemory: false);
            Assert.Equal(new long[] { 1, 2, 3, 4 }, store.EnumerateRels("R").Select(e => (long)e.Value["w"]));

            // Open a copy as a writer while the files still represent the interrupted checkpoint.
            string copy = Path.Combine(path, "crash-copy");
            Directory.CreateDirectory(copy);
            foreach (string file in new[] { "catalog.bin", "graph-data.bin", "graph-log.bin", "data.wal" })
                File.Copy(Path.Combine(path, file), Path.Combine(copy, file));
            using (var reopened = BogDatabase.Open(copy))
            using (var writer = new BogConnection(reopened))
                Assert.Equal(new long[] { 1, 2, 3, 4 }, Run(writer, ReadWeights));

            db.Checkpoint();
            CommitEdgeWithoutCheckpoint(5);
            Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, RecoveredWeights(path));
        });
    }
}
