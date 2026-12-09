using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Main;

public class SchemaVisibilityTests
{
    public static IEnumerable<object[]> Changes()
    {
        foreach (var ddl in new[] { "ALTER TABLE P RENAME TO Q", "ALTER TABLE P ADD tag STRING DEFAULT 'x'",
                     "DROP TABLE P", "CALL create_index('P','id') RETURN *" })
            foreach (bool pauseAtFlush in new[] { false, true })
                foreach (bool fail in new[] { false, true })
                    yield return [ddl, pauseAtFlush, fail];
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task ExistingReaderWaitsForDurableSchema(string ddl, bool pauseAtFlush, bool fail)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var db = BogDatabase.Open(path);
            using var writer = new BogConnection(db);
            using var reader = new BogConnection(db);
            writer.Query("CREATE NODE TABLE P(id INT64 PRIMARY KEY)").ThrowIfFailed();
            writer.Query("CREATE (:P {id:1})").ThrowIfFailed();
            reader.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
            var original = db.Catalog.GetTableEntry("P")!;

            using var paused = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            void Pause()
            {
                paused.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            }
            if (!pauseAtFlush) db.Catalog.OnSchemaChanged = Pause;
            var wal = db.StorageManager.GetWAL();
            wal.FlushCommit = stream =>
            {
                if (pauseAtFlush) Pause();
                if (fail) throw new IOException("injected flush failure");
                stream.Flush(true);
            };
            var write = Task.Run(() => writer.Query(ddl));
            string Observe()
            {
                if (ddl.Contains("RENAME")) return (reader.HasTable("Q") && original.Name == "Q").ToString();
                if (ddl.StartsWith("DROP")) return (original.IsDeleted && !reader.HasTable("P")).ToString();
                if (ddl.Contains("ADD") && original.ContainsProperty("tag")) return reader.Query("MATCH (p:P) RETURN p.tag").ThrowIfFailed().Single().GetString(0)!;
                return db.Catalog.ContainsIndexEntry("P", "id").ToString();
            }
            string? seen = null, error = null;
            using var started = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                started.Set();
                try { seen = Observe(); }
                catch (Exception e) { error = e.Message; }
            });
            try
            {
                Assert.True(paused.Wait(TimeSpan.FromSeconds(15)));
                thread.Start();
                Assert.True(started.Wait(TimeSpan.FromSeconds(15)));
                Assert.True(SpinWait.SpinUntil(() => !thread.IsAlive ||
                    (thread.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(15)));
                Assert.True(thread.IsAlive, $"Read completed early with {seen ?? error}");
            }
            finally { resume.Set(); }
            var result = await write;
            Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
            Assert.Equal(!fail, result.IsSuccess);
            if (fail)
            {
                Assert.Contains("injected flush failure", result.ErrorMessage);
                Assert.Contains("must be reopened", error);
                Assert.Null(seen);
            }
            else
            {
                Assert.Null(error);
                Assert.Equal(ddl.Contains("ADD") ? "x" : "True", seen);
            }
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public async Task RunningQueryFinishesBeforeRenameButIdleReadTransactionDoesNotDelayIt()
    {
        using var db = BogDatabase.CreateInMemory();
        using var reader = new BogConnection(db);
        using var writer = new BogConnection(db);
        writer.Query("CREATE NODE TABLE P(id INT64 PRIMARY KEY)").ThrowIfFailed();
        writer.Query("CREATE (:P {id:1})").ThrowIfFailed();
        reader.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
        using var reading = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        db.ScalarFunctionRegistry.Register("pause_read", args =>
        {
            reading.Set();
            if (!resume.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            return args[0];
        });
        var read = Task.Run(() => reader.Query("MATCH (p:P) RETURN pause_read(p.id)").ThrowIfFailed());
        Assert.True(reading.Wait(TimeSpan.FromSeconds(15)));
        var rename = Task.Run(() => writer.Query("ALTER TABLE P RENAME TO Q").ThrowIfFailed());
        try
        {
            Assert.True(SpinWait.SpinUntil(() => db.TransactionManager.SchemaWriterPending || rename.IsCompleted,
                TimeSpan.FromSeconds(15)));
            Assert.False(rename.IsCompleted);
        }
        finally { resume.Set(); }
        Assert.Equal(1L, Assert.Single(await read).GetInt64(0));
        await rename.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(reader.HasTable("Q"));
        Assert.Single(reader.Query("MATCH (q:Q) RETURN q.id").ThrowIfFailed());
    }
}
