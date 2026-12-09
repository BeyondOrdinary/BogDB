using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Processor;

public sealed class IndexSnapshotTests
{
    [Fact]
    public void ReusedPostingSurvivesOverlappingSnapshots()
    {
        using var db = BogDatabase.CreateInMemory();
        using var writer = new BogConnection(db);
        using var first = new BogConnection(db);
        using var middle = new BogConnection(db);
        using var last = new BogConnection(db);
        void Run(BogConnection c, string q) => Assert.True(c.Query(q).IsSuccess, q);
        Run(writer, "CREATE NODE TABLE P(id INT64 PRIMARY KEY, tag STRING)");
        Run(writer, "CREATE (:P {id:1, tag:'A'})");
        writer.CreateIndex("P", "tag");
        Run(first, "BEGIN TRANSACTION READ ONLY");
        Run(writer, "MATCH (p:P) SET p.tag='B'");
        Run(middle, "BEGIN TRANSACTION READ ONLY");
        Run(writer, "MATCH (p:P) SET p.tag='A'");
        Run(last, "BEGIN TRANSACTION READ ONLY");
        Run(writer, "MATCH (p:P) DELETE p");
        first.Rollback();
        Assert.Single(middle.Query("MATCH (p:P) WHERE p.tag='B' RETURN p.id"));
        middle.Commit();
        Assert.Single(last.Query("MATCH (p:P) WHERE p.tag='A' RETURN p.id"));
        last.Commit();
        Assert.False(db.GetNodePropertyIndex("P").TryLookupAll("tag", "A", out _));
        Assert.False(db.GetNodePropertyIndex("P").TryLookupAll("tag", "B", out _));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReaderKeepsIndexedRowAcrossCommit(bool disk, bool update)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var db = disk ? BogDatabase.Open(path) : BogDatabase.CreateInMemory();
            using var writer = new BogConnection(db);
            using var reader = new BogConnection(db);
            void Ok(string q) => Assert.True(writer.Query(q).IsSuccess, q);
            Ok("CREATE NODE TABLE P(id INT64, tag STRING, PRIMARY KEY(id))");
            Ok("CREATE (:P {id:1, tag:'old'})");
            writer.CreateIndex("P", "tag");
            Assert.True(reader.Query("BEGIN TRANSACTION READ ONLY").IsSuccess);
            Ok(update ? "MATCH (p:P) SET p.tag='new'" : "MATCH (p:P) DELETE p");
            string[] Tags(BogConnection c, string where = "") =>
                c.Query($"MATCH (p:P) {where} RETURN p.tag").Select(r => r.GetString(0)).ToArray();
            Assert.Equal(new[] { "old" }, Tags(reader));
            Assert.Equal(Tags(reader), Tags(reader, "WHERE p.tag='old'"));
            Assert.Empty(Tags(reader, "WHERE p.tag='new'"));
            Assert.Empty(Tags(writer, "WHERE p.tag='old'"));
            Assert.Equal(update ? new[] { "new" } : Array.Empty<string>(), Tags(writer, "WHERE p.tag='new'"));
            Assert.True(reader.Query("COMMIT").IsSuccess);
            Assert.False(db.GetNodePropertyIndex("P").TryLookupAll("tag", "old", out _));
        }
        finally { Directory.Delete(path, true); }
    }
}
