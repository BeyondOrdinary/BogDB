using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Processor;

/// <summary>
/// A MATCH whose pattern reads variables bound by earlier clauses (UNWIND/WITH aliases, nodes
/// from an earlier MATCH, or another part of the same MATCH) is evaluated once per outer row.
/// Regression: the pattern was joined to the earlier clauses and evaluated once, so its inline
/// properties and pushed-down WHERE read whatever row happened to be bound. Reads returned no
/// rows or the last row's nodes, and `UNWIND ... MATCH ... CREATE` attached every relationship
/// to the last row's endpoints.
/// </summary>
public sealed class CorrelatedMatchTests : IDisposable
{
    private readonly BogDatabase _db = BogDatabase.CreateInMemory();
    private readonly BogConnection _conn;

    public CorrelatedMatchTests()
    {
        _conn = new BogConnection(_db);
        Rows("CREATE NODE TABLE N (id INT64, PRIMARY KEY(id))");
        Rows("CREATE REL TABLE R (FROM N TO N, w INT64)");
        Rows("CREATE (:N {id: 1}), (:N {id: 2}), (:N {id: 3}), (:N {id: 4})");
    }

    public void Dispose()
    {
        _conn.Dispose();
        _db.Dispose();
    }

    private List<Dictionary<string, object?>> Rows(string query, IReadOnlyDictionary<string, object?>? parameters = null, BogConnection? conn = null)
    {
        var result = (conn ?? _conn).Query(query, parameters);
        Assert.True(result.IsSuccess, $"{query}\n{result.ErrorMessage}");
        var rows = new List<Dictionary<string, object?>>();
        while (result.HasNext())
            rows.Add(result.GetNext().GetAsDictionary());
        return rows;
    }

    // GetAsDictionary() reports a null value as "", so both read as "null" here.
    private static string[] Pairs(IEnumerable<Dictionary<string, object?>> rows, params string[] columns)
        => rows.Select(r => string.Join(",", columns.Select(c => r[c] is null or "" ? "null" : r[c]!.ToString()))).ToArray();

    private string[] Edges(BogConnection? conn = null)
        => Pairs(Rows("MATCH (a:N)-[r:R]->(b:N) RETURN a.id AS f, b.id AS t, r.w AS w ORDER BY w, f", conn: conn), "f", "t", "w");

    private void AddChain()
    {
        Rows("MATCH (a:N {id: 1}), (b:N {id: 2}) CREATE (a)-[:R {w: 12}]->(b)");
        Rows("MATCH (a:N {id: 2}), (b:N {id: 3}) CREATE (a)-[:R {w: 23}]->(b)");
    }

    // ── Reads ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("UNWIND [1, 2, 3] AS i MATCH (a:N {id: i}) RETURN i, a.id AS a")]
    [InlineData("UNWIND [1, 2, 3] AS i MATCH (a:N) WHERE a.id = i RETURN i, a.id AS a")]
    [InlineData("UNWIND [1, 2, 3] AS i WITH i MATCH (a:N {id: i}) RETURN i, a.id AS a")]
    public void Unwind_ThenMatchOnOneNode_FindsEachRowsNode(string query)
    {
        Assert.Equal(new[] { "1,1", "2,2", "3,3" }, Pairs(Rows(query + " ORDER BY i"), "i", "a"));
    }

    [Fact]
    public void Unwind_ThenMatchOnTwoNodes_PairsEachRowsNodes()
    {
        var rows = Rows("UNWIND [1, 2, 3] AS i MATCH (a:N {id: i}), (b:N {id: i + 1}) RETURN i, a.id AS a, b.id AS b ORDER BY i");
        Assert.Equal(new[] { "1,1,2", "2,2,3", "3,3,4" }, Pairs(rows, "i", "a", "b"));
    }

    [Fact]
    public void Unwind_KeepsDuplicatesAndDropsMisses()
    {
        Assert.Equal(new[] { "1", "1", "2" }, Pairs(Rows("UNWIND [1, 1, 2, 9] AS i MATCH (a:N {id: i}) RETURN a.id AS a ORDER BY a"), "a"));
    }

    [Fact]
    public void Unwind_ThenMatchAPath_ExpandsFromEachRowsNode()
    {
        AddChain();
        var rows = Rows("UNWIND [1, 2] AS i MATCH (a:N {id: i})-[r:R]->(b:N) RETURN i, r.w AS w, b.id AS b ORDER BY i");
        Assert.Equal(new[] { "1,12,2", "2,23,3" }, Pairs(rows, "i", "w", "b"));
    }

    [Fact]
    public void LaterMatch_ReadsANodeFromAnEarlierMatch()
    {
        var rows = Rows("MATCH (a:N) WHERE a.id < 3 MATCH (b:N {id: a.id + 2}) RETURN a.id AS a, b.id AS b ORDER BY a");
        Assert.Equal(new[] { "1,3", "2,4" }, Pairs(rows, "a", "b"));
    }

    [Fact]
    public void LaterMatch_ReusingAVariable_StaysOnThatNode()
    {
        AddChain();
        var rows = Rows("MATCH (a:N) WHERE a.id <= 2 MATCH (a)-[r:R]->(b:N {id: a.id + 1}) RETURN a.id AS a, b.id AS b ORDER BY a");
        Assert.Equal(new[] { "1,2", "2,3" }, Pairs(rows, "a", "b"));
    }

    [Fact]
    public void OneMatch_PartReadingAnotherPart()
    {
        Assert.Equal(new[] { "1,2" }, Pairs(Rows("MATCH (a:N {id: 1}), (b:N {id: a.id + 1}) RETURN a.id AS a, b.id AS b"), "a", "b"));
        Assert.Equal(new[] { "1,2" }, Pairs(Rows("MATCH (a:N {id: 1}), (c:N {id: 3}), (b:N {id: a.id + 1}) RETURN a.id AS a, b.id AS b"), "a", "b"));
    }

    [Fact]
    public void OptionalMatch_IsEvaluatedPerRow()
    {
        AddChain();
        var rows = Rows("UNWIND [2, 3, 9] AS i OPTIONAL MATCH (a:N {id: i})-[r:R]->(b:N) RETURN i, b.id AS b ORDER BY i");
        Assert.Equal(new[] { "2,3", "3,null", "9,null" }, Pairs(rows, "i", "b"));
    }

    [Fact]
    public void Explain_ShowsApplyOnlyForCorrelatedPatterns()
    {
        string Plan(string q) => Rows("EXPLAIN " + q)[0]["explain result"]!.ToString()!;
        Assert.Contains("APPLY", Plan("UNWIND [1, 2] AS i MATCH (a:N {id: i}) RETURN a.id"));
        Assert.DoesNotContain("APPLY", Plan("UNWIND [1, 2] AS i MATCH (a:N {id: 1}) RETURN a.id, i"));
        Assert.DoesNotContain("APPLY", Plan("MATCH (a:N)-[r:R]->(b:N) RETURN a.id"));
    }

    // ── Writes ────────────────────────────────────────────────────────────────

    [Fact]
    public void UnwindMatchCreate_AttachesEachRelationshipToItsRowsNodes()
    {
        Rows("UNWIND [1, 2, 3] AS i MATCH (a:N {id: i}), (b:N {id: i + 1}) CREATE (a)-[:R {w: i}]->(b)");
        Assert.Equal(new[] { "1,2,1", "2,3,2", "3,4,3" }, Edges());
    }

    [Fact]
    public void UnwindMatchMerge_CreatesOncePerPairAndThenMatches()
    {
        const string merge = "UNWIND [1, 2, 3] AS i MATCH (a:N {id: i}), (b:N {id: i + 1}) MERGE (a)-[:R {w: i}]->(b)";
        Rows(merge);
        Rows(merge);
        Assert.Equal(new[] { "1,2,1", "2,3,2", "3,4,3" }, Edges());
    }

    [Fact]
    public void MatchThenCorrelatedMatchCreate()
    {
        Rows("MATCH (a:N) WHERE a.id < 4 MATCH (b:N {id: a.id + 1}) CREATE (a)-[:R {w: a.id}]->(b)");
        Assert.Equal(new[] { "1,2,1", "2,3,2", "3,4,3" }, Edges());
    }

    [Fact]
    public void BulkLoadFromAParameterList()
    {
        static Dictionary<string, object?> Edge(long src, long dst, long w) => new() { ["src"] = src, ["dst"] = dst, ["w"] = w };
        Rows("UNWIND $rows AS row MATCH (a:N {id: row.src}), (b:N {id: row.dst}) CREATE (a)-[:R {w: row.w}]->(b)",
            new Dictionary<string, object?> { ["rows"] = new List<object?> { Edge(4, 1, 4), Edge(1, 2, 1), Edge(2, 3, 2) } });
        Assert.Equal(new[] { "1,2,1", "2,3,2", "4,1,4" }, Edges());
    }

    [Fact]
    public void CreateToAnUnnamedNewNode_ConnectsToIt()
    {
        Rows("MATCH (a:N {id: 1}) CREATE (a)-[:R {w: 5}]->(:N {id: 20})");
        Rows("UNWIND [2, 3] AS i MATCH (a:N {id: i}) CREATE (a)-[:R {w: i * 10}]->(:N {id: i + 20})");
        Assert.Equal(new[] { "1,20,5", "2,22,20", "3,23,30" }, Edges());
    }

    [Fact]
    public void SetOnCorrelatedRelationship_PersistsTheChange()
    {
        AddChain();
        Rows("WITH 12 AS i MATCH (a:N)-[r:R]->(b:N) WHERE r.w=i SET r.w=50");
        Assert.Equal(new[] { "2,3,23", "1,2,50" }, Edges());
    }

    [Fact]
    public void OptionalMiss_PreservesNullEndpointAndRollsBackCreate()
    {
        var rows = Rows("UNWIND [9] AS id OPTIONAL MATCH (a:N {id:id}) RETURN a.id IS NULL AS missing");
        Assert.True(Assert.IsType<bool>(Assert.Single(rows)["missing"]));
        var write = _conn.Query("UNWIND [1,9] AS i OPTIONAL MATCH (a:N {id:i}) CREATE (a)-[:R]->(:N {id:i+10})");
        Assert.False(write.IsSuccess);
        Assert.Empty(Edges());
        Assert.Equal(new[] { "4" }, Pairs(Rows("MATCH (a:N) RETURN count(*) AS n"), "n"));
    }

    [Fact]
    public void CreateIncomingRelationship_UsesRightEndpointAsSource()
    {
        Rows("MATCH (a:N {id:1}) CREATE (a)<-[:R {w:9}]-(:N {id:9})");
        Assert.Equal(new[] { "9,1,9" }, Edges());
    }

    [Fact]
    public void CreateCannotFeedNewNodesBackIntoItsMatch()
    {
        var rows = Rows("UNWIND [4,5] AS i MATCH (a:N {id:i}) CREATE (:N {id:i+1}) RETURN i");
        Assert.Equal(new[] { "4" }, Pairs(rows, "i"));
        Assert.Equal(new[] { "5" }, Pairs(Rows("MATCH (a:N) WHERE a.id>=5 RETURN a.id AS id"), "id"));
    }

    [Theory]
    [InlineData("c")]
    [InlineData("b")]
    public void PrimaryKeyLookup_FallsBackOnLegacyStorageKeyCollision(string secondKey)
    {
        var dir = Directory.CreateTempSubdirectory("bogdb-key-");
        var path = Path.Combine(dir.FullName, "db.bogdb");
        const string match = "MATCH (a:P {name:'b'}) RETURN a.x AS x ORDER BY x";
        var expected = secondKey == "b" ? new[] { "1", "2" } : new[] { "1" };
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                Rows("CREATE NODE TABLE P(name STRING, x INT64, PRIMARY KEY(name))", conn: conn);
                conn.BeginWriteTransaction();
                conn.UpsertNode("P", "a", new() { ["name"] = "b", ["x"] = 1L });
                conn.UpsertNode("P", "b", new() { ["name"] = secondKey, ["x"] = 2L });
                conn.Commit();
                Assert.Equal(expected, Pairs(Rows(match, conn: conn), "x"));
            }

            using var reopened = BogDatabase.Open(path);
            using var reader = new BogConnection(reopened);
            Assert.Equal(expected, Pairs(Rows(match, conn: reader), "x"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void VolatilePrimaryKeyExpression_IsEvaluatedOncePerCandidate()
    {
        Assert.Equal(new[] { "1", "2", "3", "4" },
            Pairs(Rows("MATCH (a:N {id:nextval('s')}) RETURN a.id AS id ORDER BY id"), "id"));
        Assert.Equal(new[] { "4" }, Pairs(Rows("RETURN currval('s') AS v"), "v"));
    }

    [Fact]
    public void BulkLoad_KeyedByNestedFieldsAndSubscripts()
    {
        // row.e.src binds to struct_extract and row.ids[2] to a subscript. Both are pure, so the
        // keyed lookup still applies (it used to scan the table once per row: ~100x slower).
        static Dictionary<string, object?> Row(long src, long dst, long w) => new()
        {
            ["e"] = new Dictionary<string, object?> { ["src"] = src, ["w"] = w },
            ["ids"] = new List<object?> { src, dst },
        };
        Rows("UNWIND $rows AS row MATCH (a:N {id: row.e.src}), (b:N {id: row.ids[2]}) CREATE (a)-[:R {w: row.e.w}]->(b)",
            new Dictionary<string, object?> { ["rows"] = new List<object?> { Row(1, 2, 12), Row(3, 4, 34) } });
        Assert.Equal(new[] { "1,2,12", "3,4,34" }, Edges());
    }

    [Fact]
    public void KeyExpression_UsingADatabaseFunctionOverride_IsEvaluatedOncePerCandidate()
    {
        // A function the database registers under a built-in's name may not be pure.
        var calls = 0;
        _db.ScalarFunctionRegistry.Register("struct_extract", a =>
        {
            calls++;
            return ((IDictionary<string, object?>)a[0]!)[(string)a[1]!];
        });
        var rows = Rows("MATCH (a:N {id: $p.id}) RETURN a.id AS id",
            new Dictionary<string, object?> { ["p"] = new Dictionary<string, object?> { ["id"] = 2L } });
        Assert.Equal(new[] { "2" }, Pairs(rows, "id"));
        Assert.Equal(4, calls);
    }

    [Theory]
    [InlineData("MATCH (:N {id:1}) UNWIND [2,3] AS i MATCH (:N {id:i}) RETURN i ORDER BY i")]
    [InlineData("UNWIND [2,3] AS i MATCH (:N {id:i}), (:N {id:i+1}) RETURN i ORDER BY i")]
    [InlineData("MATCH (a:N) WHERE a.id<=2 WITH a.id+1 AS i MATCH (a:N {id:i}) RETURN i ORDER BY i")]
    public void IndependentVariables_DoNotBecomeJoinKeys(string query)
    {
        Assert.Equal(new[] { "2", "3" }, Pairs(Rows(query), "i"));
    }

    [Fact]
    public void NewEntityBindingShadowsDroppedScalar()
    {
        var rows = Rows("WITH 99 AS a WITH 2 AS i MATCH (a:N {id:i}) RETURN a");
        var node = Assert.IsAssignableFrom<IDictionary<string, object>>(Assert.Single(rows)["a"]);
        Assert.Equal(2L, node["id"]);
    }

    [Theory]
    [InlineData("MATCH (a) WITH a,1 AS i MATCH (a) WHERE a.id=i RETURN count(*) AS n")]
    [InlineData("MATCH (a) WITH a AS x,1 AS i MATCH (x) WHERE x.id=i RETURN count(*) AS n")]
    public void RematchingANode_WithDuplicateKeysAcrossTables_PreservesIdentity(string query)
    {
        Rows("CREATE NODE TABLE M(id INT64,PRIMARY KEY(id))");
        Rows("CREATE (:M {id:1})");
        Assert.Equal(new[] { "2" }, Pairs(Rows(query), "n"));
    }

    [Theory]
    [InlineData("UNWIND [12,23] AS i MATCH (a:N)-[r:R {w:i}]->(b:N) RETURN i,r.w AS v ORDER BY i", "12,12", "23,23")]
    [InlineData("UNWIND [2,3] AS i MATCH (a:N)-[r:R]->(b:N {id:i}) RETURN i,b.id AS v ORDER BY i", "2,2", "3,3")]
    [InlineData("UNWIND [2,3] AS i MATCH (a:N {id:1})-[r:R*1..2]->(b:N {id:i}) RETURN i,b.id AS v ORDER BY i", "2,2", "3,3")]
    public void ExpansionChecksCorrelatedInlineProperties(string query, string first, string second)
    {
        AddChain();
        Assert.Equal(new[] { first, second }, Pairs(Rows(query), "i", "v"));
    }

    [Theory]
    [InlineData("UNWIND [1,9] AS i MATCH (a:N {id:1}) WHERE EXISTS {MATCH (b:N {id:i})} RETURN i", "1")]
    [InlineData("UNWIND [12,99] AS i MATCH (a:N {id:1})-[r:R*1..2 (rr, nn | WHERE rr.w=i)]->(b:N) RETURN i", "12")]
    public void NestedPredicateImportsOuterVariable(string query, string expected)
    {
        AddChain();
        Assert.Equal(new[] { expected }, Pairs(Rows(query), "i"));
    }

    [Fact]
    public void PatternPartCanReadPrecedingNamedPath()
    {
        AddChain();
        Assert.Equal(new[] { "1" }, Pairs(Rows("MATCH p=(a:N {id:1})-[:R]->(b:N), (c:N {id:length(p)}) RETURN c.id AS id"), "id"));
    }

    [Fact]
    public void LimitStopsTheCorrelatedReadAfterItsFirstResult()
    {
        Assert.Single(Rows("WITH 0 AS x MATCH (a:N) WHERE nextval('z')>x RETURN a.id LIMIT 1"));
        Assert.Equal(new[] { "1" }, Pairs(Rows("RETURN currval('z') AS v"), "v"));
    }

    [Fact]
    public void BulkCreatedRelationships_SurviveReopen()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"bogdb-correlated-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "db.bogdb");
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                Rows("CREATE NODE TABLE N (id INT64, PRIMARY KEY(id))", conn: conn);
                Rows("CREATE REL TABLE R (FROM N TO N, w INT64)", conn: conn);
                Rows("UNWIND range(1, 5) AS i CREATE (:N {id: i})", conn: conn);
                Rows("UNWIND range(1, 4) AS i MATCH (a:N {id: i}), (b:N {id: i + 1}) CREATE (a)-[:R {w: i}]->(b)", conn: conn);
            }

            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
                Assert.Equal(new[] { "1,2,1", "2,3,2", "3,4,3", "4,5,4" }, Edges(conn));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
