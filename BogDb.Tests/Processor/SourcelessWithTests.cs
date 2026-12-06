using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Processor;

/// <summary>
/// A WITH with no MATCH/UNWIND before it projects over a single empty row, like a source-less
/// RETURN. Regression: the planner skipped such a WITH entirely, so `WITH 1 AS x RETURN x`
/// returned null and functions in the WITH were never called.
/// </summary>
public sealed class SourcelessWithTests : IDisposable
{
    private readonly BogDatabase _db = BogDatabase.CreateInMemory();
    private readonly BogConnection _conn;
    private int _calls;

    public SourcelessWithTests()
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

    private object? Single(string query, string column) => Assert.Single(Rows(query))[column];

    private void CreateItems()
    {
        Rows("CREATE NODE TABLE Item (id INT64, PRIMARY KEY(id))");
        Rows("CREATE (:Item {id: 1}), (:Item {id: 2}), (:Item {id: 3})");
    }

    [Fact]
    public void LiteralAlias_IsVisibleToReturn()
    {
        Assert.Equal(1L, Single("WITH 1 AS x RETURN x", "x"));
    }

    [Fact]
    public void SeveralAliases_AreAllBound()
    {
        var row = Assert.Single(Rows("WITH 1 AS x, 'b' AS y RETURN x, y"));
        Assert.Equal(1L, row["x"]);
        Assert.Equal("b", row["y"]);
    }

    [Fact]
    public void Expressions_UseTheAlias()
    {
        Assert.Equal(3L, Convert.ToInt64(Single("WITH 1 + 2 AS x RETURN x", "x")));
        Assert.Equal(2L, Convert.ToInt64(Single("WITH 1 AS x RETURN x + 1 AS y", "y")));
    }

    [Fact]
    public void ChainedWith_CarriesValuesThrough()
    {
        Assert.Equal(2L, Convert.ToInt64(Single("WITH 1 AS x WITH x + 1 AS y RETURN y", "y")));
    }

    [Fact]
    public void WithWhere_FiltersTheSingleRow()
    {
        Assert.Equal(5L, Single("WITH 5 AS x WHERE x > 3 RETURN x", "x"));
        Assert.Empty(Rows("WITH 5 AS x WHERE x > 10 RETURN x"));
    }

    [Fact]
    public void WithOrderByAndLimit()
    {
        Assert.Equal(1L, Single("WITH 1 AS v ORDER BY v LIMIT 1 RETURN v", "v"));
    }

    [Fact]
    public void Aggregate_OverTheSingleRow()
    {
        Assert.Equal(1L, Single("WITH count(*) AS c RETURN c", "c"));
    }

    [Fact]
    public void ListAlias_CanBeUnwound()
    {
        var values = Rows("WITH [3, 1, 2] AS l UNWIND l AS v RETURN v ORDER BY v").Select(r => r["v"]).ToArray();
        Assert.Equal(new object?[] { 1L, 2L, 3L }, values);
    }

    [Fact]
    public void Alias_CanFilterALaterMatch()
    {
        CreateItems();
        Assert.Equal(2L, Single("WITH 2 AS target MATCH (i:Item) WHERE i.id = target RETURN i.id AS id", "id"));
    }

    [Fact]
    public void Function_IsCalledOnce()
    {
        _calls = 0;
        Assert.Equal(1L, Single("WITH count_call() AS x RETURN x", "x"));
        Assert.Equal(1, _calls);
    }

    [Fact]
    public void OrderByAlias_InWith_IsCalledOncePerRow()
    {
        _calls = 0;
        Rows("WITH count_call() AS x ORDER BY x RETURN x");
        Assert.Equal(1, _calls);

        _calls = 0;
        Rows("UNWIND [1, 2, 3] AS i WITH count_call() AS x ORDER BY x DESC RETURN x");
        Assert.Equal(3, _calls);
    }

    [Fact]
    public void Nextval_InWith_Advances()
    {
        Assert.Equal(1L, Single("WITH nextval('s') AS id RETURN id", "id"));
        Assert.Equal(2L, Single("WITH nextval('s') AS id RETURN id", "id"));
    }
}
