using BogDb.Core.Extension;
using BogDb.Core.Main;
using BogDb.Core.Storage;
using BogDb.Extensions.Vector;
using Xunit;

namespace BogDb.Tests.Extension;

public class VectorSnapshotTests
{
    [Fact]
    public async Task CompactedIndexKeepsReaderSnapshotAndReopensWithLatestVectors()
    {
        string path = Directory.CreateTempSubdirectory().FullName;
        static double DistanceToKeyZero(BogConnection c) => c.Query(
            "CALL query_vector_index('D','v',[0.0,0.0],320) RETURN *").ThrowIfFailed()
            .Single(row => row.GetInt64(1) == 0).GetDouble(2);
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var reader = new BogConnection(db))
            using (var writer = new BogConnection(db))
            {
                new VectorExtension().Load(db);
                writer.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY, emb FLOAT[])").ThrowIfFailed();
                writer.Query("UNWIND range(0,319) AS i CREATE (:D {id:i,emb:[i,0]})").ThrowIfFailed();
                writer.Query("CALL create_vector_index('D','v','emb','l2') RETURN *").ThrowIfFailed();
                reader.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
                Assert.Equal(0d, DistanceToKeyZero(reader));
                writer.Query("MATCH (d:D) WHERE d.id < 256 SET d.emb=[d.id+500,0]").ThrowIfFailed();
                var participant = (VectorPersistenceParticipant)db.RegisteredExtensionServices["vector.persistence"];
                var compaction = participant.Registry.GetCompaction("D", "v");
                Assert.NotNull(compaction);
                await compaction;
                Assert.Equal(0d, DistanceToKeyZero(reader));
                Assert.Equal(500d, DistanceToKeyZero(writer));
                reader.Commit();
                db.Checkpoint();
            }
            using var reopened = BogDatabase.Open(path);
            new VectorExtension().Load(reopened);
            using var connection = new BogConnection(reopened);
            Assert.Equal(500d, DistanceToKeyZero(connection));
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData("CREATE (:D {id:3, emb:[0.0,0.0]})")]
    [InlineData("MATCH (d:D {id:2}) SET d.emb=[0.0,0.0]")]
    [InlineData("MATCH (d:D {id:1}) DELETE d")]
    public void OldReaderKeepsItsVectorsDuringMutationAndCommit(string mutation)
    {
        using var db = BogDatabase.CreateInMemory();
        new VectorExtension().Load(db);
        var registry = ((VectorPersistenceParticipant)db.RegisteredExtensionServices["vector.persistence"]).Registry;
        using var writer = new BogConnection(db);
        using var reader = new BogConnection(db);
        writer.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY, emb FLOAT[])").ThrowIfFailed();
        writer.Query("CREATE (:D {id:1,emb:[1.0,0.0]}), (:D {id:2,emb:[2.0,0.0]})").ThrowIfFailed();
        writer.Query("CALL create_vector_index('D','v','emb','l2') RETURN *").ThrowIfFailed();
        reader.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
        static (long, double)[] Search(BogConnection c) =>
            c.Query("CALL query_vector_index('D','v',[0.0,0.0],3) RETURN *").ThrowIfFailed()
                .Select(r => (r.GetInt64(1), r.GetDouble(2))).ToArray();

        var expected = new[] { (1L, 1d), (2L, 2d) };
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
        Assert.Equal(1, registry.RetainedRevisions("D","v"));
        reader.Commit();
        Assert.Equal(0, registry.RetainedRevisions("D","v"));
        Assert.Equal(privateView, Search(reader));
    }

    [Theory]
    [InlineData("l2")]
    [InlineData("dotproduct")]
    [InlineData("cosine")]
    public void SpatialSearchAndRebasedHistoryAgreeWithExactOrdering(string metric)
    {
        using var db = BogDatabase.CreateInMemory();
        using var writer = new BogConnection(db);
        using var older = new BogConnection(db);
        using var middle = new BogConnection(db);
        new VectorExtension().Load(db);
        writer.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY, emb FLOAT[])").ThrowIfFailed();
        var random = new Random(138);
        var original = new Dictionary<int, float[]>();
        void Upsert(int key, float[] values) => writer.UpsertNode("D", (long)key,
            new() { ["id"] = (long)key, ["emb"] = values.Select(v => (object?)v).ToList() });
        writer.BeginWriteTransaction();
        for (int i = 0; i < 640; i++)
        {
            original[i] = Enumerable.Range(0, 9).Select(_ => i % 31 == 0 ? 0f : random.Next(-10, 11)).ToArray();
            Upsert(i, original[i]);
        }
        writer.Commit();
        writer.Query($"CALL create_vector_index('D','v','emb','{metric}') RETURN *").ThrowIfFailed();
        older.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
        var intermediate = new Dictionary<int, float[]>(original);
        for (int batch = 0; batch < 2; batch++)
        {
            writer.BeginWriteTransaction();
            for (int i = 0; i < 200; i++)
            {
                int id = batch * 150 + i;
                var value = Enumerable.Repeat((float)(i % 3 - 1), 9).ToArray();
                Upsert(id, value);
                if (batch == 0) intermediate[id] = value;
            }
            writer.Commit();
            if (batch == 0) middle.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
        }
        foreach (var (reader, snapshot) in new[] { (older, original), (middle, intermediate) })
            foreach (var query in new[] { original[1], original[2], original[0] })
            {
                var expected = snapshot.Select(p => (Id: (long)p.Key, Distance: VectorMetric.Distance(metric, query, p.Value)))
                    .OrderBy(p => p.Distance).ThenBy(p => p.Id.ToString(), StringComparer.Ordinal).Take(12).ToArray();
                var literal = string.Join(",", query);
                var actual = reader.Query($"CALL query_vector_index('D','v',[{literal}],12) RETURN *").ThrowIfFailed()
                    .Select(r => (r.GetInt64(1), r.GetDouble(2))).ToArray();
                Assert.Equal(expected, actual);
            }
    }

    [Fact]
    public void RebuildingFromAnOlderReaderCannotPublishItsGraphOverNewWrites()
    {
        using var db = BogDatabase.CreateInMemory();
        using var writer = new BogConnection(db);
        using var older = new BogConnection(db);
        new VectorExtension().Load(db);
        writer.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY, emb FLOAT[])").ThrowIfFailed();
        writer.Query("CREATE (:D {id:1,emb:[0.0,0.0]})").ThrowIfFailed();
        writer.Query("CALL create_vector_index('D','v','emb','l2') RETURN *").ThrowIfFailed();
        older.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
        writer.Query("MATCH (d:D {id:1}) SET d.emb=[3.0,4.0]").ThrowIfFailed();
        older.Query("CALL rebuild_vector_index('D','v') RETURN *").ThrowIfFailed();
        const string search = "CALL query_vector_index('D','v',[0.0,0.0],1) RETURN *";
        Assert.Equal(5, writer.Query(search).ThrowIfFailed().Single().GetDouble(2));
        writer.BeginWriteTransaction();
        writer.Query("MATCH (d:D {id:1}) DELETE d").ThrowIfFailed();
        Assert.Empty(writer.Query(search).ThrowIfFailed());
        writer.Rollback();
        Assert.Equal(5, writer.Query(search).ThrowIfFailed().Single().GetDouble(2));
        Assert.Equal(0, older.Query(search).ThrowIfFailed().Single().GetDouble(2));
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
