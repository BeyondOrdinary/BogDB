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
/// Property access on map values (<c>row.key</c>, <c>row.a.b</c>, <c>$p.key</c>) and the list and
/// string subscript and slice operators (<c>x[i]</c>, <c>x[a..b]</c>).
/// Regression: <c>row.key</c> on an UNWIND or WITH map evaluated to null, and the parser dropped
/// every subscript and slice, so <c>x[1]</c> returned <c>x</c> itself.
/// Parsing and semantics follow Kùzu: list operators apply left to right; <c>x[i]</c> is
/// LIST_EXTRACT (1-based, negative from the end; 0 or out of range fails), <c>x[a..b]</c> is
/// LIST_SLICE (inclusive, clamped) and <c>m.key</c> is STRUCT_EXTRACT (case-insensitive).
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

    private string Error(string query, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var result = _conn.Query(query, parameters);
        Assert.False(result.IsSuccess, $"{query} should fail");
        return result.ErrorMessage!;
    }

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
    public void MapsFromWith_RejectMissingFieldsAndPreservePresentNulls()
    {
        Assert.Equal("1 | null", Single("WITH {a: 1, b: null} AS m RETURN m.A, m.b"));
        const string invalid = "WITH {a: {b:1}} AS m WITH m AS n RETURN n.a.missing";
        using var prepared = _conn.Prepare(invalid);
        Assert.False(prepared.IsSuccess);
        Assert.Equal("Invalid struct field name: missing.", prepared.ErrorMessage);
        Assert.Equal(prepared.ErrorMessage, Error(invalid));
        Assert.Equal(prepared.ErrorMessage, Error("RETURN $m.missing", Params("m", new Dictionary<string, object?>())));
        Assert.Equal("null", Single("RETURN $m.missing", Params("m", null)));
    }

    [Fact]
    public void FieldNames_IgnoreCase_AsInKuzu()
    {
        // Kùzu test/test_files/tck/expressions/map/Map1.test, Scenario4.
        Assert.Equal("'Mats' | 'Mats'", Single("WITH {name: 'Mats', nome: 'Pontus'} AS map RETURN map.name, map.nAMe"));

        // A parameter map is often case-sensitive; an exact match still wins.
        var p = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = "exact", ["NAME"] = "upper", ["Other"] = 1L };
        Assert.Equal("'exact' | 'upper' | 1", Single("RETURN $p.name, $p.NAME, $p.other", Params("p", p)));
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
        Assert.Equal("'Ann' | null", Single("RETURN $p.name, $p.other", Params("p", Map(("name", "Ann"), ("other", null)))));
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

    // ── Subscripts: Kùzu's LIST_EXTRACT ────────────────────────────────────────

    [Fact]
    public void ListSubscript_IsOneBased_NegativeFromTheEnd()
    {
        // Kùzu test/test_files/function/list.test, ListExtractNegativeIdx and ListExtractPositiveIdx.
        Assert.Equal("5 | 2 | 8 | 8 | 2 | 5", Single("WITH [5, 2, 8] AS l RETURN l[1], l[2], l[3], l[-1], l[-2], l[-3]"));
    }

    [Fact]
    public void ListSubscript_ZeroOrOutOfRange_Fails()
    {
        // Kùzu test/test_files/function/list.test, ListExtractZeroIdx and the out-of-range cases.
        Assert.Equal("List extract takes 1-based position.", Error("WITH [5, 2, 8] AS l RETURN l[0]"));
        Assert.Equal("list_extract(list, index): index=4 is out of range.", Error("WITH [5, 2, 8] AS l RETURN l[4]"));
        Assert.Equal("list_extract(list, index): index=-4 is out of range.", Error("WITH [5, 2, 8] AS l RETURN l[-4]"));
    }

    [Fact]
    public void ListExtractAndListElement_AreTheSubscript()
    {
        // Kùzu test/test_files/function/list.test: LIST_ELEMENT is an alias of LIST_EXTRACT, the
        // function x[i] parses to. Errors name the function as it was called.
        Assert.Equal("8 | 2 | 5 | 'h'", Single("RETURN list_extract([5, 2, 8], -1), list_element([5, 2, 8], 2), list_extract([5, 2, 8], -3), list_element('hello', 1)"));
        Assert.Equal("List extract takes 1-based position.", Error("RETURN list_extract([5, 2, 8], 0)"));
        Assert.Equal("List extract takes 1-based position.", Error("RETURN list_element([5, 2, 8], 0)"));
        Assert.Equal("list_extract(list, index): index=4 is out of range.", Error("RETURN list_element([5, 2, 8], 4)"));
        Assert.Equal("list_extract(list, index): index=-4 is out of range.", Error("RETURN list_extract([5, 2, 8], -4)"));
        Assert.StartsWith("Function LIST_ELEMENT did not receive correct arguments:\nActual:   (BOOL,INT64)\n",
            Error("RETURN list_element(true, 1)"));
        Assert.StartsWith("Function LIST_EXTRACT did not receive correct arguments:\nActual:   (INT64[])\n",
            Error("RETURN list_extract([5, 2, 8])"));
        Assert.Equal("null | null", Single("RETURN list_extract(null, 1), list_element([1, 2], null)"));
    }

    [Fact]
    public void Subscript_WithANonIntegerPosition_Fails()
    {
        // Kùzu test/test_files/tck/expressions/list/List1.test, Scenario8.
        const string expected = "(LIST,INT64) -> ANY\n          (STRING,INT64) -> STRING\n          (ARRAY,INT64) -> ANY";
        foreach (var (idx, type) in new[] { ("true", "BOOL"), ("4.7", "DOUBLE"), ("'1'", "STRING"), ("[1]", "INT64[]"), ("{x: 3}", "STRUCT(x INT64)") })
        {
            Assert.Equal($"Function LIST_EXTRACT did not receive correct arguments:\nActual:   (INT64[],{type})\nExpected: {expected}",
                Error($"WITH [1, 2, 3, 4, 5] AS list, {idx} AS idx RETURN list[idx]"));
        }
    }

    [Fact]
    public void Subscript_OnAMapOrOtherNonList_Fails()
    {
        // Kùzu has no dynamic map access (its TCK Map2 scenarios are skipped): read a map with m.key.
        Assert.StartsWith("Function LIST_EXTRACT did not receive correct arguments:\nActual:   (BOOL,INT64)\n",
            Error("WITH true AS b RETURN b[1]"));
        Assert.StartsWith("Function LIST_EXTRACT did not receive correct arguments:\nActual:   (STRUCT(a INT64),STRING)\n",
            Error("WITH {a: 1} AS m RETURN m['a']"));
        Run("CREATE (:P {id: 1, name: 'Ann'})");
        Assert.StartsWith("Function LIST_EXTRACT did not receive correct arguments:", Error("MATCH (p:P) RETURN p['name']"));
    }

    [Fact]
    public void StringSubscript_ReturnsACharacter_OrEmptyPastTheEnd()
    {
        // Kùzu ListExtract on STRING: 0 or past the end gives '', and a negative position past the
        // start gives the first character.
        Assert.Equal("'h' | 'o' | '' | '' | 'h'", Single("RETURN 'hello'[1], 'hello'[-1], 'hello'[9], 'hello'[0], 'hello'[-9]"));
    }

    [Fact]
    public void StringSubscriptsAndSlices_CountGraphemes()
    {
        // 'a', then 'é' written as e + a combining accent, then 'b': three characters, as in Kùzu.
        Assert.Equal("'é' | 'éb'", Single("RETURN $s[2], $s[2..]", Params("s", "aéb")));
    }

    [Fact]
    public void ParameterSubscripts()
    {
        Assert.Equal("'b'", Single("RETURN $l[2]", Params("l", new List<object?> { "a", "b" })));
    }

    [Fact]
    public void ChainedSubscriptsAndFieldAccess()
    {
        Assert.Equal("3", Single("RETURN [[1, 2], [3, 4]][2][1]"));
        // Kùzu test/test_files/tck/expressions/map/Map1.test, Scenario3.
        Assert.Equal("null | 42", Single(
            "WITH [{existing: 42, notMissing: null}, {existing: 42, notMissing: null}] AS list " +
            "RETURN (list[1]).notMissing, (list[1]).existing"));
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

    // ── Slices: Kùzu's LIST_SLICE ──────────────────────────────────────────────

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
    public void Slice_OfANonListOrWithANonIntegerBound_Fails()
    {
        const string expected = "(LIST,INT64,INT64) -> LIST\n          (ARRAY,INT64,INT64) -> LIST\n          (STRING,INT64,INT64) -> STRING";
        Assert.Equal($"Function LIST_SLICE did not receive correct arguments:\nActual:   (STRUCT(a INT64),INT64,INT64)\nExpected: {expected}",
            Error("WITH {a: 1} AS m RETURN m[1..2]"));
        Assert.Equal($"Function LIST_SLICE did not receive correct arguments:\nActual:   (INT64[],INT64,STRING)\nExpected: {expected}",
            Error("RETURN [1, 2, 3][1..'2']"));
    }

    [Fact]
    public void ListOperators_ApplyLeftToRight_AsInKuzu()
    {
        // `[1, 2][2] IN [2, 3]` subscripts first. `x IN l[2..3]` slices the result of IN, which
        // fails as it does in Kùzu, so the slice of the list has to be parenthesized.
        Assert.Equal("true | true | false",
            Single("RETURN [1, 2][2] IN [2, 3], 2 IN ([1, 2, 3][2..3]), 1 IN ([1, 2, 3][2..3])"));
        Assert.StartsWith("Function LIST_SLICE did not receive correct arguments:\nActual:   (BOOL,INT64,INT64)\n",
            Error("RETURN 2 IN [1, 2, 3][2..3]"));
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

    [Fact]
    public void MapShadowingANode_SelectsTheCorrectWriteTarget()
    {
        Run("CREATE (:P {id:1,name:'Ann'}), (:P {id:2,name:'Bo'})");
        Run("MATCH (n:P {id:1}) WITH {id:2} AS n MATCH (target:P {id:n.id}) SET target.name='changed'");
        Assert.Equal(new[] { "1 | 'Ann'", "2 | 'changed'" }, Rows("MATCH (p:P) RETURN p.id,p.name ORDER BY p.id"));
    }

    [Fact]
    public void ProjectedMapAliases_TakeEffectAfterEvaluatingSiblingExpressions()
    {
        Assert.Equal("2 | 1", Single("WITH {id:1} AS m WITH {id:2} AS m,m.id AS prior RETURN m.id,prior"));
    }

    [Fact]
    public void OverriddenBuiltinPredicate_AgreesWithAndWithoutAnIndex()
    {
        Run("CREATE (:P {id:1,name:'Ann'})");
        _db.ScalarFunctionRegistry.Register("size", _ => 99L);
        const string query = "MATCH (p:P) WHERE p.name='Ann' AND size([1,2])=2 RETURN p.id";
        Assert.Empty(Rows(query));
        _conn.CreateIndex("P", "name");
        Assert.Empty(Rows(query));
        Assert.Equal("1", Single(query.Replace("=2 RETURN", "=99 RETURN")));
    }

    [Fact]
    public void ScalarFieldAccess_RejectsAnInvalidReceiver()
    {
        Assert.Contains("INT64", Error("WITH 12 AS n, 'secret' AS name RETURN n.name"));
        Assert.Contains("INT64", Error("UNWIND [{name:1},12] AS n RETURN n.name"));
    }

    [Fact]
    public void FieldAccessOnANonMap_FailsWithKuzusMessages()
    {
        // receiver.key: Kùzu's ExpressionUtil::validateDataType.
        Assert.Equal("x has data type INT64 but (NODE,REL,STRUCT,ANY) was expected.",
            Error("WITH 5 AS x RETURN x.a"));
        Assert.Equal("m.a has data type INT64[] but (NODE,REL,STRUCT,ANY) was expected.",
            Error("WITH {a: [1, 2]} AS m RETURN m.a.b"));
        Assert.Equal("null", Single("WITH null AS x RETURN x.a"));

        // struct_extract() called directly: Kùzu's function match failure.
        Assert.Equal("Function STRUCT_EXTRACT did not receive correct arguments:\n" +
                     "Actual:   (INT64,STRING)\n" +
                     "Expected: (STRUCT,STRING) -> ANY\n" +
                     "          (NODE,STRING) -> ANY\n" +
                     "          (REL,STRING) -> ANY",
            Error("RETURN struct_extract(5, 'a')"));
    }

    [Theory]
    [InlineData("UNWIND [{name:3}] AS `some map` RETURN `some map`.name")]
    [InlineData("WITH {`some key`:3} AS m RETURN m.`some key`")]
    [InlineData("WITH {`some``key`:3} AS m RETURN struct_extract(m,'some``key')")]
    [InlineData("WITH {`some``key`:3} AS m RETURN m.`some``key`")]
    public void EscapedMapNames_UseDecodedIdentifiers(string query) => Assert.Equal("3", Single(query));

    [Fact]
    public void EscapedNames_KeepDoubledBackticks_AsInKuzu()
    {
        // Kùzu strips only the outer backticks (Transformer::transformSymbolicName).
        Assert.Equal("['some``key']", Single("WITH {`some``key`: 3} AS m RETURN keys(m)"));
        Assert.Contains("Invalid struct field name:", Error("WITH {`some``key`: 3} AS m RETURN struct_extract(m, 'some`key')"));
    }

    [Fact]
    public void SubscriptAndSlice_ConsumeTheCompletedAggregate()
    {
        Assert.Equal("42", Single("RETURN collect(42)[1]"));
        Assert.Equal("1", Single("UNWIND [1,2] AS x RETURN collect(x)[1]"));
        Assert.Equal("1 | 3", Single("UNWIND [1,1,2] AS x RETURN collect(DISTINCT x)[1],count(*)"));
        Assert.Equal("2 | [2]", Single("UNWIND [1,2] AS x RETURN (collect({v:x})[-1]).v, collect(x)[2:]"));
        Assert.Equal(new[] { "0 | 4", "1 | 3" }, Rows(
            "UNWIND [1,2,3,4] AS x WITH x, x%2 AS k RETURN k, collect(x)[-1] AS last ORDER BY k"));
        Assert.Equal(new[] { "1 | 3", "2 | 6" }, Rows(
            "UNWIND [[1,3],[1,4],[2,5],[2,6]] AS pair WITH pair[1] AS k,pair[2] AS x " +
            "RETURN k AS pos, collect(x)[k] AS picked ORDER BY pos"));
    }

    [Fact]
    public void NamedSlice_MatchesBracketSlice()
    {
        Assert.Equal("[2, 3] | [2, 3] | 'ab' | 'ab'", Single(
            "RETURN list_slice([1,2,3],-2,-1), [1,2,3][-2:-1], list_slice('abc',1,2), 'abc'[1:2]"));
        Assert.StartsWith("Function LIST_SLICE did not receive correct arguments", Error("RETURN list_slice([1],1)"));
    }

    [Fact]
    public void UInt16Position_WidensForExtractionAndSlicing()
    {
        Assert.Equal("5 | [5] | 'b'", Single("RETURN [4,5][$i], [4,5][$i:$i], list_extract('ab',$i)",
            Params("i", (ushort)2)));
        Assert.Equal("5", Single("RETURN [4,5][CAST(2 AS UINT16)]"));
    }

    [Fact]
    public void Size_PreservesNullAndCountsGraphemes()
    {
        Assert.Equal("null | 1 | 1 | 0", Single("RETURN size(null), size('😀'), size('é'), size('')"));
    }
}
