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

    // Null checks use IS NULL because GetAsDictionary() reports a null value as "".

    [Fact]
    public void Nextval_Increments_WithinOneDatabase()
    {
        Assert.Equal(1L, Scalar(_connA, "RETURN nextval('s') AS v"));
        Assert.Equal(2L, Scalar(_connA, "RETURN nextval('s') AS v"));
        Assert.Equal(2L, Scalar(_connA, "RETURN currval('s') AS v"));
    }

    [Fact]
    public void Counters_AreIndependentAcrossDatabases()
    {
        Scalar(_connA, "RETURN nextval('shared_name') AS v");
        Scalar(_connA, "RETURN nextval('shared_name') AS v");
        Scalar(_connA, "RETURN nextval('shared_name') AS v");

        // Same name in database B starts from scratch and leaves A untouched.
        Assert.Equal(true, Scalar(_connB, "RETURN currval('shared_name') IS NULL AS v"));
        Assert.Equal(1L, Scalar(_connB, "RETURN nextval('shared_name') AS v"));
        Assert.Equal(3L, Scalar(_connA, "RETURN currval('shared_name') AS v"));
    }

    [Fact]
    public void Setval_AffectsOnlyItsOwnDatabase()
    {
        Scalar(_connA, "RETURN nextval('s') AS v");
        Assert.Equal(100L, Scalar(_connB, "RETURN setval('s', 100) AS v"));

        Assert.Equal(1L, Scalar(_connA, "RETURN currval('s') AS v"));
        Assert.Equal(101L, Scalar(_connB, "RETURN nextval('s') AS v"));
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

    [Theory]
    [InlineData("list_transform")]
    [InlineData("list_apply")]
    public void NamedListTransform_UsesTheActiveDatabase(string function)
    {
        Scalar(_connB, "RETURN setval('s', 40) AS v");
        var query = $"UNWIND ['s'] AS name UNWIND {function}([name,name], 'nextval') AS v RETURN v";
        Assert.Equal(new object?[] { 1L, 2L }, Rows(_connA, query).Select(r => r["v"]));
        Assert.Equal(new object?[] { 41L, 42L }, Rows(_connB, query).Select(r => r["v"]));
        Assert.Equal(2L, Scalar(_connA, "RETURN currval('s') AS v"));
    }
    [Fact]
    public void DeclaredSequence_UsesOptionsAndSurvivesReopen()
    {
        var path = System.IO.Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                Rows(conn, "CREATE NODE TABLE ticket(id INT64, PRIMARY KEY(id))");
                Rows(conn, "CREATE SEQUENCE ticket INCREMENT -2 MINVALUE -5 MAXVALUE -1 CYCLE");
                Assert.False(conn.Query("RETURN currval('ticket')").IsSuccess);
                Assert.False(conn.Query("CREATE SEQUENCE ticket").IsSuccess);
                Rows(conn, "CREATE SEQUENCE IF NOT EXISTS ticket START 20");
                Assert.Equal("ticket", Assert.Single(db.Catalog.GetSequenceEntries()).Name);
                Assert.Equal(-1L, Scalar(conn, "RETURN nextval('ticket') AS v"));
                Assert.Equal(-3L, Scalar(conn, "RETURN nextval('ticket') AS v"));
                var row = Assert.Single(Rows(conn, "CALL show_sequences() YIELD * WHERE name='ticket' RETURN *"));
                Assert.Equal(-2L, row["increment"]);
                Assert.Equal(-1L, row["start value"]);
                Assert.Equal(-5L, row["min value"]);
                Assert.Equal("True", row["cycle"]);
            }
            using (var db = BogDatabase.Open(path, new BogDatabaseOptions().WithReadOnly()))
            using (var conn = new BogConnection(db))
            {
                Assert.Equal(-3L, Scalar(conn, "RETURN currval('ticket') AS v"));
                Assert.False(conn.Query("RETURN nextval('ticket')").IsSuccess);
                Assert.False(conn.Query("CREATE SEQUENCE another").IsSuccess);
            }
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                Assert.Equal("ticket", Assert.Single(db.Catalog.GetSequenceEntries()).Name);
                Assert.Equal(-3L, Scalar(conn, "RETURN currval('ticket') AS v"));
                Assert.Equal(-5L, Scalar(conn, "RETURN nextval('ticket') AS v"));
                Assert.Equal(-1L, Scalar(conn, "RETURN nextval('ticket') AS v"));
                Assert.False(conn.Query("RETURN setval('ticket', 50)").IsSuccess);
                Rows(conn, "DROP SEQUENCE ticket");
                Rows(conn, "DROP SEQUENCE IF EXISTS ticket");
                Assert.Empty(db.Catalog.GetSequenceEntries());
                Assert.Empty(Rows(conn, "CALL show_sequences() RETURN *"));
                Rows(conn, "CREATE (:ticket {id:1})");
            }
        }
        finally { System.IO.Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData("INCREMENT 0")]
    [InlineData("MINVALUE 3 MAXVALUE 2")]
    [InlineData("START 0")]
    [InlineData("START 9223372036854775808")]
    [InlineData("START 1 START 2")]
    public void InvalidDefinitions_LeaveNoSequence(string options)
    {
        Assert.False(_connA.Query("CREATE SEQUENCE bad " + options).IsSuccess);
        Assert.Empty(Rows(_connA, "CALL show_sequences() RETURN *"));
    }

    [Theory]
    [InlineData("START -9223372036854775808 INCREMENT -1", long.MinValue)]
    [InlineData("START 9223372036854775807", long.MaxValue)]
    public void ExhaustedSequence_LeavesItsLastValueIntact(string options, long last)
    {
        Rows(_connA, "CREATE SEQUENCE boundary " + options);
        Assert.Equal(last, Scalar(_connA, "RETURN nextval('boundary') AS v"));
        Assert.False(_connA.Query("RETURN nextval('boundary')").IsSuccess);
        Assert.Equal(last, Scalar(_connA, "RETURN currval('boundary') AS v"));
    }


    [Fact]
    public void IfNotExistsPromotesImplicitCounterWithItsIssuedValue()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                Scalar(conn, "RETURN setval('carry', 8) AS v");
                Assert.False(conn.Query("CREATE SEQUENCE IF NOT EXISTS carry MAXVALUE 4").IsSuccess);
                Assert.Equal(8L, Scalar(conn, "RETURN currval('carry') AS v"));
                Rows(conn, "CREATE SEQUENCE IF NOT EXISTS carry INCREMENT 3");
                Rows(conn, "CREATE SEQUENCE IF NOT EXISTS carry INCREMENT 10");
            }
            using var reopened = BogDatabase.Open(path);
            using var reader = new BogConnection(reopened);
            Assert.Equal("carry", Assert.Single(reopened.Catalog.GetSequenceEntries()).Name);
            Assert.Equal(11L, Scalar(reader, "RETURN nextval('carry') AS v"));
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData("nextval('s')")]
    [InlineData("setval('s', 30)")]
    [InlineData("list_transform(['s'], 'nextval')")]
    public void ExplicitReadOnlyTransactionRejectsSequenceMutation(string expression)
    {
        Rows(_connA, "CREATE SEQUENCE s");
        Scalar(_connA, "RETURN nextval('s') AS v");
        Rows(_connA, "BEGIN TRANSACTION READ ONLY");
        var denied = _connA.Query("RETURN " + expression);
        Assert.False(denied.IsSuccess);
        Assert.Contains("read-only", denied.ErrorMessage);
        Assert.False(_connA.Query("RETURN nextval('implicit')").IsSuccess);
        Rows(_connA, "ROLLBACK");
        Assert.Equal(1L, Scalar(_connA, "RETURN currval('s') AS v"));
        Assert.Equal(1L, Scalar(_connA, "RETURN nextval('implicit') AS v"));
    }
}
