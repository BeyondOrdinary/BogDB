using BogDb.Core.Common;
using BogDb.Core.Main;
using BogDb.Core.Processor.Operator.Persistent.Reader.CSV;
using Xunit;

namespace BogDb.Tests.Processor;

/// <summary>
/// Regressions from the review of the 2.0 and 2.1 changes: bound endpoints and equal keys in
/// traversal, CSV parsing and validation for COPY, list defaults, and public API compatibility.
/// </summary>
public class ReviewFindingTests : IDisposable
{
    private readonly List<string> _files = [];

    public void Dispose()
    {
        foreach (var file in _files)
            if (File.Exists(file)) File.Delete(file);
    }

    private string Csv(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"bogdb-review-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, content);
        _files.Add(path);
        return path;
    }

    private static List<object?> Column(BogConnection c, string query)
    {
        var result = c.Query(query);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        var values = new List<object?>();
        while (result.HasNext()) values.Add(result.GetNext().GetValue(0));
        return values;
    }

    private static object?[] Items(object? list) => ((System.Collections.IEnumerable)list!).Cast<object?>().ToArray();

    private static BogConnection SharedKeys(BogDatabase db, params string[] connections)
    {
        var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE A(id INT64 PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE NODE TABLE B(id INT64 PRIMARY KEY)").ThrowIfFailed();
        c.Query($"CREATE REL TABLE G({string.Join(", ", connections)})").ThrowIfFailed();
        c.Query("CREATE (:A {id: 1}), (:B {id: 1})").ThrowIfFailed();
        c.Query("MATCH (a:A {id: 1}), (b:B {id: 1}) CREATE (a)-[:G]->(b)").ThrowIfFailed();
        return c;
    }

    [Fact]
    public void ABoundDestinationKeepsItsTable()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = SharedKeys(db, "FROM A TO B", "FROM A TO A");

        // z is A(1); the only edge ends at B(1), which shares the key.
        Assert.Equal(new object?[] { 0L },
            Column(c, "MATCH (z) WHERE label(z) = 'A' WITH z MATCH (a:A)-[r:G]->(z) RETURN count(r)"));
        c.Query("MATCH (z) WHERE label(z) = 'A' WITH z MATCH (a:A)-[r:G]->(z) DELETE r").ThrowIfFailed();
        Assert.Equal(new object?[] { 1L }, Column(c, "MATCH ()-[r:G]->() RETURN count(r)"));

        Assert.Equal(new object?[] { 1L },
            Column(c, "MATCH (z) WHERE label(z) = 'B' WITH z MATCH (a:A)-[r:G]->(z) RETURN count(r)"));
    }

    [Fact]
    public void UndirectedHopsKeepEdgesBetweenEqualKeysInDifferentTables()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = SharedKeys(db, "FROM A TO B", "FROM A TO A");

        Assert.Equal(new object?[] { 1L }, Column(c, "MATCH (b:B)-[:G*1..2]-(a:A) RETURN count(*)"));
        Assert.Equal(new object?[] { 1L }, Column(c, "MATCH (b:B)<-[:G*1..2]-(a:A) RETURN count(*)"));
        Assert.Equal(new object?[] { 1L }, Column(c, "MATCH (a:A)-[:G*1..2]-(b:B) RETURN count(*)"));
    }

    [Fact]
    public void UndirectedHopsCountASelfLoopAsASingleHopDoes()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = SharedKeys(db, "FROM A TO B", "FROM A TO A");
        c.Query("MATCH (a:A {id: 1}) CREATE (a)-[:G]->(a)").ThrowIfFailed();

        // An undirected hop reads a self-loop from both adjacency lists, as Kùzu does.
        Assert.Equal(Column(c, "MATCH (a:A)-[:G]-(x:A) RETURN count(*)"),
            Column(c, "MATCH (a:A)-[:G*1..1]-(x:A) RETURN count(*)"));
        Assert.Equal(new object?[] { 1L }, Column(c, "MATCH (b:B)-[:G*1..1]-(a:A) RETURN count(*)"));
    }

    [Fact]
    public void TheOneArgumentReadAllRowsOverloadIsPublic()
    {
        var method = typeof(CSVReader).GetMethod(nameof(CSVReader.ReadAllRows), [typeof(int)]);
        Assert.NotNull(method);
        Assert.True(method!.IsPublic);

        using var reader = new CSVReader("id,name\n1,\"a, b\"\n", treatAsContent: true);
        Assert.Equal(new[] { "1", "a, b" }, reader.ReadAllRows(2).Single());
    }

    [Fact]
    public void ParsedDescriptorsCompareByValue()
    {
        Assert.Equal(DeclaredTypeDescriptor.Parse("INT64"), DeclaredTypeDescriptor.Parse("INT64"));
        Assert.Equal(DeclaredTypeDescriptor.Parse("FLOAT[3]"), DeclaredTypeDescriptor.Parse("FLOAT[3]"));
        Assert.Equal(DeclaredTypeDescriptor.Parse("FLOAT[3]").GetHashCode(), DeclaredTypeDescriptor.Parse("FLOAT[3]").GetHashCode());
        Assert.NotEqual(DeclaredTypeDescriptor.Parse("FLOAT[3]"), DeclaredTypeDescriptor.Parse("FLOAT[4]"));
        var lookup = new HashSet<DeclaredTypeDescriptor> { DeclaredTypeDescriptor.Parse("INT64[][2]") };
        Assert.Contains(DeclaredTypeDescriptor.Parse("INT64[][2]"), lookup);
    }

    [Fact]
    public void ListDefaultsApplyToLaterInserts()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE T(id INT64 PRIMARY KEY)").ThrowIfFailed();
        c.Query("CREATE (:T {id: 1})").ThrowIfFailed();
        c.Query("ALTER TABLE T ADD a INT64[2] DEFAULT [7, 8]").ThrowIfFailed();
        c.Query("ALTER TABLE T ADD n INT64 DEFAULT 5").ThrowIfFailed();

        c.Query("CREATE (:T {id: 2})").ThrowIfFailed();
        c.BeginWriteTransaction();
        c.UpsertNode("T", 3L, new Dictionary<string, object> { ["id"] = 3L });
        c.Commit();

        foreach (var id in new[] { 1, 2, 3 })
        {
            Assert.Equal(new object?[] { 7L, 8L }, Items(Column(c, $"MATCH (t:T {{id: {id}}}) RETURN t.a").Single()));
            Assert.Equal(new object?[] { 5L }, Column(c, $"MATCH (t:T {{id: {id}}}) RETURN t.n"));
        }
    }

    [Fact]
    public void CopyRejectsListElementsThatAreNotTheDeclaredType()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE T(id INT64 PRIMARY KEY, b BOOL[2], d DATE[2], n INT64[1])").ThrowIfFailed();

        c.Query($"COPY T FROM '{Csv("id,b,d,n\n1,\"[FALSE,true]\",\"[2024-01-02,2024-02-03]\",[5]\n")}' (header=true)").ThrowIfFailed();
        Assert.Equal(new object?[] { false, true }, Items(Column(c, "MATCH (t:T) RETURN t.b").Single()));
        Assert.Equal(new object?[] { "2024-01-02", "2024-02-03" }, Items(Column(c, "MATCH (t:T) RETURN t.d").Single()));

        foreach (var row in new[] { "2,\"[FALSE,invalid]\",,", "3,,\"[nonsense,alsoInvalid]\",", "4,,,[x]" })
        {
            var result = c.Query($"COPY T FROM '{Csv("id,b,d,n\n" + row + "\n")}' (header=true)");
            Assert.False(result.IsSuccess, row);
            Assert.Contains("is not a valid", result.ErrorMessage);
        }
        Assert.Equal(new object?[] { 1L }, Column(c, "MATCH (t:T) RETURN count(*)"));
    }

    [Fact]
    public void CopyKeepsWhitespaceInsideQuotedStrings()
    {
        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE S(k STRING PRIMARY KEY, v STRING)").ThrowIfFailed();
        c.Query($"COPY S FROM '{Csv("k,v\n\" abc \",\"  hello  \"\nabc, plain \n")}' (header=true)").ThrowIfFailed();

        Assert.Equal(new object?[] { " abc ", "abc" }, Column(c, "MATCH (s:S) RETURN s.k ORDER BY s.k"));
        Assert.Equal(new object?[] { "  hello  ", "plain" }, Column(c, "MATCH (s:S) RETURN s.v ORDER BY s.k"));
    }

    [Fact]
    public void BracketsInsideQuotedListElementsDoNotEndTheList()
    {
        Assert.Equal(["1", "[']','x']"], CsvRecordSplitter.Split("1,[']','x']", isListColumn: i => i == 1));
        Assert.Equal(["1", "[\"[,\",'a]']", "z"], CsvRecordSplitter.Split("1,[\"[,\",'a]'],z", isListColumn: i => i == 1));

        using var db = BogDatabase.CreateInMemory();
        using var c = new BogConnection(db);
        c.Query("CREATE NODE TABLE T(id INT64 PRIMARY KEY, s STRING[2])").ThrowIfFailed();
        c.Query($"COPY T FROM '{Csv("id,s\n1,[']','x']\n")}' (header=true)").ThrowIfFailed();
        Assert.Equal(new object?[] { "]", "x" }, Items(Column(c, "MATCH (t:T) RETURN t.s").Single()));
    }
}
