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
