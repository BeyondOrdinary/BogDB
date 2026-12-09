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
            using var db = BogDatabase.Open(path);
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
    public void MissingCatalogRedoCannotBeReportedAsDurable()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var db = BogDatabase.Open(path);
            using var conn = new BogConnection(db);
            Ok(conn, "CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))");
            var blocker = Directory.CreateDirectory(Path.Combine(path, "catalog.bin.tmp"));
            try
            {
                Assert.False(conn.Query("ALTER TABLE P RENAME TO Q").IsSuccess);
                Assert.True(db.CheckpointPending);
                Assert.False(conn.Query("CREATE (:Q {id:1})").IsSuccess);
            }
            finally { blocker.Delete(); }
            Ok(conn, "CREATE (:Q {id:2})");
            using var recovered = BogDatabase.Open(path, new BogDatabaseOptions().WithReadOnly());
            using var check = new BogConnection(recovered);
            Assert.Equal(2L, Assert.Single(check.Query("MATCH (q:Q) RETURN q.id")).GetInt64(0));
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
            using (var db = BogDatabase.Open(path))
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
