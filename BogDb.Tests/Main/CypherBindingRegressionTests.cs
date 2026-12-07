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
    [InlineData("WITH {a:1} AS m RETURN (collect(m)[1]).missing LIMIT 0")]
    [InlineData("WITH CASE WHEN true THEN {a:1} ELSE {a:2} END AS m RETURN m.missing LIMIT 0")]
    [InlineData("WITH CASE 1 WHEN 1 THEN {a:1} ELSE {a:2} END AS m RETURN m.missing LIMIT 0")]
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

    private sealed class FunctionRows(string name, Func<IReadOnlyList<object?>, Dictionary<string, object?>> row)
        : ITableFunction
    {
        public string Name => name;
        public int Invocations { get; private set; }
        public IEnumerable<Dictionary<string, object?>> Invoke(IReadOnlyList<object?> args)
        {
            Invocations++;
            yield return row(args);
        }
    }

    [Fact]
    public void WildcardUnionAlignsScalarAndInferredColumnsByPosition()
    {
        _db.FunctionRegistry.Register(new DynamicRows());
        _db.FunctionRegistry.Register(new FunctionRows("other_rows", _ => new() { ["x"] = 7L, ["y"] = 8L }));
        const string dyn = "CALL dynamic_rows() YIELD * RETURN *";
        var result = Run(dyn + " UNION ALL RETURN 9 AS a, 10 AS b UNION ALL CALL other_rows() YIELD * RETURN *");
        Assert.Equal(new[] { "v", "extra" }, result.ColumnNames);
        Assert.Equal(new object?[] { 1L, 2L, 9L, 7L }, result.Select(r => r.GetValue(0)));
        Assert.Equal(new object?[] { null, 3L, 10L, 8L }, result.Select(r => r.GetValue(1)));
        Assert.Equal(2, Run(dyn + " UNION RETURN 2 AS v, 3 AS extra").Count());
        Assert.Equal(3, Run("RETURN 0 AS a, 0 AS b UNION ALL " + dyn).Count());
        Assert.False(_conn.Query(dyn + " UNION ALL RETURN 9 AS a").IsSuccess);
        Assert.Equal(new[] { "a", "b" }, Run(dyn + " LIMIT 0 UNION ALL RETURN 1 AS a, 2 AS b").ColumnNames);
    }

    [Fact]
    public void ExpandedWildcardPreservesSingleMapCell()
    {
        var payload = new Dictionary<string, object?> { ["v"] = 1L, ["ok"] = 2L };
        _db.FunctionRegistry.Register(new FunctionRows("boxed", _ => new() { ["v"] = payload }));
        var row = Assert.Single(Run("CALL boxed() YIELD * RETURN *"));
        var cell = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(row.GetValue(0));
        Assert.Equal(1L, cell["v"]);
        Assert.Equal(2L, cell["ok"]);
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("[2,1]")]
    public void SparseInferredFieldFilterIsIndependentOfOuterRowOrder(string input)
    {
        var sparse = new FunctionRows("sparse_rows", args => new() { [Equals(args[0], 1L) ? "a" : "b"] = args[0] });
        _db.FunctionRegistry.Register(sparse);
        var query = $"UNWIND {input} AS k CALL sparse_rows(k) YIELD * ";
        Assert.Equal(1L, Assert.Single(Run(query + "WHERE b IS NULL RETURN k")).GetValue(0));
        Assert.Equal(2, sparse.Invocations);
        Assert.False(_conn.Query(query + "RETURN absent").IsSuccess);
        Assert.Equal(4, sparse.Invocations);
        Assert.Single(Run("UNWIND [1,2] AS k CALL sparse_rows(k) YIELD * RETURN a LIMIT 1"));
        Assert.Equal(5, sparse.Invocations);
        var explicitAlias = Run("UNWIND [1,2] AS k CALL sparse_rows(k) YIELD b AS x WHERE x IS NULL RETURN k");
        Assert.Equal(1L, Assert.Single(explicitAlias).GetValue(0));
        Assert.Equal(7, sparse.Invocations);
    }

    [Fact]
    public void CorrelatedCallImportsInferredFieldForEachRow()
    {
        _db.FunctionRegistry.Register(new DynamicRows());
        var result = Run("CALL dynamic_rows() YIELD * CALL { WITH v RETURN v+1 AS w } RETURN w");
        Assert.Equal(new object[] { 2L, 3L }, result.Select(row => row.GetValue(0)));
    }

    [Theory]
    [InlineData("CALL dynamic_rows() YIELD extra AS V")]
    [InlineData("UNWIND [9] AS V")]
    [InlineData("WITH *, 9 AS V")]
    [InlineData("WITH * CALL dynamic_rows() YIELD extra AS V")]
    public void LaterAliasesCannotShadowInferredColumns(string clause)
    {
        _db.FunctionRegistry.Register(new DynamicRows());
        var result = _conn.Query("CALL dynamic_rows() YIELD * " + clause + " RETURN *");
        Assert.False(result.IsSuccess);
        Assert.Contains("already exists in scope", result.ErrorMessage);
        Run("CALL dynamic_rows() YIELD * WITH 1 AS k UNWIND [9] AS V RETURN V");
    }

    [Fact]
    public void PreparedOrdinalsStopAtFirstInferredWildcard()
    {
        var function = new DynamicRows();
        _db.FunctionRegistry.Register(function);
        const string query = "WITH 5 AS a CALL dynamic_rows() YIELD * RETURN *, 9 AS k";
        using var prepared = _conn.Prepare(query);
        Assert.True(prepared.IsSuccess, prepared.ErrorMessage);
        var prefix = Assert.Single(prepared.ResultColumns);
        Assert.Equal("a", prefix.Name);
        Assert.Equal(0, prefix.Ordinal);
        Assert.Equal(0, function.Invocations);
        var result = Run(query);
        Assert.Equal(new[] { "a", "v", "extra", "k" }, result.ColumnNames);
        Assert.All(result, row => Assert.Equal(9L, row.GetValue(3)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SpilledSortPreservesNodeOwnerAndInferredColumnComparer(bool node)
    {
        using var db = BogDatabase.CreateInMemory(new BogDatabaseOptions().WithBufferPoolSizeBytes(32768));
        using var conn = new BogConnection(db);
        string query;
        if (node)
        {
            Assert.True(conn.Query("CREATE NODE TABLE P(id INT64, label STRING, PRIMARY KEY(id))").IsSuccess);
            Assert.True(conn.Query("UNWIND range(1,100) AS i CREATE (:P {id:i})").IsSuccess);
            query = "MATCH (p:P) WITH [p] AS ps ORDER BY (ps[1]).id RETURN (ps[1]).label";
        }
        else
        {
            db.FunctionRegistry.Register(new FunctionRows("inferred", args => new() { ["v"] = args[0] }));
            query = "UNWIND range(1,100) AS i CALL inferred(i) YIELD * WITH * ORDER BY v RETURN V";
        }
        var result = conn.Query(query, new BogDbQueryMetricsOptions { CaptureExecutionMetrics = true });
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.True(result.ExecutionMetrics!.SpillCount > 0);
        Assert.Equal(100, result.Count());
        if (node) Assert.All(result, row => Assert.Null(row.GetValue(0)));
        else Assert.Equal(Enumerable.Range(1, 100).Select(i => (long)i), result.Select(row => row.GetInt64(0)));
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
