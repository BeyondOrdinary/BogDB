using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Processor;

/// <summary>
/// Regression tests for Cypher behaviors that differed from Kùzu: the =~ operator, uuid(), SET to
/// NULL, ORDER BY on a grouping expression, NULL ordering, DELETE of connected nodes and rows from
/// writes without RETURN.
/// </summary>
public class CypherParityFixTests
{
    private static BogConnection People(BogDatabase db)
    {
        var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE P(id INT64 PRIMARY KEY, name STRING, age INT64)").ThrowIfFailed();
        c.Query("CREATE NODE TABLE C(id INT64 PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE REL TABLE K(FROM P TO P)").ThrowIfFailed();
        c.Query("CREATE (:P {id: 1, name: 'Ann', age: 30}), (:P {id: 2, name: 'Bob', age: 25}), " +
                "(:P {id: 3, name: 'Cat', age: 35}), (:P {id: 4, name: 'Dan'}), (:C {id: 1})").ThrowIfFailed();
        c.Query("MATCH (a:P {id: 1}), (b:P {id: 2}) CREATE (a)-[:K]->(b)").ThrowIfFailed();
        return c;
    }

    private static List<object?[]> Rows(BogConnection c, string query)
    {
        var result = c.Query(query);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        var rows = new List<object?[]>();
        while (result.HasNext())
        {
            var row = result.GetNext();
            rows.Add(Enumerable.Range(0, row.Count).Select(row.GetValue).ToArray());
        }
        return rows;
    }

    private static List<object?> Column(BogConnection c, string query) => Rows(c, query).Select(r => r[0]).ToList();

    [Fact]
    public void RegexOperatorMatchesTheWholeString()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = People(db);

        Assert.Equal(new object?[] { true, false, true }, Rows(c, "RETURN 'abc' =~ 'a.c', 'abc' =~ 'b', 'abc' =~ '.*b.*'").Single());
        Assert.Equal(new object?[] { "Ann" }, Column(c, "MATCH (p:P) WHERE p.name =~ 'A.*' RETURN p.name"));
        Assert.Null(Rows(c, "RETURN NULL =~ 'a'").Single()[0]);
    }

    [Fact]
    public void UuidParsesItsArgument()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        const string id = "a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11";

        Assert.Equal(id, Rows(c, $"RETURN uuid('{id.ToUpperInvariant()}')").Single()[0]);
        Assert.Null(Rows(c, "RETURN uuid('not a uuid')").Single()[0]);
        Assert.True(Guid.TryParse(Rows(c, "RETURN uuid()").Single()[0]?.ToString(), out _));

        c.Query("CREATE NODE TABLE U(id INT64 PRIMARY KEY, u UUID)").ThrowIfFailed();
        c.Query($"CREATE (:U {{id: 1, u: uuid('{id}')}})").ThrowIfFailed();
        Assert.Equal(id, Column(c, "MATCH (x:U) RETURN x.u").Single());
    }

    [Fact]
    public void SettingNullReturnsNullInTheSameStatement()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = People(db);

        Assert.Equal(new object?[] { null, null }, Rows(c, "MATCH (p:P {id: 1}) SET p.age = NULL, p.name = NULL RETURN p.age, p.name").Single());
        Assert.Equal(new object?[] { true, true }, Rows(c, "MATCH (p:P {id: 1}) RETURN p.age IS NULL, p.name IS NULL").Single());
        Assert.Equal(new object?[] { true }, Rows(c, "MATCH (p:P {id: 2}) SET p.age = NULL RETURN p.age IS NULL").Single());
    }

    [Fact]
    public void OrderByAGroupingExpressionSortsTheGroups()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = People(db);

        Assert.Equal(new object?[] { "C", "P" }, Column(c, "MATCH (n) RETURN label(n), count(*) ORDER BY label(n)"));
        Assert.Equal(new object?[] { "P", "C" }, Column(c, "MATCH (n) RETURN label(n), count(*) ORDER BY label(n) DESC"));
        Assert.Equal(new object?[] { "C", "P" }, Column(c, "MATCH (n) RETURN label(n) AS l, count(*) ORDER BY l"));
    }

    [Fact]
    public void NullsSortAsTheLargestValue()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = People(db);

        Assert.Equal(new object?[] { "Bob", "Ann", "Cat", "Dan" }, Column(c, "MATCH (p:P) RETURN p.name ORDER BY p.age"));
        Assert.Equal(new object?[] { "Dan", "Cat", "Ann", "Bob" }, Column(c, "MATCH (p:P) RETURN p.name ORDER BY p.age DESC"));
        Assert.Equal(new object?[] { "Ann", "Cat" }, Column(c, "MATCH (p:P) RETURN p.name ORDER BY p.age SKIP 1 LIMIT 2"));
        Assert.Equal(new object?[] { "Bob", "Ann" }, Column(c, "MATCH (p:P) RETURN p.name ORDER BY p.age LIMIT 2"));
        Assert.Equal(new object?[] { 25L, 30L, 35L, null }, Column(c, "UNWIND [30, NULL, 25, 35] AS x RETURN x ORDER BY x"));
    }

    [Fact]
    public void DeleteRefusesANodeWithRelationships()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = People(db);

        var result = c.Query("MATCH (p:P {id: 2}) DELETE p");
        Assert.False(result.IsSuccess);
        Assert.Contains("DETACH DELETE", result.ErrorMessage);
        Assert.Equal(new object?[] { 4L }, Column(c, "MATCH (p:P) RETURN count(*)"));
        Assert.Equal(new object?[] { 1L }, Column(c, "MATCH ()-[k:K]->() RETURN count(k)"));

        c.Query("MATCH (p:P {id: 3}) DELETE p").ThrowIfFailed();
        c.Query("MATCH (p:P {id: 2}) DETACH DELETE p").ThrowIfFailed();
        Assert.Equal(new object?[] { 2L }, Column(c, "MATCH (p:P) RETURN count(*)"));
        Assert.Equal(new object?[] { 0L }, Column(c, "MATCH ()-[k:K]->() RETURN count(k)"));
    }

    [Theory]
    [InlineData("MATCH (a:P {id: 3}), (b:P {id: 4}) CREATE (a)-[:K]->(b)")]
    [InlineData("MATCH (p:P {id: 4}) SET p.age = 50")]
    [InlineData("MATCH (p:P {id: 3}) DELETE p")]
    [InlineData("MATCH ()-[k:K]->() DELETE k")]
    [InlineData("MERGE (p:P {id: 9})")]
    [InlineData("CREATE (:P {id: 10})")]
    public void WritesWithoutReturnProduceNoRows(string query)
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = People(db);

        Assert.Empty(Rows(c, query));
    }
}
