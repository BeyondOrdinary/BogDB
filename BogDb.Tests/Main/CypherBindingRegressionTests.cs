using BogDb.Core.Extension;
using BogDb.Core.Main;
using BogDb.Core.Main.QueryResult;
using BogDb.Core.Parser;
using BogDb.Core.Parser.Query;
using Xunit;

namespace BogDb.Tests.Main;

public sealed class CypherBindingRegressionTests : IDisposable
{
    private readonly BogDatabase _db = BogDatabase.CreateInMemory();
    private readonly BogConnection _conn;

    public CypherBindingRegressionTests() => _conn = new(_db);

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

    [Fact]
    public void SparseEntitiesExposeDeclaredNullableFieldsThroughStructExtractAndCollect()
    {
        Run("CREATE NODE TABLE P(id INT64, name STRING, PRIMARY KEY(id))");
        Run("CREATE REL TABLE R(FROM P TO P, weight INT64)");
        Run("CREATE (:P {id:1})");
        Run("MATCH (p:P) CREATE (p)-[:R]->(p)");
        var row = Run("MATCH (p:P)-[r:R]->() RETURN struct_extract(p,'name') IS NULL, " +
            "struct_extract(r,'weight') IS NULL").GetNext();
        Assert.Equal(true, row.GetValue(0));
        Assert.Equal(true, row.GetValue(1));
        Assert.Equal(true, Run("MATCH (p:P) RETURN (collect(p)[1]).name IS NULL").GetNext().GetValue(0));
        Assert.False(_conn.Query("MATCH (p:P) RETURN struct_extract(p,'absent')").IsSuccess);
        Assert.False(_conn.Query("WITH {name:null} AS m RETURN m.absent").IsSuccess);
    }

    [Fact]
    public void SubqueryUnionUsesShapeCommonToAllBranches()
    {
        const string union = "CALL { RETURN {a:1} AS m, 0 AS flag UNION ALL RETURN {b:2} AS m, 1 AS flag } ";
        Assert.Equal(2L, Run(union + "WITH m, flag WHERE flag = 1 RETURN m.b").GetNext().GetValue(0));
        Assert.Equal(1L, Run(union + "WITH m, flag WHERE flag = 0 RETURN m.a").GetNext().GetValue(0));
        Assert.False(_conn.Query(union + "RETURN m.b").IsSuccess);
    }

    [Theory]
    [InlineData("UNWIND [{a:1},{a:2}] AS m RETURN m.missing LIMIT 0")]
    [InlineData("RETURN {a:1} AS m ORDER BY m.missing LIMIT 0")]
    public void KnownShapeIsCheckedBeforeExecution(string query)
    {
        using var prepared = _conn.Prepare(query);
        Assert.False(prepared.IsSuccess);
        Assert.Contains("Invalid struct field name: missing", prepared.ErrorMessage);
        Assert.False(_conn.Query(query).IsSuccess);
        Run(query.Replace("missing", "a"));
    }

    private sealed class DynamicRows : ITableFunction
    {
        public string Name => "dynamic_rows";
        public int Invocations { get; private set; }

        public IEnumerable<Dictionary<string, object?>> Invoke(IReadOnlyList<object?> args)
        {
            Invocations++;
            yield return new() { ["v"] = 1L };
            yield return new() { ["v"] = 2L, ["extra"] = 3L };
        }
    }

    [Fact]
    public void SchemaInferredYieldSupportsFiltersOuterColumnsAndWildcardProjection()
    {
        var function = new DynamicRows();
        _db.FunctionRegistry.Register(function);
        const string query = "WITH 9 AS k CALL dynamic_rows() YIELD * WHERE v=1 WITH * RETURN *";
        using var prepared = _conn.Prepare(query);
        Assert.True(prepared.IsSuccess, prepared.ErrorMessage);
        Assert.Equal(0, function.Invocations);
        var result = Run(query);
        Assert.Equal(new[] { "k", "v", "extra" }, result.ColumnNames);
        var row = Assert.Single(result);
        Assert.Equal(9L, row.GetValue(0));
        Assert.Equal(1L, row.GetValue(1));
        Assert.Null(row.GetValue(2));
        Assert.Equal(1, function.Invocations);
        Assert.Equal(2L, Run("CALL dynamic_rows() YIELD * WHERE extra IS NOT NULL RETURN v").GetNext().GetValue(0));
        var empty = Run("CALL dynamic_rows() YIELD * WHERE v=0 RETURN *");
        Assert.Empty(empty);
        Assert.Equal(new[] { "v", "extra" }, empty.ColumnNames);
        Assert.False(_conn.Query("WITH 9 AS v CALL dynamic_rows() YIELD * RETURN *").IsSuccess);
        Assert.Equal(3L, Run("CALL dynamic_rows() YIELD EXTRA AS x WHERE x IS NOT NULL RETURN x").GetNext().GetValue(0));
        Assert.False(_conn.Query("CALL dynamic_rows() YIELD absent AS x RETURN x").IsSuccess);
    }

    [Fact]
    public void ExplicitYieldChecksSourceColumnBeforeAddingAlias()
    {
        const string typo = "CALL show_tables() YIELD absent AS x WHERE x IS NULL RETURN count(*)";
        using var prepared = _conn.Prepare(typo);
        Assert.False(prepared.IsSuccess);
        Assert.Contains("absent", prepared.ErrorMessage);
        Assert.False(_conn.Query(typo).IsSuccess);
        Run("CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))");
        Assert.Equal("P", Run("CALL show_tables() YIELD name AS x WHERE x='P' RETURN x").GetNext().GetValue(0));
    }

    [Fact]
    public void OriginalPublicConstructorsRemainCallableByCompiledClients()
    {
        var binder = typeof(Core.Binder.Binder).GetConstructor(
            [typeof(Core.Catalog.Catalog), typeof(Func<string, List<string>>), typeof(Func<string, ExtensionOption>)]);
        Assert.NotNull(binder);
        Assert.IsType<Core.Binder.Binder>(binder.Invoke([_db.Catalog, null, null]));
        var call = typeof(InQueryCallClause).GetConstructor(
            [typeof(ParsedFunctionExpression), typeof(IReadOnlyList<ParsedExpression>)]);
        Assert.NotNull(call);
        var clause = Assert.IsType<InQueryCallClause>(call.Invoke(
            [new ParsedFunctionExpression("show_tables", "show_tables()"), Array.Empty<ParsedExpression>()]));
        Assert.False(clause.YieldAll);
    }
}
