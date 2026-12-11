using BogDb.Core.Main;
using Xunit;

namespace BogDb.Tests.Processor;

// Node tables commonly number their keys from 1, so the same key names a node in several tables.
// A relationship's endpoints must resolve to the tables its schema connects, not the first table
// that happens to hold the key.
public class SharedPrimaryKeyTraversalTests
{
    // A1 -AB-> B1, A1 -AA-> A2, A3 -AA-> A1, B1 -BB-> B2. A1 and B1 share key 1, A2 and B2 share key 2.
    private static BogConnection Open(BogDatabase db)
    {
        var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE A(id INT64 PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE NODE TABLE B(id INT64 PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE REL TABLE AB(FROM A TO B)").ThrowIfFailed();
        c.Query("CREATE REL TABLE AA(FROM A TO A)").ThrowIfFailed();
        c.Query("CREATE REL TABLE BB(FROM B TO B)").ThrowIfFailed();
        c.Query("CREATE (:A {id:1}), (:A {id:2}), (:A {id:3}), (:B {id:1}), (:B {id:2})").ThrowIfFailed();
        c.Query("MATCH (a:A {id:1}), (b:B {id:1}) CREATE (a)-[:AB]->(b)").ThrowIfFailed();
        c.Query("MATCH (a:A {id:1}), (b:A {id:2}) CREATE (a)-[:AA]->(b)").ThrowIfFailed();
        c.Query("MATCH (a:A {id:3}), (b:A {id:1}) CREATE (a)-[:AA]->(b)").ThrowIfFailed();
        c.Query("MATCH (a:B {id:1}), (b:B {id:2}) CREATE (a)-[:BB]->(b)").ThrowIfFailed();
        return c;
    }

    private static List<string> Rows(BogConnection c, string query)
    {
        var result = c.Query(query);
        result.ThrowIfFailed();
        var rows = new List<string>();
        while (result.HasNext())
            rows.Add(string.Join(",", result.GetNext().GetAsDictionary().Values.Select(v => v is null or DBNull ? "null" : v.ToString())));
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    [Fact]
    public void SingleHopsResolveEndpointsToTheirDeclaredTables()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = Open(db);
        Assert.Equal(["1"], Rows(c, "MATCH ()-[r:AB]->() RETURN count(r)"));
        Assert.Equal(["4"], Rows(c, "MATCH ()-[r]->() RETURN count(r)"));
        Assert.Equal(["B,1"], Rows(c, "MATCH (a:A {id:1})-[:AB]->(x) RETURN label(x), x.id"));
        Assert.Equal(["A,1"], Rows(c, "MATCH (x)-[:AB]->(b:B {id:1}) RETURN label(x), x.id"));
        Assert.Equal(["A,1"], Rows(c, "MATCH (b:B {id:1})<-[:AB]-(x) RETURN label(x), x.id"));
        Assert.Equal(["AA,A,2", "AB,B,1"], Rows(c, "MATCH (a:A {id:1})-[r]->(x) RETURN label(r), label(x), x.id"));
        Assert.Equal(["BB,B,2"], Rows(c, "MATCH (b:B {id:1})-[r]->(x) RETURN label(r), label(x), x.id"));
    }

    [Fact]
    public void ABoundSourceKeepsItsTable()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = Open(db);
        Assert.Equal(["AA,A,2", "AB,B,1"], Rows(c, "MATCH (a:A {id:1}) MATCH (a)-[r]->(x) RETURN label(r), label(x), x.id"));
        Assert.Equal(["BB,B,2"], Rows(c, "MATCH (b:B {id:1}) MATCH (b)-[r]->(x) RETURN label(r), label(x), x.id"));
    }

    [Fact]
    public void VariableLengthHopsFollowOnlyConnectionsFromTheCurrentTable()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = Open(db);
        Assert.Equal(["B,2"], Rows(c, "MATCH (a:A {id:1})-[:AB|AA|BB*2..2]->(x) RETURN label(x), x.id"));
        Assert.Empty(Rows(c, "MATCH (a:A {id:1})-[:AB|AA*2..2]->(x) RETURN x.id"));
        Assert.Equal(["A,2", "B,1"], Rows(c, "MATCH (a:A {id:1})-[:AB|AA*1..2]->(x) RETURN label(x), x.id"));
        Assert.Equal(["A,1"], Rows(c, "MATCH (b:B {id:1})<-[:AB|AA*1..1]-(x) RETURN label(x), x.id"));
        Assert.Equal(["A,1", "A,3"], Rows(c, "MATCH (b:B {id:1})<-[:AB|AA*1..2]-(x) RETURN label(x), x.id"));
        Assert.Equal(["A,1", "B,2"], Rows(c, "MATCH (b:B {id:1})-[:AB|BB*1..1]-(x) RETURN label(x), x.id"));
        Assert.Empty(Rows(c, "MATCH (b:B {id:1})-[:AB|BB*2..2]-(x) RETURN x.id"));
        Assert.Equal(["A,1", "A,2", "A,3"], Rows(c, "MATCH (b:B {id:1})-[:AB|AA*1..2]-(x) RETURN label(x), x.id"));
    }

    [Fact]
    public void UndirectedHopsReachNodesOnTheSourceSideOfTheSchema()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE A(id INT64 PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE NODE TABLE B(id INT64 PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE REL TABLE AB(FROM A TO B)").ThrowIfFailed();
        c.Query("CREATE (:A {id:7})-[:AB]->(:B {id:8})").ThrowIfFailed();
        // The pattern's B endpoint rules out the A-to-B orientation but not B-to-A.
        Assert.Equal(["A,7"], Rows(c, "MATCH (b:B {id:8})-[:AB]-(x) RETURN label(x), x.id"));
        Assert.Equal(["A,7"], Rows(c, "MATCH (b:B)-[:AB]-(x:A) RETURN label(x), x.id"));
        Assert.Equal(["A,7"], Rows(c, "MATCH (b:B {id:8})-[:AB*1..2]-(x) RETURN label(x), x.id"));
        Assert.Equal(["B,8"], Rows(c, "MATCH (a:A {id:7})-[:AB]-(x) RETURN label(x), x.id"));
    }

    [Fact]
    public void MergeFindsTheExistingEdgeBetweenNodesThatShareAKey()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = Open(db);
        c.Query("MATCH (a:A {id:1}), (b:B {id:1}) MERGE (a)-[:AB]->(b)").ThrowIfFailed();
        c.Query("MERGE (:A {id:1})-[:AB]->(:B {id:1})").ThrowIfFailed();
        Assert.Equal(["1"], Rows(c, "MATCH (a:A)-[r:AB]->(b:B) RETURN count(r)"));
        c.Query("MATCH (b:B {id:1}), (x:B {id:2}) MERGE (b)-[:BB]->(x)").ThrowIfFailed();
        Assert.Equal(["1"], Rows(c, "MATCH ()-[r:BB]->() RETURN count(r)"));
    }

    [Fact]
    public void LabelNamesTheTableOfANodeOrRelationship()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = Open(db);
        Assert.Equal(["A", "A", "A", "B", "B"], Rows(c, "MATCH (x) RETURN label(x)"));
        Assert.Equal(["B"], Rows(c, "MATCH (x:B {id:2}) RETURN labels(x)"));
        Assert.Equal(["AB"], Rows(c, "MATCH ()-[r:AB]->() RETURN label(r)"));
        Assert.Null(c.Query("RETURN label(NULL)").ThrowIfFailed().Single().GetValue(0));
    }
}
