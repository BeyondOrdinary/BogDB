using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BogDb.Core.Main;
using BogDb.Core.Main.QueryResult;
using Xunit;

namespace BogDb.Tests.Processor;

/// <summary>
/// A projection item that wraps an aggregate (<c>r.d + toString(count(*))</c>) is evaluated after
/// grouping, from the group's key values and aggregate results. A grouping key used again inside
/// such an item must read the group's key value. Regression: keys were matched by object
/// identity, so the repeated <c>r.d</c> (a separately bound copy) was evaluated after grouping,
/// where <c>r</c> is no longer bound, and read as null.
/// </summary>
public sealed class AggregateExpressionTests : IDisposable
{
    private readonly BogDatabase _db = BogDatabase.CreateInMemory();
    private readonly BogConnection _conn;

    public AggregateExpressionTests()
    {
        _conn = new BogConnection(_db);
        Run("CREATE NODE TABLE P (id INT64, name STRING, dept STRING, PRIMARY KEY(id))");
        Run("CREATE (:P {id: 1, name: 'Ann', dept: 'eng'}), (:P {id: 2, name: 'Bo', dept: 'eng'}), (:P {id: 3, name: 'Cy', dept: 'ops'})");
    }

    public void Dispose()
    {
        _conn.Dispose();
        _db.Dispose();
    }

    private QueryResult Run(string query)
    {
        var result = _conn.Query(query);
        Assert.True(result.IsSuccess, $"{query}\n{result.ErrorMessage}");
        return result;
    }

    private string[] Rows(string query)
    {
        var result = Run(query);
        var rows = new List<string>();
        while (result.HasNext())
        {
            var row = result.GetNext();
            rows.Add(string.Join(" | ", Enumerable.Range(0, row.Count).Select(i => row.GetValue(i) switch
            {
                null => "null",
                string s => "'" + s + "'",
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                var v => v.ToString(),
            })));
        }
        return rows.ToArray();
    }

    [Fact]
    public void MapFieldKey_ReusedInsideAnAggregateExpression()
    {
        Assert.Equal(new[] { "'a' | 'a2'", "'b' | 'b1'" }, Rows(
            "UNWIND [{d: 'a'}, {d: 'a'}, {d: 'b'}] AS r RETURN r.d AS d, r.d + toString(count(*)) AS label ORDER BY d"));
    }

    [Fact]
    public void NodePropertyKey_ReusedInsideAnAggregateExpression()
    {
        Assert.Equal(new[] { "'eng' | 'eng:2'", "'ops' | 'ops:1'" }, Rows(
            "MATCH (p:P) RETURN p.dept AS dept, p.dept + ':' + toString(count(*)) AS label ORDER BY dept"));
    }

    [Fact]
    public void NodePropertyKey_UnderAnotherAlias_OrUnaliased()
    {
        // Node properties already read the group's node; these guard the other spellings.
        Assert.Equal(new[] { "'eng' | 'eng:2'", "'ops' | 'ops:1'" }, Rows(
            "MATCH (p:P) RETURN p.dept AS team, p.dept + ':' + toString(count(*)) AS label ORDER BY team"));
        Assert.Equal(new[] { "'eng' | 'eng:2'", "'ops' | 'ops:1'" }, Rows(
            "MATCH (p:P) RETURN p.dept, p.dept + ':' + toString(count(*)) ORDER BY p.dept"));
    }

    [Fact]
    public void ComputedKey_ReusedInsideAnAggregateExpression()
    {
        Assert.Equal(new[] { "0 | 2", "1 | 102" }, Rows(
            "UNWIND [1, 2, 3, 4] AS x RETURN x % 2 AS parity, (x % 2) * 100 + count(*) AS y ORDER BY parity"));
    }

    [Fact]
    public void VariableKey_ReusedInsideAnAggregateExpression()
    {
        Assert.Equal(new[] { "1 | 12", "2 | 21" }, Rows(
            "UNWIND [1, 1, 2] AS x RETURN x, x * 10 + count(*) AS y ORDER BY x"));
    }

    [Fact]
    public void PropertyOfANodeKey_InsideAnAggregateExpression()
    {
        Assert.Equal(new[] { "'Ann#1'", "'Bo#1'", "'Cy#1'" }, Rows(
            "MATCH (p:P) WITH p, p.name + '#' + toString(count(*)) AS label RETURN label ORDER BY label"));
    }

    [Fact]
    public void KeyInsideCase_WithinAnAggregateExpression()
    {
        Assert.Equal(new[] { "'eng' | 20", "'ops' | 0" }, Rows(
            "MATCH (p:P) RETURN p.dept AS dept, CASE WHEN p.dept = 'eng' THEN count(*) * 10 ELSE 0 END AS score ORDER BY dept"));
    }

    [Fact]
    public void WithProjection_ReadsTheKeyToo()
    {
        Assert.Equal(new[] { "'eng-2'", "'ops-1'" }, Rows(
            "MATCH (p:P) WITH p.dept + '-' + toString(count(*)) AS label, p.dept AS dept RETURN label ORDER BY label"));
    }
}
