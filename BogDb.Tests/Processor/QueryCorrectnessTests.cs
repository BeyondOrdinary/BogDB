using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Processor;

/// <summary>
/// Regressions for query results that were wrong without an error: simple CASE, unknown functions,
/// shortest-path semantics, path functions and INT64 arithmetic.
/// </summary>
public class QueryCorrectnessTests
{
    // 1→2→3→4→5→6 weighs 5 in five hops; 1→4→5→6 weighs 7 in three.
    private static BogConnection Chain(BogDatabase db)
    {
        var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE P(id INT64 PRIMARY KEY, age INT64)").ThrowIfFailed();
        c.Query("CREATE REL TABLE K(FROM P TO P, w DOUBLE)").ThrowIfFailed();
        c.Query("UNWIND range(1, 6) AS i CREATE (:P {id: i, age: 20 + i})").ThrowIfFailed();
        c.Query("UNWIND [[1,2,1.0],[2,3,1.0],[3,4,1.0],[1,4,5.0],[4,5,1.0],[5,6,1.0]] AS e " +
                "MATCH (a:P {id: e[1]}), (b:P {id: e[2]}) CREATE (a)-[:K {w: e[3]}]->(b)").ThrowIfFailed();
        return c;
    }

    private static List<object?[]> Rows(BogConnection c, string query)
    {
        var result = c.Query(query);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        var rows = new List<object?[]>();
        while (result.HasNext())
        {
            var row = result.GetNext();
            rows.Add(Enumerable.Range(0, row.Count).Select(row.GetValue).ToArray());
        }
        return rows;
    }

    private static object? Single(BogConnection c, string query) => Rows(c, query).Single()[0];

    private static string Error(BogConnection c, string query)
    {
        var result = c.Query(query);
        Assert.False(result.IsSuccess, $"Expected '{query}' to fail.");
        return result.ErrorMessage!;
    }

    private static object?[] Items(object? list) => ((System.Collections.IEnumerable)list!).Cast<object?>().ToArray();

    [Fact]
    public void SimpleCaseComparesTheSubjectWithEachWhen()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = Chain(db);

        Assert.Equal(new object?[] { "even", "one", null }, Rows(c,
            "RETURN CASE 2 % 2 WHEN 0 THEN 'even' ELSE 'odd' END, CASE 1 WHEN 1 THEN 'one' END, CASE 'a' WHEN 'b' THEN 'B' END").Single());
        Assert.Equal(new object?[] { "odd", "even", "odd" }, Rows(c,
            "MATCH (p:P) RETURN CASE p.age % 2 WHEN 0 THEN 'even' ELSE 'odd' END ORDER BY p.age LIMIT 3").Select(r => r[0]));
        Assert.Equal("big", Single(c, "RETURN CASE WHEN 5 > 3 THEN 'big' ELSE 'small' END"));
    }

    [Fact]
    public void UnknownFunctionsAreErrors()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = Chain(db);

        Assert.Contains("NO_SUCH_FUNCTION does not exist", Error(c, "RETURN no_such_function(1)"));
        Assert.Contains("NO_SUCH_AGGREGATE does not exist", Error(c, "MATCH (p:P) RETURN no_such_aggregate(p.age)"));
    }

    [Fact]
    public void StandardDeviationAndVarianceAggregate()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = Chain(db);

        // Ages 21..26: the squared deviations sum to 17.5.
        var row = Rows(c, "MATCH (p:P) RETURN stddev_samp(p.age), stddev_pop(p.age), var_samp(p.age), var_pop(p.age)").Single();
        Assert.Equal(Math.Sqrt(3.5), (double)row[0]!, 9);
        Assert.Equal(Math.Sqrt(17.5 / 6), (double)row[1]!, 9);
        Assert.Equal(3.5, (double)row[2]!, 9);
        Assert.Equal(17.5 / 6, (double)row[3]!, 9);
        Assert.Null(Single(c, "MATCH (p:P {id: 1}) RETURN stddev_samp(p.age)"));
        Assert.Equal(new object?[] { 0L, 1L }, Rows(c,
            "MATCH (p:P) RETURN p.age % 2 AS k, var_pop(p.age) AS v ORDER BY k").Select(r => r[0]));
    }

    [Fact]
    public void ShortestKeepsOnePathOfTheFewestHopsPerDestination()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = Chain(db);

        Assert.Equal(new object?[] { 3L }, Rows(c,
            "MATCH p = (a:P {id: 1})-[:K* SHORTEST 1..5]->(b:P {id: 6}) RETURN length(p)").Select(r => r[0]));
        Assert.Equal(new object?[] { 3L }, Rows(c,
            "MATCH p = (a:P {id: 1})-[:K* ALL SHORTEST 1..5]->(b:P {id: 6}) RETURN length(p)").Select(r => r[0]));
        var perDestination = Rows(c, "MATCH p = (a:P {id: 1})-[:K* SHORTEST 1..5]->(b:P) RETURN b.id, length(p) ORDER BY b.id");
        Assert.Equal(new[] { "2:1", "3:2", "4:1", "5:2", "6:3" }, perDestination.Select(r => $"{r[0]}:{r[1]}"));
        // A diamond: 1→2→3 and 1→7→3 are both two hops.
        c.Query("CREATE (:P {id: 7, age: 27})").ThrowIfFailed();
        c.Query("MATCH (a:P {id: 1}), (b:P {id: 7}) CREATE (a)-[:K {w: 1.0}]->(b)").ThrowIfFailed();
        c.Query("MATCH (a:P {id: 7}), (b:P {id: 3}) CREATE (a)-[:K {w: 1.0}]->(b)").ThrowIfFailed();
        Assert.Equal(new[] { "1,2,3", "1,7,3" }, Rows(c,
            "MATCH p = (a:P {id: 1})-[:K* ALL SHORTEST 1..5]->(b:P {id: 3}) RETURN properties(nodes(p), 'id')")
            .Select(r => string.Join(",", Items(r[0]))).Order());
        Assert.Single(Rows(c, "MATCH p = (a:P {id: 1})-[:K* SHORTEST 1..5]->(b:P {id: 3}) RETURN length(p)"));
    }

    [Fact]
    public void WeightedShortestMinimisesTheWeightSum()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = Chain(db);

        var row = Rows(c, "MATCH p = (a:P {id: 1})-[e:K* WSHORTEST(w) 1..5]->(b:P {id: 6}) " +
                          "RETURN length(p), cost(p), cost(e), properties(nodes(p), 'id')").Single();
        Assert.Equal(5L, row[0]);
        Assert.Equal(5.0, row[1]);
        Assert.Equal(5.0, row[2]);
        Assert.Equal(new object?[] { 1L, 2L, 3L, 4L, 5L, 6L }, Items(row[3]));
        Assert.Contains("non-negative", Error(c,
            "MATCH (a:P {id: 5})-[r:K]->() SET r.w = -1.0 WITH 1 AS x " +
            "MATCH p = (a:P {id: 1})-[:K* WSHORTEST(w) 1..5]->(b:P {id: 6}) RETURN cost(p)"));
    }

    [Fact]
    public void TrailRepeatsNodesButNotRelationships()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = Chain(db);
        c.Query("MATCH (a:P {id: 3}), (b:P {id: 1}) CREATE (a)-[:K {w: 1.0}]->(b)").ThrowIfFailed();

        // 1→2→3→1 returns to its start: a trail, but not acyclic.
        Assert.Equal(new object?[] { 1L }, Rows(c,
            "MATCH p = (a:P {id: 1})-[:K* TRAIL 3..3]->(b:P {id: 1}) RETURN count(*)").Select(r => r[0]));
        Assert.Equal(new object?[] { 0L }, Rows(c,
            "MATCH p = (a:P {id: 1})-[:K* ACYCLIC 3..3]->(b:P {id: 1}) RETURN count(*)").Select(r => r[0]));
    }

    [Fact]
    public void PathFunctionsReturnNodesAndRelationships()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = Chain(db);

        const string path = "MATCH p = (a:P {id: 1})-[:K*3..3]->(b:P {id: 6}) ";
        Assert.Equal(new object?[] { 21L, 24L, 25L, 26L }, Rows(c, path + "UNWIND nodes(p) AS n RETURN n.age").Select(r => r[0]));
        var row = Rows(c, path + "RETURN properties(nodes(p), 'age'), properties(rels(p), 'w'), " +
                                 "list_transform(nodes(p), n -> n.id), label(rels(p)[1])").Single();
        Assert.Equal(new object?[] { 21L, 24L, 25L, 26L }, Items(row[0]));
        Assert.Equal(new object?[] { 5.0, 1.0, 1.0 }, Items(row[1]));
        Assert.Equal(new object?[] { 1L, 4L, 5L, 6L }, Items(row[2]));
        Assert.Equal("K", row[3]);

        var hop = Rows(c, "MATCH p = (a:P {id: 1})-[:K]->(b:P {id: 2}) RETURN properties(nodes(p), 'age'), properties(rels(p), 'w')").Single();
        Assert.Equal(new object?[] { 21L, 22L }, Items(hop[0]));
        Assert.Equal(new object?[] { 1.0 }, Items(hop[1]));
        Assert.True((bool)Single(c, path + "RETURN is_acyclic(p) AND is_trail(p)")!);
    }

    [Fact]
    public void Int64ArithmeticReportsOverflowAndDivisionByZero()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = Chain(db);

        Assert.Contains("not within INT64 range", Error(c, "RETURN 9223372036854775807 + 1"));
        Assert.Contains("not within INT64 range", Error(c, "RETURN 3000000000 * 4000000000"));
        Assert.Contains("Divide by zero", Error(c, "RETURN 1 / 0"));
        Assert.Contains("Modulo by zero", Error(c, "RETURN 5 % 0"));
        Assert.Contains("not within INT64 range", Error(c, "MATCH (p:P {id: 1}) RETURN 9223372036854775807 + p.id"));
        Assert.Contains("Divide by zero", Error(c, "MATCH (p:P {id: 1}) RETURN p.age / (p.id - 1)"));

        Assert.Equal(double.PositiveInfinity, Single(c, "RETURN 1.0 / 0"));
        Assert.Equal(-3L, Single(c, "RETURN -7 / 2"));
        Assert.Equal(9223372036854775807L, Single(c, "RETURN 9223372036854775806 + 1"));
    }

    private static BogConnection WeightedGraph(BogDatabase db, params (int From, int To, long Weight)[] edges)
    {
        var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE N(id INT64 PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE REL TABLE R(FROM N TO N, w INT64)").ThrowIfFailed();
        foreach (var id in edges.SelectMany(edge => new[] { edge.From, edge.To }).Distinct())
            c.Query($"CREATE (:N {{id:{id}}})").ThrowIfFailed();
        foreach (var (from, to, weight) in edges)
            c.Query($"MATCH (a:N {{id:{from}}}), (b:N {{id:{to}}}) CREATE (a)-[:R {{w:{weight}}}]->(b)").ThrowIfFailed();
        return c;
    }

    [Fact]
    public void UndirectedTrailCannotReuseOneRelationshipInReverse()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db, (1, 2, 5));
        Assert.Equal(0L, Single(c, "MATCH p=(a:N {id:1})-[:R* TRAIL 2..2]-(b:N {id:1}) RETURN count(*)"));
    }

    [Theory]
    [InlineData("WSHORTEST")]
    [InlineData("ALL WSHORTEST")]
    public void WeightedShortestRetainsThePrefixWithEnoughRemainingHops(string kind)
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db, (1, 2, 1), (2, 3, 1), (1, 3, 5), (3, 4, 1));
        Assert.Equal(6L, Single(c, $"MATCH p=(a:N {{id:1}})-[:R* {kind}(w) 1..2]->(b:N {{id:4}}) RETURN cost(p)"));
    }

    [Theory]
    [InlineData("SHORTEST", 1)]
    [InlineData("ALL SHORTEST", 2)]
    [InlineData("WSHORTEST(w)", 1)]
    [InlineData("ALL WSHORTEST(w)", 1)]
    public void OneHopPatternsHonorTheirPathType(string kind, int expected)
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db, (1, 2, 5), (1, 2, 2));
        var rows = Rows(c, $"MATCH p=(a:N {{id:1}})-[:R* {kind} 1..1]->(b:N) RETURN cost(p)");
        Assert.Equal(expected, rows.Count);
        if (kind.Contains("WSHORTEST"))
            Assert.Equal(2L, rows.Single()[0]);
    }

    [Fact]
    public void CaseEvaluatesOnlyTheSelectedBranch()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE SEQUENCE s START 1").ThrowIfFailed();
        Assert.Equal(7L, Single(c, "UNWIND [0] AS x RETURN CASE x WHEN 1 THEN nextval('s') ELSE 7 END"));
        Assert.Equal(1L, Single(c, "RETURN nextval('s')"));
        Assert.Equal(7L, Single(c, "UNWIND [0] AS x RETURN CASE WHEN x=1 THEN 1/x ELSE 7 END"));
        Assert.Equal(7L, Single(c, "RETURN CASE WHEN true THEN 7 ELSE 1/0 END"));
        Assert.Contains("Divide by zero", Error(c, "RETURN CASE WHEN true THEN 1/0 ELSE 7 END"));
    }

    [Fact]
    public void AllWeightedShortestReturnsZeroWeightTiesWithoutCycling()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db, (1, 2, 1), (1, 3, 1), (3, 2, 0), (2, 3, 0));
        Assert.Equal(new object?[] { 1L, 2L }, Rows(c,
            "MATCH p=(a:N {id:1})-[:R* ALL WSHORTEST(w)]->(b:N {id:2}) RETURN length(p) AS n ORDER BY n")
            .Select(row => row[0]));
    }

    [Fact]
    public void WeightedShortestChecksEdgesToAlreadyReachedNodes()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db, (1, 2, 1), (1, 3, 2), (3, 2, -5));
        Assert.Contains("non-negative", Error(c,
            "MATCH p=(a:N {id:1})-[:R* WSHORTEST(w) 1..3]->(b:N {id:2}) RETURN cost(p)"));
    }

    [Theory]
    [InlineData("WSHORTEST")]
    [InlineData("ALL WSHORTEST")]
    public void LargeIntegralWeightsRemainDistinct(string kind)
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db, (1, 2, 9007199254740993), (1, 2, 9007199254740992), (2, 3, 1));
        var row = Rows(c, $"MATCH p=(a:N {{id:1}})-[:R* {kind}(w) 1..3]->(b:N {{id:3}}) " +
            "RETURN cost(p), properties(rels(p),'w')").Single();
        Assert.Equal(9007199254740993L, row[0]);
        Assert.Equal(new object?[] { 9007199254740992L, 1L }, Items(row[1]));
    }

    [Fact]
    public void PathPredicatesUseQualifiedNodesAndRelationshipRows()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db, (1, 2, 1), (1, 2, 1));
        c.Query("CREATE NODE TABLE B(id INT64 PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE REL TABLE S(FROM N TO B)").ThrowIfFailed();
        c.Query("CREATE (:B {id:1})").ThrowIfFailed();
        c.Query("MATCH (a:N {id:1}),(b:B {id:1}) CREATE (a)-[:S]->(b)").ThrowIfFailed();
        foreach (var pattern in new[] { ":S", ":S* ACYCLIC 1..2" })
            Assert.Equal(true, Single(c, $"MATCH p=(a:N)-[{pattern}]->(b:B) RETURN is_acyclic(p)"));
        var rows = Rows(c, "MATCH p=(a:N {id:1})-[:R* TRAIL 2..2]-(b:N {id:1}) RETURN is_trail(p), is_acyclic(p)");
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(new object?[] { true, false }, row));
    }

    [Theory]
    [InlineData(":R")]
    [InlineData(":R*1..2")]
    public void PathRelationshipsPreserveParallelEdgeIdentity(string pattern)
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db, (1, 2, 5), (1, 2, 5));
        Assert.Equal(2L, Single(c, $"MATCH p=(a:N {{id:1}})-[{pattern}]->(b:N) UNWIND rels(p) AS r RETURN count(DISTINCT r)"));
    }

    [Theory]
    [InlineData(":R")]
    [InlineData(":R*1..2")]
    public void DeletingAnUnwoundRelationshipKeepsItsParallelSibling(string pattern)
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db, (1, 2, 5), (1, 2, 8));
        c.Query($"MATCH p=(a:N {{id:1}})-[{pattern}]->(b:N) UNWIND rels(p) AS r " +
                "WITH r WHERE r.w = 8 DELETE r").ThrowIfFailed();
        Assert.Equal(5L, Single(c, "MATCH ()-[r:R]->() RETURN r.w"));
        c.Query("MATCH p=()-[:R]->() UNWIND rels(p) AS r DELETE r").ThrowIfFailed();
        Assert.Equal(0L, Single(c, "MATCH ()-[r:R]->() RETURN count(r)"));
    }

    [Fact]
    public void AllWeightedShortestStreamsDenseTiesAndHonorsTheDestination()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db);
        c.Query("UNWIND range(1,9) AS i CREATE (:N {id:i})").ThrowIfFailed();
        c.Query("MATCH (a:N),(b:N) WHERE a.id <> b.id CREATE (a)-[:R {w:0}]->(b)").ThrowIfFailed();

        const string match = "MATCH p=(a:N {id:1})-[:R* ALL WSHORTEST(w) 1..5]->(b:N {id:9}) ";
        const string first = match + "RETURN cost(p) LIMIT 1";
        Assert.Equal(0L, Single(c, first));
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, Single(c, first));
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        // Retaining every equal-cost prefix before LIMIT used over 25 MiB for this graph.
        Assert.True(bytes < 8 * 1024 * 1024, $"First path allocated {bytes:N0} bytes.");
        // Choose and order zero to four intermediate vertices from the seven available.
        Assert.Equal(1100L, Single(c, match + "RETURN count(*)"));
    }

    [Fact]
    public void AllWeightedShortestKeepsTiesCreatedByFloatingPointAddition()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db);
        c.Query("UNWIND range(1,4) AS i CREATE (:N {id:i})").ThrowIfFailed();
        c.Query("CREATE REL TABLE D(FROM N TO N,w DOUBLE)").ThrowIfFailed();
        c.Query("UNWIND [[1,2,3.0],[1,3,1.0],[3,2,1.0],[2,4,1e20]] AS e " +
                "MATCH (a:N {id:e[1]}),(b:N {id:e[2]}) CREATE (a)-[:D {w:e[3]}]->(b)").ThrowIfFailed();
        var rows = Rows(c, "MATCH p=(a:N {id:1})-[:D* ALL WSHORTEST(w) 1..3]->(b:N {id:4}) " +
            "RETURN length(p) AS hops, cost(p) ORDER BY hops");
        Assert.Equal(new object?[] { 2L, 3L }, rows.Select(row => row[0]));
        Assert.All(rows, row => Assert.Equal(1e20, row[1]));
    }

    [Theory]
    [InlineData("WSHORTEST")]
    [InlineData("ALL WSHORTEST")]
    public void MixedWeightTypesRetainTheirAdditionSemantics(string kind)
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db, (1, 2, 9007199254740992), (2, 3, 1));
        c.Query("CREATE REL TABLE D(FROM N TO N,w DOUBLE)").ThrowIfFailed();
        c.Query("MATCH (a:N {id:1}),(b:N {id:2}) CREATE (a)-[:D {w:9007199254740992.0}]->(b)").ThrowIfFailed();
        Assert.Equal(9007199254740992.0, Single(c,
            $"MATCH p=(a:N {{id:1}})-[:R|D* {kind}(w) 1..2]->(b:N {{id:3}}) RETURN cost(p)"));
    }

    [Fact]
    public void MinimumHopsPreservesTiesAcrossDistinctSimplePrefixes()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db, (1, 4, 0), (1, 2, 1), (1, 3, 1), (2, 4, 0), (3, 4, 0), (4, 2, 0));
        var rows = Rows(c, "MATCH p=(a:N {id:1})-[:R* ALL WSHORTEST(w) 2..4]->(b:N {id:4}) " +
            "RETURN properties(nodes(p),'id'), cost(p)");
        Assert.Equal(new[] { "1,2,4", "1,3,4" },
            rows.Select(row => string.Join(",", Items(row[0]))).OrderBy(path => path));
        Assert.All(rows, row => Assert.Equal(1L, row[1]));
    }

    [Theory]
    [InlineData("SHORTEST 0..3")]
    [InlineData("ALL SHORTEST 2..3")]
    public void UnweightedShortestRejectsUnsupportedLowerBoundsAtBindTime(string pattern)
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = WeightedGraph(db);
        Assert.Contains("must be 1", Error(c, $"MATCH p=(a:N)-[:R* {pattern}]->(b:N) RETURN p"));
    }

    [Fact]
    public void VarianceOfAdjacentLargeIntegersIsTranslationInvariant()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        var row = Rows(c, "UNWIND [9007199254740992,9007199254740993] AS x " +
            "RETURN var_pop(x), var_samp(x), stddev_pop(x), stddev_samp(x)").Single();
        Assert.Equal(new object?[] { 0.25, 0.5, 0.5, Math.Sqrt(0.5) }, row);
    }

    [Fact]
    public void IntegersWrittenToDoubleColumnsAreStoredAsDoubles()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE N(id INT64 PRIMARY KEY, d DOUBLE)").ThrowIfFailed();
        c.Query("CREATE REL TABLE R(FROM N TO N, w DOUBLE)").ThrowIfFailed();
        c.Query("CREATE (:N {id: 1, d: 0.5}), (:N {id: 2, d: 3}), (:N {id: 3, d: 0})").ThrowIfFailed();
        c.Query("MATCH (a:N {id: 1}), (b:N {id: 2}) CREATE (a)-[:R {w: 0.5}]->(b)").ThrowIfFailed();
        c.Query("MATCH (a:N {id: 2}), (b:N {id: 3}) CREATE (a)-[:R {w: 2}]->(b)").ThrowIfFailed();
        c.Query("MATCH (n:N {id: 1}) SET n.d = 7").ThrowIfFailed();

        Assert.Equal(new object?[] { 0.0, 3.0, 7.0 }, Rows(c, "MATCH (n:N) RETURN n.d ORDER BY n.d").Select(r => r[0]));
        Assert.Equal(new object?[] { 0.5, 2.0 }, Rows(c, "MATCH ()-[r:R]->() RETURN r.w ORDER BY r.w").Select(r => r[0]));
        Assert.Equal(2.5, Single(c, "MATCH p = (a:N {id: 1})-[:R* WSHORTEST(w)]->(b:N {id: 3}) RETURN cost(p)"));
    }
}
