using System;
using System.Collections.Generic;
using System.Linq;
using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Function;

/// <summary>
/// Sequences belong to one database: nextval/currval/setval and SHOW_SEQUENCES never see
/// or change another database's counters, even in the same process.
/// </summary>
public sealed class SequenceIsolationTests : IDisposable
{
    private readonly BogDatabase _dbA = BogDatabase.CreateInMemory();
    private readonly BogDatabase _dbB = BogDatabase.CreateInMemory();
    private readonly BogConnection _connA;
    private readonly BogConnection _connB;

    public SequenceIsolationTests()
    {
        _connA = new BogConnection(_dbA);
        _connB = new BogConnection(_dbB);
    }

    public void Dispose()
    {
        _connA.Dispose();
        _connB.Dispose();
        _dbA.Dispose();
        _dbB.Dispose();
    }

    private static List<Dictionary<string, object?>> Rows(BogConnection conn, string query)
    {
        var result = conn.Query(query);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        var rows = new List<Dictionary<string, object?>>();
        while (result.HasNext())
            rows.Add(result.GetNext().GetAsDictionary());
        return rows;
    }

    private static object? Scalar(BogConnection conn, string query) => Rows(conn, query).Single()["v"];

    // Note: assertions compare counters rather than expecting nextval to return 1, 2, 3.
    // A standalone RETURN currently evaluates its expressions twice (expression scan, then
    // projection), so each `RETURN nextval(...)` advances the counter by 2. That is separate
    // from per-database isolation, and the golden corpus (serial-sequence) records it as-is.
    // Null checks use IS NULL because GetAsDictionary() reports a null value as "".

    [Fact]
    public void Nextval_Increments_WithinOneDatabase()
    {
        var first = (long)Scalar(_connA, "RETURN nextval('s') AS v")!;
        var second = (long)Scalar(_connA, "RETURN nextval('s') AS v")!;

        Assert.True(second > first, $"Expected {second} > {first}");
        Assert.Equal(second, Scalar(_connA, "RETURN currval('s') AS v"));
    }

    [Fact]
    public void Counters_AreIndependentAcrossDatabases()
    {
        var firstInA = (long)Scalar(_connA, "RETURN nextval('shared_name') AS v")!;
        Scalar(_connA, "RETURN nextval('shared_name') AS v");
        var lastInA = (long)Scalar(_connA, "RETURN nextval('shared_name') AS v")!;

        // Same name in database B starts from scratch and leaves A untouched.
        Assert.Equal(true, Scalar(_connB, "RETURN currval('shared_name') IS NULL AS v"));
        Assert.Equal(firstInA, Scalar(_connB, "RETURN nextval('shared_name') AS v"));
        Assert.Equal(lastInA, Scalar(_connA, "RETURN currval('shared_name') AS v"));
    }

    [Fact]
    public void Setval_AffectsOnlyItsOwnDatabase()
    {
        var inA = (long)Scalar(_connA, "RETURN nextval('s') AS v")!;
        Assert.Equal(100L, Scalar(_connB, "RETURN setval('s', 100) AS v"));

        Assert.Equal(inA, Scalar(_connA, "RETURN currval('s') AS v"));
        var nextInB = (long)Scalar(_connB, "RETURN nextval('s') AS v")!;
        Assert.True(nextInB > 100, $"Expected {nextInB} > 100");
        Assert.Equal(nextInB, Scalar(_connB, "RETURN currval('s') AS v"));
    }

    [Fact]
    public void ShowSequences_ListsOnlyThisDatabasesSequences()
    {
        Scalar(_connA, "RETURN nextval('only_in_a') AS v");
        Scalar(_connB, "RETURN nextval('only_in_b') AS v");

        var namesA = Rows(_connA, "CALL SHOW_SEQUENCES() RETURN *").Select(r => r["name"]?.ToString()).ToList();
        var namesB = Rows(_connB, "CALL SHOW_SEQUENCES() RETURN *").Select(r => r["name"]?.ToString()).ToList();

        Assert.Equal(new[] { "only_in_a" }, namesA);
        Assert.Equal(new[] { "only_in_b" }, namesB);
    }

    [Fact]
    public void Nextval_InPredicate_IsEvaluatedPerRow_NotAtPlanTime()
    {
        Rows(_connA, "CREATE NODE TABLE Item (id INT64, PRIMARY KEY(id))");
        Rows(_connA, "CREATE (:Item {id: 1}), (:Item {id: 2}), (:Item {id: 3})");

        var count = Scalar(_connA, "MATCH (i:Item) WHERE nextval('per_row') > 0 RETURN count(*) AS v");

        Assert.Equal(3L, count);
        Assert.Equal(3L, Scalar(_connA, "RETURN currval('per_row') AS v"));
    }

    [Fact]
    public void Sequences_DoNotSurviveDisposeAndReopen_InMemory()
    {
        Scalar(_connA, "RETURN nextval('s') AS v");

        using var fresh = BogDatabase.CreateInMemory();
        using var conn = new BogConnection(fresh);
        Assert.Equal(true, Scalar(conn, "RETURN currval('s') IS NULL AS v"));
        Assert.Empty(Rows(conn, "CALL SHOW_SEQUENCES() RETURN *"));
    }
}
