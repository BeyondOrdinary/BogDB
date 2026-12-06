using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Processor;

/// <summary>
/// A node table's primary key is unique and required. Regressions: CREATE with an existing key
/// silently overwrote the node; tables keyed on a column other than "id" accepted duplicates
/// (nodes were keyed on a random GUID); a missing key stored a GUID string in the key column;
/// SET could change a key; COPY kept the last of duplicate rows.
/// </summary>
public sealed class PrimaryKeyEnforcementTests : IDisposable
{
    private const string Duplicate = "Found duplicated primary key value";

    private readonly BogDatabase _db = BogDatabase.CreateInMemory();
    private readonly BogConnection _conn;
    private readonly List<string> _tempPaths = new();

    public PrimaryKeyEnforcementTests()
    {
        _conn = new BogConnection(_db);
        Ok("CREATE NODE TABLE Item (id INT64, name STRING, PRIMARY KEY(id))");
        Ok("CREATE NODE TABLE Person (name STRING, age INT64, PRIMARY KEY(name))");
    }

    public void Dispose()
    {
        _conn.Dispose();
        _db.Dispose();
        foreach (var path in _tempPaths)
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else if (File.Exists(path)) File.Delete(path);
        }
    }

    private List<Dictionary<string, object?>> Ok(string query, BogConnection? conn = null)
    {
        var result = (conn ?? _conn).Query(query);
        Assert.True(result.IsSuccess, $"{query}\n{result.ErrorMessage}");
        var rows = new List<Dictionary<string, object?>>();
        while (result.HasNext())
            rows.Add(result.GetNext().GetAsDictionary());
        return rows;
    }

    private string Fails(string query, BogConnection? conn = null)
    {
        var result = (conn ?? _conn).Query(query);
        Assert.False(result.IsSuccess, $"Expected failure: {query}");
        return result.ErrorMessage;
    }

    private long Count(string match) => (long)Assert.Single(Ok($"{match} RETURN count(*) AS n"))["n"]!;

    // ── CREATE ────────────────────────────────────────────────────────────────

    [Fact]
    public void Create_WithExistingKey_FailsAndKeepsTheOriginal()
    {
        Ok("CREATE (:Item {id: 1, name: 'a'})");

        Assert.Contains(Duplicate, Fails("CREATE (:Item {id: 1, name: 'b'})"));
        Assert.Equal("a", Assert.Single(Ok("MATCH (i:Item) RETURN i.name AS name"))["name"]);
    }

    [Fact]
    public void Create_DuplicateWithinOneStatement_FailsAndWritesNothing()
    {
        Assert.Contains(Duplicate, Fails("UNWIND [5, 5] AS k CREATE (:Item {id: k})"));
        Assert.Equal(0L, Count("MATCH (i:Item)"));
    }

    [Fact]
    public void Create_OnTableKeyedByAnotherColumn_RejectsDuplicates()
    {
        Ok("CREATE (:Person {name: 'ann', age: 1})");

        Assert.Contains(Duplicate, Fails("CREATE (:Person {name: 'ann', age: 2})"));
        Assert.Equal(1L, Assert.Single(Ok("MATCH (p:Person {name: 'ann'}) RETURN p.age AS age"))["age"]);
    }

    [Fact]
    public void Create_WithoutKey_Fails()
    {
        Assert.Contains("primary key 'id' must be given a value", Fails("CREATE (:Item {name: 'no key'})"));
        Assert.Contains("primary key 'name' must be given a value", Fails("CREATE (:Person {age: 3})"));
        Assert.Equal(0L, Count("MATCH (i:Item)"));

        // The key column stays well-typed, so key comparisons keep working.
        Ok("CREATE (:Item {id: 5})");
        Assert.Equal(1L, Count("MATCH (i:Item) WHERE i.id = 5"));
    }

    [Fact]
    public void Create_AfterDelete_ReusesTheKey()
    {
        Ok("CREATE (:Item {id: 1, name: 'first'})");
        Ok("MATCH (i:Item {id: 1}) DELETE i");
        Ok("CREATE (:Item {id: 1, name: 'second'})");
        Assert.Equal("second", Assert.Single(Ok("MATCH (i:Item) RETURN i.name AS name"))["name"]);

        // Within one statement too.
        Ok("MATCH (i:Item {id: 1}) DELETE i WITH count(*) AS gone CREATE (:Item {id: 1, name: 'third'})");
        Assert.Equal("third", Assert.Single(Ok("MATCH (i:Item) RETURN i.name AS name"))["name"]);
    }

    [Fact]
    public void Create_AfterDelete_InOneTransaction_ReusesTheKey()
    {
        Ok("CREATE (:Item {id: 1, name: 'first'})");
        Ok("BEGIN TRANSACTION");
        Ok("MATCH (i:Item {id: 1}) DELETE i");
        Ok("CREATE (:Item {id: 1, name: 'second'})");
        Ok("COMMIT");
        Assert.Equal("second", Assert.Single(Ok("MATCH (i:Item) RETURN i.name AS name"))["name"]);
    }

    // ── MERGE ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Merge_OnExistingKey_MatchesInsteadOfFailing()
    {
        Ok("CREATE (:Item {id: 1, name: 'a'})");
        Assert.Equal("a", Assert.Single(Ok("MERGE (i:Item {id: 1}) RETURN i.name AS name"))["name"]);

        Ok("CREATE (:Person {name: 'ann', age: 1})");
        Assert.Equal(1L, Assert.Single(Ok("MERGE (p:Person {name: 'ann'}) RETURN p.age AS age"))["age"]);
        Assert.Equal(1L, Count("MATCH (p:Person)"));
    }

    [Fact]
    public void Merge_ConflictingWithExistingKey_FailsOnAnyKeyColumn()
    {
        Ok("CREATE (:Person {name: 'ann', age: 1})");

        Assert.Contains(Duplicate, Fails("MERGE (p:Person {name: 'ann', age: 9})"));
        Assert.Equal(1L, Count("MATCH (p:Person)"));
    }

    [Fact]
    public void Merge_ThenCreate_AgreeOnTheKey()
    {
        Ok("MERGE (p:Person {name: 'bob', age: 2})");
        Assert.Contains(Duplicate, Fails("CREATE (:Person {name: 'bob', age: 3})"));
        Assert.Contains("must be given a value", Fails("MERGE (p:Person {age: 4})"));
    }

    // ── SET ───────────────────────────────────────────────────────────────────

    [Fact]
    public void Set_OnPrimaryKey_IsRejected()
    {
        Ok("CREATE (:Item {id: 1, name: 'a'}), (:Item {id: 2, name: 'b'})");
        Ok("CREATE (:Person {name: 'ann', age: 1})");

        Assert.Contains("used as primary key", Fails("MATCH (i:Item {id: 2}) SET i.id = 1"));
        Assert.Contains("used as primary key", Fails("MATCH (p:Person) SET p.name = 'eve'"));
        Assert.Contains("used as primary key", Fails("MERGE (i:Item {id: 3}) ON CREATE SET i.id = 4"));

        Ok("MATCH (i:Item {id: 2}) SET i.name = 'still fine'");
        Assert.Equal(new object?[] { 1L, 2L }, Ok("MATCH (i:Item) RETURN i.id AS id ORDER BY id").Select(r => r["id"]));
    }

    // ── COPY ──────────────────────────────────────────────────────────────────

    private string Csv(params string[] lines)
    {
        var path = Path.Combine(Path.GetTempPath(), $"bogdb-pk-{Guid.NewGuid():N}.csv");
        File.WriteAllLines(path, lines);
        _tempPaths.Add(path);
        return path;
    }

    [Fact]
    public void Copy_WithDuplicateKeysInFile_FailsAndLoadsNothing()
    {
        var path = Csv("id,name", "1,x", "2,y", "1,z");

        Assert.Contains(Duplicate, Fails($"COPY Item FROM '{path}' (header=true)"));
        Assert.Equal(0L, Count("MATCH (i:Item)"));
    }

    [Fact]
    public void Copy_WithKeyAlreadyInTable_Fails()
    {
        Ok("CREATE (:Item {id: 2, name: 'existing'})");
        var path = Csv("id,name", "1,x", "2,y");

        Assert.Contains(Duplicate, Fails($"COPY Item FROM '{path}' (header=true)"));
        Assert.Equal("existing", Assert.Single(Ok("MATCH (i:Item) RETURN i.name AS name"))["name"]);
    }

    [Fact]
    public void Copy_WithUniqueKeys_Loads()
    {
        var path = Csv("id,name", "1,x", "2,y");
        Ok($"COPY Item FROM '{path}' (header=true)");
        Assert.Equal(2L, Count("MATCH (i:Item)"));
    }

    // ── Durability ────────────────────────────────────────────────────────────

    [Fact]
    public void FailedCreate_IsNotRestoredOnReopen()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"bogdb-pk-{Guid.NewGuid():N}");
        _tempPaths.Add(dir);
        var path = Path.Combine(dir, "db.bogdb");
        Directory.CreateDirectory(dir);

        using (var db = BogDatabase.Open(path))
        using (var conn = new BogConnection(db))
        {
            Ok("CREATE NODE TABLE Item (id INT64, name STRING, PRIMARY KEY(id))", conn);
            Ok("CREATE (:Item {id: 1, name: 'kept'})", conn);
            Assert.Contains(Duplicate, Fails("CREATE (:Item {id: 1, name: 'rejected'})", conn));
            Assert.Contains(Duplicate, Fails("UNWIND [2, 2] AS k CREATE (:Item {id: k, name: 'rejected'})", conn));
        }

        using (var db = BogDatabase.Open(path))
        using (var conn = new BogConnection(db))
        {
            var rows = Ok("MATCH (i:Item) RETURN i.id AS id, i.name AS name ORDER BY id", conn);
            Assert.Equal(new object?[] { 1L }, rows.Select(r => r["id"]));
            Assert.Equal("kept", rows[0]["name"]);
        }
    }

    [Fact]
    public void CopyCannotWriteInsideExplicitReadOnlyTransaction()
    {
        Ok("CREATE (:Item {id:1})");
        var csv = Csv("id,name", "2,new", "1,duplicate");
        Ok("BEGIN TRANSACTION READ ONLY");
        Assert.Contains("read-only", Fails($"COPY Item FROM '{csv}' (header=true)"));
        Ok("ROLLBACK");
        Assert.Equal(1L, Count("MATCH (:Item)"));
    }

    [Fact]
    public void SetCannotRenamePrimaryKeyThroughWithAlias()
    {
        Ok("CREATE (:Person {name:'ann'})");
        Assert.Contains("used as primary key", Fails("MATCH (p:Person) WITH p AS other SET other.name = 'eve'"));
        Assert.Equal("ann", Assert.Single(Ok("MATCH (p:Person) RETURN p.name AS name"))["name"]);
    }

    [Theory]
    [InlineData("MATCH (p:P) SET p = $props")]
    [InlineData("MERGE (p:P {name:'ann'}) ON MATCH SET p = $props")]
    [InlineData("MERGE (p:P {name:'ann'})-[:R]->(p) ON MATCH SET p = $props")]
    [InlineData("MERGE (p:P {name:'ann'})-[:R]->(p)-[:S]->(p) ON MATCH SET p = $props")]
    public void ReplacingNodeMapPreservesDeclaredKeyAndCanChangeOrdinaryId(string statement)
    {
        Ok("CREATE NODE TABLE P (name STRING, id INT64, PRIMARY KEY(name))");
        Ok("CREATE (:P {name:'ann', id:42})");
        Ok("CREATE REL TABLE R (FROM P TO P)");
        Ok("CREATE REL TABLE S (FROM P TO P)");
        Ok("MATCH (p:P) CREATE (p)-[:R]->(p), (p)-[:S]->(p)");
        var props = new Dictionary<string, object?> { ["id"] = 123L, ["name"] = "eve" };
        var parameters = new Dictionary<string, object?> { ["props"] = props };
        Assert.Contains("primary key", _conn.Query(statement, parameters).ErrorMessage);
        props["name"] = null;
        Assert.Contains("primary key", _conn.Query(statement, parameters).ErrorMessage);
        props.Remove("name");
        var result = _conn.Query(statement, parameters);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        var row = Assert.Single(Ok("MATCH (p:P) RETURN p.name AS name,p.id AS id"));
        Assert.Equal("ann", row["name"]);
        Assert.Equal(123L, row["id"]);
    }

    [Theory]
    [InlineData("MERGE (p:P {name:'ann', id:42}) RETURN p.id AS id")]
    [InlineData("MERGE (p:P {name:'ann'}) RETURN p.id AS id")]
    public void MergeResolvesOrdinaryIdIndependentlyOfStorageKey(string query)
    {
        Ok("CREATE NODE TABLE P (name STRING, id INT64, PRIMARY KEY(name))");
        Ok("CREATE (:P {name:'ann', id:42})");
        Assert.Equal(42L, Assert.Single(Ok(query))["id"]);
        Assert.Equal(1L, Count("MATCH (:P)"));
    }

    [Fact]
    public void FailedWriteMakesExplicitTransactionRollbackOnly()
    {
        Ok("BEGIN TRANSACTION");
        Ok("CREATE (:Item {id:99})");
        Assert.Contains(Duplicate, Fails("UNWIND [1,1] AS x CREATE (:Item {id:x})"));
        Assert.Contains("Roll back", Fails("CHECKPOINT"));
        Assert.Contains("Roll back", Fails("COMMIT"));
        Assert.Throws<InvalidOperationException>(() => _conn.Commit());
        Ok("ROLLBACK");
        Assert.Equal(0L, Count("MATCH (:Item)"));
        Ok("CREATE (:Item {id:1})");
    }

    [Theory]
    [InlineData("MATCH (p:P) SET p.id=88")]
    [InlineData("MATCH (p:P) MERGE (p)-[:R]->(p) ON CREATE SET p.id=88")]
    public void NodeAssignmentUsesMatchedTableEvenWhenStorageKeysOverlap(string query)
    {
        Ok("CREATE NODE TABLE P (name INT64, id INT64, PRIMARY KEY(name))");
        Ok("CREATE REL TABLE R (FROM P TO P)");
        Ok("CREATE (:Item {id:1}), (:P {name:1,id:42})");
        Ok(query);
        Assert.Equal(88L, Assert.Single(Ok("MATCH (p:P) RETURN p.id AS id"))["id"]);
        Assert.Equal(1L, Assert.Single(Ok("MATCH (i:Item) RETURN i.id AS id"))["id"]);
    }

    [Fact]
    public void MixedSetItemsRunInOrderOnTheirBoundEntities()
    {
        Ok("CREATE REL TABLE R (FROM Person TO Person, w INT64)");
        Ok("CREATE (:Person {name:'a',age:2}), (:Person {name:'b',age:3})");
        Ok("MATCH (a:Person {name:'a'}), (b:Person {name:'b'}) CREATE (a)-[r:R]->(b) " +
            "SET a.age=4, r.w=a.age+1, b.age=r.w+1");
        var row = Assert.Single(Ok("MATCH (a:Person)-[r:R]->(b:Person) RETURN a.age AS a,r.w AS w,b.age AS b"));
        Assert.Equal(4L, row["a"]);
        Assert.Equal(5L, row["w"]);
        Assert.Equal(6L, row["b"]);
    }

    [Theory]
    [InlineData("MATCH (p:person) SET p=$m")]
    [InlineData("MATCH (p:person) MERGE (p)-[:R]->(p) ON CREATE SET p=$m")]
    public void NodeMapAssignmentAcceptsDifferentLabelCase(string query)
    {
        Ok("CREATE (:Person {name:'a',age:9})");
        Ok("CREATE REL TABLE R (FROM Person TO Person)");
        var result = _conn.Query(query, new Dictionary<string, object?> { ["m"] = new Dictionary<string, object> { ["age"] = 42L } });
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal(42L, Assert.Single(Ok("MATCH (p:Person) RETURN p.age AS age"))["age"]);
    }
}
