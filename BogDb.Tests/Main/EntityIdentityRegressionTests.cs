using BogDb.Core.Extension;
using BogDb.Core.Main;
using BogDb.Core.Main.QueryResult;
using Xunit;

namespace BogDb.Tests.Main;

public sealed class EntityIdentityRegressionTests : IDisposable
{
    private readonly BogDatabase _db = BogDatabase.CreateInMemory();
    private readonly BogConnection _conn;

    public EntityIdentityRegressionTests() => _conn = new(_db);

    public void Dispose()
    {
        _conn.Dispose();
        _db.Dispose();
    }

    private QueryResult Run(string query)
    {
        var result = _conn.Query(query);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        return result;
    }


    private sealed class OneRow(long value) : ITableFunction
    {
        public string Name => "one";
        public IReadOnlyList<(string Name, string Type)> Schema => [("v", "INT64")];
        public IEnumerable<Dictionary<string, object?>> Invoke(IReadOnlyList<object?> args)
        {
            yield return new() { ["v"] = value };
        }
    }

    private void SeedThreeNodes()
    {
        Run("CREATE NODE TABLE P(id INT64, tag INT64, PRIMARY KEY(id))");
        Run("UNWIND [1,2,3] AS k CREATE (:P {id:k})");
    }

    [Fact]
    public void RenamedNodeAndReusedLocalNameHaveIndependentIdentities()
    {
        SeedThreeNodes();
        var rows = Run("MATCH (p:P {id:1}) CALL { WITH p AS x MATCH (p:P) SET p.tag=x.id " +
            "RETURN x.id AS original,p.id AS local } RETURN original,local ORDER BY local");
        Assert.Equal(new long[] { 1, 2, 3 }, rows.Select(r => r.GetInt64(1)));
        Assert.All(rows, r => Assert.Equal(1L, r.GetInt64(0)));
        Assert.Equal(3L, Run("MATCH (p:P {tag:1}) RETURN count(*)").GetNext().GetInt64(0));
    }

    [Fact]
    public void WildcardUnionExportsTheNodeIdentityFromEachBranch()
    {
        SeedThreeNodes();
        _db.FunctionRegistry.Register(new OneRow(17L));
        Run("CALL { MATCH (p:P {id:1}) CALL one() YIELD * RETURN * UNION ALL " +
            "MATCH (q:P {id:2}) CALL one() YIELD * RETURN * } SET p.tag=v RETURN p.id");
        Assert.Equal(new long[] { 1, 2 }, Run("MATCH (p:P {tag:17}) RETURN p.id ORDER BY p.id").Select(r => r.GetInt64(0)));
        Run("CALL { CALL one() YIELD * MATCH (p:P {id:2}) RETURN * UNION ALL " +
            "CALL one() YIELD * MATCH (q:P {id:3}) RETURN * } SET p.tag=19 RETURN p.id");
        Assert.Equal(new long[] { 2, 3 }, Run("MATCH (p:P {tag:19}) RETURN p.id ORDER BY p.id").Select(r => r.GetInt64(0)));
    }

    [Fact]
    public void WildcardUnionExportsIndividualParallelRelationshipIdentities()
    {
        SeedThreeNodes();
        Run("CREATE REL TABLE R(FROM P TO P,w INT64)");
        Run("UNWIND [1,2,3] AS k MATCH (a:P {id:1}),(b:P {id:2}) CREATE (a)-[:R {w:k}]->(b)");
        _db.FunctionRegistry.Register(new OneRow(17L));
        Run("CALL { MATCH ()-[r:R]->() WHERE r.w=1 WITH r CALL one() YIELD * RETURN * UNION ALL " +
            "MATCH ()-[s:R]->() WHERE s.w=2 WITH s CALL one() YIELD * RETURN * } SET r.w=v RETURN r.w");
        Assert.Equal(new long[] { 3, 17, 17 }, Run("MATCH ()-[r:R]->() RETURN r.w ORDER BY r.w").Select(r => r.GetInt64(0)));
    }

    [Theory]
    [InlineData("RETURN 7 AS x UNION ALL CREATE (:P {id:4})")]
    [InlineData("CREATE (:P {id:4}) UNION RETURN 7 AS x")]
    public void WriteOnlyUnionArmIsRejectedBeforeAnyMutation(string query)
    {
        SeedThreeNodes();
        Assert.Contains("same number of columns", _conn.Query(query).ErrorMessage);
        Assert.Empty(Run("MATCH (p:P {id:4}) RETURN p.id"));
    }

    [Fact]
    public void UnionDeleteUsesTheSelectedNodesTable()
    {
        Run("CREATE NODE TABLE Other(id INT64, PRIMARY KEY(id))");
        Run("UNWIND [1,2] AS k CREATE (:Other {id:k})");
        SeedThreeNodes();
        Run("CALL { MATCH (p:P {id:1}) RETURN p AS selected UNION ALL " +
            "MATCH (q:P {id:2}) RETURN q AS second } DELETE selected RETURN count(*)");
        Assert.Equal(new long[] { 1, 2 }, Run("MATCH (p:Other) RETURN p.id ORDER BY p.id").Select(r => r.GetInt64(0)));
        Assert.Equal(3L, Assert.Single(Run("MATCH (p:P) RETURN p.id")).GetInt64(0));
    }

    [Fact]
    public void ScalarUnionArmCannotDeleteItsHiddenNode()
    {
        SeedThreeNodes();
        var result = _conn.Query("CALL { MATCH (p:P {id:1}) RETURN p UNION ALL MATCH (s:P {id:2}) " +
            "WITH s AS q RETURN 42 AS q } DELETE p RETURN count(*)");
        Assert.Contains("DELETE requires a graph entity", result.ErrorMessage);
        Assert.Equal(3L, Run("MATCH (p:P) RETURN count(*)").GetNext().GetInt64(0));
    }

    [Theory]
    [InlineData("q")]
    [InlineData("computed")]
    public void DeleteUsesComputedEntityIdentityAcrossUnion(string alias)
    {
        SeedThreeNodes();
        var call = "CALL { MATCH (p:P {id:1}) RETURN p UNION ALL " +
            $"MATCH (s:P {{id:2}}), (q:P {{id:3}}) RETURN CASE WHEN true THEN s ELSE null END AS {alias} }} ";
        Assert.Equal(new long[] { 1, 2 }, Run(call + "RETURN p.id").Select(row => row.GetInt64(0)));
        Assert.Equal(2L, Assert.Single(Run(call + "DELETE p RETURN count(*)")).GetInt64(0));
        Assert.Equal(3L, Assert.Single(Run("MATCH (p:P) RETURN p.id")).GetInt64(0));
    }

    [Fact]
    public void ComputedLeftUnionColumnDeletesOnlyItsProjectedNodes()
    {
        SeedThreeNodes();
        _db.FunctionRegistry.Register(new OneRow(1L));
        const string call = "CALL { MATCH (a:P {id:1}) CALL one() YIELD * " +
            "RETURN CASE WHEN true THEN a ELSE null END AS sel,v UNION ALL " +
            "MATCH (b:P {id:2}),(sel:P {id:3}) RETURN b AS other,42 AS dummy } ";
        Assert.Equal(new long[] { 1, 2 }, Run(call + "RETURN sel.id").Select(row => row.GetInt64(0)));
        Assert.Equal(2L, Assert.Single(Run(call + "DELETE sel RETURN count(*)")).GetInt64(0));
        Assert.Equal(3L, Assert.Single(Run("MATCH (p:P) RETURN p.id")).GetInt64(0));
    }
}
