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

    [Theory]
    [InlineData("WITH 1 AS dummy")]
    [InlineData("WITH * WITH v AS kept")]
    public void LocalGraphVariableInSecondUnionArmUpdatesEveryMatch(string localScope)
    {
        Run("CREATE NODE TABLE P(id INT64, tag INT64, PRIMARY KEY(id))");
        Run("UNWIND [1,2,3] AS k CREATE (:P {id:k})");
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 8L }));
        var result = Run("MATCH (p:P {id:1}) CALL one() YIELD * CALL { WITH * RETURN p.id AS w " +
            "UNION ALL " + localScope + " MATCH (p:P) SET p.tag=7 RETURN p.id AS w } RETURN w ORDER BY w");
        Assert.Equal(new long[] { 1, 1, 2, 3 }, result.Select(row => row.GetInt64(0)));
        Assert.Equal(3L, Run("MATCH (p:P {tag:7}) RETURN count(*)").GetNext().GetInt64(0));
    }

    [Theory]
    [InlineData("RETURN 0 AS k")]
    [InlineData("RETURN 0 AS k LIMIT 0")]
    public void UnionChainRejectsWideFinalArmAfterInferredMiddleArm(string first)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 8L }));
        string prefix = first + " UNION ALL CALL one() YIELD * RETURN * UNION ALL ";
        Assert.Contains("same number of columns", _conn.Query(prefix + "RETURN 2 AS x, 3 AS y").ErrorMessage);
        Assert.Equal(new[] { "k" }, Run(prefix + "RETURN 2 AS x").ColumnNames);
    }

    [Fact]
    public void WritingCallReservesExportedWildcardNamesAndRollsBackOnCollision()
    {
        Run("CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))");
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        _db.FunctionRegistry.Register(new FunctionRows("other", _ => new() { ["y"] = 3L }));
        const string call = "CALL { CREATE (:P {id:1}) WITH 0 AS t CALL one() YIELD * RETURN * } ";
        Assert.Contains("Variable v already exists in scope", _conn.Query(call + "CALL other() YIELD y AS v RETURN v").ErrorMessage);
        Assert.Equal(0L, Run("MATCH (p:P) RETURN count(*)").GetNext().GetInt64(0));
        Assert.Equal(1L, Run(call + "RETURN v").GetNext().GetInt64(0));
    }

    [Theory]
    [InlineData("UNWIND [1,2] AS k")]
    [InlineData("UNWIND [1,2] AS x CALL inferred(x) YIELD *")]
    public void ImportingWithReadsOuterReferencesInsideArithmetic(string outer)
    {
        _db.FunctionRegistry.Register(new FunctionRows("inferred", args => new() { ["k"] = args[0] }));
        var rows = Run(outer + " CALL { WITH k+3 AS y RETURN y AS w } RETURN w");
        Assert.Equal(new long[] { 4, 5 }, rows.Select(row => row.GetInt64(0)));
    }

    [Theory]
    [InlineData("RETURN DISTINCT *")]
    [InlineData("WITH DISTINCT * RETURN *")]
    public void WildcardDistinctTreatsMissingAndExplicitNullAsEqual(string projection)
    {
        _db.FunctionRegistry.Register(new SparseNullRows());
        var wildcard = Run("CALL sparse_rows() YIELD * " + projection);
        Assert.Equal(new[] { "a", "b" }, wildcard.ColumnNames);
        Assert.Null(Assert.Single(wildcard).GetValue(1));
    }

    private sealed class SparseNullRows : ITableFunction
    {
        public string Name => "sparse_rows";
        public IEnumerable<Dictionary<string, object?>> Invoke(IReadOnlyList<object?> args)
        {
            yield return new() { ["a"] = 1L };
            yield return new() { ["a"] = 1L, ["b"] = null };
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
    public void OptionalMatchWithNoSharedKeysUpdatesAllMatchesAndPreservesAnUnmatchedRow()
    {
        SeedThreeNodes();
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 7L }));
        var rows = Run("CALL one() YIELD * CALL { WITH v OPTIONAL MATCH (q:P) SET q.tag=v RETURN q.id AS w } " +
            "RETURN w ORDER BY w");
        Assert.Equal(new long[] { 1, 2, 3 }, rows.Select(r => r.GetInt64(0)));
        Assert.Equal(3L, Run("MATCH (p:P {tag:7}) RETURN count(*)").GetNext().GetInt64(0));
        Assert.Null(Assert.Single(Run("WITH 1 AS k OPTIONAL MATCH (q:P {id:99}) RETURN q.id")).GetValue(0));
        Assert.Null(Assert.Single(Run("MATCH (p:P {id:1}) WITH p.id AS k OPTIONAL MATCH (p:P {id:99}) " +
            "SET p.tag=88 RETURN p.id")).GetValue(0));
        Assert.Empty(Run("MATCH (p:P {tag:88}) RETURN p.id"));
    }

    [Fact]
    public void WildcardUnionExportsTheNodeIdentityFromEachBranch()
    {
        SeedThreeNodes();
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 17L }));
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
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 17L }));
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
    public void CorrelatedUnionReplacesProvisionalNamesWithoutLosingOrdinalValues()
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 2L }));
        const string query = "UNWIND [1,2] AS k CALL { WITH k AS arg WHERE arg=2 CALL one() YIELD * RETURN * " +
            "UNION ALL RETURN 42 AS z,99 AS filler } ";
        var rows = Run(query + "RETURN * UNION ALL RETURN 7 AS k,7 AS arg,7 AS v");
        Assert.Equal(new[] { "k", "arg", "v" }, rows.ColumnNames);
        Assert.Equal(new long[] { 99, 2, 99, 7 }, rows.Select(r => r.GetInt64(2)));
        Assert.Equal(new long[] { 99, 2, 99 }, Run(query + "RETURN v").Select(r => r.GetInt64(0)));
        var fallbackCollision = query.Replace("AS filler", "AS k");
        Assert.Equal(new long[] { 99, 2, 99 }, Run(fallbackCollision + "RETURN v").Select(r => r.GetInt64(0)));
        Assert.Contains("already exists in scope", _conn.Query(fallbackCollision.Replace("[1,2]", "[1]") + "RETURN *").ErrorMessage);
    }

    [Fact]
    public void FixedUnionColumnsCanDetermineThatEveryEmptyWildcardHasZeroWidth()
    {
        _db.FunctionRegistry.Register(new NoRows());
        const string left = "CALL no_rows() YIELD * CALL no_rows() YIELD * RETURN *,1 AS x LIMIT 0 UNION ALL ";
        var rows = Run(left + "RETURN 2 AS other");
        Assert.Equal(new[] { "x" }, rows.ColumnNames);
        Assert.Equal(2L, Assert.Single(rows).GetInt64(0));
        Assert.False(_conn.Query(left + "RETURN 2 AS x,3 AS y").IsSuccess);
    }

    [Fact]
    public void WildcardAggregationGroupsAbsentAndExplicitNullTogether()
    {
        _db.FunctionRegistry.Register(new SparseNullRows());
        var rows = Run("CALL sparse_rows() YIELD * RETURN *,count(*) AS n UNION ALL RETURN 9 AS a,null AS b,1 AS n");
        Assert.Equal(new[] { "a", "b", "n" }, rows.ColumnNames);
        Assert.Equal(new long[] { 2, 1 }, rows.Select(r => r.GetInt64(2)));
        Assert.All(rows, r => Assert.Null(r.GetValue(1)));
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

    [Fact]
    public void FallbackWildcardWidthMustFitResolvedSchema()
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        _db.FunctionRegistry.Register(new FunctionRows("vary", args => Equals(args[0], 1L)
            ? new() { ["a"] = 10L, ["b"] = 20L } : new() { ["e"] = 30L }));
        var result = _conn.Query("UNWIND [1,2] AS k CALL { WITH k AS arg WHERE arg=2 CALL one() YIELD * RETURN * " +
            "UNION ALL WITH k AS z CALL vary(z) YIELD * RETURN * } RETURN *");
        Assert.Contains("same number of columns", result.ErrorMessage);
    }

    [Fact]
    public void FallbackWildcardMayBorrowTheNameOfAFixedColumn()
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        var rows = Run("UNWIND [1,2] AS k CALL { WITH k AS arg WHERE arg=2 CALL one() YIELD * RETURN * " +
            "UNION ALL RETURN 42 AS x,99 AS arg } RETURN *");
        Assert.Equal(new[] { "k", "arg", "v" }, rows.ColumnNames);
        Assert.Equal(new long[] { 42, 2, 42 }, rows.Select(r => r.GetInt64(1)));
        Assert.Equal(new long[] { 99, 1, 99 }, rows.Select(r => r.GetInt64(2)));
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

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("[3,1,2]")]
    public void SparseUnionFallbackUsesInvocationWidthInEitherOrder(string order)
    {
        _db.FunctionRegistry.Register(new FunctionRows("sparse", args =>
            new() { [Equals(args[0], 1L) ? "a" : "b"] = args[0] }));
        var rows = Run($"UNWIND {order} AS k CALL {{ WITH k AS arg WHERE arg<3 CALL sparse(arg) YIELD * RETURN * " +
            "UNION ALL RETURN 42 AS z,99 AS filler } RETURN * ORDER BY k,arg");
        Assert.Equal(new[] { "k", "arg", "a", "b" }, rows.ColumnNames);
        Assert.Equal(new object?[] { 1L, 99L, null, null, 99L }, rows.Select(row => row.GetValue(2)));
        Assert.Equal(new object?[] { null, null, 2L, 99L, null }, rows.Select(row => row.GetValue(3)));
    }

    [Fact]
    public void ComputedLeftUnionColumnDeletesOnlyItsProjectedNodes()
    {
        SeedThreeNodes();
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        const string call = "CALL { MATCH (a:P {id:1}) CALL one() YIELD * " +
            "RETURN CASE WHEN true THEN a ELSE null END AS sel,v UNION ALL " +
            "MATCH (b:P {id:2}),(sel:P {id:3}) RETURN b AS other,42 AS dummy } ";
        Assert.Equal(new long[] { 1, 2 }, Run(call + "RETURN sel.id").Select(row => row.GetInt64(0)));
        Assert.Equal(2L, Assert.Single(Run(call + "DELETE sel RETURN count(*)")).GetInt64(0));
        Assert.Equal(3L, Assert.Single(Run("MATCH (p:P) RETURN p.id")).GetInt64(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SortAfterLimitDoesNotExecuteUnusedWildcardSource(bool spill)
    {
        using var db = BogDatabase.CreateInMemory(new BogDatabaseOptions().WithBufferPoolSizeBytes(32 * 1024));
        using var conn = new BogConnection(db);
        db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        Assert.True(conn.Query("CREATE SEQUENCE q START 1").IsSuccess);
        var payload = spill ? new string('x', 8192) : "x";
        var rows = conn.Query("UNWIND [1,2,3] AS k CALL { WITH k AS arg WHERE arg=3 CALL one() YIELD * RETURN * " +
            $"UNION ALL WITH k AS z RETURN nextval('q') AS x,'{payload}' AS filler }} WITH k LIMIT 1 RETURN k ORDER BY k",
            new BogDbQueryMetricsOptions { CaptureExecutionMetrics = true });
        Assert.True(rows.IsSuccess, rows.ErrorMessage);
        Assert.Equal(1L, Assert.Single(rows).GetInt64(0));
        Assert.Equal(spill, rows.ExecutionMetrics!.SpillCount > 0);
        Assert.Equal(1L, Assert.Single(conn.Query("RETURN currval('q')")).GetInt64(0));
    }

    [Fact]
    public void LimitedCorrelatedStarUsesTheSameNamesAsExplicitFields()
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        const string call = "UNWIND [1,2] AS k CALL { WITH k AS arg WHERE arg=2 CALL one() YIELD * RETURN * " +
            "UNION ALL RETURN 42 AS x,99 AS filler } ";
        var star = Run(call + "RETURN * LIMIT 1");
        Assert.Equal(new[] { "k", "arg", "v" }, star.ColumnNames);
        Assert.Equal(99L, Assert.Single(star).GetInt64(2));
        Assert.Equal(99L, Assert.Single(Run(call + "WITH * LIMIT 1 RETURN v")).GetInt64(0));
        Assert.Contains("Unknown YIELD column", _conn.Query(call + "WITH * LIMIT 1 RETURN filler").ErrorMessage);
    }

    [Fact]
    public void UnionOutputDoesNotOverwriteTheResumingBranchBindings()
    {
        SeedThreeNodes();
        Run("CREATE (:P {id:4})");
        const string call = "CALL { MATCH (p:P {id:1}) RETURN 0 AS sel,p AS victim UNION ALL " +
            "MATCH (b:P {id:2}),(sel:P {id:3}),(keeper:P {id:4}) UNWIND [1,2] AS i " +
            "RETURN b AS x,CASE WHEN i=1 THEN keeper ELSE sel END AS y } ";
        Assert.Equal(new long[] { 1, 4, 3 }, Run(call + "RETURN victim.id").Select(row => row.GetInt64(0)));
        Assert.Equal(3L, Assert.Single(Run(call + "DELETE victim RETURN count(*)")).GetInt64(0));
        Assert.Equal(2L, Assert.Single(Run("MATCH (p:P) RETURN p.id")).GetInt64(0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WildcardDiscoveryDefersFallbackUntilItsRowIsConsumed(bool limit)
    {
        var one = new FunctionRows("one", _ => new() { ["v"] = 8L });
        _db.FunctionRegistry.Register(one);
        Run($"CREATE SEQUENCE q START 1 MAXVALUE {(limit ? 1 : 3)}");
        const string call = "UNWIND [1,2,3] AS k CALL { WITH k AS arg WHERE arg=3 CALL one() YIELD * RETURN * " +
            "UNION ALL WITH k AS z RETURN nextval('q') AS x,99 AS filler } ";
        var result = Run(call + (limit ? "WITH * LIMIT 1 RETURN *" : "RETURN k,arg,v"));
        Assert.Equal(new[] { "k", "arg", "v" }, result.ColumnNames);
        Assert.Equal(limit ? new long[] { 1 } : [1, 2, 3, 3], result.Select(r => r.GetInt64(1)));
        Assert.Equal(limit ? new long[] { 99 } : [99, 99, 8, 99], result.Select(r => r.GetInt64(2)));
        Assert.Equal(limit ? 1L : 3L, Assert.Single(Run("RETURN currval('q')")).GetInt64(0));
        Assert.Equal(1, one.Invocations);
    }

    [Theory]
    [InlineData("v")]
    [InlineData("filler")]
    public void WildcardDiscoverySeesEarlierCorrelatedWrites(string fallbackName)
    {
        Run("CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))");
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        var result = Run("UNWIND [1,2,3] AS k CALL { WITH k AS arg WHERE arg=3 MATCH (p:P {id:2}) " +
            "WITH arg CALL one() YIELD * RETURN * UNION ALL WITH k AS z CREATE (:P {id:z}) " +
            $"RETURN z AS a,99 AS {fallbackName} }} RETURN k,arg,v");
        Assert.Equal(new long[] { 1, 2, 3, 3 }, result.Select(row => row.GetInt64(0)));
        Assert.Equal(new long[] { 99, 99, 1, 99 }, result.Select(row => row.GetInt64(2)));
        Assert.Equal(new long[] { 1, 2, 3 }, Run("MATCH (p:P) RETURN p.id ORDER BY p.id").Select(row => row.GetInt64(0)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WildcardDiscoveryDefersLeftReturnExpressions(bool limit)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        Run($"CREATE SEQUENCE q START 1 MAXVALUE {(limit ? 1 : 4)}");
        if (limit) Run("RETURN nextval('q')");
        string fallback = limit ? "7" : "nextval('q')";
        var result = Run("UNWIND [1,2,3] AS k CALL { WITH k AS arg WHERE arg=3 CALL one() YIELD * " +
            $"RETURN *,nextval('q') AS n UNION ALL RETURN 42 AS x,99 AS filler,{fallback} AS n }} " +
            (limit ? "WITH * LIMIT 1 RETURN *" : "RETURN k,arg,v,n"));
        Assert.Equal(new[] { "k", "arg", "v", "n" }, result.ColumnNames);
        Assert.Equal(limit ? new long[] { 7 } : [1, 2, 3, 4], result.Select(row => row.GetInt64(3)));
        Assert.Equal(limit ? 1L : 4L, Assert.Single(Run("RETURN currval('q')")).GetInt64(0));
    }

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("[3,2,1]")]
    public void CorrelatedUnionUsesEarliestObservedWildcardArm(string order)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        _db.FunctionRegistry.Register(new FunctionRows("other", _ => new() { ["w"] = 1L }));
        string call = $"UNWIND {order} AS k CALL {{ WITH k AS arg WHERE arg=0 CALL one() YIELD * RETURN * " +
            "UNION ALL WITH k AS z WHERE z=3 CALL other() YIELD * RETURN * UNION ALL RETURN 42 AS x,99 AS filler } ";
        var rows = Run(call + "RETURN * ORDER BY k,arg");
        Assert.Equal(new[] { "k", "arg", "w" }, rows.ColumnNames);
        Assert.Equal(new long[] { 99, 99, 1, 99 }, Run(call + "RETURN k,arg,w ORDER BY k,arg").Select(r => r.GetInt64(2)));
        Assert.Equal(rows.ColumnNames, Run(call + "WITH * LIMIT 1 RETURN *").ColumnNames);
    }

    [Theory]
    [InlineData("RETURN DISTINCT *,nextval('q') AS n LIMIT 2")]
    [InlineData("WITH *,nextval('q') AS n LIMIT 1 RETURN *")]
    [InlineData("WITH *,nextval('q') AS n ORDER BY arg RETURN *")]
    [InlineData("WITH *,nextval('q') AS n WHERE arg=3 RETURN *")]
    [InlineData("WITH *,nextval('q') AS n WHERE arg=3 RETURN * LIMIT 2")]
    public void WildcardModifiersDeferUnconsumedExpressions(string projection)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        Run("CREATE SEQUENCE q START 1 MAXVALUE 1");
        Run("RETURN nextval('q')");
        // Identical input rows also exercise DISTINCT when its complete keys contain a volatile scalar.
        string call = "UNWIND [1,2,3] AS k CALL { WITH k AS arg WHERE arg=3 UNWIND [1,1] AS i WITH arg CALL one() YIELD * " + projection +
            " UNION ALL RETURN 42 AS x,99 AS filler,7 AS n } ";
        var result = Run(call + "WITH * LIMIT 1 RETURN *");
        Assert.Equal(new[] { "k", "arg", "v", "n" }, result.ColumnNames);
        Assert.Equal(7L, Assert.Single(result).GetInt64(3));
        Assert.Contains("maximum value", _conn.Query(call + "RETURN *").ErrorMessage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WildcardDiscoveryDefersUnimportedOuterColumns(bool limited)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        Run($"CREATE SEQUENCE q START 1 MAXVALUE {(limited ? 1 : 3)}");
        var result = Run("UNWIND [1,2,3] AS k WITH k,nextval('q') AS issued CALL { " +
            "WITH k AS arg WHERE arg=3 CALL one() YIELD * RETURN * UNION ALL RETURN 42 AS x,99 AS filler } " +
            (limited ? "WITH * LIMIT 1 RETURN *" : "RETURN k,issued,arg,v"));
        Assert.Equal(new[] { "k", "issued", "arg", "v" }, result.ColumnNames);
        Assert.Equal(limited ? new long[] { 1 } : [1, 2, 3, 3], result.Select(row => row.GetInt64(1)));
        Assert.Equal(limited ? 1L : 3L, Assert.Single(Run("RETURN currval('q')")).GetInt64(0));
    }

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("[2,1,3]")]
    public void EmptyFirstArmPreservesSparseMiddleArmFields(string order)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        _db.FunctionRegistry.Register(new FunctionRows("sparse", args => new() { [Equals(args[0], 1L) ? "a" : "b"] = args[0] }));
        string query = $"UNWIND {order} AS k CALL {{ WITH k AS p WHERE p=0 CALL one() YIELD * RETURN * " +
            "UNION ALL WITH k AS arg WHERE arg<3 CALL sparse(arg) YIELD * RETURN * UNION ALL RETURN 42 AS z,99 AS filler } ";
        var rows = Run(query + "RETURN k,p,a,b ORDER BY k,p");
        Assert.Equal(new object?[] { 1L, 99L, null, null }, rows.Take(4).Select(row => row.GetValue(2)));
        Assert.Equal(new object?[] { null, null, 2L, 99L }, rows.Take(4).Select(row => row.GetValue(3)));
        Assert.Contains("a", Run(query + "RETURN *").ColumnNames);
        Assert.Contains("b", Run(query + "RETURN *").ColumnNames);
    }

    [Fact]
    public void WildcardImportsPreserveSequenceOrderAcrossColumns()
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        Run("CREATE SEQUENCE q START 1");
        var rows = Run("UNWIND [1,2,3] AS k WITH k,nextval('q') AS a,nextval('q') AS b " +
            "CALL { WITH k AS arg,b AS b2 WHERE arg=3 CALL one() YIELD * RETURN * " +
            "UNION ALL RETURN 42 AS x,40 AS b2,99 AS filler } RETURN v,k,a,b");
        Assert.Equal(new long[] { 1,3,5,5 }, rows.Select(row => row.GetInt64(2)));
        Assert.Equal(new long[] { 2,4,6,6 }, rows.Select(row => row.GetInt64(3)));
    }

    [Theory]
    [InlineData("WHERE k > 0")]
    [InlineData("LIMIT 3")]
    [InlineData("SKIP 0")]
    [InlineData("WITH k,issued + 1 AS adjusted")]
    [InlineData("WITH k + 0 AS k,issued + 1 AS adjusted")]
    public void OuterModifiersDeferUnusedSequenceValues(string modifier)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        Run("CREATE SEQUENCE q START 1 MAXVALUE 1");
        var rows = Run($"UNWIND [1,2,3] AS k WITH k,nextval('q') AS issued {modifier} " +
            "CALL { WITH k AS arg WHERE arg=3 CALL one() YIELD * RETURN * " +
            "UNION ALL RETURN 42 AS x,99 AS filler } WITH * LIMIT 1 RETURN *");
        Assert.Equal(modifier.StartsWith("WITH") ? 2L : 1L, Assert.Single(rows).GetInt64(1));
        Assert.Equal(1L, Assert.Single(Run("RETURN currval('q')")).GetInt64(0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OuterRejectedRowsAdvanceSequencesInConsumptionOrder(bool limited)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        Run($"CREATE SEQUENCE q START 1 MAXVALUE {(limited ? 1 : 4)}");
        var result = Run("UNWIND [1,2,3,4] AS k WITH k,nextval('q') AS issued WHERE k<>3 " +
            "CALL { WITH k AS arg WHERE arg=4 CALL one() YIELD * RETURN * UNION ALL RETURN 42 AS x,99 AS filler } " +
            (limited ? "WITH * LIMIT 1 " : "") + "RETURN v,k,issued");
        Assert.Equal(limited ? new long[] { 1 } : [1, 2, 4, 4], result.Select(r => r.GetInt64(2)));
    }

    [Theory]
    [InlineData("WITH abs(k) AS k,nextval('q') AS issued")]
    [InlineData("WITH k,nextval('q') AS issued WHERE lower('Y')='y'")]
    [InlineData("WITH k,nextval('q') AS issued WHERE abs(k)>0")]
    [InlineData("WITH k,nextval('q') AS issued WITH DISTINCT k,issued")]
    public void OuterWildcardDiscoveryUsesKnownProjectionKeys(string projection)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        Run("CREATE SEQUENCE q START 1 MAXVALUE 1");
        var rows = Run($"UNWIND [1,2,3] AS k {projection} CALL {{ WITH k AS arg WHERE arg=3 " +
            "CALL one() YIELD * RETURN * UNION ALL RETURN 42 AS x,99 AS filler } WITH * LIMIT 1 RETURN *");
        Assert.Equal(new[] { "k", "issued", "arg", "v" }, rows.ColumnNames);
        Assert.Equal(1L, Assert.Single(rows).GetInt64(1));
        Assert.Equal(1L, Assert.Single(Run("RETURN currval('q')")).GetInt64(0));
    }

    [Fact]
    public void OuterDistinctResolvesTiedDeferredKeysInOrder()
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        Run("CREATE SEQUENCE q START 1");
        var rows = Run("UNWIND [1,2,2,3] AS k WITH k,nextval('q') AS issued WITH DISTINCT k,issued " +
            "CALL { WITH k AS arg WHERE arg=3 CALL one() YIELD * RETURN * UNION ALL RETURN 42 AS x,99 AS filler } RETURN v,k,issued");
        Assert.Equal(new long[] { 1, 2, 3, 4, 4 }, rows.Select(row => row.GetInt64(2)));
    }

    [Theory]
    [InlineData("WITH CAST(k AS INT64) AS k,nextval(SEQ) AS issued")]
    [InlineData("WITH CASE WHEN k>0 THEN k ELSE 0 END AS k,nextval(SEQ) AS issued")]
    [InlineData("WITH CASE k WHEN 0 THEN 0 ELSE k END AS k,nextval(SEQ) AS issued")]
    [InlineData("WITH k,nextval(SEQ) AS issued WHERE k IN [1,2,3]")]
    [InlineData("WITH k,nextval(SEQ) AS issued WITH DISTINCT k,issued")]
    public void BoundedWildcardMatchesExplicitYieldWithOneSequenceValue(string projection)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        long[] FirstRow(string sequence, string yield)
        {
            Run($"CREATE SEQUENCE {sequence} START 1 MAXVALUE 1");
            var rows = Run($"UNWIND [1,2,2,3] AS k {projection.Replace("SEQ", $"'{sequence}'")} " +
                $"CALL {{ WITH k AS arg WHERE arg=3 CALL one() {yield} UNION ALL RETURN 42 AS x,99 AS filler }} " +
                "WITH * LIMIT 1 RETURN *");
            Assert.Equal(new[] { "k", "issued", "arg", "v" }, rows.ColumnNames);
            Assert.Equal(1L, Assert.Single(Run($"RETURN currval('{sequence}')")).GetInt64(0));
            var row = Assert.Single(rows);
            return Enumerable.Range(0, row.Count).Select(i => row.GetInt64(i)).ToArray();
        }
        Assert.Equal(FirstRow("explicit_seq", "YIELD v RETURN arg,v"), FirstRow("wild_seq", "YIELD * RETURN *"));
    }

    [Theory]
    [InlineData("nextval", "UNION ALL", "", 5)]
    [InlineData("currval", "UNION ALL", "", 4)]
    [InlineData("nextval", "UNION", "WITH k,issued + 0 AS issued", 5)]
    [InlineData("nextval", "UNION ALL", "WITH k,issued WHERE k<>2", 3)]
    public void DistinctWildcardPreservesSequenceObservationsAndMultiplicity(string function, string union, string modifier, int count)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        (long, long, long, long)[] Read(string sequence, string yield)
        {
            Run($"CREATE SEQUENCE {sequence} START 1");
            if (function == "currval") Run($"RETURN nextval('{sequence}')");
            var rows = Run($"UNWIND [1,2,2,3] AS k WITH k,{function}('{sequence}') AS issued WITH DISTINCT k,issued {modifier} " +
                $"CALL {{ WITH k AS arg WHERE arg=3 CALL one() {yield} {union} RETURN 42 AS x,99 AS filler }} " +
                $"RETURN v,k,issued,currval('{sequence}') AS observed");
            return rows.Select(row => (row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3))).ToArray();
        }
        var expected = Read("explicit_seq", "YIELD v RETURN arg,v");
        Assert.Equal(count, expected.Length);
        Assert.Equal(1L, expected[0].Item4);
        Assert.Equal(expected, Read("wild_seq", "YIELD * RETURN *"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BoundedWildcardFiltersObserveSequenceAfterProjection(bool limit)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        Run("CREATE SEQUENCE q START 1");
        var rows = Run("UNWIND [1,2] AS k CALL { WITH k AS arg WHERE arg=2 CALL one() YIELD * " +
            "WITH *,nextval('q') AS n WHERE currval('q')=1 RETURN * LIMIT 2 " +
            "UNION ALL RETURN 42 AS x,99 AS filler,7 AS n } " + (limit ? "WITH * LIMIT 1 RETURN v,n" : "RETURN v,n"));
        Assert.Equal(limit ? new long[] { 7 } : [7,1,7], rows.Select(row => row.GetInt64(1)));
        if (limit) Assert.False(_conn.Query("RETURN currval('q')").IsSuccess);
    }

    [Fact]
    public void WildcardDiscoveryHonorsDistinctLimitInTheLeftArm()
    {
        _db.FunctionRegistry.Register(new FunctionRows("vary", args =>
            new() { [Equals(args[0], 3L) ? "unreachable" : "v"] = args[0] }));
        var result = Run("UNWIND [1,2] AS k CALL { WITH k AS arg WHERE arg=2 UNWIND [1,1,2,3] AS i " +
            "CALL vary(i) YIELD * RETURN DISTINCT * LIMIT 2 UNION ALL RETURN 42 AS x,7 AS y,99 AS filler } " +
            "RETURN k,arg,v");
        Assert.Equal(new long[] { 99, 1, 2, 99 }, result.Select(row => row.GetInt64(2)));
    }

    [Theory]
    [InlineData("UNION ALL")]
    [InlineData("UNION")]
    public void EnclosingUnionPreservesLimitedLeftWildcardNames(string union)
    {
        _db.FunctionRegistry.Register(new FunctionRows("one", _ => new() { ["v"] = 1L }));
        var result = Run("UNWIND [1,2,3] AS k CALL { WITH k AS arg WHERE arg=3 CALL one() YIELD * RETURN * " +
            $"UNION ALL RETURN 42 AS x,99 AS filler }} RETURN * LIMIT 1 {union} RETURN 0 AS x,0 AS y,0 AS z LIMIT 0");
        Assert.Equal(new[] { "k", "arg", "v" }, result.ColumnNames);
        Assert.Equal(99L, Assert.Single(result).GetInt64(2));
    }

    [Fact]
    public void SpilledSortRestoresCorrelatedUnionWildcardFields()
    {
        using var db = BogDatabase.CreateInMemory(new BogDatabaseOptions().WithBufferPoolSizeBytes(32 * 1024));
        using var conn = new BogConnection(db);
        string payload = new string('x', 8192);
        db.FunctionRegistry.Register(new FunctionRows("wide", _ => new() { ["v"] = payload }));
        var result = conn.Query("UNWIND [1,2] AS k CALL { WITH k AS arg WHERE arg=2 CALL wide() YIELD * RETURN * " +
            "UNION ALL RETURN 42 AS z,99 AS filler } RETURN * ORDER BY k,arg",
            new BogDbQueryMetricsOptions { CaptureExecutionMetrics = true });
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.True(result.ExecutionMetrics!.SpillCount > 0);
        Assert.Equal(new[] { "k", "arg", "v" }, result.ColumnNames);
        Assert.Equal(new object?[] { 99L, payload, 99L }, result.Select(row => row.GetValue(2)));
    }

    [Fact]
    public void OptionalMatchPreservesTheScalarReboundInsideACorrelatedCall()
    {
        SeedThreeNodes();
        var rows = Run("UNWIND [1,2] AS k CALL { WITH k AS arg UNWIND [7,8] AS k " +
            "OPTIONAL MATCH (q:P {id:1}) RETURN k AS local,q.id AS matched } RETURN local,matched");
        Assert.Equal(new long[] { 7, 8, 7, 8 }, rows.Select(r => r.GetInt64(0)));
        Assert.All(rows, row => Assert.Equal(1L, row.GetInt64(1)));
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
