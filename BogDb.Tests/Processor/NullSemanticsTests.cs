using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BogDb.Core.Main;
using BogDb.Core.Main.QueryResult;
using Xunit;

namespace BogDb.Tests.Processor;

/// <summary>
/// Kùzu's null semantics: a comparison or arithmetic operation with a null operand is null,
/// AND/OR/XOR/NOT follow three-valued logic, and a filter keeps a row only when its predicate is
/// true. Regression: comparisons were plain booleans (null &gt; 0 was false, null &lt;= 1 true), NOT
/// turned an unknown into true, and arithmetic read null as 0 or '' (null * 10 was 0), so
/// `WHERE x &lt;= 5` and `WHERE NOT x &gt; 5` kept rows where x is null.
/// </summary>
public sealed class NullSemanticsTests : IDisposable
{
    private readonly BogDatabase _db = BogDatabase.CreateInMemory();
    private readonly BogConnection _conn;

    public NullSemanticsTests()
    {
        _conn = new BogConnection(_db);
        Run("CREATE NODE TABLE P (id INT64, name STRING, age INT64, PRIMARY KEY(id))");
        Run("CREATE (:P {id: 1, name: 'Ann'}), (:P {id: 2, name: 'Bo', age: 30}), (:P {id: 3, name: 'Cy', age: 50})");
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
            rows.Add(string.Join(" | ", Enumerable.Range(0, row.Count).Select(i => Show(row.GetValue(i)))));
        }
        return rows.ToArray();
    }

    private string Single(string query) => Assert.Single(Rows(query));

    private static string Show(object? value) => value switch
    {
        null or DBNull => "null",
        string s => "'" + s + "'",
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "null",
    };

    // ── Comparisons ──────────────────────────────────────────────────────────

    [Fact]
    public void ComparisonWithANullOperand_IsNull()
    {
        // Were: false | true | true | false | true
        Assert.Equal("null | null | null | null | null",
            Single("RETURN null > 0, null <= 1, null = null, 1 = null, null <> 1"));
        Assert.Equal("true", Single("RETURN (null > 1) IS NULL"));
    }

    [Fact]
    public void Filters_DropRowsWhosePredicateIsNull()
    {
        // Were: [null, 3] and [null, 3].
        Assert.Equal(new[] { "3" }, Rows("UNWIND [null, 3, 7] AS x WITH x WHERE x <= 5 RETURN x"));
        Assert.Equal(new[] { "3" }, Rows("UNWIND [null, 3, 7] AS x WITH x WHERE NOT x > 5 RETURN x"));
    }

    [Fact]
    public void Filters_OnAMissingProperty()
    {
        // Ann has no age. Were: [1, 2] for the NOT form.
        Assert.Equal(new[] { "2" }, Rows("MATCH (p:P) WHERE p.age < 40 RETURN p.id ORDER BY p.id"));
        Assert.Equal(new[] { "2" }, Rows("MATCH (p:P) WHERE NOT p.age >= 40 RETURN p.id ORDER BY p.id"));
        Assert.Equal(new[] { "1" }, Rows("MATCH (p:P) WHERE p.age IS NULL RETURN p.id"));
    }

    // ── Three-valued logic (Kùzu src/include/function/boolean/boolean_functions.h) ─────

    [Fact]
    public void And_IsFalseIfEitherSideIsFalse_ElseNullIfEitherIsNull()
    {
        // Were: false | false | false
        Assert.Equal("null | false | null | false | null",
            Single("RETURN true AND null, false AND null, null AND true, null AND false, null AND null"));
    }

    [Fact]
    public void Or_IsTrueIfEitherSideIsTrue_ElseNullIfEitherIsNull()
    {
        // Were: false | false
        Assert.Equal("true | null | true | null | null",
            Single("RETURN true OR null, false OR null, null OR true, null OR false, null OR null"));
    }

    [Fact]
    public void XorAndNot_WithNull_AreNull()
    {
        // Were: true | false | true
        Assert.Equal("null | null | null", Single("RETURN null XOR true, false XOR null, NOT null"));
    }

    [Fact]
    public void And_SkipsTheRightSideWhenTheLeftIsFalse()
    {
        // Sequences are created on first use.
        Assert.Equal("false", Single("RETURN false AND nextval('s') > 0"));
        Assert.Equal("null", Single("RETURN null AND nextval('s') > 0"));
        Assert.Equal("1", Single("RETURN currval('s')"));
    }

    // ── Arithmetic ─────────────────────────────────────────────────────────────

    [Fact]
    public void ArithmeticWithNull_IsNull()
    {
        // Were: 0 | 10 | 0 | 0 | 0
        Assert.Equal("null | null | null | null | null | null",
            Single("WITH null AS n RETURN n * 10, 10 - n, -n, n / 2, n % 2, n ^ 2"));
        Assert.Equal("null | null | null | null",
            Single("WITH null AS n RETURN round(n), abs(n), sqrt(n), round(1.25, n)"));
        Assert.Equal("2 | 6", Single("RETURN 1 + 1, 2 * 3"));
    }

    [Fact]
    public void StringConcatenationWithNull_IsNull()
    {
        // Were: 'a' | '2'
        Assert.Equal("null | null", Single("RETURN 'a' + null, null + '2'"));
        Assert.Equal("null", Single("WITH 'a' AS s, null AS n RETURN s + n"));
    }

    [Fact]
    public void TemporalArithmeticWithNull_IsNull()
    {
        Assert.Equal("null", Single("WITH null AS i RETURN date('2026-06-15') + i"));
    }

    // ── Operators built on these ─────────────────────────────────────────────

    [Fact]
    public void InWithANullElement_IsNull()
    {
        // Was: false (and NOT of it true).
        Assert.Equal("null | null | true | false", Single("RETURN null IN [1, 2], NOT null IN [1, 2], 2 IN [1, 2], 3 IN [1, 2]"));
    }

    [Fact]
    public void NotOfANullStringPredicate_IsNull()
    {
        // STARTS WITH on null was already null; NOT turned it into true.
        Assert.Equal(new[] { "2" }, Rows("MATCH (p:P) WITH p, CASE WHEN p.id = 1 THEN null ELSE p.name END AS n " +
                                         "WHERE NOT n STARTS WITH 'C' RETURN p.id ORDER BY p.id"));
    }

    [Fact]
    public void CaseAndCoalesce_TreatAnUnknownConditionAsNotTrue()
    {
        Assert.Equal("'no' | false", Single("RETURN CASE WHEN null > 1 THEN 'yes' ELSE 'no' END, coalesce(null > 1, false)"));
    }

    [Fact]
    public void ConstantConjunctsNextToAnIndexedEquality_FoldWithThreeValuedLogic()
    {
        // The planner folds constant conjuncts next to an indexed equality. It folded NOT (null > 1)
        // to true and dropped it, returning the row.
        _conn.CreateIndex("P", "name");
        Assert.Equal("0", Single("MATCH (p:P) WHERE p.name = 'Ann' AND NOT (null > 1) RETURN count(p)"));
        Assert.Equal("0", Single("MATCH (p:P) WHERE p.name = 'Ann' AND (null = null) RETURN count(p)"));
        Assert.Equal("1", Single("MATCH (p:P) WHERE p.name = 'Ann' AND (null > 1 OR true) RETURN count(p)"));
    }
}
