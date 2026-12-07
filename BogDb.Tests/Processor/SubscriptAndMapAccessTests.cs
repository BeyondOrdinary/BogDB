using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BogDb.Core.Main;
using BogDb.Core.Main.QueryResult;
using Xunit;

namespace BogDb.Tests.Processor;

/// <summary>
/// Property access on map values (<c>row.key</c>, <c>row.a.b</c>, <c>$p.key</c>) and the list,
/// map and string subscript and slice operators (<c>x[i]</c>, <c>m['k']</c>, <c>x[a..b]</c>).
/// Regression: <c>row.key</c> on an UNWIND or WITH map evaluated to null, and the parser dropped
/// every subscript and slice, so <c>x[1]</c> returned <c>x</c> itself.
/// Positions are 1-based, as in <c>list_extract</c> and <c>list_slice</c>; negative positions
/// count from the end, and a slice includes its end.
/// </summary>
public sealed class SubscriptAndMapAccessTests : IDisposable
{
    private readonly BogDatabase _db = BogDatabase.CreateInMemory();
    private readonly BogConnection _conn;

    public SubscriptAndMapAccessTests()
    {
        _conn = new BogConnection(_db);
        Run("CREATE NODE TABLE P (id INT64, name STRING, PRIMARY KEY(id))");
        Run("CREATE REL TABLE KNOWS (FROM P TO P, since INT64)");
    }

    public void Dispose()
    {
        _conn.Dispose();
        _db.Dispose();
    }

    private QueryResult Run(string query, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var result = _conn.Query(query, parameters);
        Assert.True(result.IsSuccess, $"{query}\n{result.ErrorMessage}");
        return result;
    }

    /// <summary>Every row, each value rendered by <see cref="Show"/> and joined with " | ".</summary>
    private string[] Rows(string query, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var result = Run(query, parameters);
        var rows = new List<string>();
        while (result.HasNext())
        {
            var row = result.GetNext();
            rows.Add(string.Join(" | ", Enumerable.Range(0, row.Count).Select(i => Show(row.GetValue(i)))));
        }
        return rows.ToArray();
    }

    private string Single(string query, IReadOnlyDictionary<string, object?>? parameters = null)
        => Assert.Single(Rows(query, parameters));

    private static string Show(object? value) => value switch
    {
        null or DBNull => "null",
        string s => "'" + s + "'",
        bool b => b ? "true" : "false",
        IFormattable f when value is not IEnumerable => f.ToString(null, CultureInfo.InvariantCulture),
        IDictionary map => "{" + string.Join(", ", map.Keys.Cast<object>().OrderBy(k => k.ToString())
            .Select(k => k + ": " + Show(map[k]))) + "}",
        IEnumerable items => "[" + string.Join(", ", items.Cast<object?>().Select(Show)) + "]",
        _ => value.ToString() ?? "null",
    };

    private static Dictionary<string, object?> Map(params (string Key, object? Value)[] entries)
        => entries.ToDictionary(e => e.Key, e => e.Value);

    private static Dictionary<string, object?> Params(string name, object? value) => new() { [name] = value };

    // ── Map property access ──────────────────────────────────────────────────

    [Fact]
    public void UnwoundMapRows_ExposeTheirKeys()
    {
        var rows = new List<object?> { Map(("name", "Ann"), ("age", 31L)), Map(("name", "Bo"), ("age", 27L)) };
        Assert.Equal(new[] { "'Ann' | 31", "'Bo' | 27" },
            Rows("UNWIND $rows AS row RETURN row.name, row.age", Params("rows", rows)));
    }

    [Fact]
    public void MapsFromWith_ExposeTheirKeys_AndMissingKeysAreNull()
    {
        Assert.Equal("1 | 'x' | null", Single("WITH {a: 1, b: 'x'} AS m RETURN m.a, m.b, m.missing"));
    }

    [Fact]
    public void NestedMapAccess()
    {
        Assert.Equal("42", Single("WITH {a: {b: {c: 42}}} AS m RETURN m.a.b.c"));

        var rows = new List<object?> { Map(("a", Map(("b", "deep")))) };
        Assert.Equal("'deep'", Single("UNWIND $rows AS row RETURN row.a.b", Params("rows", rows)));
    }

    [Fact]
    public void ParameterAndLiteralMaps()
    {
        Assert.Equal("'Ann' | null", Single("RETURN $p.name, $p.other", Params("p", Map(("name", "Ann")))));
        Assert.Equal("5", Single("RETURN {a: 5}.a"));
    }

    [Fact]
    public void PropertyOfNull_IsNull()
    {
        Assert.Equal("null", Single("WITH null AS m RETURN m.a"));
    }

    [Fact]
    public void MapKey_WinsOverAnUnrelatedVariableOfTheSameName()
    {
        // The executor used to fall back to any scalar named like the property.
        Assert.Equal("'right'", Single("WITH 'wrong' AS name, {name: 'right'} AS m RETURN m.name"));
    }

    [Fact]
    public void MapAccess_InWhere()
    {
        var rows = new List<object?> { Map(("name", "Ann"), ("age", 31L)), Map(("name", "Bo"), ("age", 27L)) };
        Assert.Equal(new[] { "'Ann'" },
            Rows("UNWIND $rows AS row WITH row WHERE row.age > 30 RETURN row.name", Params("rows", rows)));
    }

    [Fact]
    public void MapAccess_InGroupingAndAggregates()
    {
        var rows = new List<object?>
        {
            Map(("dept", "eng"), ("name", "Ann")), Map(("dept", "ops"), ("name", "Bo")), Map(("dept", "eng"), ("name", "Cy")),
        };
        Assert.Equal(new[] { "'eng' | 2 | ['Ann', 'Cy']", "'ops' | 1 | ['Bo']" },
            Rows("UNWIND $rows AS row RETURN row.dept, count(*), collect(row.name) ORDER BY row.dept", Params("rows", rows)));
    }

    [Fact]
    public void BulkLoad_CreatesNodesAndRelationshipsFromMapRows()
    {
        var people = new List<object?> { Map(("id", 1L), ("name", "Ann")), Map(("id", 2L), ("name", "Bo")), Map(("id", 3L), ("name", "Cy")) };
        Run("UNWIND $people AS row CREATE (:P {id: row.id, name: row.name})", Params("people", people));

        var edges = new List<object?>
        {
            Map(("src", 1L), ("dst", 2L), ("since", 2001L)),
            Map(("src", 2L), ("dst", 3L), ("since", 2002L)),
            Map(("src", 3L), ("dst", 1L), ("since", 2003L)),
        };
        Run("UNWIND $edges AS row MATCH (a:P {id: row.src}), (b:P {id: row.dst}) CREATE (a)-[:KNOWS {since: row.since}]->(b)",
            Params("edges", edges));

        Assert.Equal(new[] { "'Ann' | 'Bo' | 2001", "'Bo' | 'Cy' | 2002", "'Cy' | 'Ann' | 2003" },
            Rows("MATCH (a:P)-[k:KNOWS]->(b:P) RETURN a.name, b.name, k.since ORDER BY k.since"));
    }

    [Fact]
    public void MergeAndSetFromMapRows()
    {
        Run("CREATE (:P {id: 1, name: 'old'})");
        var rows = new List<object?> { Map(("id", 1L), ("name", "Ann")), Map(("id", 2L), ("name", "Bo")) };
        Run("UNWIND $rows AS row MERGE (p:P {id: row.id}) SET p.name = row.name", Params("rows", rows));
        Assert.Equal(new[] { "1 | 'Ann'", "2 | 'Bo'" }, Rows("MATCH (p:P) RETURN p.id, p.name ORDER BY p.id"));
    }

    [Fact]
    public void CollectedNodes_ExposeTheirProperties()
    {
        Run("CREATE (:P {id: 1, name: 'Ann'}), (:P {id: 2, name: 'Bo'})");
        Assert.Equal(new[] { "'Ann'", "'Bo'" },
            Rows("MATCH (p:P) WITH collect(p) AS ps UNWIND ps AS q RETURN q.name ORDER BY q.name"));
    }

    // ── Subscripts ────────────────────────────────────────────────────────────

    [Fact]
    public void ListSubscript_IsOneBased_NegativeFromTheEnd_OutOfRangeIsNull()
    {
        Assert.Equal("10 | 30 | 30 | 20 | null | null | null",
            Single("WITH [10, 20, 30] AS l RETURN l[1], l[3], l[-1], l[-2], l[4], l[0], l[-4]"));
    }

    [Fact]
    public void MapSubscript_ByLiteralAndComputedKey()
    {
        Assert.Equal("1 | 2 | null", Single("WITH {a: 1, b: 2} AS m, 'b' AS k RETURN m['a'], m[k], m['zz']"));
    }

    [Fact]
    public void StringSubscript_ReturnsACharacter()
    {
        Assert.Equal("'h' | 'o' | null", Single("RETURN 'hello'[1], 'hello'[-1], 'hello'[9]"));
    }

    [Fact]
    public void ParameterSubscripts()
    {
        var p = new Dictionary<string, object?> { ["l"] = new List<object?> { "a", "b" }, ["m"] = Map(("k", 7L)) };
        Assert.Equal("'b' | 7", Single("RETURN $l[2], $m['k']", p));
    }

    [Fact]
    public void ChainedSubscriptsAndPropertyAccess()
    {
        Assert.Equal("3", Single("RETURN [[1, 2], [3, 4]][2][1]"));
        Assert.Equal("'x'", Single("WITH {a: [1, {b: 'x'}]} AS m RETURN m.a[2]['b']"));
    }

    [Fact]
    public void NullContainerOrIndex_IsNull()
    {
        Assert.Equal("null | null", Single("WITH null AS l RETURN l[1], [1, 2][null]"));
    }

    [Fact]
    public void Subscript_InWhereAndOrderBy()
    {
        Assert.Equal(new[] { "4", "6" },
            Rows("UNWIND [[1, 2], [3, 4], [5, 6]] AS p WITH p WHERE p[1] > 1 RETURN p[2] ORDER BY p[-1]"));
    }

    [Fact]
    public void NodeProperty_BySubscript()
    {
        Run("CREATE (:P {id: 1, name: 'Ann'})");
        Assert.Equal("'Ann'", Single("MATCH (p:P) RETURN p['name']"));
    }

    // ── Slices ────────────────────────────────────────────────────────────────

    [Fact]
    public void ListSlices()
    {
        Assert.Equal("[2, 3] | [1, 2] | [4, 5] | [4, 5] | [2, 3] | [] | [1, 2, 3, 4, 5]",
            Single("WITH [1, 2, 3, 4, 5] AS l RETURN l[2..3], l[..2], l[4..], l[-2..], l[2:3], l[3..2], l[0..9]"));
    }

    [Fact]
    public void StringSlices()
    {
        Assert.Equal("'el' | 'he' | 'llo'", Single("RETURN 'hello'[2..3], 'hello'[..2], 'hello'[3..]"));
    }

    [Fact]
    public void SliceWithANullBound_IsNull()
    {
        Assert.Equal("null", Single("RETURN [1, 2, 3][null..2]"));
    }

    [Fact]
    public void ListOperators_ApplyLeftToRight_AsInKuzu()
    {
        // `[1, 2][2] IN [2, 3]` subscripts first; `x IN l[2..3]` would slice the result of IN,
        // so the slice of the list has to be parenthesized.
        Assert.Equal("true | true | false",
            Single("RETURN [1, 2][2] IN [2, 3], 2 IN ([1, 2, 3][2..3]), 1 IN ([1, 2, 3][2..3])"));
    }

    [Fact]
    public void OpenSlices_RunToTheEnds()
    {
        Assert.Equal("[1, 2, 3] | [1, 2] | [2, 3]", Single("WITH [1, 2, 3] AS l RETURN l[..], l[:2], l[2:]"));
    }

    [Fact]
    public void Size_CountsListElements()
    {
        // size() used to measure the list's text form: size([1, 2]) was 5. Kùzu's size() takes a
        // list, array, map or string.
        Assert.Equal("2 | 3 | 3 | 0", Single("WITH [1, 2, 3] AS l RETURN size([1, 2]), size(l), size('abc'), size(l[3..2])"));
    }

    // ── Planning ──────────────────────────────────────────────────────────────

    // With an index on the filtered property, the planner folds constant conjuncts next to the
    // indexed equality and drops the ones that are true. It evaluated list and map literals, and
    // functions registered on the database, as null, so `x <> 2` over them counted as true.

    [Fact]
    public void ConstantConjuncts_OverListAndMapLiterals_FoldToTheirRealValue()
    {
        _conn.CreateIndex("P", "name");
        Run("CREATE (:P {id: 1, name: 'Ann'}), (:P {id: 2, name: 'Bo'})");
        Assert.Equal("1", Single("MATCH (p:P) WHERE p.name = 'Ann' AND [1, 2][1] = 1 RETURN count(p)"));
        Assert.Equal("0", Single("MATCH (p:P) WHERE p.name = 'Ann' AND [1, 2][1] <> 1 RETURN count(p)"));
        Assert.Equal("0", Single("MATCH (p:P) WHERE p.name = 'Ann' AND {a: 1}.a <> 1 RETURN count(p)"));
        Assert.Equal("0", Single("MATCH (p:P) WHERE p.name = 'Ann' AND NOT 2 IN [1, 2] RETURN count(p)"));
        Assert.Equal("0", Single("MATCH (p:P) WHERE p.name = 'Ann' AND size([1, 2]) <> 2 RETURN count(p)"));
    }

    [Fact]
    public void ConstantConjuncts_OverDatabaseFunctions_AreEvaluatedAtRunTime()
    {
        _db.ScalarFunctionRegistry.Register("plus_one", a => (long)a[0]! + 1);
        _conn.CreateIndex("P", "name");
        Run("CREATE (:P {id: 1, name: 'Ann'})");
        Assert.Equal("1", Single("MATCH (p:P) WHERE p.name = 'Ann' AND plus_one(1) = 2 RETURN count(p)"));
        Assert.Equal("0", Single("MATCH (p:P) WHERE p.name = 'Ann' AND plus_one(1) <> 2 RETURN count(p)"));
    }

    [Fact]
    public void ColumnNames_FollowTheSourceText()
    {
        var result = Run("WITH {a: {b: 1}} AS m, [1, 2] AS l RETURN m.a.b, l[1], l[1..2]");
        Assert.Equal(new[] { "m.a.b", "l[1]", "l[1..2]" }, result.ColumnNames);
    }
}
