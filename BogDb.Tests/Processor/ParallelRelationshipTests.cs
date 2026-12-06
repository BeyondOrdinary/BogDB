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
        Run(conn, "CREATE NODE TABLE Item (id INT64, PRIMARY KEY(id))");
        Run(conn, "CREATE REL TABLE R (FROM Item TO Item, w INT64)");
        Run(conn, "CREATE (:Item {id:1}), (:Item {id:5})");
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
}
