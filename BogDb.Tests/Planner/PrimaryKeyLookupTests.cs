using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Planner;

public class PrimaryKeyLookupTests
{
    [Theory]
    [InlineData("MATCH (d:D) WHERE d.key = 2 RETURN d.value")]
    [InlineData("MATCH (d:D {key:2}) RETURN d.value")]
    [InlineData("MATCH (d:D) WHERE d.key = $id RETURN d.value")]
    [InlineData("MATCH (d:D) WHERE 2 = d.key RETURN d.value")]
    [InlineData("MATCH (d:D) WHERE d.key=-1 DELETE d")]
    [InlineData("MATCH (d:D {key:$id})-[:L]->(e) RETURN e.value")]
    [InlineData("MERGE (d:D {key:$id}) RETURN d.value")]
    [InlineData("MATCH (d:D) WHERE d.key=$id SET d.value='changed'")]
    [InlineData("MATCH (d:D) WHERE d.key=$id DELETE d")]
    public void PhysicalPlanIdentifiesKeyAccess(string query)
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE D(key INT64 PRIMARY KEY, value STRING)").ThrowIfFailed();
        c.Query("CREATE REL TABLE L(FROM D TO D)").ThrowIfFailed();
        var parameters = new Dictionary<string, object?> { ["id"] = 2L };
        var plan = c.Query("EXPLAIN " + query, parameters).Single().GetString(0);
        Assert.Contains("PRIMARY_KEY_LOOKUP", plan);
    }

    [Fact]
    public void RolledBackReplacementRestoresTheEarlierKeyOffset()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE D(key INT64 PRIMARY KEY, value STRING)").ThrowIfFailed();
        c.Query("CREATE (:D {key:1,value:'original'})").ThrowIfFailed();
        c.BeginWriteTransaction();
        c.Query("MATCH (d:D {key:1}) DELETE d").ThrowIfFailed();
        c.Query("CREATE (:D {key:1,value:'temporary'})").ThrowIfFailed();
        c.Rollback();
        Assert.Equal("original", c.Query("MATCH (d:D) WHERE d.key=1 RETURN d.value").Single().GetString(0));
        c.Query("MATCH (d:D {key:1}) SET d.value='updated'").ThrowIfFailed();
        Assert.Equal("updated", c.Query("MERGE (d:D {key:1}) RETURN d.value").Single().GetString(0));
    }

    [Fact]
    public void OldSnapshotFindsTheSameKeyVersionsAsAScan()
    {
        using var db = BogDatabase.CreateInMemory();
        using var writer = new BogConnection(db);
        using var reader = new BogConnection(db);
        writer.Query("CREATE NODE TABLE D(key INT64 PRIMARY KEY, value STRING)").ThrowIfFailed();
        writer.Query("UNWIND [1,2,3] AS i CREATE (:D {key:i,value:'original'})").ThrowIfFailed();
        writer.Query("CALL create_index('D','value') RETURN *").ThrowIfFailed();
        reader.Query("BEGIN TRANSACTION READ ONLY").ThrowIfFailed();
        writer.Query("MATCH (d:D {key:1}) DELETE d").ThrowIfFailed();
        writer.Query("MATCH (d:D {key:2}) SET d.value='updated'").ThrowIfFailed();
        writer.Query("MATCH (d:D {key:3}) DELETE d").ThrowIfFailed();
        writer.Query("CREATE (:D {key:3,value:'replacement'})").ThrowIfFailed();
        foreach (var c in new[] { reader, writer })
        {
            var scan = c.Query("MATCH (d:D) RETURN d.key,d.value").ToDictionary(r => r.GetInt64(0), r => r.GetString(1));
            foreach (long key in new[] { 1L, 2L, 3L, 4L })
            {
                var rows = c.Query("MATCH (d:D) WHERE d.key=$key RETURN d.value",
                    new Dictionary<string, object?> { ["key"] = (double)key }).Select(r => r.GetString(0));
                Assert.Equal(scan.ContainsKey(key) ? new[] {scan[key]} : [], rows);
            }
            Assert.Contains("INDEX_SCAN", c.Query("EXPLAIN MATCH (d:D) WHERE d.value='original' RETURN d.key").Single().GetString(0));
            var byValue = c.Query("MATCH (d:D) WHERE d.value='original' RETURN d.key").Select(r => r.GetInt64(0)).Order();
            Assert.Equal(scan.Where(kv => kv.Value == "original").Select(kv => kv.Key).Order(), byValue);
        }
    }
}
