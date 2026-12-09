using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Main;

public class CheckpointStatusTests
{
    [Fact]
    public void WritableReopenReportsOutstandingRecoveredWal()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (BogDatabase.Open(path)) { }
            using (var wal = new BogDb.Core.Transaction.WAL(path, readOnly: false, inMemory: false))
            {
                wal.LogBeginTransaction();
                wal.LogAndFlushCommit(new BogDb.Core.Transaction.Transaction(BogDb.Core.Transaction.TransactionType.WRITE));
            }
            using var db = BogDatabase.Open(path);
            Assert.Equal(new CheckpointStatus(true, null, null), db.CheckpointStatus);
            db.Checkpoint();
            Assert.False(db.CheckpointStatus.IsPending);
            Assert.NotNull(db.CheckpointStatus.LastSucceededUtc);
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void HostCanObserveFailureAndSuccessfulRetry()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var db = BogDatabase.Open(path, new BogDatabaseOptions().WithCheckpointThresholdBytes(0));
            using var conn = new BogConnection(db);
            Assert.True(conn.Query("CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))").IsSuccess);
            var previous = db.CheckpointStatus;
            Assert.False(previous.IsPending);
            Assert.NotNull(previous.LastSucceededUtc);
            var blocker = Directory.CreateDirectory(Path.Combine(path, "graph-data.bin.tmp"));
            try
            {
                Assert.True(conn.Query("CREATE (:P {id:1})").IsSuccess);
                var pending = db.CheckpointStatus;
                Assert.True(pending.IsPending);
                Assert.False(string.IsNullOrEmpty(pending.LastError));
                Assert.Equal(previous.LastSucceededUtc, pending.LastSucceededUtc);
                var error = Assert.ThrowsAny<Exception>(db.Checkpoint);
                Assert.Equal(error.Message, db.CheckpointStatus.LastError);
            }
            finally { blocker.Delete(); }
            db.Checkpoint();
            var recovered = db.CheckpointStatus;
            Assert.False(recovered.IsPending);
            Assert.Null(recovered.LastError);
            Assert.True(recovered.LastSucceededUtc >= previous.LastSucceededUtc);
        }
        finally { Directory.Delete(path, true); }
    }
}
