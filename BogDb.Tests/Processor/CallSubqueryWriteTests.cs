using System;
using System.Collections.Generic;
using System.Linq;
using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Processor;

/// <summary>
/// CALL { ... } subqueries run once per outer row when they import outer variables or write.
/// Regressions: a correlated subquery importing a plain value (e.g. an UNWIND alias) silently
/// produced no rows and performed none of its writes, and aliases defined inside a subquery
/// leaked into (or reshaped) the enclosing query's scope.
/// </summary>
public sealed class CallSubqueryWriteTests : IDisposable
{
    private readonly BogDatabase _db = BogDatabase.CreateInMemory();
    private readonly BogConnection _conn;

    public CallSubqueryWriteTests()
    {
        _conn = new BogConnection(_db);
        Rows("CREATE NODE TABLE Item (id INT64, PRIMARY KEY(id))");
    }

    public void Dispose()
    {
        _conn.Dispose();
        _db.Dispose();
    }

    private List<Dictionary<string, object?>> Rows(string query, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var result = _conn.Query(query, parameters);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        var rows = new List<Dictionary<string, object?>>();
        while (result.HasNext())
            rows.Add(result.GetNext().GetAsDictionary());
        return rows;
    }

    private long ItemCount() => (long)Assert.Single(Rows("MATCH (i:Item) RETURN count(*) AS n"))["n"]!;

    private long[] ItemIds() => Rows("MATCH (i:Item) RETURN i.id AS id ORDER BY id")
        .Select(r => (long)r["id"]!).ToArray();

    [Fact]
    public void CorrelatedValue_WritesOncePerOuterRow()
    {
        var rows = Rows("UNWIND [1,2,3] AS x CALL { WITH x CREATE (:Item {id:x}) RETURN x AS y } RETURN y ORDER BY y");

        Assert.Equal(new object?[] { 1L, 2L, 3L }, rows.Select(r => r["y"]));
        Assert.Equal(new[] { 1L, 2L, 3L }, ItemIds());
    }

    [Fact]
    public void CorrelatedValue_AliasAndLimitInsideSubquery()
    {
        var rows = Rows("UNWIND [1,2,3] AS x CALL { WITH x CREATE (:Item {id:x}) WITH x AS y LIMIT 1 RETURN y } RETURN y ORDER BY y");

        Assert.Equal(new object?[] { 1L, 2L, 3L }, rows.Select(r => r["y"]));
        Assert.Equal(3L, ItemCount());
    }

    [Fact]
    public void SubqueryReturningNoRows_StillWrites()
    {
        var rows = Rows("UNWIND [1,2,3] AS x CALL { WITH x CREATE (:Item {id:x}) WITH x AS y WHERE false RETURN y } RETURN y");

        Assert.Empty(rows);
        Assert.Equal(3L, ItemCount());
    }

    [Fact]
    public void NonCorrelatedWrite_RunsOncePerOuterRow()
    {
        var rows = Rows("UNWIND [1,2,3] AS x CALL { CREATE (:Item {id: nextval('ids')}) RETURN 1 AS one } RETURN x, one");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { 1L, 2L, 3L }, ItemIds());
    }

    [Fact]
    public void NonCorrelatedWrite_DoesNotRunWithoutOuterRows()
    {
        Assert.Empty(Rows("UNWIND [] AS x CALL { CREATE (:Item {id: 1}) RETURN 1 AS one } RETURN one"));
        Assert.Equal(0L, ItemCount());
    }

    [Fact]
    public void NonCorrelatedRead_IsUnchanged()
    {
        Rows("CREATE (:Item {id: 5}), (:Item {id: 6})");
        var rows = Rows("UNWIND [1,2] AS x CALL { MATCH (i:Item) RETURN count(*) AS n } RETURN x, n ORDER BY x");

        Assert.Equal(new object?[] { 2L, 2L }, rows.Select(r => r["n"]));
    }

    [Fact]
    public void CorrelatedNode_WritesPerMatchedNode()
    {
        Rows("CREATE NODE TABLE Tag (id INT64, PRIMARY KEY(id))");
        Rows("CREATE (:Item {id: 1}), (:Item {id: 2})");

        var rows = Rows("MATCH (i:Item) CALL { WITH i CREATE (:Tag {id: i.id * 10}) RETURN i.id AS src } RETURN src ORDER BY src");

        Assert.Equal(new object?[] { 1L, 2L }, rows.Select(r => r["src"]));
        Assert.Equal(new object?[] { 10L, 20L },
            Rows("MATCH (t:Tag) RETURN t.id AS id ORDER BY id").Select(r => r["id"]));
    }

    [Fact]
    public void OuterVariables_StayInScopeAfterCall()
    {
        var rows = Rows("UNWIND [1,2] AS x CALL { WITH x RETURN x * 2 AS d } RETURN x, d ORDER BY x");

        Assert.Equal(new object?[] { 1L, 2L }, rows.Select(r => r["x"]));
        Assert.Equal(new[] { 2L, 4L }, rows.Select(r => Convert.ToInt64(r["d"])));
    }

    [Fact]
    public void InnerAliases_DoNotLeakIntoTheOuterQuery()
    {
        var result = _conn.Query("UNWIND [1] AS x CALL { WITH x WITH x AS tmp RETURN tmp + 1 AS y } RETURN tmp");
        Assert.False(result.IsSuccess);
    }

    [Fact]
    public void ImportedText_IsPassedAsAValue()
    {
        Rows("CREATE NODE TABLE Person (id INT64, name STRING, PRIMARY KEY(id))");

        var rows = Rows("UNWIND [\"O'Brien\"] AS n CALL { WITH n CREATE (:Person {id: 1, name: n}) RETURN n AS m } RETURN m");

        Assert.Equal("O'Brien", Assert.Single(rows)["m"]);
        Assert.Equal("O'Brien", Assert.Single(Rows("MATCH (p:Person) RETURN p.name AS name"))["name"]);
    }

    [Fact]
    public void FailingSubquery_FailsTheQuery()
    {
        // The subquery fails while running (a parameter that was not supplied). This used to be
        // swallowed, returning a "successful" result with the subquery's rows and writes missing.
        var result = _conn.Query("UNWIND [1,2] AS x CALL { WITH x CREATE (:Item {id:x}) RETURN $missing AS y } RETURN y");

        Assert.False(result.IsSuccess);
        Assert.Contains("CALL subquery failed", result.ErrorMessage);
        Assert.Contains("missing", result.ErrorMessage);
    }

    [Theory]
    [InlineData("RETURN y LIMIT 0", 0)]
    [InlineData("RETURN y LIMIT 1", 1)]
    [InlineData("WITH y LIMIT 1 RETURN y", 1)]
    public void OuterLimitDrainsWritingCall(string projection, int rowCount)
    {
        var rows = Rows($"UNWIND [1,2,3] AS x CALL {{ WITH x CREATE (:Item {{id:x}}) RETURN x AS y }} {projection}");
        Assert.Equal(rowCount, rows.Count);
        Assert.Equal(new long[] { 1, 2, 3 }, ItemIds());
    }

    [Theory]
    [InlineData("WITH x WITH 77 AS x RETURN x AS y")]
    [InlineData("WITH 77 AS x RETURN x AS y")]
    public void OnlyReturnedBindingsEscapeCall(string inner)
    {
        var rows = Rows($"UNWIND [10,20] AS x CALL {{ {inner} }} RETURN x,y ORDER BY x");
        Assert.Equal(new object?[] { 10L, 20L }, rows.Select(r => r["x"]));
        Assert.All(rows, row => Assert.Equal(77L, row["y"]));
    }

    [Fact]
    public void OptionalNodeCanBeImportedWhenNull()
    {
        Rows("CREATE (:Item {id:1})");
        var row = Assert.Single(Rows("OPTIONAL MATCH (i:Item {id:999}) " +
            "CALL { WITH i RETURN i IS NULL AS z, i.id IS NULL AS k } RETURN z,k"));
        Assert.Equal(true, row["z"]);
        Assert.Equal(true, row["k"]);
    }

    [Fact]
    public void ImportsPreserveUserParametersInsideAndOutsideCall()
    {
        const string query = "UNWIND [10] AS x CALL { WITH x RETURN x + $__bogdb_call_import_0 AS y } " +
            "RETURN y, $__bogdb_call_import_0 AS original";
        var row = Assert.Single(Rows(query, new Dictionary<string, object?> { ["__bogdb_call_import_0"] = 999L }));
        Assert.Equal(1009L, row["y"]);
        Assert.Equal(999L, row["original"]);
        Assert.False(_conn.Query(query).IsSuccess);
    }

    [Theory]
    [InlineData("MATCH (i:Item {id:99}) RETURN i.id AS z", 0)]
    [InlineData("MATCH (i:Item) RETURN count(*) AS z", 2)]
    public void IndependentCallReadsAfterWritingCall(string read, int count)
    {
        var rows = Rows("UNWIND [7,8] AS x CALL { WITH x CREATE (:Item {id:x}) RETURN x AS y } " +
            $"CALL {{ {read} }} RETURN y,z");
        Assert.Equal(count, rows.Count);
        Assert.All(rows, row => Assert.Equal(2L, row["z"]));
        Assert.Equal(new long[] { 7, 8 }, ItemIds());
    }
}
