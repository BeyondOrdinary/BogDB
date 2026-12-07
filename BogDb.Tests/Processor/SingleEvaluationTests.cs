using System;
using System.Collections.Generic;
using System.Threading;
using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Processor;

/// <summary>
/// Each expression in a query is evaluated once per row. A counting function, registered on
/// the database, records how many times the executor actually calls it. Regression: a
/// source-less RETURN used to evaluate its items twice (once in the expressions scan, again in
/// the projection), so side-effecting functions such as nextval ran twice.
/// </summary>
public sealed class SingleEvaluationTests : IDisposable
{
    private readonly BogDatabase _db = BogDatabase.CreateInMemory();
    private readonly BogConnection _conn;
    private int _calls;

    public SingleEvaluationTests()
    {
        _conn = new BogConnection(_db);
        _db.ScalarFunctionRegistry.RegisterContextAware("count_call", (_, _, _) =>
            (long)Interlocked.Increment(ref _calls));
    }

    public void Dispose()
    {
        _conn.Dispose();
        _db.Dispose();
    }

    private List<Dictionary<string, object?>> Rows(string query)
    {
        var result = _conn.Query(query);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        var rows = new List<Dictionary<string, object?>>();
        while (result.HasNext())
            rows.Add(result.GetNext().GetAsDictionary());
        return rows;
    }

    private int CallsFor(string query)
    {
        _calls = 0;
        Rows(query);
        return _calls;
    }

    [Fact]
    public void SourcelessReturn_EvaluatesEachItemOnce()
    {
        Assert.Equal(1, CallsFor("RETURN count_call() AS v"));
        Assert.Equal(2, CallsFor("RETURN count_call() AS a, count_call() AS b"));
    }

    [Fact]
    public void SourcelessReturn_ReturnsTheSingleEvaluatedValue()
    {
        _calls = 0;
        var rows = Rows("RETURN count_call() AS v");
        Assert.Equal(1L, Assert.Single(rows)["v"]);
    }

    [Fact]
    public void SourcelessReturn_WithDistinctOrOrderBy_EvaluatesOnce()
    {
        Assert.Equal(1, CallsFor("RETURN DISTINCT count_call() AS v"));
        Assert.Equal(1, CallsFor("RETURN count_call() AS v ORDER BY v"));
    }

    [Fact]
    public void With_ThenReturn_EvaluatesOncePerRow()
    {
        Assert.Equal(2, CallsFor("UNWIND [1, 2] AS i WITH count_call() AS x RETURN x"));
    }

    [Fact]
    public void Unwind_EvaluatesOncePerRow()
    {
        Assert.Equal(3, CallsFor("UNWIND [1, 2, 3] AS i RETURN count_call() AS v"));
    }

    [Fact]
    public void Match_EvaluatesOncePerRow()
    {
        Rows("CREATE NODE TABLE Item (id INT64, PRIMARY KEY(id))");
        Rows("CREATE (:Item {id: 1}), (:Item {id: 2}), (:Item {id: 3})");

        Assert.Equal(3, CallsFor("MATCH (i:Item) RETURN count_call() AS v"));
    }

    [Fact]
    public void OrderByAlias_ReusesProjectedValue_OncePerRow()
    {
        Rows("CREATE NODE TABLE Item (id INT64, PRIMARY KEY(id))");
        Rows("CREATE (:Item {id: 1}), (:Item {id: 2}), (:Item {id: 3})");

        Assert.Equal(3, CallsFor("MATCH (i:Item) RETURN count_call() AS v ORDER BY v"));
        Assert.Equal(3, CallsFor("MATCH (i:Item) RETURN DISTINCT count_call() AS v ORDER BY v DESC"));
    }

    [Fact]
    public void OrderByAlias_StillSortsByTheProjectedValue()
    {
        Rows("CREATE NODE TABLE Item (id INT64, PRIMARY KEY(id))");
        Rows("CREATE (:Item {id: 1}), (:Item {id: 2}), (:Item {id: 3})");

        var desc = Rows("MATCH (i:Item) RETURN i.id * 10 AS v ORDER BY v DESC");
        Assert.Equal(new object?[] { 30L, 20L, 10L }, desc.ConvertAll(r => r["v"]));

        var byCall = Rows("MATCH (i:Item) RETURN count_call() AS v ORDER BY v DESC");
        Assert.Equal(new object?[] { 3L, 2L, 1L }, byCall.ConvertAll(r => r["v"]));

        // DISTINCT + ORDER BY on an alias of a computed expression (was rejected by the binder).
        var distinct = Rows("UNWIND [1, 2, 2, 3] AS x RETURN DISTINCT x * 10 AS v ORDER BY v DESC");
        Assert.Equal(new object?[] { 30L, 20L, 10L }, distinct.ConvertAll(r => r["v"]));
    }

    [Fact]
    public void Nextval_InSourcelessReturn_AdvancesByOne()
    {
        Assert.Equal(1L, Assert.Single(Rows("RETURN nextval('s') AS v"))["v"]);
        Assert.Equal(2L, Assert.Single(Rows("RETURN nextval('s') AS v"))["v"]);
        Assert.Equal(2L, Assert.Single(Rows("RETURN currval('s') AS v"))["v"]);
    }

    [Theory]
    [InlineData("RETURN i * 10 AS k, count(*) AS n ORDER BY k")]
    [InlineData("WITH i * 10 AS k, count(*) AS n ORDER BY k RETURN k")]
    public void OrderByGroupedAlias_SortsByTheComputedKey(string projection)
    {
        var rows = Rows("UNWIND [3,1,2] AS i " + projection);
        Assert.Equal(new object?[] { 10L, 20L, 30L }, rows.ConvertAll(r => r["k"]));
    }

    [Theory]
    [InlineData("RETURN nextval('s') AS v ORDER BY v + 1 DESC")]
    [InlineData("WITH nextval('s') AS v ORDER BY v + 1 DESC RETURN v")]
    [InlineData("RETURN nextval('s') AS v, count(*) AS n ORDER BY v DESC")]
    public void OrderByAlias_AdvancesSequenceOncePerInputRow(string projection)
    {
        var rows = Rows("UNWIND [1,2,3] AS i " + projection);
        Assert.Equal(new object?[] { 3L, 2L, 1L }, rows.ConvertAll(r => r["v"]));
        Assert.Equal(3L, Assert.Single(Rows("RETURN currval('s') AS v"))["v"]);
    }

    [Theory]
    [InlineData("RETURN -i.id AS id, i.id AS src, count(*) AS n ORDER BY id")]
    [InlineData("WITH -i.id AS id, i.id AS src, count(*) AS n ORDER BY id RETURN id")]
    public void GroupedAlias_KeepsItsSortValueWhenAPropertyHasTheSameName(string projection)
    {
        Rows("CREATE NODE TABLE Item (id INT64, PRIMARY KEY(id))");
        Rows("CREATE (:Item {id:1}), (:Item {id:2})");
        var rows = Rows("MATCH (i:Item) " + projection);
        Assert.Equal(new object?[] { -2L, -1L }, rows.ConvertAll(r => r["id"]));
    }
}
