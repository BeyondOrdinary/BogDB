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

    private sealed class NoRows : ITableFunction
    {
        public string Name => "no_rows";
        public IEnumerable<Dictionary<string, object?>> Invoke(IReadOnlyList<object?> args) => [];
    }

    [Fact]
    public void UnionDistinguishesAnUnobservedSchemaFromAnEmptyDictionary()
    {
        _db.FunctionRegistry.Register(new NoRows());
        _db.FunctionRegistry.Register(new FunctionRows("empty_map", _ => new()));
        const string rest = " YIELD * RETURN * UNION ALL RETURN 5 AS v";
        var result = Run("CALL no_rows()" + rest);
        Assert.Equal(new[] { "v" }, result.ColumnNames);
        Assert.Equal(5L, Assert.Single(result).GetValue(0));
        Assert.Contains("same number of columns", _conn.Query("CALL empty_map()" + rest).ErrorMessage);
    }

    [Fact]
    public void EmptyUnionBranchesPreserveNamesAndValidateKnownWidths()
    {
        _db.FunctionRegistry.Register(new DynamicRows());
        const string left = "CALL dynamic_rows() YIELD * RETURN *";
        const string empty = left + " LIMIT 0 UNION ALL RETURN 5 AS first LIMIT 0";
        var result = Run(empty);
        Assert.Empty(result);
        Assert.Equal(new[] { "first" }, result.ColumnNames);
        var chained = Run(empty + " UNION ALL RETURN 6 AS last");
        Assert.Equal(new[] { "first" }, chained.ColumnNames);
        Assert.Equal(6L, Assert.Single(chained).GetValue(0));
        Assert.Contains("same number of columns", _conn.Query(left + " UNION ALL RETURN 5 AS first LIMIT 0").ErrorMessage);
        Assert.Contains("same number of columns", _conn.Query(
            "RETURN 5 AS first UNION ALL CALL dynamic_rows() YIELD * WHERE v=0 RETURN *").ErrorMessage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnionAlignsImplicitAndExplicitTableFunctionColumns(bool implicitFirst)
    {
        _db.FunctionRegistry.Register(new DynamicRows());
        const string implicitCall = "CALL dynamic_rows() RETURN *";
        const string explicitCall = "CALL dynamic_rows() YIELD * RETURN *";
        var result = Run(implicitFirst ? implicitCall + " UNION ALL " + explicitCall : explicitCall + " UNION ALL " + implicitCall);
        Assert.Equal(new[] { "v", "extra" }, result.ColumnNames);
        Assert.Equal(new object?[] { null, 3L, null, 3L }, result.Select(row => row.GetValue(1)));
    }

    [Fact]
    public void UnionInferredNameCannotBeReusedByAnExplicitAlias()
    {
        _db.FunctionRegistry.Register(new DynamicRows());
        var result = _conn.Query("CALL { CALL dynamic_rows() YIELD * RETURN * LIMIT 0 UNION ALL RETURN 7 AS u } " +
            "CALL dynamic_rows() YIELD v AS u RETURN u");
        Assert.Contains("already exists in scope", result.ErrorMessage);
    }

    [Theory]
    [InlineData("* RETURN b")]
    [InlineData("b AS value RETURN value")]
    [InlineData("* CALL { WITH * RETURN b AS value } RETURN value")]
    public void SparseFieldLookaheadStopsBeforeUnneededSequenceAdvance(string projection)
    {
        var sparse = new FunctionRows("sparse_rows", args => new() { [Equals(args[0], 1L) ? "a" : "b"] = args[0] });
        _db.FunctionRegistry.Register(sparse);
        Run("CREATE SEQUENCE quota MAXVALUE 2");
        var result = Run("UNWIND [1,2,3] AS k CALL sparse_rows(k,nextval('quota')) YIELD " + projection + " LIMIT 1");
        Assert.Null(Assert.Single(result).GetValue(0));
        Assert.Equal(2, sparse.Invocations);
        Assert.Equal(2L, Run("RETURN currval('quota')").GetNext().GetValue(0));
    }

    [Fact]
    public void LateWildcardFieldConflictsWithAnEarlierRowOfAnotherSource()
    {
        _db.FunctionRegistry.Register(new FunctionRows("first_rows", args => new() { [Equals(args[0], 1L) ? "a" : "x"] = 21L }));
        _db.FunctionRegistry.Register(new FunctionRows("second_rows", args => new() { [Equals(args[0], 1L) ? "x" : "b"] = 10L }));
        var result = _conn.Query("UNWIND [1,2] AS k CALL first_rows(k) YIELD * CALL second_rows(k) YIELD * RETURN x");
        Assert.Contains("Variable x already exists in scope", result.ErrorMessage);
    }

    [Fact]
    public void QuantifierLocalDoesNotReserveTheOuterWildcardName()
    {
        _db.FunctionRegistry.Register(new DynamicRows());
        var rows = Run("CALL dynamic_rows() YIELD * RETURN ANY(v IN [2] WHERE v=2) AS ok, v");
        Assert.All(rows, row => Assert.Equal(true, row.GetValue(0)));
        Assert.Equal(new object[] { 1L, 2L }, rows.Select(row => row.GetValue(1)));
        var lambda = Run("CALL dynamic_rows() YIELD * RETURN list_reduce([2,3], (v,b) -> v+b), v");
        Assert.All(lambda, row => Assert.Equal(5L, row.GetValue(0)));
        Assert.Equal(new object[] { 1L, 2L }, lambda.Select(row => row.GetValue(1)));
    }

    [Fact]
    public void ExistsPredicateInheritsTheSchemaOfASparseOuterRow()
    {
        Run("CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))");
        Run("CREATE (:P {id:1})");
        _db.FunctionRegistry.Register(new DynamicRows());
        var rows = Run("CALL dynamic_rows() YIELD * WHERE EXISTS { MATCH (p:P) WHERE extra IS NULL } RETURN v");
        Assert.Equal(1L, Assert.Single(rows).GetValue(0));

        var sparse = new FunctionRows("sparse_outer", args => new() { [Equals(args[0], 1L) ? "a" : "b"] = args[0] });
        _db.FunctionRegistry.Register(sparse);
        rows = Run("UNWIND [1,2] AS k CALL sparse_outer(k) YIELD * " +
            "WHERE EXISTS { MATCH (p:P) WHERE b IS NULL } RETURN k");
        Assert.Equal(1L, Assert.Single(rows).GetValue(0));
        Assert.Equal(2, sparse.Invocations);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("v")]
    public void CorrelatedWithStarImportsTableFunctionFields(string yield)
    {
        _db.FunctionRegistry.Register(new DynamicRows());
        var rows = Run("WITH 3 AS k CALL dynamic_rows() YIELD " + yield +
            " CALL { WITH * RETURN v+k AS w } RETURN w");
        Assert.Equal(new object[] { 4L, 5L }, rows.Select(row => row.GetValue(0)));
    }

    [Fact]
    public void CorrelatedWildcardMatchUpdatesOnlyItsImportedNode()
    {
        Run("CREATE NODE TABLE P(id INT64, tag INT64, PRIMARY KEY(id))");
        Run("UNWIND [1,2,3] AS k CREATE (:P {id:k, tag:0})");
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        var result = Run("MATCH (p:P) CALL one() YIELD * CALL { WITH * MATCH (p:P) " +
            "SET p.tag=p.tag+1 RETURN p.id AS w } RETURN p.id,w ORDER BY p.id");
        Assert.Equal(new object[] { 1L, 2L, 3L }, result.Select(r => r.GetValue(1)));
        Assert.Equal(new object[] { 1L, 1L, 1L }, Run("MATCH (p:P) RETURN p.tag").Select(r => r.GetValue(0)));

        var counts = Run("MATCH (p:P) CALL one() YIELD * CALL { WITH * MATCH (q:P) RETURN count(*) AS n } RETURN n");
        Assert.Equal(new object[] { 3L, 3L, 3L }, counts.Select(r => r.GetValue(0)));
    }

    [Theory]
    [InlineData("WITH * RETURN v AS w", "WITH * RETURN v+1 AS w", 1, 2)]
    [InlineData("RETURN 3 AS w", "WITH v RETURN v AS w", 3, 1)]
    public void EachCorrelatedUnionArmCanImportOuterFields(string left, string right, long first, long second)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        var rows = Run($"CALL one() YIELD * CALL {{ {left} UNION ALL {right} }} RETURN w");
        Assert.Equal(new object[] { first, second }, rows.Select(r => r.GetValue(0)));
        var missingImport = _conn.Query("CALL one() YIELD * CALL { RETURN v AS w UNION ALL WITH * RETURN v AS w } RETURN w");
        Assert.Contains("not in scope", missingImport.ErrorMessage);
    }

    [Fact]
    public void WithStarImportsRelationshipAlongsideExplicitYield()
    {
        Run("CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))");
        Run("CREATE REL TABLE R(FROM P TO P, weight INT64)");
        Run("CREATE (:P {id:1})");
        Run("MATCH (p:P) CREATE (p)-[:R {weight:71}]->(p)");
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        var rows = Run("MATCH ()-[r:R]->() CALL one() YIELD v CALL { WITH * RETURN r.weight+v AS w } RETURN w");
        Assert.Equal(72L, Assert.Single(rows).GetValue(0));
    }

    [Fact]
    public void EmptyUnionFallbackIsLocalToItsCorrelatedInvocation()
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 8L }));
        _db.FunctionRegistry.Register(new FunctionRows("outer_row", _ => new() { ["tag"] = 1L }));
        // On k=1 the call is never invoked. On k=2 it supplies a differently named field.
        var rows = Run("UNWIND [1,2] AS k CALL outer_row() YIELD * CALL { WITH * " +
            "WITH k AS arg WHERE arg=2 CALL one() YIELD * RETURN * " +
            "UNION ALL RETURN 42 AS n, 99 AS filler } RETURN k,arg");
        Assert.Equal(new object[] { 1L, 2L, 2L }, rows.Select(r => r.GetValue(0)));
        Assert.Equal(new object[] { 42L, 2L, 42L }, rows.Select(r => r.GetValue(1)));
    }

    [Theory]
    [InlineData("a", 1L, null)]
    [InlineData("b", null, 2L)]
    public void CorrelatedCallExportsSparseFieldsForNamedProjection(string field, long? first, long? second)
    {
        var sparse = new FunctionRows("sparse", args => new() { [Equals(args[0], 1L) ? "a" : "b"] = args[0] });
        _db.FunctionRegistry.Register(sparse);
        var rows = Run($"UNWIND [1,2] AS k CALL {{ WITH k AS arg CALL sparse(arg) YIELD * RETURN * }} RETURN {field}");
        Assert.Equal(new object?[] { first, second }, rows.Select(r => r.GetValue(0)));
        Assert.Equal(2, sparse.Invocations);
    }

    [Fact]
    public void CorrelatedCallExportReservesItsInferredColumnNames()
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        _db.FunctionRegistry.Register(new FunctionRows("other", _ => new() { ["y"] = 3L }));
        var result = _conn.Query("UNWIND [1,2] AS k CALL { WITH k AS arg CALL one() YIELD * RETURN * } " +
            "CALL other() YIELD y AS v RETURN v");
        Assert.Contains("Variable v already exists in scope", result.ErrorMessage);
    }

    [Fact]
    public void ImplicitColumnsSurviveWithStarInUnion()
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 5L }));
        var rows = Run("CALL one() WITH * RETURN * UNION ALL CALL one() YIELD * RETURN *");
        Assert.Equal(new[] { "v" }, rows.ColumnNames);
        Assert.Equal(new object[] { 5L, 5L }, rows.Select(r => r.GetValue(0)));
    }

    [Fact]
    public void ChainedUnionRetainsTheMinimumWidthOfAnEmptyBranch()
    {
        _db.FunctionRegistry.Register(new NoRows());
        const string chain = "CALL no_rows() YIELD * RETURN * UNION ALL " +
            "WITH 2 AS a,3 AS b CALL no_rows() YIELD * RETURN * UNION ALL ";
        Assert.Contains("same number of columns", _conn.Query(chain + "RETURN 7 AS z").ErrorMessage);
        Assert.Single(Run(chain + "RETURN 7 AS z, 8 AS w"));
    }

    [Fact]
    public void LookaheadChecksAllWildcardSourcesAfterEachPull()
    {
        var one = new FunctionRows("one", _ => new() { ["v"] = 1L });
        var sparse = new FunctionRows("sparse", args => new() { [Equals(args[0], 1L) ? "a" : "b"] = args[0] });
        _db.FunctionRegistry.Register(one);
        _db.FunctionRegistry.Register(sparse);
        Run("CREATE SEQUENCE quota MAXVALUE 2");
        var rows = Run("UNWIND [1,2,3] AS k CALL one(nextval('quota')) YIELD * " +
            "CALL sparse(k) YIELD * RETURN b LIMIT 1");
        Assert.Null(Assert.Single(rows).GetValue(0));
        Assert.Equal(2, one.Invocations);
        Assert.Equal(2, sparse.Invocations);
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
