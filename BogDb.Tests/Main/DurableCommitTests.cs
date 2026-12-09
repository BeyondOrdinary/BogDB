using System;
using System.IO;
using System.Linq;
using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Main;

public sealed class DurableCommitTests
{
    private static void Ok(BogConnection conn, string query)
    {
        var result = conn.Query(query);
        Assert.True(result.IsSuccess, result.ErrorMessage);
    }

    private static long[] Ids(BogConnection conn) =>
        conn.Query("MATCH (p:P) RETURN p.id ORDER BY p.id").Select(row => row.GetInt64(0)).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoggedTableDdlSurvivesCheckpointFailure(bool drop)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var db = BogDatabase.Open(path, new BogDatabaseOptions().WithCheckpointThresholdBytes(0));
            using var conn = new BogConnection(db);
            const string create = "CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))";
            if (drop) Ok(conn, create);
            var blocker = Directory.CreateDirectory(Path.Combine(path, "catalog.bin.tmp"));
            try
            {
                Ok(conn, drop ? "DROP TABLE P" : create);
                Assert.True(db.CheckpointPending);
                using var recovered = BogDatabase.Open(path,
                    new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState());
                Assert.Equal(!drop, recovered.Catalog.ContainsTable(null, "P"));
            }
            finally { blocker.Delete(); }
            db.Checkpoint();
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void LoggedRenameSurvivesCheckpointFailure()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var db = BogDatabase.Open(path, new BogDatabaseOptions().WithCheckpointThresholdBytes(0));
            using var conn = new BogConnection(db);
            Ok(conn, "CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))");
            var blocker = Directory.CreateDirectory(Path.Combine(path, "catalog.bin.tmp"));
            try
            {
                Ok(conn, "ALTER TABLE P RENAME TO Q");
                Assert.True(db.CheckpointPending);
                Ok(conn, "CREATE (:Q {id:1})");
            }
            finally { blocker.Delete(); }
            Ok(conn, "CREATE (:Q {id:2})");
            using var recovered = BogDatabase.Open(path, new BogDatabaseOptions().WithReadOnly());
            using var check = new BogConnection(recovered);
            Assert.Equal(new long[] { 1, 2 }, check.Query("MATCH (q:Q) RETURN q.id ORDER BY q.id").Select(r => r.GetInt64(0)));
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BulkInsertFlushesGraphBeforeWalCommitAndRecoversOnlyCommittedRows(bool failGraphSync)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var writer = new BogConnection(db))
            {
                Ok(writer, "CREATE NODE TABLE P(id INT64 PRIMARY KEY)");
                var calls = new List<string>();
                db.GraphLog.FlushForCommit = stream =>
                {
                    calls.Add("graph");
                    if (failGraphSync) throw new IOException("graph sync failed");
                    stream.Flush(true);
                };
                db.StorageManager.GetWAL().FlushCommit = stream =>
                {
                    calls.Add("wal");
                    stream.Flush(true);
                };
                var blocker = Directory.CreateDirectory(Path.Combine(path, "catalog.bin.tmp"));
                try
                {
                    var result = writer.Query("UNWIND range(1,12) AS i CREATE (:P {id:i})");
                    if (failGraphSync) Assert.Contains("graph sync failed", result.ErrorMessage);
                    else Assert.True(result.IsSuccess, result.ErrorMessage);
                    Assert.Equal(failGraphSync ? new[] { "graph" } : new[] { "graph", "wal" }, calls);
                    using var recovered = BogDatabase.Open(path,
                        new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState());
                    using var reader = new BogConnection(recovered);
                    Assert.Equal(failGraphSync ? 0 : 12, Ids(reader).Length);
                    Assert.Equal(Ids(reader), Ids(writer));
                }
                finally { blocker.Delete(); }
                db.GraphLog.FlushForCommit = stream => stream.Flush(true);
                Ok(writer, "CREATE (:P {id:13})");
            }
            using var reopened = BogDatabase.Open(path);
            using var check = new BogConnection(reopened);
            Assert.Equal(failGraphSync ? new long[] { 13 } : Enumerable.Range(1,13).Select(i => (long)i), Ids(check));
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("api")]
    [InlineData("cypher")]
    [InlineData("batch")]
    public void DurableCommitSucceedsAndFailedCheckpointCanBeRetried(string mode)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (var db = BogDatabase.Open(path, new BogDatabaseOptions().WithCheckpointThresholdBytes(0)))
            using (var conn = new BogConnection(db))
            {
                Ok(conn, "CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))");
                Ok(conn, "CREATE REL TABLE R(FROM P TO P, w INT64)");
                Ok(conn, "CREATE (:P {id:1})");
                var blocker = Directory.CreateDirectory(Path.Combine(path, "graph-data.bin.tmp"));
                const string insert = "MATCH (p:P {id:1}) CREATE (p)-[:R {w:7}]->(p)";
                if (mode == "auto") Ok(conn, insert);
                else if (mode == "batch") conn.ExecuteWriteTransaction(() => Ok(conn, insert));
                else
                {
                    conn.BeginWriteTransaction();
                    Ok(conn, insert);
                    if (mode == "api") conn.Commit();
                    else Ok(conn, "COMMIT");
                }
                Assert.True(db.CheckpointPending);
                Assert.ThrowsAny<Exception>(db.Checkpoint);
                using (var recovered = BogDatabase.Open(path,
                    new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState()))
                using (var reader = new BogConnection(recovered))
                    Assert.Single(reader.Query("MATCH ()-[r:R]->() RETURN r.w"));
                blocker.Delete();
                Ok(conn, "MATCH (p:P {id:1}) CREATE (p)-[:R {w:8}]->(p)");
                Assert.False(db.CheckpointPending);
                db.Checkpoint();
            }
            using var reopened = BogDatabase.Open(path);
            using var check = new BogConnection(reopened);
            Assert.Equal(new long[] { 7, 8 }, check.Query("MATCH ()-[r:R]->() RETURN r.w ORDER BY r.w")
                .Select(row => row.GetInt64(0)));
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedWalFlushNeverPublishesRows(bool autoCommit)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var writer = new BogConnection(db))
            using (var observer = new BogConnection(db))
            {
                Ok(writer, "CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))");
                Ok(writer, "CREATE (:P {id:1})");
                Ok(writer, "CALL create_index('P','id') RETURN *");
                var wal = db.StorageManager.GetWAL();
                var flush = wal.FlushCommit;
                wal.FlushCommit = stream =>
                {
                    stream.Flush(); // The commit marker can already have reached the file.
                    Assert.Equal(1L, Assert.Single(observer.Query(
                        "MATCH (p:P) WHERE p.id = 1 RETURN p.id")).GetInt64(0));
                    throw new IOException("injected WAL flush failure");
                };
                if (autoCommit)
                    Assert.Contains("injected WAL flush failure", writer.Query("CREATE (:P {id:2})").ErrorMessage);
                else
                {
                    writer.BeginWriteTransaction();
                    Ok(writer, "MATCH (p:P) DELETE p");
                    Ok(writer, "CREATE (:P {id:2})");
                    Assert.Throws<IOException>(writer.Commit);
                }
                wal.FlushCommit = flush;
                Assert.Equal(new long[] { 1 }, Ids(observer));
                Assert.Equal(1L, Assert.Single(observer.Query(
                    "MATCH (p:P) WHERE p.id = 1 RETURN p.id")).GetInt64(0));
                using (var recovered = BogDatabase.Open(path,
                    new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState()))
                using (var reader = new BogConnection(recovered))
                    Assert.Equal(new long[] { 1 }, Ids(reader));
                if (!autoCommit) writer.Rollback();
                Ok(writer, "CREATE (:P {id:3})");
            }
            using var reopened = BogDatabase.Open(path);
            using var check = new BogConnection(reopened);
            Assert.Equal(new long[] { 1, 3 }, Ids(check));
        }
        finally { Directory.Delete(path, true); }
    }
}
