using BogDb.Core.Extension;
using BogDb.Core.Main;
using BogDb.Core.Storage;
using BogDb.Extensions.FTS;
using Xunit;

namespace BogDb.Tests.Extension;

public class FtsSnapshotTests
{
    [Theory]
    [InlineData("CREATE (:D {id:3, text:'red fox red red'})")]
    [InlineData("MATCH (d:D {id:2}) SET d.text='silver fox silver'")]
    [InlineData("MATCH (d:D {id:1}) DELETE d")]
    public void ReadersKeepDocumentsPositionsAndCorpusStatisticsAcrossCommit(string mutation)
    {
        using var db = BogDatabase.CreateInMemory();
        var extension = new FtsExtension();
        extension.Load(db);
        using var writer = new BogConnection(db);
        using var reader = new BogConnection(db);
        writer.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY, text STRING)").ThrowIfFailed();
        writer.Query("CREATE (:D {id:1,text:'silver red fox'}), (:D {id:2,text:'red fox red'})").ThrowIfFailed();
        writer.Query("CALL CREATE_FTS_INDEX('D','f',['text']) RETURN *").ThrowIfFailed();
        reader.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();

        const string terms = "red silver \"red fox\"";
        var reference = new FtsIndex("reference", "D", ["text"]);
        reference.AddDocument(1, "silver red fox");
        reference.AddDocument(2, "red fox red");
        var expected = reference.Query(terms).Select(r => (r.docId, Math.Round(r.score, 6))).ToArray();
        (long, double)[] Search(BogConnection c) =>
            c.Query($"CALL QUERY_FTS_INDEX('f','{terms}') RETURN *").Select(r => (r.GetInt64(0), r.GetDouble(1))).ToArray();

        int observations = 0;
        db.RegisterNodeMutationListener(new Observer(() =>
        {
            Assert.Equal(expected, Search(reader));
            observations++;
        }));
        writer.BeginWriteTransaction();
        writer.Query(mutation).ThrowIfFailed();
        var privateView = Search(writer);
        Assert.NotEqual(expected, privateView);
        writer.Commit();
        Assert.Equal(2, observations);
        Assert.Equal(expected, Search(reader));
        Assert.Equal(privateView, Search(writer));
        Assert.Equal(1, extension.Indexes["f"].RetainedRevisions);
        reader.Commit();
        Assert.Equal(0, extension.Indexes["f"].RetainedRevisions);
        Assert.Equal(privateView, Search(reader));
    }

    [Fact]
    public void ReadersBeforeALazyBuildCanStillSearchTheirOwnSnapshot()
    {
        using var db = BogDatabase.CreateInMemory();
        var fts = new FtsExtension();
        fts.Load(db);
        using var writer = new BogConnection(db);
        using var old = new BogConnection(db);
        writer.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY, text STRING)").ThrowIfFailed();
        writer.Query("CREATE (:D {id:1,text:'original'})").ThrowIfFailed();
        writer.Query("CALL CREATE_FTS_INDEX('D','f',['text']) RETURN *").ThrowIfFailed();
        old.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
        writer.Query("MATCH (d:D) SET d.text='replacement'").ThrowIfFailed();
        fts.Indexes.Remove("f"); // The persisted definition is present, but there is no loaded index.
        Assert.Single(writer.Query("CALL QUERY_FTS_INDEX('f','replacement') RETURN *"));
        var published = fts.Indexes["f"];
        Assert.Single(old.Query("CALL QUERY_FTS_INDEX('f','original') RETURN *"));
        Assert.Empty(old.Query("CALL QUERY_FTS_INDEX('f','replacement') RETURN *"));
        Assert.Same(published, fts.Indexes["f"]);
    }

    private sealed class Observer(Action check) : INodeMutationListener
    {
        public void OnNodeMutation(BogDb.Core.Transaction.Transaction tx, string table, object id,
            NodeMutationKind kind, IReadOnlyDictionary<string, object>? properties)
        {
            check();
            tx.TrackVersionedAction(UndoRecordType.UPDATE_INFO, check, () => { });
        }
    }
}
