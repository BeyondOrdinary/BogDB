using BogDb.Core.Catalog;
using BogDb.Core.Main;
using BogDb.Extensions.FTS;
using BogDb.Extensions.Vector;
using Xunit;

namespace BogDb.Tests.Main;

public class SchemaCommitFailureTests
{
    private const string CreateVector = "CALL create_vector_index('P','vec','embedding') RETURN *";
    private const string CreateFts = "CALL CREATE_FTS_INDEX('P','text_index',['body']) RETURN *";
    private const string CreateHash = "CALL create_index('P','body') RETURN *";

    public static IEnumerable<object[]> Cases()
    {
        foreach (var ddl in new[] {
            "CREATE NODE TABLE Q(id INT64 PRIMARY KEY)", "CREATE REL TABLE S(FROM P TO P)",
            "DROP TABLE U", "DROP TABLE R", "ALTER TABLE P RENAME TO Q", "ALTER TABLE R RENAME TO S",
            "ALTER TABLE P ADD flag STRING DEFAULT 'ready'", "ALTER TABLE P DROP body",
            "ALTER TABLE P RENAME body TO content", "ALTER TABLE R ADD w INT64 DEFAULT 1",
            "ALTER TABLE R DROP old", "ALTER TABLE R RENAME old TO label",
            "ALTER TABLE R ADD FROM P TO U", "ALTER TABLE R DROP FROM P TO U",
            "CREATE SEQUENCE ticket", "DROP SEQUENCE ticket", "EnsureNodeTable", "EnsureRelTable" })
            yield return [ddl, false];
        foreach (var ddl in new[] { CreateHash, "Connection.CreateIndex", "Database.CreateIndex",
                     CreateVector, "CALL drop_vector_index('P','vec') RETURN *",
                     CreateFts, "CALL DROP_FTS_INDEX('text_index') RETURN *" })
            foreach (bool snapshot in new[] { false, true })
                yield return [ddl, snapshot];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void FailedSchemaCommitFencesHandleAndReopensWithOldDefinitions(string ddl, bool snapshot)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string[] before, after;
            using (var db = BogDatabase.Open(path))
            using (var writer = new BogConnection(db))
            using (var observer = new BogConnection(db))
            {
                var fts = LoadExtensions(db);
                Ok(writer, "CREATE NODE TABLE P(id INT64 PRIMARY KEY, body STRING, embedding FLOAT[])");
                Ok(writer, "CREATE NODE TABLE U(id INT64 PRIMARY KEY)");
                Ok(writer, "CREATE REL TABLE R(FROM P TO P, old STRING)");
                Ok(writer, "CREATE (:P {id:1, body:'hello', embedding:[1.0,0.0]})");
                if (ddl.StartsWith("ALTER TABLE R DROP FROM")) Ok(writer, "ALTER TABLE R ADD FROM P TO U");
                if (ddl.StartsWith("DROP SEQUENCE")) Ok(writer, "CREATE SEQUENCE ticket");
                if (ddl.Contains("drop_vector")) Ok(writer, CreateVector);
                if (ddl.Contains("DROP_FTS")) Ok(writer, CreateFts);
                var originalCatalog = db.Catalog;
                before = Definitions(db, writer, fts);
                Ok(observer, "BEGIN TRANSACTION READ ONLY");
                if (snapshot) Directory.CreateDirectory(Path.Combine(path, "catalog.bin.tmp"));
                else db.StorageManager.GetWAL().FlushCommit = s => { s.Flush(); throw new IOException("injected WAL flush"); };

                var error = Assert.ThrowsAny<Exception>(() => Apply(db, writer, ddl));
                Assert.Contains(snapshot ? "catalog.bin.tmp" : "injected WAL flush", error.Message);
                if (snapshot) Directory.Delete(Path.Combine(path, "catalog.bin.tmp"));

                Assert.Contains("must be reopened", Assert.Throws<InvalidOperationException>(() =>
                    originalCatalog.ContainsTable(null, "P")).Message);
                using var fresh = new BogConnection(db);
                foreach (var connection in new[] { writer, observer, fresh })
                {
                    Assert.Contains("must be reopened", connection.Query("RETURN 1").ErrorMessage);
                    Assert.Contains("must be reopened", connection.Query("CREATE (:P {id:2})").ErrorMessage);
                    Assert.Contains("must be reopened", connection.Prepare("RETURN 1").ErrorMessage);
                    Assert.Contains("must be reopened", Assert.Throws<InvalidOperationException>(() => connection.HasTable("P")).Message);
                }
                Assert.Contains("must be reopened", Assert.Throws<InvalidOperationException>(db.Checkpoint).Message);
                using var recovered = BogDatabase.Open(path, new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState());
                using var read = new BogConnection(recovered);
                Assert.Equal(before, Definitions(recovered, read, LoadExtensions(recovered)));
            }
            using (var db = BogDatabase.Open(path))
            using (var retry = new BogConnection(db))
            {
                var fts = LoadExtensions(db);
                Assert.Equal(before, Definitions(db, retry, fts));
                Apply(db, retry, ddl);
                after = Definitions(db, retry, fts);
                Assert.NotEqual(before, after);
            }
            using var reopened = BogDatabase.Open(path);
            using var check = new BogConnection(reopened);
            Assert.Equal(after, Definitions(reopened, check, LoadExtensions(reopened)));
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void StartupSchemaSurvivesDeferredCheckpointAndReopen()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                LoadExtensions(db);
                Ok(conn, "CREATE NODE TABLE P(id INT64 PRIMARY KEY, body STRING, embedding FLOAT[])");
                Ok(conn, "CREATE (:P {id:1, body:'hello', embedding:[1.0,0.0]})");
                Ok(conn, "ALTER TABLE P ADD state STRING DEFAULT 'ready'");
                Ok(conn, CreateHash);
                Ok(conn, CreateVector);
                var blocker = Directory.CreateDirectory(Path.Combine(path, "graph-data.bin.tmp"));
                try
                {
                    Ok(conn, CreateFts);
                    Assert.True(db.CheckpointStatus.IsPending);
                    using var recovered = BogDatabase.Open(path,
                        new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState());
                    using var reader = new BogConnection(recovered);
                    AssertStartupQueries(recovered, reader);
                }
                finally { blocker.Delete(); }
                db.Checkpoint();
                Assert.False(db.CheckpointStatus.IsPending);
            }
            using var reopened = BogDatabase.Open(path);
            using var check = new BogConnection(reopened);
            AssertStartupQueries(reopened, check);
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DurableSequenceDefinitionSurvivesBlockedCatalogCheckpoint(bool drop)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var db = BogDatabase.Open(path, new BogDatabaseOptions().WithCheckpointThresholdBytes(0));
            using var conn = new BogConnection(db);
            if (drop) Ok(conn, "CREATE SEQUENCE s");
            var blocker = Directory.CreateDirectory(Path.Combine(path, "catalog.bin.tmp"));
            try
            {
                Ok(conn, drop ? "DROP SEQUENCE s" : "CREATE SEQUENCE s");
                Assert.True(db.CheckpointPending);
                using var recovered = BogDatabase.Open(path,
                    new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState());
                Assert.Equal(!drop, recovered.Catalog.GetSequenceEntries().Any(s => s.Name == "s"));
            }
            finally { blocker.Delete(); }
            db.Checkpoint();
        }
        finally { Directory.Delete(path, true); }
    }

    private static void AssertStartupQueries(BogDatabase db, BogConnection conn)
    {
        LoadExtensions(db);
        Assert.True(db.Catalog.ContainsIndexEntry("P", "body"));
        Assert.Equal("ready", Assert.Single(conn.Query("MATCH (p:P) WHERE p.body='hello' RETURN p.state").ThrowIfFailed()).GetString(0));
        Assert.Single(conn.Query("CALL query_vector_index('P','vec',[1.0,0.0],1) RETURN *").ThrowIfFailed());
        Assert.Single(conn.Query("CALL QUERY_FTS_INDEX('text_index','hello') RETURN *").ThrowIfFailed());
    }

    [Fact]
    public void LegacyIndexDefinitionsSurviveAFailedMigrationAndStayDroppedAfterSuccessfulRetry()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string catalog = Path.Combine(path, "catalog.bin");
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                LoadExtensions(db);
                Ok(conn, "CREATE NODE TABLE P(id INT64 PRIMARY KEY, body STRING, embedding FLOAT[])");
                Ok(conn, CreateFts);
                Ok(conn, CreateVector);
            }
            // Older checkpoints have the same core catalog and JSON files, with no definition trailer.
            using (var stream = File.Open(catalog, FileMode.Open, FileAccess.ReadWrite))
            using (var reader = new BinaryReader(stream))
            using (BogDb.Core.Catalog.Catalog.Deserialize(reader))
                stream.SetLength(stream.Position);
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                Assert.Contains("text_index", LoadExtensions(db).Indexes.Keys);
                Assert.Single(conn.Query("CALL show_vector_indexes() RETURN *").ThrowIfFailed());
                var blocker = Directory.CreateDirectory(catalog + ".tmp");
                Assert.False(conn.Query("CALL DROP_FTS_INDEX('text_index') RETURN *").IsSuccess);
                blocker.Delete();
            }
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                Assert.Contains("text_index", LoadExtensions(db).Indexes.Keys);
                Ok(conn, "CALL DROP_FTS_INDEX('text_index') RETURN *");
                Ok(conn, "CALL drop_vector_index('P','vec') RETURN *");
            }
            using var reopened = BogDatabase.Open(path);
            using var check = new BogConnection(reopened);
            Assert.Empty(LoadExtensions(reopened).Indexes);
            Assert.Empty(check.Query("CALL show_vector_indexes() RETURN *").ThrowIfFailed());
            Assert.False(reopened.Catalog.ContainsIndexEntry("P", "embedding"));
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void ConcurrentImplicitAdvanceFailsPromotionBeforeWalFlushAndCanRetry()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var ddl = new BogConnection(db))
            using (var other = new BogConnection(db))
            {
                // Stop the real sequence statement between execution and auto-commit.
                ddl.BeginWriteTransaction();
                ddl.ClientContext.ActiveTransaction.IsAutoCommit = true;
                Ok(ddl, "CREATE SEQUENCE IF NOT EXISTS s MAXVALUE 1");
                Ok(other, "RETURN nextval('s')");
                Ok(other, "RETURN nextval('s')");
                var wal = db.StorageManager.GetWAL();
                var flush = wal.FlushCommit;
                int flushes = 0;
                wal.FlushCommit = stream => { flushes++; flush(stream); };
                Assert.Contains("bounds", Assert.Throws<InvalidOperationException>(ddl.Commit).Message);
                ddl.Rollback();
                Assert.Equal(0, flushes);
                Assert.Empty(db.Catalog.GetSequenceEntries());
                Assert.Equal(2L, Assert.Single(other.Query("RETURN currval('s')")).GetInt64(0));
                Assert.Contains("does not exist", ddl.Query("DROP SEQUENCE missing").ErrorMessage);
                Assert.Equal(0, flushes);
                Ok(ddl, "CREATE SEQUENCE IF NOT EXISTS s MAXVALUE 8");
                Assert.Equal(1, flushes);
            }
            using var reopened = BogDatabase.Open(path);
            using var check = new BogConnection(reopened);
            Assert.Equal(3L, Assert.Single(check.Query("RETURN nextval('s')")).GetInt64(0));
        }
        finally { Directory.Delete(path, true); }
    }

    private static FtsExtension LoadExtensions(BogDatabase db)
    {
        var fts = new FtsExtension();
        fts.Load(db);
        new VectorExtension().Load(db);
        return fts;
    }

    private static string[] Definitions(BogDatabase db, BogConnection conn, FtsExtension fts)
    {
        var catalog = db.Catalog;
        var definitions = new List<string>();
        foreach (var table in catalog.GetNodeTableEntries().Concat(catalog.GetRelTableEntries()))
        {
            definitions.Add("table " + table.Name);
            foreach (var p in table.GetProperties())
                definitions.Add($"{table.Name}.{p.ColumnDef.Name} {p.ColumnDef.Type} {p.DefaultExpressionName}");
            if (table is RelGroupCatalogEntry rel)
                foreach (var edge in rel.GetConnections())
                    definitions.Add($"{rel.Name} {edge.SrcTableName}->{edge.DstTableName}");
        }
        definitions.AddRange(catalog.GetSequenceEntries().Select(s => "sequence " + s.Name));
        definitions.AddRange(catalog.GetIndexEntries().Select(i => $"index {i.TableName}.{i.PropertyName}"));
        definitions.AddRange(fts.Indexes.Keys.Select(k => "fts " + k));
        definitions.AddRange(conn.Query("CALL show_vector_indexes() RETURN *").ThrowIfFailed().Select(r => "vector " + r.GetString("index")));
        return definitions.Order(StringComparer.Ordinal).ToArray();
    }

    private static void Ok(BogConnection connection, string query) => connection.Query(query).ThrowIfFailed();

    private static void Apply(BogDatabase db, BogConnection conn, string ddl)
    {
        switch (ddl)
        {
            case "EnsureNodeTable": conn.EnsureNodeTable("Q"); break;
            case "EnsureRelTable": conn.EnsureRelTable("S", "P", "P"); break;
            case "Connection.CreateIndex": conn.CreateIndex("P", "body"); break;
            case "Database.CreateIndex": db.CreateIndex("P", "body"); break;
            default: Ok(conn, ddl); break;
        }
    }
}
