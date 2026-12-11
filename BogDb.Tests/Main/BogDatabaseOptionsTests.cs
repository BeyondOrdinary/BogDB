using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using BogDb.Core.Common;
using BogDb.Core.GraphDataScience;
using BogDb.Core.Main;
using BogDb.Core.Storage;
using BogDb.Core.Transaction;
using Xunit;

namespace BogDb.Tests.Main;

public sealed class BogDatabaseOptionsTests
{
    [Fact]
    public void CreateInMemory_WithOptions_AppliesBufferManagerLimits()
    {
        var options = new BogDatabaseOptions()
            .WithBufferPoolSizeBytes(8 * 4096)
            .WithMaxMappedDatabaseSizeBytes(64 * 4096);

        using var db = BogDatabase.CreateInMemory(options);

        Assert.Equal(8 * 4096, db.Options.BufferPoolSizeBytes);
        Assert.Equal(64 * 4096, db.Options.MaxMappedDatabaseSizeBytes);
        Assert.Equal(8 * 4096, db.BufferManager.MemoryLimit);
    }

    [Fact]
    public void Open_WithOptions_ClonesOptionsForLiveDatabase()
    {
        var options = new BogDatabaseOptions()
            .WithBufferPoolSizeBytes(16 * 4096)
            .WithMaxMappedDatabaseSizeBytes(128 * 4096)
            .WithReadOnly()
            .WithReadCommittedRecoveryState();

        using var db = BogDatabase.Open(":memory:", options);
        options.WithBufferPoolSizeBytes(32 * 4096);
        options.WithReadOnly(false);

        Assert.Equal(16 * 4096, db.Options.BufferPoolSizeBytes);
        Assert.Equal(16 * 4096, db.BufferManager.MemoryLimit);
        Assert.True(db.Options.ReadOnly);
        Assert.True(db.Options.ReadCommittedRecoveryState);
    }

    [Fact]
    public void Open_ThrowsDatabaseBusyException_WhenDatabaseAlreadyOpen()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"bogdb_db_open_lock_{Guid.NewGuid()}");
        Directory.CreateDirectory(dbPath);

        try
        {
            using var first = BogDatabase.Open(dbPath);

            var ex = Assert.Throws<DatabaseBusyException>(() => BogDatabase.Open(dbPath));

            Assert.Equal(dbPath, ex.DatabasePath);
            Assert.Contains("currently in use by another writer", ex.Message);
        }
        finally
        {
            if (Directory.Exists(dbPath))
            {
                try { Directory.Delete(dbPath, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void Open_ReadOnly_AllowsConcurrentOpenWithWriter()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"bogdb_db_readonly_open_{Guid.NewGuid()}");

        try
        {
            using (var seedDb = BogDatabase.Open(dbPath))
            using (var seedConn = new BogConnection(seedDb))
            {
                seedConn.EnsureNodeTable("Person", new System.Collections.Generic.Dictionary<string, BogDb.Core.Common.LogicalTypeID>
                {
                    ["id"] = BogDb.Core.Common.LogicalTypeID.STRING,
                    ["name"] = BogDb.Core.Common.LogicalTypeID.STRING
                });
                seedConn.BeginWriteTransaction();
                seedConn.UpsertNodeById("Person", "p1", new System.Collections.Generic.Dictionary<string, object>
                {
                    ["id"] = "p1",
                    ["name"] = "Ada"
                });
                seedConn.Commit();
                seedDb.Checkpoint();

                using var readOnlyDb = BogDatabase.Open(dbPath, new BogDatabaseOptions().WithReadOnly());
                using var readOnlyConn = new BogConnection(readOnlyDb);

                var result = readOnlyConn.Query("MATCH (p:Person) RETURN p.id AS id, p.name AS name");
                Assert.True(result.IsSuccess, result.ErrorMessage);
                Assert.True(result.HasNext());
                var row = result.GetNext();
                Assert.Equal("p1", row.GetString(0));
                Assert.Equal("Ada", row.GetString(1));
                Assert.True(readOnlyDb.IsReadOnly);
            }
        }
        finally
        {
            if (Directory.Exists(dbPath))
            {
                try { Directory.Delete(dbPath, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void Open_ReadOnly_CanOptionallyIncludeCommittedRecoveryState()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"bogdb_db_readonly_recovery_{Guid.NewGuid()}");
        BogDatabase? db = null;

        try
        {
            db = BogDatabase.Open(dbPath);
            using var conn = new BogConnection(db);

            conn.EnsureNodeTable("Person", new Dictionary<string, LogicalTypeID>
            {
                ["id"] = LogicalTypeID.STRING,
                ["name"] = LogicalTypeID.STRING
            });

            var committedTx = db.TransactionManager.BeginTransaction(conn.ClientContext, TransactionType.WRITE);
            var committedProps = new Dictionary<string, object>
            {
                ["id"] = "p2",
                ["name"] = "Grace"
            };
            db.NodeTables["Person"].Upsert(committedTx, "p2", committedProps);
            db.GraphLog.AppendNode("Person", "p2", committedProps);
            db.TransactionManager.Commit(conn.ClientContext, committedTx);

            SimulateCrashClose(db);
            db = null;

            using var snapshotDb = BogDatabase.Open(dbPath, new BogDatabaseOptions().WithReadOnly());
            using var snapshotConn = new BogConnection(snapshotDb);
            Assert.Null(snapshotConn.ReadNode("Person", "p2"));

            using var committedDb = BogDatabase.Open(
                dbPath,
                new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState());
            using var committedConn = new BogConnection(committedDb);
            var recoveredNode = committedConn.ReadNode("Person", "p2");
            Assert.NotNull(recoveredNode);
            Assert.Equal("Grace", recoveredNode!["name"]);
        }
        finally
        {
            db?.Dispose();
            if (Directory.Exists(dbPath))
            {
                try { Directory.Delete(dbPath, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task Open_ReadOnly_InSeparateProcess_CanQueryWhileWriterProcessHoldsDatabase()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"bogdb_db_process_readonly_{Guid.NewGuid()}");
        var signalDir = Path.Combine(Path.GetTempPath(), $"bogdb_db_process_signals_{Guid.NewGuid()}");
        Directory.CreateDirectory(signalDir);

        try
        {
            using (var db = BogDatabase.Open(dbPath))
            using (var conn = new BogConnection(db))
            {
                conn.EnsureNodeTable("Person", new Dictionary<string, LogicalTypeID>
                {
                    ["id"] = LogicalTypeID.STRING,
                    ["name"] = LogicalTypeID.STRING
                });
                conn.BeginWriteTransaction();
                conn.UpsertNodeById("Person", "p1", new Dictionary<string, object>
                {
                    ["id"] = "p1",
                    ["name"] = "Ada"
                });
                conn.Commit();
            }

            var writerReadyFile = Path.Combine(signalDir, "writer.ready");
            var writerReleaseFile = Path.Combine(signalDir, "writer.release");
            var readerResultFile = Path.Combine(signalDir, "reader-result.json");

            using var writer = StartProcessHost("writer-hold", dbPath, writerReadyFile, writerReleaseFile);
            await WaitForFileAsync(writerReadyFile);

            using var reader = StartProcessHost("readonly-query", dbPath, readerResultFile, bool.FalseString);
            await WaitForExitAsync(reader, 15000);
            Assert.Equal(0, reader.ExitCode);

            var payload = JsonSerializer.Deserialize<ProcessHostQueryResult>(
                await File.ReadAllTextAsync(readerResultFile));
            Assert.NotNull(payload);
            Assert.Equal(new[] { "id", "name" }, payload!.Columns);
            Assert.Single(payload.Rows);
            Assert.Equal("p1", payload.Rows[0]["id"]?.ToString());
            Assert.Equal("Ada", payload.Rows[0]["name"]?.ToString());

            await File.WriteAllTextAsync(writerReleaseFile, "release");
            await WaitForExitAsync(writer, 15000);
            Assert.Equal(0, writer.ExitCode);
        }
        finally
        {
            if (Directory.Exists(signalDir))
            {
                try { Directory.Delete(signalDir, recursive: true); } catch { }
            }

            if (Directory.Exists(dbPath))
            {
                try { Directory.Delete(dbPath, recursive: true); } catch { }
            }
        }
    }

    [Theory]
    [InlineData("nextval('issued')", 40)]
    [InlineData("setval('issued', 71)", 71)]
    public async Task AcknowledgedSequenceValueSurvivesProcessExitWithActiveWriter(string expression, long issued)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var connection = new BogConnection(db))
            {
                Assert.True(connection.Query("CREATE NODE TABLE Pending(id INT64, PRIMARY KEY(id))").IsSuccess);
                Assert.True(connection.Query("CREATE SEQUENCE issued START 40").IsSuccess);
            }

            using var child = StartProcessHost("advance-sequence-and-exit", path, "RETURN " + expression);
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Assert.Equal(issued.ToString(), (await child.StandardOutput.ReadToEndAsync()).Trim());

            using var reopened = BogDatabase.Open(path);
            using var reader = new BogConnection(reopened);
            Assert.Equal(0L, reader.Query("MATCH (p:Pending) RETURN count(*)").GetNext().GetValue(0));
            Assert.Equal(issued + 1, reader.Query("RETURN nextval('issued')").GetNext().GetValue(0));
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SequenceCheckpointStaysWithOpenedDirectoryAfterPathChangesAndCrash(bool retargetLink)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var first = Path.Combine(root, "first", "db");
        var second = Path.Combine(root, "second", "db");
        try
        {
            using (var db = BogDatabase.Open(first))
            using (var conn = new BogConnection(db))
            {
                Assert.True(conn.Query("CREATE NODE TABLE Pending(id INT64, PRIMARY KEY(id))").IsSuccess);
                Assert.True(conn.Query("CREATE SEQUENCE issued START 33").IsSuccess);
            }
            using (var db = BogDatabase.Open(second))
            using (var conn = new BogConnection(db))
                Assert.True(conn.Query("CREATE SEQUENCE elsewhere START 55").IsSuccess);

            var link = Path.Combine(root, "current");
            if (retargetLink)
                Directory.CreateSymbolicLink(link, Path.GetDirectoryName(first)!);
            using var child = retargetLink
                ? StartProcessHost("advance-sequence-and-exit", Path.Combine(link, "db"),
                    "RETURN nextval('issued')", link, Path.GetDirectoryName(second)!)
                : StartProcessHost("advance-sequence-and-exit", first,
                    "RETURN nextval('issued')", Path.GetDirectoryName(second)!);
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Assert.Equal("33", (await child.StandardOutput.ReadToEndAsync()).Trim());

            using var firstDb = BogDatabase.Open(first);
            using var secondDb = BogDatabase.Open(second);
            using var issuer = new BogConnection(firstDb);
            using var other = new BogConnection(secondDb);
            Assert.Equal(34L, issuer.Query("RETURN nextval('issued')").GetNext().GetValue(0));
            Assert.Equal("elsewhere", Assert.Single(secondDb.Catalog.GetSequenceEntries()).Name);
            Assert.Equal(55L, other.Query("RETURN nextval('elsewhere')").GetNext().GetValue(0));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void UnixSequenceDirectoryResolvesSymlinksBeforeParentComponents()
    {
        if (OperatingSystem.IsWindows()) return; // Win32 normalizes ".." before traversing links.
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "sub", "deep"));
            Directory.CreateSymbolicLink(Path.Combine(root, "jump"), "sub/deep");
            Directory.CreateSymbolicLink(Path.Combine(root, "current"), "jump/../db");
            using (var wrong = BogDatabase.Open(Path.Combine(root, "db")))
            using (var writer = new BogConnection(wrong))
                Assert.True(writer.Query("CREATE SEQUENCE other START 70").IsSuccess);

            using (var right = BogDatabase.Open(Path.Combine(root, "current")))
            using (var writer = new BogConnection(right))
            {
                Assert.True(writer.Query("CREATE SEQUENCE ticket START 41").IsSuccess);
                Assert.Equal(41L, writer.Query("RETURN nextval('ticket')").GetNext().GetValue(0));
            }
            using var reopened = BogDatabase.Open(Path.Combine(root, "sub", "db"));
            using var reader = new BogConnection(reopened);
            Assert.Equal(42L, reader.Query("RETURN nextval('ticket')").GetNext().GetValue(0));
            using var other = BogDatabase.Open(Path.Combine(root, "db"));
            Assert.Equal("other", Assert.Single(other.Catalog.GetSequenceEntries()).Name);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ReplacingTheLockedDirectoryCannotPublishAnAdvanceInAnotherDatabase()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var path = Path.Combine(root, "db");
        var archive = Path.Combine(root, "archive");
        var other = Path.Combine(root, "other");
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                Assert.True(conn.Query("CREATE NODE TABLE Pending(id INT64, PRIMARY KEY(id))").IsSuccess);
                Assert.True(conn.Query("CREATE SEQUENCE ticket START 41").IsSuccess);
            }
            using (var db = BogDatabase.Open(other))
            using (var conn = new BogConnection(db))
                Assert.True(conn.Query("CREATE SEQUENCE other START 70").IsSuccess);

            using var child = StartProcessHost("replace-sequence-directory-and-exit", path,
                "RETURN nextval('ticket')", archive, other);
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            bool moved = Directory.Exists(archive);
            Assert.True(moved || OperatingSystem.IsWindows());
            Assert.Equal(moved ? "advance rejected" : "rename denied", (await child.StandardOutput.ReadToEndAsync()).Trim());

            using var original = BogDatabase.Open(moved ? archive : path);
            using var issuer = new BogConnection(original);
            Assert.Equal(41L, issuer.Query("RETURN nextval('ticket')").GetNext().GetValue(0));
            using var second = BogDatabase.Open(other);
            Assert.Equal("other", Assert.Single(second.Catalog.GetSequenceEntries()).Name);
            using var reader = new BogConnection(second);
            Assert.Equal(70L, reader.Query("RETURN nextval('other')").GetNext().GetValue(0));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("CREATE NODE TABLE Extra(id INT64, PRIMARY KEY(id))")]
    [InlineData("CREATE REL TABLE Extra(FROM P TO P)")]
    [InlineData("DROP TABLE P")]
    [InlineData("ALTER TABLE P RENAME TO Extra")]
    [InlineData("ALTER TABLE P ADD extra INT64")]
    [InlineData("ALTER TABLE P DROP value")]
    [InlineData("ALTER TABLE P RENAME value TO extra")]
    [InlineData("ALTER TABLE R ADD FROM P TO P")]
    [InlineData("ALTER TABLE R DROP FROM P TO P")]
    [InlineData("CREATE SEQUENCE extra")]
    [InlineData("DROP SEQUENCE original")]
    [InlineData("CALL create_index('P','value')")]
    [InlineData("CALL create_fts_index('P','extra',['value'])")]
    [InlineData("CALL drop_fts_index('original')")]
    [InlineData("CALL create_vector_index('P','extra','value')")]
    [InlineData("CALL drop_vector_index('P','original')")]
    public async Task RejectedDdlSurvivesExitImmediatelyAfterRollback(string ddl)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
                foreach (var query in new[] { "CREATE NODE TABLE P(id INT64, value STRING, PRIMARY KEY(id))",
                    "CREATE REL TABLE R(FROM P TO P)", "CREATE SEQUENCE original", "CREATE (:P {id:1,value:'seed'})" })
                    Assert.True(conn.Query(query).IsSuccess, query);

            var catalogBefore = File.ReadAllBytes(Path.Combine(path, "catalog.bin"));
            using var child = StartProcessHost("reject-ddl-and-exit", path, ddl);
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            using var reopened = BogDatabase.Open(path);
            Assert.Equal(catalogBefore, File.ReadAllBytes(Path.Combine(path, "catalog.bin")));
            Assert.Equal("original", Assert.Single(reopened.Catalog.GetSequenceEntries()).Name);
            using var reader = new BogConnection(reopened);
            Assert.Equal("seed", Assert.Single(reader.Query("MATCH (p:P) RETURN p.value")).GetValue(0));
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public async Task RebuildsIndexesFromUncheckpointedCommitsAfterProcessExit()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                new BogDb.Extensions.Vector.VectorExtension().Load(db);
                new BogDb.Extensions.FTS.FtsExtension().Load(db);
                foreach (var query in new[] { "CREATE NODE TABLE D(id INT64 PRIMARY KEY, body STRING, emb FLOAT[])",
                    "CREATE (:D {id:1, body:'old', emb:[9.0,9.0]})", "CALL create_index('D','body') RETURN *",
                    "CALL create_vector_index('D','v','emb','l2') RETURN *", "CALL CREATE_FTS_INDEX('D','f',['body']) RETURN *" })
                    conn.Query(query).ThrowIfFailed();
            }
            using var child = StartProcessHost("write-and-exit", path,
                "CREATE (:D {id:2, body:'fresh', emb:[1.0,2.0]})",
                "MATCH (d:D {id:1}) DELETE d", "MATCH (d:D {id:2}) SET d.body='final'");
            await WaitForExitAsync(child, 30000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            using var recovered = BogDatabase.Open(path);
            Assert.True(recovered.CheckpointStatus.IsPending);
            new BogDb.Extensions.Vector.VectorExtension().Load(recovered);
            new BogDb.Extensions.FTS.FtsExtension().Load(recovered);
            using var reader = new BogConnection(recovered);
            Assert.Equal(1L, reader.Query("MATCH (d:D) RETURN count(*)").Single().GetInt64(0));
            Assert.Equal(2L, reader.Query("MATCH (d:D) WHERE d.body='final' RETURN d.id").Single().GetInt64(0));
            Assert.Equal(2L, reader.Query("CALL QUERY_FTS_INDEX('f','final') RETURN *").Single().GetInt64(0));
            var nearest = reader.Query("CALL query_vector_index('D','v',[1.0,2.0],1) RETURN *").Single();
            Assert.Equal(2L, nearest.GetInt64(1));
            Assert.Equal(0d, nearest.GetDouble(2));
            reader.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
            using var writer = new BogConnection(recovered);
            writer.Query("MATCH (d:D {id:2}) SET d.body='changed'").ThrowIfFailed();
            Assert.Equal(2L, reader.Query("CALL QUERY_FTS_INDEX('f','final') RETURN *").Single().GetInt64(0));
            reader.Commit();
            Assert.Empty(reader.Query("CALL QUERY_FTS_INDEX('f','final') RETURN *"));
            Assert.Equal(2L, reader.Query("CALL QUERY_FTS_INDEX('f','changed') RETURN *").Single().GetInt64(0));
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData("clean")]
    [InlineData("write-and-exit")]
    [InlineData("exit-during-checkpoint")]
    public async Task OpenRestoresEquivalentRowsIndexesAndSequence(string mode)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        string[] writes = {
            "CREATE (:D {id:3, body:'fresh', emb:[0.0,0.0]})",
            "MATCH (d:D {id:2}) SET d.body='updated'",
            "MATCH (d:D {id:1}) DELETE d",
            "MATCH (a:D {id:2}), (b:D {id:3}) CREATE (a)-[:L {w:1}]->(b)",
            "MATCH (a:D {id:2}), (b:D {id:3}) CREATE (a)-[:L {w:2}]->(b)",
            "RETURN nextval('ticket')"
        };
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                new BogDb.Extensions.Vector.VectorExtension().Load(db);
                new BogDb.Extensions.FTS.FtsExtension().Load(db);
                foreach (var q in new[] {
                    "CREATE NODE TABLE D(id INT64 PRIMARY KEY, body STRING, emb FLOAT[])",
                    "CREATE REL TABLE L(FROM D TO D, w INT64)", "CREATE SEQUENCE ticket START 40",
                    "CREATE (:D {id:1, body:'removed', emb:[1.0,1.0]})",
                    "CREATE (:D {id:2, body:'old', emb:[2.0,2.0]})",
                    "CALL create_index('D','body') RETURN *",
                    "CALL create_vector_index('D','v','emb','l2') RETURN *",
                    "CALL CREATE_FTS_INDEX('D','f',['body']) RETURN *" })
                    conn.Query(q).ThrowIfFailed();
                if (mode == "clean")
                    foreach (var q in writes) conn.Query(q).ThrowIfFailed();
            }
            if (mode != "clean")
            {
                using var child = StartProcessHost(new[] { mode, path }.Concat(writes).ToArray());
                await WaitForExitAsync(child, 30000);
                Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            }
            using var recovered = BogDatabase.Open(path);
            Assert.Equal(mode != "clean", recovered.CheckpointStatus.IsPending);
            new BogDb.Extensions.Vector.VectorExtension().Load(recovered);
            new BogDb.Extensions.FTS.FtsExtension().Load(recovered);
            using var reader = new BogConnection(recovered);
            Assert.Equal(new long[] { 2, 3 }, reader.Query("MATCH (d:D) RETURN d.id ORDER BY d.id").ThrowIfFailed().Select(r => r.GetInt64(0)));
            Assert.Equal(new long[] { 1, 2 }, reader.Query("MATCH (:D {id:2})-[r:L]->(:D {id:3}) RETURN r.w ORDER BY r.w").ThrowIfFailed().Select(r => r.GetInt64(0)));
            Assert.Equal(2, reader.Query("MATCH (d:D) WHERE d.body='updated' RETURN d.id").ThrowIfFailed().Single().GetInt64(0));
            Assert.Empty(reader.Query("CALL QUERY_FTS_INDEX('f','removed') RETURN *").ThrowIfFailed());
            Assert.Equal(2, reader.Query("CALL QUERY_FTS_INDEX('f','updated') RETURN *").ThrowIfFailed().Single().GetInt64(0));
            Assert.Equal(3, reader.Query("CALL query_vector_index('D','v',[0.0,0.0],1) RETURN *").ThrowIfFailed().Single().GetInt64(1));
            Assert.Equal(41, reader.Query("RETURN nextval('ticket')").ThrowIfFailed().Single().GetInt64(0));
            recovered.Checkpoint();
            Assert.False(recovered.CheckpointStatus.IsPending);
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VectorReadersUseRecoveredEmbeddingsAsTheirBaseline(bool crash)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        const string update = "MATCH (d:D {id:1}) SET d.emb=[3.0,4.0]";
        const string query = "CALL query_vector_index('D','v',[0.0,0.0],1) RETURN *";
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var writer = new BogConnection(db))
            {
                new BogDb.Extensions.Vector.VectorExtension().Load(db);
                writer.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY, emb FLOAT[])").ThrowIfFailed();
                writer.Query("CREATE (:D {id:1,emb:[0.0,0.0]})").ThrowIfFailed();
                writer.Query("CALL create_vector_index('D','v','emb','l2') RETURN *").ThrowIfFailed();
                if (!crash) writer.Query(update).ThrowIfFailed();
            }
            if (crash)
            {
                using var child = StartProcessHost("write-and-exit", path, update);
                await WaitForExitAsync(child, 30000);
                Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            }
            using var reopened = BogDatabase.Open(path);
            new BogDb.Extensions.Vector.VectorExtension().Load(reopened);
            using var older = new BogConnection(reopened);
            using var current = new BogConnection(reopened);
            older.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
            current.Query("MATCH (d:D {id:1}) SET d.emb=[6.0,8.0]").ThrowIfFailed();
            Assert.Equal(5, older.Query(query).ThrowIfFailed().Single().GetDouble(2));
            Assert.Equal(10, current.Query(query).ThrowIfFailed().Single().GetDouble(2));
            older.Commit();
        }
        finally { Directory.Delete(path, true); }
    }

    public static IEnumerable<object[]> AlterRecoveryCases()
    {
        foreach (var blocker in new[] { "catalog.bin.tmp", "graph-data.bin.tmp", "after-graph" })
            foreach (var kind in new[] { "rename", "add", "drop", "property", "endpoints+", "endpoints-", "nested" })
                yield return new object[] { blocker, kind };
    }

    [Theory]
    [MemberData(nameof(AlterRecoveryCases))]
    public async Task CommittedAlterRecoversAfterProcessExit(string blocker, string kind)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        const string edge = "MATCH (a:T {id:1}), (b:V {id:9}) CREATE (a)-[:R]->(b)";
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                var setup = new List<string> { "CREATE NODE TABLE T(id INT64 PRIMARY KEY, old STRING)",
                    "CREATE NODE TABLE V(id INT64 PRIMARY KEY)", "CREATE REL TABLE R(FROM T TO T)",
                    "CREATE (:T {id:1, old:'first'})", "CREATE (:V {id:9})" };
                if (kind == "endpoints-") setup.AddRange(new[] { "ALTER TABLE R ADD FROM T TO V", edge });
                foreach (var q in setup) Assert.True(conn.Query(q).IsSuccess, q);
            }
            var (alter, write) = kind switch
            {
                "rename" => ("ALTER TABLE T RENAME TO Q", "CREATE (:Q {id:2})"),
                "add" => ("ALTER TABLE T ADD p STRING DEFAULT 'x'", "CREATE (:T {id:2, p:'second'})"),
                "drop" => ("ALTER TABLE T DROP old", "CREATE (:T {id:2})"),
                "property" => ("ALTER TABLE T RENAME old TO p", "CREATE (:T {id:2, p:'second'})"),
                "endpoints+" => ("ALTER TABLE R ADD FROM T TO V", edge),
                "endpoints-" => ("ALTER TABLE R DROP FROM T TO V", "MATCH (a:T) CREATE (a)-[:R]->(a)"),
                _ => ("ALTER TABLE T ADD weights FLOAT[][]", "CREATE (:T {id:2, weights:[[1.0]]})")
            };
            using var child = StartProcessHost("alter-and-exit", path, blocker, alter, write);
            await WaitForExitAsync(child, 30000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            if (blocker != "after-graph") Directory.Delete(Path.Combine(path, blocker));
            foreach (var readOnly in new[] { true, false })
            {
                using var db = BogDatabase.Open(path, new BogDatabaseOptions()
                    .WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                using var conn = new BogConnection(db);
                var name = kind == "rename" ? "Q" : "T";
                var entry = db.Catalog.GetTableEntry(name)!;
                Assert.NotNull(entry);
                if (kind.StartsWith("endpoints"))
                {
                    var rel = (BogDb.Core.Catalog.RelGroupCatalogEntry)db.Catalog.GetTableEntry("R")!;
                    Assert.Equal(kind == "endpoints+", rel.ContainsConnection("T", "V"));
                    var target = Assert.Single(conn.Query("MATCH ()-[:R]->(v) RETURN v.id"));
                    Assert.Equal(kind == "endpoints+" ? 9L : 1L, target.GetInt64(0));
                    continue;
                }
                Assert.Equal(new long[] { 1, 2 }, conn.Query($"MATCH (n:{name}) RETURN n.id ORDER BY n.id")
                    .Select(row => row.GetInt64(0)));
                if (kind == "rename") Assert.Null(db.Catalog.GetTableEntry("T"));
                if (kind is "drop" or "property") Assert.False(entry.ContainsProperty("old"));
                if (kind is "add" or "property")
                {
                    Assert.Equal(new[] { kind == "add" ? "x" : "first", "second" },
                        conn.Query("MATCH (n:T) RETURN n.p ORDER BY n.id").Select(row => row.GetString(0)));
                    if (kind == "add" && !readOnly)
                    {
                        conn.ExecuteWriteTransaction(() => conn.UpsertNode("T", 3L, new() { ["id"] = 3L }));
                        Assert.Equal("x", Assert.Single(conn.Query("MATCH (n:T {id:3}) RETURN n.p")).GetString(0));
                    }
                }
                if (kind == "nested")
                {
                    Assert.Equal("FLOAT[][]", entry.GetProperty("weights").DeclaredType);
                    Assert.NotNull(Assert.Single(conn.Query("MATCH (n:T {id:2}) RETURN n.weights")).GetValue(0));
                }
            }
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void RejectedDdlDoesNotPoisonExplicitTransaction()
    {
        using var db = BogDatabase.CreateInMemory();
        using var conn = new BogConnection(db);
        Assert.True(conn.Query("CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))").IsSuccess);
        using var prepared = conn.Prepare("ALTER TABLE P RENAME TO Q");
        conn.BeginWriteTransaction();
        Assert.Contains("outside the transaction", conn.Execute(prepared).ErrorMessage);
        Assert.Contains("outside the transaction", conn.Prepare("ALTER TABLE Missing DROP nope").ErrorMessage);
        Assert.Contains("outside the transaction", conn.Query("CALL { CALL create_index('P','id') RETURN 1 AS x } RETURN x").ErrorMessage);
        Assert.Throws<InvalidOperationException>(() => conn.EnsureNodeTable("Q"));
        Assert.Throws<InvalidOperationException>(() => conn.EnsureRelTable("R", "P", "P"));
        Assert.Throws<InvalidOperationException>(() => conn.CreateIndex("P", "id"));
        Assert.Throws<InvalidOperationException>(() => db.CreateIndex("P", "id"));
        Assert.True(conn.Query("CREATE (:P {id:7})").IsSuccess);
        conn.Commit();
        Assert.Equal(7L, Assert.Single(conn.Query("MATCH (p:P) RETURN p.id")).GetValue(0));
    }

    [Fact]
    public async Task CatalogMutationUsesTheStatementOwnerAcrossThreads()
    {
        using var db = BogDatabase.CreateInMemory();
        using var conn = new BogConnection(db);
        conn.EnsureNodeTable("P", new() { ["id"] = LogicalTypeID.INT64 });
        Assert.True(conn.Query("CREATE (:P {id:1})").IsSuccess);
        using var reader = new BogConnection(db);
        Assert.True(reader.Query("BEGIN TRANSACTION READ ONLY").IsSuccess);
        Assert.True(conn.Query("MATCH (p:P) DELETE p").IsSuccess);
        Assert.Contains("outside the transaction", Assert.Throws<InvalidOperationException>(() => reader.CreateIndex("P", "id")).Message);
        db.CreateIndex("P", "id");
        Assert.True(db.Catalog.ContainsIndexEntry("P", "id"));
        Assert.Equal(1L, Assert.Single(reader.Query("MATCH (p:P) WHERE p.id=1 RETURN p.id")).GetInt64(0));
        conn.BeginWriteTransaction();
        Assert.Contains("another connection", Assert.Throws<InvalidOperationException>(() => db.CreateIndex("P", "id")).Message);
        conn.ClientContext.ActiveTransaction.IsAutoCommit = true;
        using (db.TransactionManager.EnterStatement(conn.ClientContext.ActiveTransaction))
            await Task.Run(() => db.CreateIndex("P", "id"));
        conn.Commit();
        reader.Rollback();
    }

    [Fact]
    public void CatalogAndProcedureApisRespectAnotherExplicitWriter()
    {
        using var db = BogDatabase.CreateInMemory();
        using var conn = new BogConnection(db);
        conn.EnsureNodeTable("P", new() { ["id"] = LogicalTypeID.INT64 });
        new BogDb.Extensions.FTS.FtsExtension().Load(db);
        new BogDb.Extensions.Vector.VectorExtension().Load(db);
        var entry = db.Catalog.GetTableEntry("P")!;
        var property = entry.GetProperty("id");
        conn.BeginWriteTransaction();
        Assert.Throws<InvalidOperationException>(() => db.Catalog.CreateIndexEntry("P", "id"));
        Assert.Throws<InvalidOperationException>(() => entry.DropProperty("id"));
        Assert.Throws<InvalidOperationException>(() => property.ColumnDef.Name = "other");
        foreach (var proc in new[] { "create_fts_index", "drop_fts_index", "create_vector_index", "drop_vector_index" })
        {
            var registered = db.FunctionRegistry.TryGet(proc, out var function) ||
                db.StandaloneTableFunctionRegistry.TryGet(proc, out function);
            Assert.True(registered, proc);
            Assert.Contains("another connection", Assert.Throws<InvalidOperationException>(
                () => function!.Invoke([]).ToList()).Message);
        }
        Assert.True(conn.Query("ROLLBACK").IsSuccess);
        Assert.True(entry.ContainsProperty("id"));
        Assert.False(db.Catalog.ContainsIndexEntry("P", "id"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AmbiguousLegacyRenameRefusesRecoveryWithoutChangingArchive(bool restoreOlderCatalog)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // Produced by 2eff37d: checkpoint P(1), rename P to Q in a transaction,
            // roll back, insert Q(3), interrupt the checkpoint before graph-data publication.
            System.IO.Compression.ZipFile.ExtractToDirectory(Path.Combine(FindRepoRoot(), "BogDb.Tests",
                "Fixtures", "Recovery", "legacy-cut-rename.zip"), path);
            if (restoreOlderCatalog)
            {
                // A crash before catalog publication instead leaves the checkpoint's P.
                var catalogPath = Path.Combine(path, "catalog.bin");
                BogDb.Core.Catalog.Catalog catalog;
                using (var input = new BinaryReader(File.OpenRead(catalogPath)))
                    catalog = BogDb.Core.Catalog.Catalog.Deserialize(input);
                catalog.RenameTableEntry(BogDb.Core.Transaction.Transaction.DUMMY_TRANSACTION, "Q", "P");
                using var writer = new BinaryWriter(File.Create(catalogPath));
                catalog.Serialize(writer);
            }
            var before = Directory.GetFiles(path).ToDictionary(p => p, File.ReadAllBytes);
            foreach (bool readOnly in new[] { true, false })
            {
                var error = Assert.Throws<InvalidDataException>(() => BogDatabase.Open(path,
                    new BogDatabaseOptions().WithReadOnly(readOnly).WithReadCommittedRecoveryState()));
                Assert.Contains("read-only", error.Message);
                Assert.Equal(before.Keys.Order(), Directory.GetFiles(path).Order());
                foreach (var (file, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(file));
            }
            using var snapshot = BogDatabase.Open(path, new BogDatabaseOptions().WithReadOnly());
            Assert.Contains(snapshot.EnumerateNodeRows("P"), row => Equals(row.Key, 1L));
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void RecordedTableCreationsRecoverWithoutAnExistingCatalogSnapshot()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (BogDatabase.Open(path)) { }
            using (var wal = new WAL(path, readOnly: false, inMemory: false))
            {
                var node = new BogDb.Core.Catalog.NodeTableCatalogEntry("P", 0);
                var rel = new BogDb.Core.Catalog.RelGroupCatalogEntry("RR", "P", "P");
                node.SetOID(0);
                rel.SetOID(1);
                wal.LogBeginTransaction();
                wal.LogCreateTableRecord(0, node);
                wal.LogCreateTableRecord(1, rel);
                wal.LogAndFlushCommit(new BogDb.Core.Transaction.Transaction(TransactionType.WRITE, 1, 1));
            }
            foreach (var readOnly in new[] { true, false })
            {
                using var db = BogDatabase.Open(path, new BogDatabaseOptions()
                    .WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                Assert.Equal("P", Assert.Single(db.Catalog.GetNodeTableEntries()).Name);
                Assert.Equal("RR", Assert.Single(db.Catalog.GetRelTableEntries()).Name);
            }
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void UnambiguousLegacyRecordsRecoverOnBothOpenModes()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // The same older writer, checkpoint interruption and row rollback, without a rename.
            System.IO.Compression.ZipFile.ExtractToDirectory(Path.Combine(FindRepoRoot(), "BogDb.Tests",
                "Fixtures", "Recovery", "legacy-consistent.zip"), path);
            foreach (bool readOnly in new[] { true, false, true })
            {
                using var db = BogDatabase.Open(path, new BogDatabaseOptions()
                    .WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                using var conn = new BogConnection(db);
                Assert.Equal(new long[] { 1, 3 }, conn.Query("MATCH (p:P) RETURN p.id ORDER BY p.id")
                    .Select(row => row.GetInt64(0)));
            }
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void BulkNodeDeleteRemovesSelfLoopsAndKeepsUnrelatedEdges()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        foreach (var q in new[] { "CREATE NODE TABLE D(id INT64 PRIMARY KEY)", "CREATE REL TABLE L(FROM D TO D)",
            "UNWIND [0,1,2,3] AS i CREATE (:D {id:i})", "MATCH (d:D) WHERE d.id < 3 CREATE (d)-[:L]->(d)",
            "MATCH (d:D {id:3}) DELETE d", "MATCH (d:D) WHERE d.id < 2 DETACH DELETE d",
            "UNWIND [0,1,3] AS i CREATE (:D {id:i})" }) c.Query(q).ThrowIfFailed();
        Assert.Contains("DETACH DELETE", c.Query("MATCH (d:D {id:2}) DELETE d").ErrorMessage);
        Assert.False(c.Query("DROP TABLE D").IsSuccess);
        Assert.Equal(2, c.Query("MATCH (d:D)-[:L]->() RETURN d.id").ThrowIfFailed().Single().GetInt64(0));
        Assert.Single(db.RelTables["L"].EnumerateRows());
    }

    [Theory]
    [InlineData("same")]
    [InlineData("later")]
    [InlineData("checkpoint")]
    [InlineData("crash")]
    [InlineData("rollback")]
    public async Task RecreatedEndpointDoesNotInheritDeletedEdges(string mode)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        const string delete = "MATCH (d:D {id:1}) DETACH DELETE d";
        const string create = "CREATE (:D {id:1})";
        static void Check(BogDatabase db, BogConnection c, bool connected)
        {
            int edges = connected ? 2 : 0;
            Assert.Equal(edges, db.RelTables["L"].EnumerateRows(c.GetReadSnapshot()).Count());
            Assert.Equal(edges, c.Query("MATCH ()-[r:L]->() RETURN count(r)").ThrowIfFailed().Single().GetInt64(0));
            Assert.Equal(connected ? 1 : 0, c.RunGds("k_hop", new GdsCallOptions
                { SourceNode = c.GetGdsNodeId("D", 0L)!.Value, MaxHops = 1 }).Count());
            Assert.Equal(connected ? 1 : 2, c.RunGds("wcc").Select(r => r["component_id"]).Distinct().Count());
        }
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var writer = new BogConnection(db))
            using (var older = new BogConnection(db))
            {
                foreach (var sql in new[] { "CREATE NODE TABLE D(id INT64 PRIMARY KEY)", "CREATE REL TABLE L(FROM D TO D)",
                    "CREATE (:D {id:0}), (:D {id:1})",
                    "MATCH (a:D {id:0}), (b:D {id:1}) CREATE (a)-[:L]->(b), (a)-[:L]->(b)" })
                    writer.Query(sql).ThrowIfFailed();
                if (mode != "crash")
                {
                    older.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
                    if (mode is "same" or "rollback") writer.BeginWriteTransaction();
                    writer.Query(delete).ThrowIfFailed();
                    if (mode == "checkpoint") db.Checkpoint();
                    writer.Query(create).ThrowIfFailed();
                    Check(db, writer, false);
                    if (mode == "same") writer.Commit();
                    if (mode == "rollback") writer.Rollback();
                    Check(db, older, true);
                    older.Commit();
                }
            }
            if (mode == "crash")
            {
                using var child = StartProcessHost("write-and-exit", path, delete, create);
                await WaitForExitAsync(child, 30000);
                Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            }
            using var reopened = BogDatabase.Open(path);
            using var conn = new BogConnection(reopened);
            Check(reopened, conn, mode == "rollback");
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EqualGroupKeysRetainEndpointTables(bool severalTargets, bool crash)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        string pattern = severalTargets ? "(t)-[:G]->(u)" : "(u)-[:G]->(t)";
        string create = $"MATCH (u:U), (t:T) CREATE {pattern}";
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var c = new BogConnection(db))
            {
                foreach (var q in new[] { "CREATE NODE TABLE U(id STRING PRIMARY KEY)", "CREATE NODE TABLE W(id STRING PRIMARY KEY)",
                    "CREATE NODE TABLE T(id STRING PRIMARY KEY)", severalTargets ? "CREATE REL TABLE G(FROM T TO U, FROM T TO W)"
                        : "CREATE REL TABLE G(FROM U TO T, FROM W TO T)", "CREATE (:U {id:'k'}),(:W {id:'k'}),(:T {id:'t'})" })
                    c.Query(q).ThrowIfFailed();
                if (!crash) c.Query(create).ThrowIfFailed();
            }
            if (crash)
            {
                using var child = StartProcessHost("write-and-exit", path, create);
                await WaitForExitAsync(child, 30000);
                Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            }
            using var reopened = BogDatabase.Open(path);
            using var reader = new BogConnection(reopened);
            long Count(string pattern) => reader.Query($"MATCH {pattern} RETURN count(*)").ThrowIfFailed().Single().GetInt64(0);
            Assert.Equal(1, Count("()-[:G]->()"));
            Assert.Equal(1, Count(severalTargets ? "(:T)-[:G]->(:U)" : "(:U)-[:G]->(:T)"));
            Assert.Equal(0, Count(severalTargets ? "(:T)-[:G]->(:W)" : "(:W)-[:G]->(:T)"));
            var from = severalTargets ? reader.GetGdsNodeId("T", "t") : reader.GetGdsNodeId("U", "k");
            var to = severalTargets ? reader.GetGdsNodeId("U", "k") : reader.GetGdsNodeId("T", "t");
            Assert.True(from.HasValue && to.HasValue);
            var row = Assert.Single(reader.RunGds("k_hop", new GdsCallOptions { SourceNode = from, MaxHops = 1 }));
            Assert.Equal(to.ToString(), row["node"]);
            reader.Query("MATCH (w:W) DETACH DELETE w").ThrowIfFailed();
            Assert.Equal(1, Count("()-[:G]->()"));
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SerialKeysResumeAfterCheckpointAndReplay(bool crash)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        string csv = Path.Combine(path, "people.csv");
        string explicitCsv = Path.Combine(path, "explicit.csv");
        File.WriteAllText(csv, "name\nd\ne\n");
        File.WriteAllText(explicitCsv, "id,name\n77,explicit\n");
        string[] writes = {
            "BEGIN TRANSACTION", "UNWIND [1,2] AS i CREATE (:S {name:'rollback'})", "ROLLBACK",
            "UNWIND ['a','b'] AS n CREATE (:S {name:n})", "MERGE (:S {name:'b'})", "MERGE (:S {name:'c'})",
            $"COPY S FROM '{csv}'", $"COPY S(id,name) FROM '{explicitCsv}'", "MATCH (s:S {name:'e'}) DELETE s" };
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var c = new BogConnection(db))
            {
                c.Query(crash ? "CREATE NODE TABLE S(name STRING,id SERIAL,PRIMARY KEY(id))"
                    : "CREATE NODE TABLE S(name STRING,id SERIAL PRIMARY KEY)").ThrowIfFailed();
                c.Query("CREATE (:S {id:50,name:'fifty'})").ThrowIfFailed();
                Assert.False(c.Query("CREATE (:S {id:null,name:'invalid'})").IsSuccess);
                Assert.False(c.Query("MERGE (:S {id:null,name:'invalid'})").IsSuccess);
                Assert.False(c.Query("CREATE (:S {id:'500',name:'invalid'})").IsSuccess);
                if (!crash) foreach (var q in writes) c.Query(q).ThrowIfFailed();
            }
            if (crash)
            {
                using var child = StartProcessHost(new[] { "write-and-exit", path }.Concat(writes).ToArray());
                await WaitForExitAsync(child, 30000);
                Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            }
            using var reopened = BogDatabase.Open(path);
            using var reader = new BogConnection(reopened);
            reader.Query("CREATE (:S {name:'last'})").ThrowIfFailed();
            Assert.Equal(new long[] { 0, 1, 2, 3, 5, 50, 77 }, reader.Query(
                "MATCH (s:S) RETURN s.id ORDER BY s.id").ThrowIfFailed().Select(r => r.GetInt64(0)));
            Assert.Equal(5, reader.Query("MATCH (s:S {name:'last'}) RETURN s.id").ThrowIfFailed().Single().GetInt64(0));
        }
        finally { Directory.Delete(path, true); }
    }

    private static Process StartProcessHost(params string[] args)
    {
        var helperDllPath = GetProcessHostDllPath();
        var psi = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "exec", helperDllPath },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        var process = Process.Start(psi);
        Assert.NotNull(process);
        return process!;
    }

    private static string GetProcessHostDllPath()
    {
        var repoRoot = FindRepoRoot();
        var targetDirectory = new DirectoryInfo(AppContext.BaseDirectory);
        var targetFramework = targetDirectory.Name;
        var configuration = targetDirectory.Parent?.Name ?? "Debug";
        var helperDllPath = Path.Combine(
            repoRoot,
            "BogDb.Tests.ProcessHost",
            "bin",
            configuration,
            targetFramework,
            "BogDb.Tests.ProcessHost.dll");

        Assert.True(File.Exists(helperDllPath), $"Process host not found at {helperDllPath}");
        return helperDllPath;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "BogDb.slnx")))
                return dir.FullName;

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not find repo root (BogDb.slnx not found).");
    }

    private static async Task WaitForFileAsync(string path, int timeoutMs = 15000)
    {
        var sw = Stopwatch.StartNew();
        while (!File.Exists(path))
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"Timed out waiting for file '{path}'.");

            await Task.Delay(100);
        }
    }

    private static async Task WaitForExitAsync(Process process, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await process.WaitForExitAsync(cts.Token);
            return;
        }
        catch (OperationCanceledException)
        {
        }

        try { process.Kill(entireProcessTree: true); } catch { }
        throw new TimeoutException($"Process '{process.ProcessName}' did not exit within {timeoutMs} ms.\nSTDOUT:\n{await process.StandardOutput.ReadToEndAsync()}\nSTDERR:\n{await process.StandardError.ReadToEndAsync()}");
    }

    private static void SimulateCrashClose(BogDatabase db)
    {
        var databaseType = typeof(BogDatabase);

        var graphLogProp = databaseType.GetProperty("GraphLog", BindingFlags.Instance | BindingFlags.NonPublic);
        (graphLogProp?.GetValue(db) as IDisposable)?.Dispose();

        var storageManagerProp = databaseType.GetProperty("StorageManager", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        (storageManagerProp?.GetValue(db) as IDisposable)?.Dispose();

        db.BufferManager.Dispose();
    }

    private sealed class ProcessHostQueryResult
    {
        public string[] Columns { get; set; } = Array.Empty<string>();
        public Dictionary<string, object?>[] Rows { get; set; } = Array.Empty<Dictionary<string, object?>>();
    }
}
