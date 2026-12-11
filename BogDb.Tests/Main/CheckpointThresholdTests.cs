using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Main;

public class CheckpointThresholdTests
{
    [Fact]
    public void SmallWritesAccumulateAndReadsNeverFlushOrCheckpoint()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const long threshold = 32768;
            using var db = BogDatabase.Open(path, new BogDatabaseOptions().WithCheckpointThresholdBytes(threshold));
            using var c = new BogConnection(db);
            c.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY, text STRING)").ThrowIfFailed();
            db.Checkpoint();
            var initial = db.CheckpointStatus;
            Assert.Equal("32768", c.Query("RETURN current_setting('checkpoint_threshold')").Single().GetString(0));
            var wal = db.StorageManager.GetWAL();
            for (int i = 0; i < 64; ++i)
            {
                c.Query($"CREATE (:D {{id:{i},text:'sample'}})").ThrowIfFailed();
                if (!db.CheckpointStatus.IsPending)
                {
                    Assert.True(i > 1);
                    Assert.Equal(0UL, wal.GetFileSize());
                    Assert.Equal(0UL, db.GraphLog.GetFileSize());
                    break;
                }
                Assert.True(wal.GetFileSize() + db.GraphLog.GetFileSize() < threshold);
                Assert.Equal(initial.LastSucceededUtc, db.CheckpointStatus.LastSucceededUtc);
            }
            Assert.False(db.CheckpointStatus.IsPending);
            c.Query("CREATE (:D {id:100})").ThrowIfFailed();
            var status = db.CheckpointStatus;
            Assert.True(status.IsPending);
            var files = Directory.GetFiles(path, "*", SearchOption.AllDirectories);
            var timestamps = files.Select(File.GetLastWriteTimeUtc).ToArray();
            wal.FlushCommit = _ => throw new IOException("unexpected WAL flush");
            db.GraphLog.FlushForCommit = _ => throw new IOException("unexpected graph flush");
            c.Query("MATCH (d:D) RETURN count(*)").ThrowIfFailed();
            c.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
            c.Query("RETURN 1").ThrowIfFailed();
            c.Query("COMMIT").ThrowIfFailed();
            Assert.Equal(status, db.CheckpointStatus);
            Assert.Equal(files.Order(), Directory.GetFiles(path, "*", SearchOption.AllDirectories).Order());
            Assert.Equal(timestamps, files.Select(File.GetLastWriteTimeUtc));
            db.Checkpoint();
            var columns = Directory.GetFiles(Path.Combine(path, "columns"), "*.kz");
            var sizes = columns.Select(f => new FileInfo(f).Length).ToArray();
            db.Checkpoint();
            Assert.Equal(sizes, columns.Select(f => new FileInfo(f).Length));
            c.Query("RETURN set_setting('checkpoint_threshold','0')").ThrowIfFailed();
            Assert.Equal(0L, db.Options.CheckpointThresholdBytes);
        }
        finally { Directory.Delete(path, true); }
    }
}
