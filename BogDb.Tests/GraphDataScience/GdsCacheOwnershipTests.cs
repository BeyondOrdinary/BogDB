using BogDb.Core.GraphDataScience;
using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.GraphDataScience;

public class GdsCacheOwnershipTests
{
    [Theory]
    [InlineData("pagerank", "pagerank_score('0:1')")]
    [InlineData("wcc", "wcc_component('0:1')")]
    [InlineData("sssp", "sssp_distance('0:0','0:1')")]
    [InlineData("sssp", "shortest_path_length('0:0','0:1')")]
    [InlineData("k_hop", "k_hop_count('0:0')")]
    public void NestedQueryCannotReplacePreviousRun(string algorithm, string scalar)
    {
        using var db = BogDatabase.CreateInMemory();
        using var a = new BogConnection(db);
        using var b = new BogConnection(db);
        a.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY)").ThrowIfFailed();
        a.Query("CREATE REL TABLE L(FROM D TO D)").ThrowIfFailed();
        a.Query("CREATE (:D {id:0})-[:L]->(:D {id:1})").ThrowIfFailed();
        var options = new GdsCallOptions { SourceNode = new NodeId(0) };
        Assert.NotEmpty(a.RunGds(algorithm, options));
        var original = a.Query("RETURN " + scalar).Single().GetValue(0);
        Assert.NotNull(original);
        a.Query("MATCH (d:D {id:1}) DETACH DELETE d").ThrowIfFailed();
        db.ScalarFunctionRegistry.Register("run_other", _ =>
        {
            b.RunGds(algorithm, new GdsCallOptions { SourceNode = new NodeId(0), MaxHops = 0 });
            Assert.NotEqual(original, b.Query("RETURN " + scalar).Single().GetValue(0));
            b.Query("RETURN clear_gds_cache()").ThrowIfFailed();
            return 1L;
        });
        var result = a.Query("RETURN run_other(), " + scalar);
        result.ThrowIfFailed();
        var row = result.Single();
        Assert.Equal(original, row.GetValue(1));
    }

    [Fact]
    public void PlannedCallAndAlgorithmAliasPublishToTheOwningConnection()
    {
        using var db = BogDatabase.CreateInMemory();
        using var a = new BogConnection(db);
        using var b = new BogConnection(db);
        a.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY)").ThrowIfFailed();
        a.Query("CREATE (:D {id:0})").ThrowIfFailed();
        var expected = a.Query("CALL weakly_connected_components() YIELD component_id RETURN component_id")
            .Single().GetInt64(0);
        Assert.Equal(expected, a.Query("RETURN wcc_component('0:0')").Single().GetInt64(0));
        Assert.Null(b.Query("RETURN wcc_component('0:0')").Single().GetValue(0));
    }

    [Fact]
    public void NewDatabaseCannotReadAnotherDatabasesLastRun()
    {
        using var first = BogDatabase.CreateInMemory();
        using var a = new BogConnection(first);
        a.Query("CREATE NODE TABLE D(id INT64 PRIMARY KEY)").ThrowIfFailed();
        a.Query("CREATE (:D {id:0})").ThrowIfFailed();
        a.Query("CALL wcc() RETURN *").ThrowIfFailed();
        Assert.NotNull(a.Query("RETURN wcc_component('0:0')").Single().GetValue(0));
        var owned = a.GdsResults;
        Assert.NotNull(owned.Get("wcc", new NodeId(0)));
        using var second = BogDatabase.CreateInMemory();
        using var b = new BogConnection(second);
        Assert.Null(b.Query("RETURN wcc_component('0:0')").Single().GetValue(0));
        a.Dispose();
        Assert.Null(owned.Get("wcc", new NodeId(0)));
    }
}
